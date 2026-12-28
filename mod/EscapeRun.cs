using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    public sealed class EscapeObservation
    {
        public string phase, reason, room, controlMode;
        public string protection;
        public int stableTicks, escapeStepTicks;
        public float? contactMargin;
        public long? returnAction, returnTick;
        public string returnRoute;
        public int returnCount;
        public float returnPenalty;
        public bool returnHistoryFull;
        public long episode, lastProgressTick;
        public string targetId;
        public CounterRejection lastCounterRejection;
        public string authorityReason;
        public long holdUntilTick, quietSinceTick;
        public bool postCounterBlocked;
        public int? targetX, targetY;
        public string routeKey, routeState, routeReason, blockedRouteKey, blockedRouteReason;
        public string timeoutReview;
        public long? routeStateTick, blockedRouteTick;
        public string shelter, shelterTravel, shelterPlanSource;
        public long? shelterSupportTick;
    }

    internal sealed class EscapeRun
    {
        private const int StableTicks = 4;
        private long lastSample = -1, lastEpoch, segmentAction;
        private int segmentIndex;
        private long segmentReplans;
        private long? sandbox;
        private int stable, clear;
        private RetreatWindow window;
        internal bool Guarding { get; private set; }
        internal readonly RetreatHistory History = new RetreatHistory();
        internal RetreatSample Previous;
        private void RestartConfirmation()
        {
            stable = clear = stalemateTicks = 0;
            quietSince = 0;
            lastSample = -1;
        }
        private bool lowerAlert, postCounterBlocked, exitingPipe;
        private string authorityReason;
        private const int LostThreatTicks = 80;
        private const int UnseenReleaseTicks = LostThreatTicks * 2;
        private const int StalemateReleaseTicks = 240;
        private const int WatchHandoffTicks = 600;
        private int stalemateTicks;
        private readonly List<BlockedEdge> blockedEdges = new List<BlockedEdge>(8);
        private PrimitiveRetreatDestination destination;
        private long started, story, quietSince, pressureSince, lastPressure, lastProgress,
            clearanceUntil, completedEpisode, completedEpoch;
        private int slot;
        private string room, completion, completedTarget, pressingThreat;
        private Vector2 origin, originFoot;
        private float bestProgress, initialDistance, bestDistance;
        private bool reachedSupport;
        private long postArrivalUntil;
        private IntVector2? commandedMouth;
        private string commandedRoute;
        private long mouthCommandTick, mouthCommandAction;
        private ShelterReturnHint shelter;
        private string shelterPlanSource;
        private long shelterSupportTick;
        private Vector2 shelterHead, shelterFoot;
        private BeamAscentObservation blockedAscent;
        private string blockedAscentTarget;

        private string routeKey, routeState, routeReason, blockedRouteKey, blockedRouteReason;
        private long routeStateTick, blockedRouteTick;
        private long? navigationRequestedTick, navigationAction;

        private sealed class BlockedEdge
        {
            internal IntVector2 from, to;
            internal string threat;
            internal Vector2? position;
        }

        internal Danger Threat { get; private set; }
        internal bool Active { get { return Threat != null; } }
        internal long StartedTick { get { return started; } }
        // Plugin ticks survive scene changes and authorization resets.
        internal long LastCompletedTick { get; private set; }
        private long lastWeaponPickupTick;
        internal long IgnoreCounterThroughTick { get { return Math.Max(LastCompletedTick, lastWeaponPickupTick); } }
        internal bool HasVerifiedSupport { get { return reachedSupport; } }
        internal IntVector2? CurrentGoal { get { return destination == null ? (IntVector2?)null :
            new IntVector2(destination.tileX, destination.tileY); } }
        internal bool TowardShelter { get { return destination != null && destination.towardShelter; } }
        internal bool HasShelterSupport { get { return shelter != null && shelterSupportTick > 0; } }
        internal bool Committed { get { return routeState == "committed"; } }
        internal bool Holding { get { return routeState == "holding"; } }
        internal bool HoldValid { get { return Holding && !window.closing && !window.Urgent; } }
        internal string NavigationFailure { get; private set; }
        private long failedAt;
        private Vector2 failedFoot, failedThreat;
        private bool failedSupported;
        private const string SolidCenter = "live_body_center_solid";
        private long recoveredCenterTick = -1;
        private long? hazardAction;
        private long hazardInputTick;
        private bool localHazardLimit;
        private bool retryableTimeout;
        private int closingSamples;
        private string closingSource;
        private bool secondaryExposed;
        internal string NavigationWaitPhase { get; private set; }

        internal void Reset()
        {
            Guarding = false;
            RestartConfirmation();
            Threat = null;
            postCounterBlocked = lowerAlert = exitingPipe = false;
            authorityReason = null;
            blockedAscent = null;
            blockedAscentTarget = null;
            clearanceUntil = postArrivalUntil = 0;
            pressureSince = 0;
            pressingThreat = null;
            ClearEscapeRoute();
        }

        private void ClearEscapeRoute()
        {
            hazardAction = null;
            localHazardLimit = false;
            retryableTimeout = false;
            closingSamples = 0;
            secondaryExposed = false;
            History.Clear();
            destination = null;
            completion = null;
            commandedMouth = null;
            commandedRoute = null;
            blockedEdges.Clear();
            routeKey = routeState = routeReason = blockedRouteKey = blockedRouteReason = null;
            routeStateTick = blockedRouteTick = 0;
            navigationRequestedTick = null;
            NavigationFailure = NavigationWaitPhase = null;
            shelter = null;
            shelterPlanSource = null;
            shelterSupportTick = 0;
        }

        private void Start(Observation frame, Danger danger, bool newThreat = false)
        {
            sandbox = frame.sandboxSessionId;
            Guarding = false;
            RestartConfirmation();
            Threat = danger;
            if (!newThreat) lowerAlert = !DangerLevels.IsEmergency(danger);
            blockedAscent = danger.beamExitBlocked ? frame.beamAscent : null;
            blockedAscentTarget = blockedAscent == null ? null : danger.creatureId;
            if (!newThreat) started = frame.tick;
            lastProgress = frame.tick;
            room = frame.room;
            story = frame.storySession;
            slot = frame.slot;
            origin = Head(frame);
            originFoot = Foot(frame);
            initialDistance = bestDistance = Vector2.Distance(origin, Point(danger));
            bestProgress = 0;
            beamDescent = 0;
            quietSince = 0;
            if (newThreat)
            {
                NavigationFailure = null;
                return;
            }
            postCounterBlocked = false;
            reachedSupport = false;
            exitingPipe = false;
            ClearEscapeRoute();
        }

        private void Complete(Observation frame, string reason)
        {
            History.Clear();
            Guarding = false;
            if (reason == "verified_room_exit" && commandedRoute != null)
            {
                routeKey = commandedRoute;
                RecordRouteState(frame.tick, "crossed", "native_room_passage");
            }
            completedEpisode = Threat.episode;
            completedEpoch = frame.epoch;
            completedTarget = Threat.creatureId;
            LastCompletedTick = frame.tick;
            Threat = null;
            postCounterBlocked = false;
            exitingPipe = false;
            destination = null;
            navigationRequestedTick = null;
            NavigationWaitPhase = NavigationFailure = null;
            completion = reason;
            clearanceUntil = frame.tick + WatchHandoffTicks;
            if (reason == "verified_room_exit") postArrivalUntil = frame.tick + 64;
        }

        private static float NearestDistance(Observation frame, Danger danger)
        {
            return Mathf.Min(Vector2.Distance(Head(frame), Point(danger)), Vector2.Distance(Foot(frame), Point(danger)));
        }

        private bool SameHandoff(Observation frame)
        {
            return completion != null && frame.slot == slot && frame.storySession == story &&
                frame.sandboxSessionId == sandbox && frame.room == room && frame.epoch == completedEpoch &&
                frame.tick >= LastCompletedTick;
        }

        private static bool QuietWatch(Observation frame, Danger danger)
        {
            return danger != null && danger.visible && danger.level == DangerLevels.Watch &&
                !danger.blocksRoute && !danger.beamExitBlocked && danger.approach <= .5f &&
                NearestDistance(frame, danger) >= Math.Max(110f, danger.preferredSpacing.GetValueOrDefault() + 30f);
        }

        // A waiting heartbeat is not pressure. A closing target still passes
        // through the measured approach and immediate contact gates in Update.
        internal static bool NeedsPassiveGuard(Observation frame, Danger danger)
        {
            return danger != null && danger.visible && !QuietWatch(frame, danger);
        }

        internal bool Update(Observation frame, Danger observed, bool authorized, bool supported,
            bool screened, bool shelterScreened = false, bool shelterSupported = false, bool lostThreatScreened = false,
            bool secondaryClear = true, bool passiveGuard = false, bool counterUnarmed = false, bool counterSafe = false,
            RetreatWindow timing = default(RetreatWindow), Func<bool> yieldMovement = null, bool trustedPipe = false,
            PrimitiveNavigationReceipt segment = null, bool centersRecovered = false)
        {
            if (Active && (slot != frame.slot || story != frame.storySession || sandbox != frame.sandboxSessionId))
            {
                Reset();
                return false;
            }
            if (Active && frame.status == "ready" && frame.room != room)
            {
                var entry = frame.ownEntry;
                if (commandedMouth.HasValue && entry != null &&
                    commandedMouth.Value == new IntVector2(entry.tileX, entry.tileY) &&
                    entry.tick >= mouthCommandTick - 1 && entry.tick <= mouthCommandTick + 3 &&
                    Crossed(entry, frame.ownArrival, room, frame.room, started, frame.carried) && entry.action == mouthCommandAction)
                {
                    // Native arrival proves the crossing, not that both chunks have left
                    // the outlet. Keep the same primitive action until its egress receipt.
                    exitingPipe = true;
                    room = frame.room;
                    blockedEdges.Clear();
                    blockedAscent = null;
                    blockedAscentTarget = null;
                    postArrivalUntil = frame.tick + 64;
                    quietSince = 0;
                    authorityReason = "pipe_egress";
                }
                else Reset();
            }
            if (!authorized)
            {
                if (Active || clearanceUntil == 0) Reset();
                return false;
            }
            if (frame.status != "ready" || frame.carried)
            {
                RestartConfirmation();
                if (frame.carried || frame.status == "dead") Reset();
                return false;
            }
            if (exitingPipe || trustedPipe && Active) { RestartConfirmation(); return true; }
            window = timing;
            if (window.Urgent && window.source.HasValue && (observed == null || !DangerLevels.IsEmergency(observed)))
            {
                var t = window.source.Value;
                observed = new Danger { visible = true, creatureId = t.id, x = t.position.x, y = t.position.y,
                    episode = Active ? Threat.episode : frame.tick, lastSeenTick = frame.tick,
                    level = DangerLevels.Emergency, reason = "contact_margin" };
            }
            bool urgent = DangerLevels.IsEmergency(observed) || window.Urgent;
            bool caution = observed != null && observed.visible && observed.level == DangerLevels.Caution &&
                (observed.reason != "approach" || observed.witnessedApproach > 0f || window.closing) &&
                (observed.reason != "nearby" || observed.openLine || observed.blocksRoute);
            bool guard = passiveGuard && observed != null && observed.visible;
            bool stopBeforeConflict = !urgent && observed != null && observed.visible && observed.blocksRoute &&
                !observed.beamExitBlocked && !window.closing && RetreatWindow.Stable(frame, supported);
            // Let L1 observe the completed handoff before waiting-only watch can
            // claim the same episode again; real caution/emergency still preempts.
            if (guard && SameHandoff(frame) && observed.creatureId == completedTarget &&
                observed.episode == completedEpisode && observed.level == DangerLevels.Watch &&
                !observed.blocksRoute && !observed.beamExitBlocked &&
                (QuietWatch(frame, observed) || frame.tick <= clearanceUntil && !window.closing &&
                    NearestDistance(frame, observed) >= 110f)) guard = false;
            bool obstructsAscent = observed != null && observed.visible && observed.beamExitBlocked;
            bool renewed = observed != null && observed.visible && observed.openLine &&
                (observed.blocksRoute || observed.approach > 1.1f && observed.witnessedApproach > .7f);
            if (!Active)
            {
                bool pressing = renewed && observed.approach >= 1.2f && observed.witnessedApproach >= 1f &&
                    (observed.blocksRoute || (Vector2.Distance(Head(frame), Point(observed)) - 27f) /
                        Mathf.Max(4.2f, observed.approach) < 36f);
                if (!pressing) pressureSince = 0;
                else
                {
                    if (pressureSince == 0 || observed.creatureId != pressingThreat || frame.tick - lastPressure > 4)
                        pressureSince = frame.tick;
                    pressingThreat = observed.creatureId;
                    lastPressure = frame.tick;
                }
                if (!urgent && !caution && !guard && !counterUnarmed && !obstructsAscent &&
                    (pressureSince == 0 || frame.tick - pressureSince < 3)) return false;
                if (observed == null) return false;
                Start(frame, observed);
                Guarding = stopBeforeConflict;
            }
            postCounterBlocked |= counterUnarmed;
            if (counterSafe) postCounterBlocked = false;
            authorityReason = postCounterBlocked ? "counter_unarmed_threat" :
                urgent ? "emergency" : caution ? "caution" : guard ? "passive_guard" : "release_cooldown";
            bool same = observed != null && observed.creatureId == Threat.creatureId;
            if (observed != null && (urgent || obstructsAscent) && !same) Start(frame, observed, true);
            else if (same && observed.visible)
            {
                Threat = observed;
                if (obstructsAscent)
                {
                    blockedAscent = frame.beamAscent;
                    blockedAscentTarget = observed.creatureId;
                }
            }

            if ((observed == null || !observed.visible) && frame.routeThreats != null)
                foreach (var sample in frame.routeThreats)
                    if (sample.id == Threat.creatureId)
                    {
                        Threat = observed = new Danger { creatureId = sample.id, creature = Threat.creature,
                            episode = Threat.episode, preferredSpacing = Threat.preferredSpacing,
                            level = DangerLevels.Watch, visible = true, lastSeenTick = frame.tick,
                            x = sample.position.x, y = sample.position.y, approach = window.closing ? 1f : 0f };
                        break;
                    }
            float traveled = Mathf.Min(Vector2.Distance(Head(frame), origin), Vector2.Distance(Foot(frame), originFoot));
            if (traveled >= bestProgress + 5f)
            {
                bestProgress = traveled;
                if (blockedAscent == null) lastProgress = frame.tick;
            }
            if (blockedAscent != null && TrackBeamDescent(frame)) lastProgress = frame.tick;
            float distance = Vector2.Distance(Head(frame), Point(Threat));
            bestDistance = Mathf.Max(distance, bestDistance);
            bool shelterSeparation = (observed == null || !observed.visible) &&
                CanReleaseTowardShelter(frame, supported || shelterSupported, shelterScreened);
            bool oldSightingSeparation = lostThreatScreened && CanSettleAfterLoss(frame, observed);
            bool newExposure = !secondaryClear && !secondaryExposed;
            secondaryExposed = !secondaryClear;
            bool liveClearance = CanReleaseCurrentThreat(frame, observed, supported);
            bool stableSupport = RetreatWindow.Stable(frame, supported);
            bool steady = stableSupport && window.CanConfirm &&
                !urgent && !renewed && !obstructsAscent && (!window.closing || window.Margin >= 1f);
            bool gap = lastEpoch != frame.epoch || frame.tick < lastSample || frame.tick > lastSample + 1;
            if (gap)
                RestartConfirmation();
            int add = frame.tick == lastSample ? 0 : 1;
            // Risk history and final contact confirmation have different clocks.
            // A flicker in a stationary corridor resets the latter only.
            bool corridor = frame.bodyMode == "CorridorClimb" && !frame.breathControl &&
                !frame.breathSurfacing && frame.submersion <= .12f;
            bool stalemateEligible = QuietWatch(frame, observed) && window.CanConfirm &&
                !urgent && !renewed && !window.closing && secondaryClear && !postCounterBlocked &&
                (Guarding || HoldValid || NavigationFailure != null || corridor && !Committed) &&
                (stableSupport || corridor);
            stalemateTicks = stalemateEligible ? Math.Min(StalemateReleaseTicks, stalemateTicks + add) : 0;
            bool rain = frame.habitat != null && frame.habitat.campaign != null && frame.habitat.rainTicks < 2200;
            bool stalemateClear = stalemateTicks >= (rain ? StableTicks : StalemateReleaseTicks);
            // At a mouth the native idle pose can persist without ever
            // producing a graph support. Only retire an already stopped owner.
            bool unseenIdle = (observed == null || !observed.visible) && window.CanConfirm &&
                !urgent && !renewed && !window.closing && secondaryClear && !postCounterBlocked &&
                (frame.tick - Threat.lastSeenTick >= (rain ? LostThreatTicks / 2 : UnseenReleaseTicks) ||
                 frame.tick - Threat.lastSeenTick > DangerLevels.EmergencyMemory &&
                 NearestDistance(frame, Threat) >= Math.Max(170f, Threat.preferredSpacing.GetValueOrDefault() + 40f));
            bool idleHandoff = (stalemateClear || unseenIdle) && corridor && frame.corridorAtRest && !Committed &&
                (NavigationFailure != null || HoldValid) && (segment == null || segment.status != "running");
            bool separated = counterSafe || observed == null || !observed.visible || stalemateClear || !observed.blocksRoute &&
                observed.approach <= .5f && NearestDistance(frame, observed) >= Math.Max(170f, observed.preferredSpacing.GetValueOrDefault() + 40f);
            bool confirming = (steady || idleHandoff) && !window.closing && !caution && separated && secondaryClear &&
                (liveClearance || stalemateClear || idleHandoff || CanSettle(frame, supported, screened) || shelterSeparation || oldSightingSeparation ||
                 lowerAlert && supported && separated && !postCounterBlocked) &&
                (counterSafe || !urgent && !renewed);
            // A timeout during release cooldown can outlive an entire slow approach.
            // Require consecutive measured pressure; a stale watch or velocity spike is not enough.
            string source = window.source.HasValue ? window.source.Value.id : null;
            if (gap || source != closingSource) closingSamples = 0;
            closingSource = source;
            closingSamples = window.closing && source != null && NavigationFailure == "primitive_timeout" &&
                RetreatWindow.Stable(frame, supported) ? Math.Min(StableTicks, closingSamples + add) : 0;
            lastSample = frame.tick;
            lastEpoch = frame.epoch;
            stable = steady ? Math.Min(StableTicks, stable + add) : 0;
            // Changing the active edge invalidates only the route confirmation, not body support.
            if (segment != null && segment.status == "running" && OwnsNavigation(frame, segment))
            {
                if (segment.id != segmentAction || segment.stepIndex != segmentIndex || segment.replans != segmentReplans)
                    clear = 0;
                segmentAction = segment.id;
                segmentIndex = segment.stepIndex;
                segmentReplans = segment.replans;
            }
            clear = confirming ? Math.Min(StableTicks, clear + add) : 0;
            quietSince = clear == 0 ? 0 : frame.tick - clear + 1;
            if (urgent || renewed && !stopBeforeConflict || obstructsAscent || window.closing || !secondaryClear ||
                !stableSupport)
                Guarding = false;
            // Retire a stale hold once per newly exposed secondary, not every
            // frame if the planner confirms that staying put is still safest.
            if (Holding && newExposure)
                RecordRouteState(frame.tick, "retrying", "secondary_threat_exposed");
            if (!stableSupport && idleHandoff && clear == StableTicks && (yieldMovement == null || yieldMovement()))
            {
                Complete(frame, "idle_corridor_handoff");
                return false;
            }
            bool canStop = stable == StableTicks && secondaryClear && !window.closing &&
                (!Committed || clear == StableTicks || DangerLevels.Rank(observed) < 2 && !guard) &&
                (Guarding || (yieldMovement != null ? yieldMovement() : !Committed));
            if (canStop)
            {
                destination = null;
                navigationRequestedTick = navigationAction = null;
                NavigationFailure = NavigationWaitPhase = routeKey = null;
                if (!Guarding) RecordRouteState(frame.tick, "holding", "stable_support");
                Guarding = true;
            }
            if (clear == StableTicks && canStop)
            {
                Complete(frame, shelterSeparation ? "shelter_supported_separation" :
                    oldSightingSeparation ? "lost_threat_screened" :
                    stalemateClear && !liveClearance ? "non_approaching_stalemate" :
                    liveClearance ? "current_threat_separated" : "supported_separation");
                return false;
            }
            bool pressuredTimeout = retryableTimeout && closingSamples == StableTicks;
            if ((urgent || pressuredTimeout) && !Guarding && NavigationFailure != null && RetryDue(frame, supported, centersRecovered))
            {
                // Invalidate already retired the request. RequestNavigation will stamp a
                // new owner; keep the encounter, forbidden edges and failure evidence.
                NavigationFailure = null;
                RecordRouteState(frame.tick, "retrying", urgent ? "emergency_reassessment" : "closing_after_timeout");
            }
            return true;
        }

        // Epoch is prepared before UpdateEscape. Revision and danger generation
        // are stamped later in Publish, so compare with the last owned frame.
        internal bool CentersRecovered(Observation frame, Observation previous, PrimitiveNavigationReceipt receipt,
            Room current, HashSet<IntVector2> seen, Rect view)
        {
            if (NavigationFailure != SolidCenter || current == null || previous == null || receipt == null ||
                frame.status != "ready" || frame.carried || !NativeMovement.EscapeSupported(frame) ||
                previous.slot != frame.slot || previous.storySession != frame.storySession ||
                previous.sandboxSessionId != frame.sandboxSessionId || previous.room != frame.room ||
                !previous.defenseActive || previous.tick + 1 != frame.tick || previous.epoch != frame.epoch ||
                previous.nativeEscapeStartedTick != started || previous.actionRevision != receipt.actionRevision ||
                previous.dangerGeneration != receipt.generation || receipt.epoch != frame.epoch ||
                receipt.id != navigationAction || receipt.source != "defense" || receipt.status != "blocked" ||
                receipt.reason != SolidCenter || receipt.room != frame.room || receipt.slot != frame.slot ||
                receipt.storySession != frame.storySession || receipt.stageReplans >= PrimitiveExecutor.MaxStageReplans ||
                receipt.localReplans >= PrimitiveExecutor.MaxLocalReplans) return false;
            var p = frame.physics;
            if (p == null || !p.Usable) return false;
            var head = Head(frame); var foot = Foot(frame);
            float reach = p.bodyLength + p.headRadius + p.rearRadius;
            return (head - foot).sqrMagnitude <= reach * reach &&
                PrimitivePlanner.IsKnownOpen(current, current.GetTilePosition(head), seen, view) &&
                PrimitivePlanner.IsKnownOpen(current, current.GetTilePosition(foot), seen, view);
        }

        private bool RetryDue(Observation frame, bool supported, bool centersRecovered)
        {
            long age = frame.tick - failedAt;
            if (NavigationFailure == SolidCenter)
            {
                // A timer can never clear a solid or unknown body center.
                if (!supported || !centersRecovered) { recoveredCenterTick = -1; return false; }
                bool confirmed = recoveredCenterTick == frame.tick - 1;
                recoveredCenterTick = frame.tick;
                return age >= 4 && confirmed;
            }
            // A new request inherits the exhausted local budget. Even a moving
            // threat must not force a new signature every few ticks in this case.
            if (NavigationFailure == "native_replan_limit") return localHazardLimit && age >= 20;
            if (!retryableTimeout && NavigationFailure != RouteHazards.Blocked && NavigationFailure != "no_safer_reachable_support" &&
                NavigationFailure != "no_path_in_current_graph" && NavigationFailure != "waiting_for_planner_timeout")
                return false;
            if (age < 4) return false;
            // A new foothold or one tile of movement changes the local graph.
            // Bound the wait even if pinned; the executor still owns support checks.
            return age >= 20 || supported && (!failedSupported ||
                (Foot(frame) - failedFoot).sqrMagnitude >= 400f ||
                (Point(Threat) - failedThreat).sqrMagnitude >= 400f);
        }

        internal void ObserveWeaponPickup(Observation frame, long tick)
        {
            if (!Active || slot != frame.slot || story != frame.storySession || room != frame.room || tick != frame.tick + 1)
                return;
            postCounterBlocked = false;
            lastWeaponPickupTick = tick;
        }

        private float beamDescent;

        private bool CanReleaseCurrentThreat(Observation frame, Danger observed, bool supported)
        {
            // A failed route is not a threat observation. Re-evaluate the live scene
            // even when an emergency began before any reachable support was found.
            bool stable = RetreatWindow.Stable(frame, supported);
            if (!stable || DangerLevels.Rank(observed) >= 2) return false;
            var current = observed != null && observed.visible ? observed : Threat;
            bool visible = observed != null && observed.visible;
            if (current == null || visible && (current.blocksRoute || current.beamExitBlocked)) return false;
            if (visible && observed.approach > .5f) return false;
            // Missing sight alone does not prove that a nearby predator is safe.
            // Keep the existing screened-loss path for closer last-seen positions.
            if (!visible && frame.tick - Threat.lastSeenTick <= DangerLevels.EmergencyMemory) return false;
            // After two lost-threat observation windows, that old coordinate cannot
            // remain current collision evidence. Consecutive verification,
            // stable body contact and other live threats still gate the handoff.
            if (!visible && frame.tick - Threat.lastSeenTick >= UnseenReleaseTicks) return true;
            return NearestDistance(frame, current) >= Math.Max(170f, current.preferredSpacing.GetValueOrDefault() + 40f);
        }

        private bool TrackBeamDescent(Observation frame)
        {
            float center = blockedAscent.column * 20 + 10;
            if (Math.Abs(frame.x - center) > 20f || Math.Abs(frame.footX - center) > 20f) return false;
            float descent = Mathf.Min(origin.y - frame.y, originFoot.y - frame.footY);
            if (descent < beamDescent + 4f) return false;
            beamDescent = descent;
            return true;
        }

        internal bool BlocksAscent(IntVector2 from)
        { return blockedAscent != null && from.x == blockedAscent.column && from.y <= blockedAscent.targetY + 1; }

        internal bool AllowsEscapeStep(IntVector2 from, IntVector2 to)
        { return !BlocksAscent(from) || to.x != from.x || to.y <= from.y; }

        internal void WitnessBeamExitBlock(Observation frame, Room current, string id, Vector2 foe)
        {
            if (blockedAscent == null || id != blockedAscentTarget || slot != frame.slot || story != frame.storySession ||
                room != frame.room || frame.room != frame.viewRoom) return;
            var head = Head(frame);
            bool open = current.VisualContact(head, foe) || current.VisualContact(Foot(frame), foe);
            var end = current.MiddleOfTile(blockedAscent.column, blockedAscent.targetY);
            if (!BeamAscent.Occupied(blockedAscent, head, foe, open, current.VisualContact(end, foe))) return;
            frame.beamExitBlock = new BeamExitBlock { column = blockedAscent.column, targetY = blockedAscent.targetY,
                creatureId = id, threatY = foe.y };
        }

        internal bool CanSettleAfterLoss(Observation frame, Danger observed)
        {
            if (!Active || frame.tick - Threat.lastSeenTick < LostThreatTicks ||
                observed != null && observed.visible || !RetreatWindow.Stable(frame, NativeMovement.EscapeSupported(frame))) return false;
            var lastPosition = Point(Threat);
            return (Head(frame) - lastPosition).sqrMagnitude >= 105f * 105f &&
                (Foot(frame) - lastPosition).sqrMagnitude >= 105f * 105f;
        }

        internal bool CanSettle(Observation frame, bool supported, bool screened)
        {
            // ContinueEscape also calls this outside the release confirmation
            // path. Earlier support must never hide a new approach or exposure.
            if (!reachedSupport || !supported || !Active || window.closing || !window.CanConfirm || secondaryExposed)
                return false;
            float distance = Vector2.Distance(Head(frame), Point(Threat));
            float traveled = Mathf.Min(Vector2.Distance(Head(frame), origin), Vector2.Distance(Foot(frame), originFoot));
            float gain = distance - initialDistance;
            float reachTime = (distance - 27f) / Mathf.Clamp(Threat.approach, 4.2f, 11f);
            return traveled >= 42f && traveled >= bestProgress - 18f && distance >= bestDistance - 35f &&
                (screened && distance >= 88f && gain >= 32f || reachTime >= 38f && gain >= 55f);
        }

        internal Danger Effective(Danger observed)
        {
            if (!Active || DangerLevels.IsEmergency(observed)) return observed;
            if (window.Urgent && Threat.reason == "contact_margin") return Threat;
            // defenseActive owns input during cooldown; it must not turn an actual
            // watch/lost observation back into an emergency on the next scan.
            if (observed != null && DangerLevels.Rank(observed) < 2) return observed;
            if (observed == null && Threat.lastSeenTick == lastSample && Threat.visible) return Threat;
            if (observed == null || exitingPipe)
                return observed ?? new Danger { episode = Threat.episode, creatureId = Threat.creatureId,
                    creature = Threat.creature, x = Threat.x, y = Threat.y, lastSeenTick = Threat.lastSeenTick,
                    level = DangerLevels.Watch, reason = "last_seen", visible = false };
            if (lowerAlert && observed != null) return observed;
            var threat = Threat;
            bool visible = observed != null && observed.visible && observed.creatureId == threat.creatureId;
            return new Danger { episode = threat.episode, creatureId = threat.creatureId, creature = threat.creature,
                x = threat.x, y = threat.y, lastSeenTick = threat.lastSeenTick, visible = visible,
                level = DangerLevels.Emergency, reason = visible && observed.beamExitBlocked ? "beam_exit_occupied" : "escape_continuing",
                beamExitBlocked = visible && observed.beamExitBlocked, blocksRoute = visible && threat.blocksRoute };
        }

        internal DefensePlanContext PlanContext(Observation frame, Room current, ShelterReturnHint hint, string retreatBias,
            bool rescueEnabled = false, Func<Landmark, float> neighborPenalty = null, Func<string, bool> originRoomSafe = null)
        {
            return new DefensePlanContext(
                (from, to) => AllowsEscapeStep(from, to) && AllowsRouteEdge(frame, from, to,
                    (a, b) => RouteHazards.ClearEscapeEdge(frame.routeThreats, current, a, b, current.VisualContact, true)),
                mark => AvoidReturnMouth(frame, mark, originRoomSafe), hint, retreatBias, frame.nativeRetreatAlly, previous: Previous,
                returnPenalty: mark => History.Penalty(frame, Threat, mark),
                protection: PartnerProtection.Observe(frame, retreatBias, rescueEnabled),
                neighborPenalty: neighborPenalty);
        }

        internal long RequestNavigation(Observation frame)
        {
            if (!navigationRequestedTick.HasValue)
            {
                navigationRequestedTick = frame.tick;
                navigationAction = null;
            }
            return navigationRequestedTick.Value;
        }

        private void BeginShelterTravel(Observation frame, ShelterReturnHint hint, string source)
        {
            if (shelter == null || shelter.room != hint.room || shelter.destination != hint.destination ||
                shelter.mouthX != hint.mouthX || shelter.mouthY != hint.mouthY)
            {
                shelterSupportTick = 0;
                shelterHead = Head(frame);
                shelterFoot = Foot(frame);
            }
            shelter = hint;
            shelterPlanSource = source;
        }

        private void RecordRouteState(long tick, string state, string reason)
        {
            routeState = state;
            routeReason = reason;
            routeStateTick = tick;
        }

        internal void YieldNavigationToCounter(long tick)
        {
            if (!Active) return;
            if (Committed) RecordRouteState(tick, "yielded", "counter_preempted");
            destination = null;
            navigationRequestedTick = null;
            NavigationFailure = NavigationWaitPhase = null;
        }

        internal void Invalidate(long tick, string reason)
        {
            if (Committed)
            {
                RecordRouteState(tick, "blocked", reason);
                blockedRouteKey = routeKey;
                blockedRouteReason = reason;
                blockedRouteTick = tick;
            }
            destination = null;
            navigationRequestedTick = null;
            NavigationWaitPhase = null;
        }

        internal void RememberBlock(Observation frame, IntVector2 from, IntVector2 to, RouteHazardObservation hazard)
        {
            // ReplanForHazard calls this before TrySpendReplan, even for a
            // duplicate edge. End stamps the same input frame, not the later poll.
            hazardAction = hazard != null && hazard.reason == RouteHazards.Blocked ? hazard.action : null;
            hazardInputTick = frame.tick;
            string id = hazard == null ? null : hazard.creatureId;
            if (from != to && !blockedEdges.Exists(edge => edge.from == from && edge.to == to && edge.threat == id))
            {
                if (blockedEdges.Count == 12) blockedEdges.RemoveAt(0);
                blockedEdges.Add(new BlockedEdge { from = from, to = to, threat = id,
                    position = hazard == null ? null : hazard.threatPosition ?? Witness(frame, id) });
            }
        }

        private static Vector2? Witness(Observation frame, string id)
        {
            if (id != null && frame.routeThreats != null)
                foreach (var threat in frame.routeThreats)
                    if (threat.id == id) return threat.position;
            return null;
        }

        internal bool AllowsRouteEdge(Observation frame, IntVector2 from, IntVector2 to,
            Func<IntVector2, IntVector2, bool> nowClear)
        {
            for (int i = blockedEdges.Count - 1; i >= 0; i--)
            {
                var edge = blockedEdges[i];
                if (Math.Abs(from.x - edge.from.x) > 1 || Math.Abs(from.y - edge.from.y) > 1 ||
                    to != edge.to && !SameDirection(edge, from, to)) continue;
                var position = Witness(frame, edge.threat);
                if (position.HasValue && (!edge.position.HasValue ||
                    (position.Value - edge.position.Value).sqrMagnitude >= 20f * 20f) &&
                    nowClear(edge.from, edge.to)) blockedEdges.RemoveAt(i);
                else return false;
            }
            return true;
        }

        private static bool SameDirection(BlockedEdge edge, IntVector2 from, IntVector2 to)
        {
            int x = Math.Sign(to.x - from.x), y = Math.Sign(to.y - from.y);
            return x == Math.Sign(edge.to.x - edge.from.x) && y == Math.Sign(edge.to.y - edge.from.y) &&
                (x == 0 ? from.x == edge.from.x : from.y == edge.from.y);
        }

        internal bool CanReleaseTowardShelter(Observation frame, bool supported, bool screened)
        {
            if (!Active || shelter == null || !supported || frame.breathSurfacing || shelterSupportTick == 0 ||
                frame.tick - shelterSupportTick > 48 || frame.tick - Threat.lastSeenTick <= 32) return false;
            var mouth = new Vector2(shelter.mouthX * 20 + 10, shelter.mouthY * 20 + 10);
            float gain = Mathf.Min(Vector2.Distance(shelterHead, mouth) - Vector2.Distance(Head(frame), mouth),
                Vector2.Distance(shelterFoot, mouth) - Vector2.Distance(Foot(frame), mouth));
            float distance = Mathf.Min(Vector2.Distance(Head(frame), Point(Threat)), Vector2.Distance(Foot(frame), Point(Threat)));
            return gain >= 32f && distance >= (screened ? 105f : 220f);
        }

        internal bool OwnsNavigation(Observation frame, PrimitiveNavigationReceipt receipt)
        {
            return navigationRequestedTick.HasValue && receipt != null && receipt.source == "defense" &&
                receipt.target != null && receipt.target.kind == "retreat" && receipt.startedTick >= navigationRequestedTick.Value &&
                receipt.slot == frame.slot && receipt.storySession == frame.storySession &&
                (!navigationAction.HasValue || receipt.id == navigationAction.Value) &&
                (exitingPipe ? receipt.id == mouthCommandAction : receipt.target.room == room);
        }

        internal void ObserveExitEntry(Observation frame, PrimitiveNavigationReceipt receipt)
        {
            if (!OwnsNavigation(frame, receipt) || receipt.retreatDestination == null || !receipt.retreatDestination.exit) return;
            var exit = receipt.retreatDestination;
            var entry = receipt.entry;
            if (entry == null || entry.kind != "exit" || entry.action != receipt.id || entry.room != receipt.target.room ||
                entry.tileX != exit.tileX || entry.tileY != exit.tileY) return;
            navigationAction = receipt.id;
            commandedMouth = new IntVector2(entry.tileX, entry.tileY);
            commandedRoute = "exit:" + entry.tileX + "," + entry.tileY;
            mouthCommandTick = entry.tick;
            mouthCommandAction = receipt.id;
        }

        internal void ObserveNavigation(Observation frame, PrimitiveNavigationReceipt receipt)
        {
            if (!OwnsNavigation(frame, receipt)) return;
            navigationAction = receipt.id;
            ObserveExitEntry(frame, receipt);
            if (receipt.status == "holding" && receipt.reason == "safe_hold")
            {
                destination = null;
                navigationRequestedTick = null;
                NavigationWaitPhase = NavigationFailure = routeKey = null;
                RecordRouteState(frame.tick, "holding", receipt.reason);
                return;
            }
            NavigationWaitPhase = receipt.status == "running" && receipt.phase != null &&
                receipt.phase.StartsWith("waiting_for_", StringComparison.Ordinal) ? receipt.phase : null;
            if (receipt.retreatDestination != null && !ReferenceEquals(destination, receipt.retreatDestination))
            {
                destination = receipt.retreatDestination;
                routeKey = (destination.exit ? "exit:" : "support:") + destination.tileX + "," + destination.tileY;
                if (destination.shelterHint != null) BeginShelterTravel(frame, destination.shelterHint, "scored_support");
                RecordRouteState(frame.tick, "committed", "observed_destination");
            }
            if (receipt.status == "succeeded")
            {
                if (exitingPipe)
                {
                    if (receipt.reason != "native_pipe_settled" || receipt.arrival == null ||
                        receipt.arrival.room != frame.room || receipt.arrival.action != receipt.id) return;
                    Complete(frame, "verified_room_exit");
                    return;
                }
                reachedSupport = true; lastProgress = frame.tick;
                if (TowardShelter) shelterSupportTick = frame.tick;
                RecordRouteState(frame.tick, "supported", "primitive_destination_support");
                destination = null;
                navigationRequestedTick = null;
            }
            else if (receipt.status == "blocked" || receipt.status == "interrupted")
            {
                exitingPipe = false;
                Invalidate(frame.tick, receipt.reason);
                if (receipt.status == "blocked")
                {
                    NavigationFailure = receipt.reason;
                    closingSamples = 0;
                    // A timeout may outlive its action. Keep the stage ceiling from the owned receipt.
                    retryableTimeout = receipt.reason == "primitive_timeout" &&
                        receipt.stageReplans < PrimitiveExecutor.MaxStageReplans;
                    recoveredCenterTick = -1;
                    // lastReplanReason describes the last *paid* retry. It may
                    // be stale, or null when this action inherited all debits.
                    localHazardLimit = receipt.replanLimit == "local" &&
                        receipt.localReplans == PrimitiveExecutor.MaxLocalReplans &&
                        receipt.stageReplans >= receipt.localReplans && receipt.stageReplans < PrimitiveExecutor.MaxStageReplans &&
                        hazardAction == receipt.id && hazardInputTick == receipt.completedTick;
                    failedAt = frame.tick;
                    failedFoot = Foot(frame);
                    failedThreat = Point(Threat);
                    failedSupported = NativeMovement.EscapeSupported(frame);
                }
            }
        }

        internal bool AvoidReturnMouth(Observation frame, Landmark exit, Func<string, bool> originRoomSafe = null)
        {
            var arrival = frame.ownArrival;
            if (frame.tick >= postArrivalUntil || arrival == null || arrival.room != frame.room ||
                arrival.tileX != exit.tileX || arrival.tileY != exit.tileY)
                return false;
            var originRoom = frame.ownEntry == null ? null : frame.ownEntry.room;
            if (Threat != null && frame.tick - arrival.tick <= 32 &&
                (DangerLevels.IsEmergency(Threat) ||
                 Threat.openLine && Vector2.Distance(Head(frame), Point(Threat)) <= 115f) &&
                !String.IsNullOrEmpty(originRoom) && originRoom != frame.room &&
                originRoomSafe != null && originRoomSafe(originRoom))
                return false;
            return true;
        }

        internal void Publish(Observation frame, string phase, string reason)
        {
            if (!Active)
            {
                if (SameHandoff(frame) && frame.tick <= LastCompletedTick + 32)
                {
                    frame.escape = new EscapeObservation { phase = "clear", reason = completion, room = frame.room, controlMode = "normal",
                        episode = completedEpisode, targetId = completedTarget, lastProgressTick = lastProgress,
                        shelter = shelter == null ? null : shelter.shelter,
                        shelterPlanSource = shelterPlanSource,
                        shelterSupportTick = shelter == null || shelterSupportTick == 0 ? (long?)null : shelterSupportTick };
                    PublishRouteState(frame.escape);
                }
                return;
            }
            var goal = CurrentGoal;
            frame.escape = new EscapeObservation { phase = phase, reason = reason, episode = Threat.episode,
                protection = frame.nativeDefensePlan == null || frame.nativeDefensePlan.Protection == null ? null :
                    frame.nativeDefensePlan.Protection.reason,
                authorityReason = authorityReason, holdUntilTick = 0, stableTicks = stable,
                timeoutReview = NavigationFailure != "primitive_timeout" ? null :
                    !retryableTimeout ? "stage_budget_exhausted" :
                    window.Urgent || authorityReason == "emergency" ? "retry_cooldown" :
                    !window.closing ? "awaiting_separation_or_pressure" :
                    !RetreatWindow.Stable(frame, NativeMovement.EscapeSupported(frame)) ? "waiting_for_support" :
                    closingSamples < StableTicks ? "confirming_approach" : "retry_cooldown",
                controlMode = Guarding ? "guard" : "defense_retreat", contactMargin = window.Margin, escapeStepTicks = window.step,
                quietSinceTick = quietSince, postCounterBlocked = postCounterBlocked,
                targetId = Threat.creatureId, room = room,
                lastProgressTick = lastProgress, targetX = goal.HasValue ? (int?)goal.Value.x : null,
                targetY = goal.HasValue ? (int?)goal.Value.y : null,
                shelter = shelter == null ? null : shelter.shelter, shelterTravel = TowardShelter ? "toward_shelter" : null,
                shelterPlanSource = shelterPlanSource,
                shelterSupportTick = shelter == null || shelterSupportTick == 0 ? (long?)null : shelterSupportTick };
            PublishRouteState(frame.escape);
        }

        private void PublishRouteState(EscapeObservation result)
        {
            var last = History.Last;
            if (last != null)
            {
                result.returnAction = last.action;
                result.returnTick = last.tick;
                result.returnRoute = "exit:" + last.x + "," + last.y;
                result.returnCount = last.count;
                result.returnPenalty = last.penalty;
                result.returnHistoryFull = History.Saturated;
            }
            result.routeKey = routeKey;
            result.routeState = routeState;
            result.routeReason = routeReason;
            result.routeStateTick = routeKey == null ? (long?)null : routeStateTick;
            result.blockedRouteKey = blockedRouteKey;
            result.blockedRouteReason = blockedRouteReason;
            result.blockedRouteTick = blockedRouteKey == null ? (long?)null : blockedRouteTick;
        }

        internal static bool Crossed(Passage entry, Passage arrival, string from, string to, long started, bool carried)
        {
            return !carried && entry != null && arrival != null && !entry.carried && !arrival.carried &&
                entry.kind == "exit" && arrival.kind == "exit" && entry.id == arrival.id && entry.room == from &&
                arrival.room == to && from != to && entry.tick >= started && arrival.tick >= entry.tick &&
                entry.inputX * entry.inwardX + entry.inputY * entry.inwardY > 0;
        }

        internal static Vector2 Point(Danger d) { return new Vector2(d.x, d.y); }
        private static Vector2 Head(Observation s) { return new Vector2(s.x, s.y); }
        private static Vector2 Foot(Observation s) { return new Vector2(s.footX, s.footY); }
    }
}
