using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    // Value snapshots only. Navigation can be read long after the player has moved.
    public sealed class PrimitiveFailureChunk
    {
        public float x, y, vx, vy;
        public int contactX, contactY, onSlope;

        internal static PrimitiveFailureChunk Capture(BodyChunk chunk)
        {
            if (chunk == null || !Finite(chunk.pos.x) || !Finite(chunk.pos.y) ||
                !Finite(chunk.vel.x) || !Finite(chunk.vel.y)) return null;
            return new PrimitiveFailureChunk { x = chunk.pos.x, y = chunk.pos.y,
                vx = chunk.vel.x, vy = chunk.vel.y, contactX = chunk.ContactPoint.x,
                contactY = chunk.ContactPoint.y, onSlope = chunk.onSlope };
        }

        private static bool Finite(float value) { return !Single.IsNaN(value) && !Single.IsInfinity(value); }
    }

    public sealed class PrimitiveFailureInput
    {
        public long tick;
        public int x, y;
        public bool jump;
    }

    public sealed class PrimitiveFailureFrame
    {
        public long tick, action, epoch, storySession, generation, actionRevision, stepTick, launchTick;
        public int slot, stepIndex;
        public string room, phase, detail, bodyMode, animation;
        public bool launched, detached;
        public long? lastJumpInputTick;
        public int? canJump, jumpStun;
        public bool? standing;
        public PrimitiveFailureChunk head, rear;
        public PrimitiveFailureInput lastInput;
    }

    public sealed class PrimitiveNavigationReceipt
    {
        public long id, tick, epoch, storySession, generation, actionRevision, startedTick, inputTick, completedTick;
        public long replans, lastReplanTick;
        public int localReplans, stageReplans;
        public string replanLimit;
        public int slot, stepIndex;
        public long? ticksWithoutFloor;
        public string walkSupportDetail;
        public string room, kind, phase, status, reason, source, lastReplanReason;
        public string originRoom;
        public long originEpoch;
        public Passage entry, arrival;
        public NavigationTarget target;
        public FailedPrimitiveStep failedStep;
        public PrimitiveFailureFrame failureFrame;
        public PrimitiveRetreatDestination retreatDestination;
        public string retreatWeapon, retreatWeaponReason, retreatWeaponGraspedItem;
        public float? retreatScore, retreatOpportunity;
        public string protectionSelection;
        internal int protectionReplans;
        internal bool partnerYielded;
        public long? retreatWeaponGraspedTick;
        public string replanFailureReason;
        public NativeMotionReceipt pounceMotion;
        internal PrimitiveNavigationReceipt Copy() { return (PrimitiveNavigationReceipt)MemberwiseClone(); }
    }

    public sealed class PrimitiveRetreatDestination
    {
        public int tileX, tileY;
        public string support;
        public bool exit, towardShelter;
        internal ShelterReturnHint shelterHint;
    }

    // One instance per Control. Only the player's game-thread input callback calls Next.
    internal sealed partial class PrimitiveExecutor
    {
        private string failureDetail;
        private ActorInputReceipt confirmedInput, confirmedJump;
        private long validatedBodyTick = -1;

        internal bool Running { get { return receipt != null && receipt.status == "running"; } }
        internal bool EnteringPipe { get { return Running && (pipeContinuation || Step != null && Step.kind == "EnterPipe"); } }
        internal bool ContinuingPipe { get { return Running && pipeContinuation; } }
        internal bool TrustedPipeTransfer { get { return EnteringPipe && receipt.entry != null && receipt.entry.action == receipt.id &&
            (pipeContinuation || ValidStep(Step) && MatchesEntry(receipt.entry, Step)); } }
        internal bool CommittedPipeIngress { get { return !ContinuingPipe && (TrustedPipeTransfer || EnteringPipe && pipeSuctionObserved); } }
        internal bool CommittedFlight
        {
            get
            {
                return Running && receipt.inputTick > 0 && Step != null &&
                    (launched && (Step.kind == "JumpTo" || Step.kind == "DropFromBeam") ||
                     Step.kind == "PounceTo" && (pounceChargeOwner == receipt.id || PounceInFlight));
            }
        }
        internal RouteHazardObservation PendingHazard { get { return Running ? pendingHazard : null; } }
        internal bool SteeringAroundHazard { get { return PendingHazard != null && receipt.phase == "waiting_for_hazard_support"; } }
        internal bool DefenseRetreat { get { return receipt != null && retreat && receipt.source == "defense" &&
            receipt.target != null && receipt.target.kind == "retreat"; } }
        internal long Id { get { return receipt == null ? 0 : receipt.id; } }
        internal string Source { get { return receipt == null ? null : receipt.source; } }
        private bool HasPendingRetreatWeapon { get { return DefenseRetreat && !pipeContinuation &&
            !retreatWeaponWaypointResolved && plan != null && plan.steps != null && plan.retreatWeapon != null &&
            plan.retreatWeaponStepCount <= plan.steps.Length; } }
        private bool AtRetreatWeaponWaypoint { get { return HasPendingRetreatWeapon &&
            receipt.stepIndex == plan.retreatWeaponStepCount; } }
        private bool MovingThroughRetreatWeaponWaypoint { get { return AtRetreatWeaponWaypoint &&
            receipt.stepIndex < plan.steps.Length && FlatRetreatWeaponApproach; } }
        private bool FlatRetreatWeaponApproach
        {
            get
            {
                if (!HasPendingRetreatWeapon || plan.retreatWeaponStepCount < 1) return false;
                var approach = plan.steps[plan.retreatWeaponStepCount - 1];
                return ValidStep(approach) && approach.kind == "Walk" && approach.fromSupport == "floor" &&
                    approach.toSupport == "floor" && approach.takeoffTile[1] == approach.landingTile[1];
            }
        }
        // Borrowed game-thread view. Callers must not mutate the plan or retain it across ticks.
        internal bool TryReadPlan(out PrimitivePlan current, out int stepIndex, out string source, out bool isRetreat)
        {
            current = Running ? plan : null;
            stepIndex = receipt == null ? 0 : receipt.stepIndex;
            source = receipt == null ? null : receipt.source;
            isRetreat = retreat;
            return current != null;
        }
        private PrimitiveStep Step { get { return plan != null && plan.steps != null && receipt.stepIndex < plan.steps.Length ? plan.steps[receipt.stepIndex] : null; } }

        internal bool Matches(Observation frame, NavigationTarget target)
        {
            return receipt != null && SameScope(frame) && SameTarget(receipt.target, target);
        }

        internal static bool SameTarget(NavigationTarget a, NavigationTarget b)
        {
            return a != null && b != null && a.kind == b.kind && a.id == b.id && a.room == b.room &&
                a.x == b.x && a.y == b.y && a.stability == b.stability && SameAvoidEdges(a.avoidEdges, b.avoidEdges);
        }

        internal static bool SameAvoidEdges(NavigationEdge[] a, NavigationEdge[] b)
        {
            if (ReferenceEquals(a, b)) return true;
            if ((a == null ? 0 : a.Length) != (b == null ? 0 : b.Length)) return false;
            for (int i = 0; a != null && i < a.Length; i++)
                if (a[i].excluded != b[i].excluded || !a[i].Matches(b[i].kind, b[i].takeoffTile, b[i].landingTile)) return false;
            return true;
        }

        internal void Start(long id, Observation frame, NavigationTarget target, PrimitivePlan initial, bool isRetreat = false,
            string source = "navigate")
        {
            bool resume = isRetreat && source == "defense" && DefenseRetreat && encounterStart.HasValue &&
                encounterStart == frame.nativeEscapeStartedTick && receipt.room == frame.room &&
                receipt.slot == frame.slot && receipt.storySession == frame.storySession && receipt.status != "succeeded";
            var prior = receipt;
            encounterStart = isRetreat ? frame.nativeEscapeStartedTick : null;
            // Preserve encounter debits, never a previous action's suspended search.
            activeSearch = null;
            plannerWaitSince = -1;
            pendingFailureStep = null;
            pendingFailureReason = null;
            retreat = isRetreat;
            plan = initial;
            receipt = new PrimitiveNavigationReceipt { id = id, slot = frame.slot, room = frame.room,
                epoch = frame.epoch, storySession = frame.storySession, generation = frame.dangerGeneration,
                actionRevision = frame.actionRevision,
                startedTick = frame.tick, target = Clone(target), source = source, status = "running", phase = "planning" };
            ResetStep(frame.tick);
            lastTick = -1;
            lastInput = null;
            partnerWalkInput = null;
            crowdStep = null;
            targetTile = null;
            targetReplanTick = frame.tick;
            reachedFrontier = null;
            exploredFrontiers.Clear();
            if (resume)
            {
                receipt.stageReplans = prior.stageReplans;
                receipt.localReplans = prior.localReplans;
                receipt.protectionReplans = prior.protectionReplans;
                receipt.partnerYielded = prior.partnerYielded;
            }
            else ResetReplanStage();
            controlledActor = null;
            failureDetail = null;
            confirmedInput = confirmedJump = null;
            validatedBodyTick = -1;
            observedSolids.Clear();
            lastSupport = null;
            floorContactTick = -1;
            doorWaitSince = doorPlanTick = -1;
            supportWaitSince = -1;
            bodySpanSince = -1;
            pipeContinuation = egressPending = false;
            arrivalScopeAdopted = nativeExitCleared = false;
            pendingHazard = null;
            hazardStep = null;
            if (!resume) attemptedRetreatPickups.Clear();
            retreatWeaponSearchSuppressed = false;
            CaptureRetreatDestination(frame);
        }

        internal PrimitiveNavigationReceipt Read() { return receipt == null ? null : receipt.Copy(); }
        internal RouteIntent CurrentRoute(Observation frame)
        {
            if (!Running) return null;
            if (lastInput != null && (receipt.phase == "clearing_outlet" || receipt.phase == "clearing_support_lip"))
                return RouteHazards.Toward(frame, "ground", RouteHazards.Foot(frame) + new Vector2(20f * lastInput.x, 20f * lastInput.y));
            if (lastInput != null && receipt.phase == "clearing_occupied_lip")
                return RouteHazards.Toward(frame, "landing", RouteHazards.Head(frame) + Vector2.right * (20f * lastInput.x));
            var point = AtRetreatWeaponWaypoint && !MovingThroughRetreatWeaponWaypoint ?
                retreatPickupPoint ?? plan.retreatWeaponPoint : null;
            if (point.HasValue) return RouteHazards.Toward(frame, "landing", point.Value);
            var step = Step;
            if (!ValidStep(step)) return null;
            return RouteHazards.PrimitiveRoute(frame, step, DefenseRetreat);
        }

        internal void ConfirmInput(ActorInputReceipt input)
        {
            if (receipt != null && input != null && input.action == receipt.id && input.slot == receipt.slot &&
                input.room == receipt.room && input.epoch == receipt.epoch && input.storySession == receipt.storySession &&
                (input.source == "primitive_navigation" || input.source == "defense"))
            {
                receipt.inputTick = input.tick;
                if (Running && input.revision == receipt.actionRevision && input.dangerGeneration == receipt.generation)
                {
                    confirmedInput = input;
                    if (input.jump) confirmedJump = input;
                }
                if (DefenseRetreat) partnerWalkInput = input;
            }
            if (RetreatPickupInput(input)) attemptedRetreatPickups.Add(lastInput.nativeRetreatPickupItem);
        }

        private bool RetreatPickupInput(ActorInputReceipt input)
        {
            return Running && DefenseRetreat && input != null && input.source == "defense" && input.pickupBySource &&
                input.action == receipt.id && input.dangerGeneration == receipt.generation && input.slot == receipt.slot &&
                input.room == receipt.room && input.epoch == receipt.epoch && input.storySession == receipt.storySession &&
                input.revision == receipt.actionRevision &&
                input.tick == lastTick + 1 && lastInput != null && lastInput.nativeRetreatPickupItem != null;
        }

        internal bool ObserveRetreatGrasp(ActorInputReceipt input, string item, long tick)
        {
            if (!RetreatPickupInput(input) || input.tick != tick || item != lastInput.nativeRetreatPickupItem ||
                !attemptedRetreatPickups.Contains(item)) return false;
            if (HasPendingRetreatWeapon && item == plan.retreatWeapon)
            {
                receipt.retreatWeaponGraspedItem = item;
                receipt.retreatWeaponGraspedTick = tick;
                ResolveRetreatWeaponWaypoint(tick, "native_target_grasped");
            }
            return true;
        }
        internal void ObserveGrasp(ActorInputReceipt input, string item, long tick)
        {
            if (Running && input != null && input.source == "primitive_navigation" && input.action == receipt.id &&
                input.tick == tick && input.pickupBySource && item == receipt.target.id && input.slot == receipt.slot &&
                input.room == receipt.room && input.epoch == receipt.epoch && input.storySession == receipt.storySession)
                End("succeeded", "native_target_grasped", tick);
        }
        internal void Interrupt(string reason, long tick)
        {
            if (Running) End("interrupted", reason, tick);
            lastInput = null;
        }

        internal void Observe(Observation frame)
        {
            if (!Running || receipt.inputTick == 0 || frame.slot != receipt.slot || frame.storySession != receipt.storySession) return;
            Passage entry = null;
            if (!EnteringPipe && !AdoptEarlyPipeEntry(frame, out entry)) return;
            var step = Step;
            if (pipeContinuation || !ValidStep(step)) return;
            entry = entry ?? (MatchesEntry(receipt.entry, step) ? receipt.entry :
                MatchesEntry(frame.ownTunnelEntry, step) ? frame.ownTunnelEntry :
                MatchesEntry(frame.ownEntry, step) ? frame.ownEntry : null);
            if (entry == null || entry.room != receipt.room || entry.tick < stepTick || entry.carried ||
                entry.action != receipt.id || entry.tileX != step.takeoffTile[0] || entry.tileY != step.takeoffTile[1]) return;
            if (AtRetreatWeaponWaypoint) ResolveRetreatWeaponWaypoint(entry.tick, "retreat_weapon_pipe_committed");
            receipt.entry = entry;
            var arrival = entry.kind == "tunnel" ? frame.ownTunnelArrival : frame.ownArrival;
            if (arrival != null && arrival.id == entry.id && arrival.action == receipt.id && arrival.tick >= entry.tick && !arrival.carried &&
                (String.IsNullOrEmpty(step.targetRoom) || arrival.room == step.targetRoom))
            {
                receipt.entry = entry;
                receipt.arrival = arrival;
                receipt.originRoom = receipt.room;
                receipt.originEpoch = receipt.epoch;
                arrivalScopeAdopted = false;
                receipt.phase = "exiting_pipe";
                if (arrival.room != receipt.room || receipt.stepIndex + 1 >= plan.steps.Length)
                {
                    pipeContinuation = egressPending = true;
                    ResetReplanStage();
                    nativeExitCleared = false;
                    plan = null;
                    receipt.stepIndex = 0;
                    lastInput = null;
                    lastTick = -1;
                }
            }
        }

        internal Command Next(Player actor, Observation frame, Room room, HashSet<IntVector2> seen, Rect view)
        {
            if (receipt == null) return new Command();
            failureDetail = null;
            validatedBodyTick = -1;
            Observe(frame);
            ReconcileArrivalScope(frame);
            if (!Running) return new Command();
            if (controlledActor != null && !ReferenceEquals(controlledActor, actor))
            { End("interrupted", "native_body_changed", frame.tick); return new Command(); }
            if (controlledActor == null) controlledActor = actor;
            var physics = PhysicsProfile.Capture(actor);
            if (!SameScope(frame) || actor == null || actor.room != room || frame.room != receipt.room)
            {
                End("interrupted", "navigation_scope_changed", frame.tick);
                return new Command();
            }
            validatedBodyTick = frame.tick;
            if (physics == null || !physics.Usable || physics.roomGravity <= .15f)
            {
                if (plan != null && PhysicsChanged(plan.physics, physics)) Replan("PhysicsShift", actor, frame, room, seen, view, physics);
                End("blocked", "unsupported_physics", frame.tick);
                return Save(frame.tick, actor, new Command());
            }
            var live = LiveFrame(actor, frame, physics);
            // Once native suction has taken this action, body circles can overlap
            // the mouth's solid lip. That is transport, not a lost approach.
            if (!pipeContinuation && ValidStep(Step) && Step.kind == "EnterPipe" &&
                (MatchesEntry(receipt.entry, Step) || actor.inShortcut || actor.enteringShortCut.HasValue &&
                    actor.enteringShortCut.Value == new IntVector2(Step.takeoffTile[0], Step.takeoffTile[1])))
            {
                if (Step.inward == null || Step.inward.Length != 2 || Math.Abs(Step.inward[0]) + Math.Abs(Step.inward[1]) != 1)
                { End("blocked", "invalid_pipe_direction", frame.tick); return Save(frame.tick, actor, new Command()); }
                if (MatchesEntry(receipt.entry, Step) || actor.enteringShortCut.HasValue &&
                    actor.enteringShortCut.Value == new IntVector2(Step.takeoffTile[0], Step.takeoffTile[1])) pipeSuctionObserved = true;
                if (receipt.inputTick == 0 || actor.inShortcut && !pipeSuctionObserved)
                { End("interrupted", "unattributed_native_pipe", frame.tick); return Save(frame.tick, actor, new Command()); }
                if (frame.tick - stepTick > 120)
                { End("blocked", "native_pipe_transit_timeout", frame.tick); return Save(frame.tick, actor, new Command()); }
                receipt.kind = "EnterPipe"; receipt.phase = "in_pipe";
                return Save(frame.tick, actor, actor.inShortcut ? new Command() :
                    new Command { x = Step.inward[0], y = Step.inward[1] });
            }
            bool targetWithinGrasp = false;
            Vector2? observedItemPosition = null;
            if (pipeContinuation && egressPending)
            {
                if (frame.tick - receipt.arrival.tick > 120)
                {
                    failureDetail = actor.inShortcut ? "egress_still_in_shortcut" : "egress_exit_tail_stalled";
                    End("blocked", "native_pipe_egress_timeout", frame.tick);
                    return Save(frame.tick, actor, new Command());
                }
                if (actor.inShortcut) return Save(frame.tick, actor, new Command());
                var nativeExit = NativeExitTail(actor, live, room, seen, view);
                if (nativeExit != null)
                {
                    if (Running) { receipt.kind = "EnterPipe"; receipt.phase = "exiting_pipe"; }
                    return Save(frame.tick, actor, nativeExit);
                }
                ResetStep(frame.tick);
                plan = PlanPipeEgress(live, room, seen, view);
                egressPending = false;
                receipt.phase = "exiting_pipe";
            }
            var geometryFailure = BodySpaceFailure(actor, live, room, seen, view);
            if (geometryFailure == "live_body_span_invalid" && actor.Consious &&
                !actor.inShortcut && (actor.grabbedBy == null || actor.grabbedBy.Count == 0))
            {
                // Animation changes can briefly stretch a connected pair. The native
                // animation label may already have advanced before the connection settles.
                geometryFailure = BodySpaceFailure(actor, live, room, seen, view, 3f);
                if (geometryFailure == null)
                {
                    if (bodySpanSince < 0) bodySpanSince = frame.tick;
                    if (frame.tick - bodySpanSince < 6)
                    {
                        receipt.phase = "waiting_for_body_span";
                        return Save(frame.tick, actor, new Command());
                    }
                    geometryFailure = "live_body_span_invalid";
                }
            }
            if (geometryFailure != null)
            { End("blocked", geometryFailure, frame.tick); return Save(frame.tick, actor, new Command()); }
            bodySpanSince = -1;
            if (live.grounded)
            {
                floorContactTick = frame.tick;
                floorContactRearY = actor.bodyChunks[1].pos.y;
            }
            if (pendingHazard != null)
            {
                if (RouteHazards.Airborne(live))
                {
                    if (frame.tick - hazardTick >= SupportWaitTicks)
                        End("blocked", "waiting_for_hazard_support_timeout", frame.tick, hazardStep);
                    else receipt.phase = "waiting_for_hazard_support";
                    return Save(frame.tick, actor, new Command());
                }
                if (frame.tick == hazardTick) return Save(frame.tick, actor, new Command());
                var blocked = hazardStep;
                pendingHazard = null;
                hazardStep = null;
                ReplacePlan(RouteHazards.Blocked, actor, live, room, seen, view, physics, blocked);
                if (!Running) return Save(frame.tick, actor, new Command());
            }
            if (!pipeContinuation && !String.IsNullOrEmpty(receipt.target.id) && (receipt.target.kind == "food" || receipt.target.kind == "item"))
            {
                var marks = live.habitat == null ? null : live.habitat.visible;
                var oldMark = marks == null ? null : Array.Find(marks, item => item.itemId == receipt.target.id || item.creatureId == receipt.target.id);
                var mark = SampleTarget == null ? oldMark : SampleTarget(receipt.target);
                if (mark == null) { End("blocked", "target_not_observed", frame.tick); return Save(frame.tick, actor, new Command()); }
                if (oldMark != null && !ReferenceEquals(mark, oldMark)) live.habitat = live.habitat.WithNavigationMark(oldMark, mark);
                var now = mark.x.HasValue && mark.y.HasValue ? room.GetTilePosition(new Vector2(mark.x.Value, mark.y.Value)) :
                    new IntVector2(mark.tileX, mark.tileY);
                var targetPosition = mark.x.HasValue && mark.y.HasValue ? new Vector2(mark.x.Value, mark.y.Value) : room.MiddleOfTile(now);
                observedItemPosition = targetPosition;
                float graspRange = NavigationEntities.LiveRange(mark);
                bool graspNear = Vector2.Distance(actor.mainBodyChunk.pos, targetPosition) < graspRange;
                targetWithinGrasp = graspNear;
                bool moved = targetTile.HasValue && Math.Max(Math.Abs(targetTile.Value.x - now.x), Math.Abs(targetTile.Value.y - now.y)) >= 2;
                var currentStep = Step;
                bool invalidLanding = false;
                if (ValidStep(currentStep) && currentStep.kind != "EnterPipe")
                {
                    var landing = new IntVector2(currentStep.landingTile[0], currentStep.landingTile[1]);
                    invalidLanding = !KnownOpen(room, landing, seen, view) || currentStep.toSupport == "floor" &&
                        !KnownFloor(room, landing, seen, view);
                }
                if (!WaitingForPlanner(plan) && (invalidLanding && frame.tick > targetReplanTick || moved && !graspNear && frame.tick - targetReplanTick >= 15) &&
                    !PounceInFlight && (!launched || live.grounded))
                {
                    Replan(invalidLanding ? "landing_support_changed" : "target_moved", actor, live, room, seen, view, physics);
                    targetReplanTick = frame.tick;
                    targetTile = now;
                }
                if (!targetTile.HasValue) targetTile = now;
            }
            if (plan != null && !WaitingForPlanner(plan) && !PounceInFlight && PhysicsChanged(plan.physics, physics))
                Replan("PhysicsShift", actor, live, room, seen, view, physics);
            else if (frame.tick > lastTick && CanHandoffAirbornePipe(actor, live, room, seen, view))
            {
                Advance(frame.tick, confirmedProgress: false);
                airbornePipeApproach = true;
            }
            else if (lastTick >= 0 && frame.tick > lastTick && launched && !live.grounded && !CaptureObserved(actor, live, room, Step, seen, view) &&
                Deviated(actor, frame.tick))
                Replan("trajectory_deviation", actor, live, room, seen, view, physics);
            if (!Running) return Save(frame.tick, actor, new Command());
            if (frame.tick == lastTick) return lastInput ?? new Command();
            string reconsider = DefenseRetreat ? ReconsiderProtection(live, actor, room, seen, view) : null;
            if (reconsider != null)
            {
                Replan(reconsider, actor, live, room, seen, view, physics);
                if (!Running) return Save(frame.tick, actor, new Command());
            }
            if (HasPendingRetreatWeapon && attemptedRetreatPickups.Contains(plan.retreatWeapon))
                ResolveRetreatWeaponWaypoint(frame.tick, "native_target_grasp_unconfirmed");
            if (HasPendingRetreatWeapon && (!live.retreatPickupEnabled || PrimitivePlanner.HasEffectiveRetreatWeapon(live)))
                ResolveRetreatWeaponWaypoint(frame.tick, "retreat_weapon_pickup_not_needed");
            if (!Running) return Save(frame.tick, actor, new Command());
            if (HasPendingRetreatWeapon && !AtRetreatWeaponWaypoint &&
                CanReconsiderRetreat(actor, live, room, seen, view) && !RetreatWeaponWindowOpen(live, room))
            {
                retreatWeaponSearchSuppressed = true;
                receipt.retreatWeaponReason = "retreat_weapon_window_closed";
                Replan(receipt.retreatWeaponReason, actor, live, room, seen, view, physics);
                if (!Running) return Save(frame.tick, actor, new Command());
            }
            if (!pipeContinuation && supportWaitSince >= 0 && frame.tick > supportWaitSince &&
                frame.tick != receipt.lastReplanTick && WaitingForSupport(plan) &&
                (live.grounded || BeamPose(live) || live.bodyMode == "CorridorClimb"))
                plan = null; // Recollect the actual start when native contact is available.
            if (WaitingForDoor(plan) && doorWaitSince >= 0 &&
                (live.habitat == null || !live.habitat.doorOpening || live.habitat.doorClosing ||
                 frame.tick - doorPlanTick >= 8 || frame.tick - doorWaitSince >= 320))
                plan = null;
            if (WaitingForPlanner(plan) && !pipeContinuation) plan = null;
            if (plan == null)
            {
                doorPlanTick = frame.tick;
                plan = PlanRoute(live, room, seen, view);
                CaptureRetreatDestination(live);
                if (!Running) return Save(frame.tick, actor, new Command());
            }
            if (plannerWaitSince >= 0 && !WaitingForPlanner(plan))
            {
                plannerWaitSince = -1;
                if (pendingFailureReason != null)
                {
                    CheckReplacement(pendingFailureReason, pendingFailureStep, frame.tick);
                    pendingFailureStep = null;
                    pendingFailureReason = null;
                    if (!Running) return Save(frame.tick, actor, new Command());
                }
                ResetStep(frame.tick);
            }
            if (WaitForPlan(frame.tick))
            {
                // Clear the physical mouth from its own receipt. No input is
                // derived from a partial path, and the planner clock keeps running.
                var tail = Running && pipeContinuation && WaitingForPlanner(plan)
                    ? ReleaseOutlet(actor, live, room, seen, view) : null;
                return Save(frame.tick, actor, tail ?? new Command());
            }
            if (doorWaitSince >= 0)
            {
                doorWaitSince = -1;
                ResetStep(frame.tick);
            }
            if (reachedFrontier.HasValue && plan != null && plan.status == "frontier" && plan.steps != null && plan.steps.Length > 0)
            {
                var end = plan.steps[plan.steps.Length - 1];
                if (ValidStep(end) && end.landingTile[0] == reachedFrontier.Value.x && end.landingTile[1] == reachedFrontier.Value.y)
                { End("blocked", "observed_frontier_reached", frame.tick); return Save(frame.tick, actor, new Command()); }
            }
            if (MovingThroughRetreatWeaponWaypoint)
                ResolveRetreatWeaponWaypoint(frame.tick, "retreat_weapon_candidate_unavailable");
            if (AtRetreatWeaponWaypoint)
            {
                var pickup = RetreatWeaponWaypointInput(actor, frame, live, room, seen, view);
                if (pickup != null) return Save(frame.tick, actor, pickup);
                if (!Running || plan == null) return Save(frame.tick, actor, new Command());
            }
            bool replaced = TryAdoptNativeSupportAndReplan(actor, live, room, seen, view);
            // ReplacePlan already armed these waits. A support wait still
            // permits native point alignment and shortcut settlement below.
            if (!Running || replaced && (WaitingForPlanner(plan) || WaitingForDoor(plan)))
                return Save(frame.tick, actor, new Command());
            if (supportWaitSince >= 0 && !WaitingForSupport(plan))
            {
                ResetStep(frame.tick);
                supportWaitSince = -1;
            }
            if (plan == null || plan.steps == null || plan.steps.Length == 0)
            {
                if (pipeContinuation && plan != null && plan.status == "waiting")
                {
                    if (frame.tick - receipt.arrival.tick >= 120)
                    {
                        failureDetail = WaitingForPlanner(plan) ? "egress_waiting_for_planner" :
                            WaitingForSupport(plan) ? "egress_waiting_for_support" : "egress_no_safe_support";
                        End("blocked", "native_pipe_egress_timeout", frame.tick);
                    }
                    else
                    {
                        receipt.phase = "waiting_for_egress_support";
                        egressPending = true;
                        var release = ReleaseOutlet(actor, live, room, seen, view);
                        if (release != null) return Save(frame.tick, actor, release);
                    }
                    return Save(frame.tick, actor, new Command());
                }
                var target = pipeContinuation ? EgressTarget(actor, room) : receipt.target;
                if (!pipeContinuation && ItemTarget && plan != null && plan.status == "complete")
                {
                    AwaitGrasp(frame.tick);
                    if (targetWithinGrasp && observedItemPosition.HasValue)
                        return Save(frame.tick, actor, PickupFinish(actor, live, room, seen, view, observedItemPosition.Value));
                    if (NativeMovement.OnVerticalBeam(live) && observedItemPosition.HasValue &&
                        observedItemPosition.Value.y > actor.mainBodyChunk.pos.y)
                        return Save(frame.tick, actor, new Command { y = 1, nativeNavigationItem = receipt.target.id });
                    if (observedItemPosition.HasValue)
                        return Save(frame.tick, actor, PickupFinish(actor, live, room, seen, view, observedItemPosition.Value));
                    return Save(frame.tick, actor, new Command { nativeNavigationItem = receipt.target.id });
                }
                bool hasPointTarget = pipeContinuation || !DefenseRetreat;
                if (hasPointTarget && plan != null && (plan.status == "complete" || plan.status == "waiting") && AtTarget(actor, live, room, target))
                {
                    supportWaitSince = -1;
                    if (++settled >= SettleFrames && receipt.inputTick > 0)
                        End("succeeded", pipeContinuation ? "native_pipe_settled" : "native_target_settled", frame.tick);
                    else receipt.phase = "settling";
                }
                else if (hasPointTarget && plan != null && (plan.status == "complete" || plan.status == "waiting") && frame.tick - stepTick <= 80 &&
                    BodyNear(actor, live, room, new IntVector2(target.x, target.y), TargetSupport(live), LandingTolerance(physics) + Math.Min(physics.headRadius, physics.rearRadius)) &&
                    Supported(actor, live, room, new IntVector2(target.x, target.y), TargetSupport(live)))
                {
                    supportWaitSince = -1;
                    settled = 0; receipt.phase = "aligning_target";
                    // Egress tracks the rear tile, not a fixed waypoint. Driving
                    // into the wall keeps BodyStill false even at landing tolerance.
                    if (OwnedEgress && HasStepInput(frame.tick) && live.bodyMode == "Crawl" && TargetSupport(live) == "floor" &&
                        BodyNear(actor, live, room, new IntVector2(target.x, target.y), "floor", LandingTolerance(physics)) &&
                        ObservedGroundContact(actor, room, seen, view))
                        return Save(frame.tick, actor, new Command());
                    var center = room.MiddleOfTile(new IntVector2(target.x, target.y));
                    var anchor = BodyAnchor(actor, live, TargetSupport(live));
                    return Save(frame.tick, actor, new Command { x = Steer(actor, center.x, false),
                        y = BeamPose(live) || CorridorPose(live) ? SteerAxis(anchor.y, BodyVelocity(actor).y, center.y, physics) : 0 });
                }
                else if (!pipeContinuation && WaitingForSupport(plan))
                {
                    settled = 0;
                    if (supportWaitSince < 0) supportWaitSince = frame.tick;
                    if (frame.tick - supportWaitSince >= SupportWaitTicks)
                        End("blocked", "waiting_for_support_timeout", frame.tick);
                    else
                    {
                        receipt.phase = "waiting_for_support";
                        var release = ReleaseSupportLip(actor, live, room, seen, view);
                        if (release != null) return Save(frame.tick, actor, release);
                    }
                }
                else
                {
                    if (OwnedEgress && receipt.phase == "aligning_target" && frame.tick - stepTick > 80)
                        failureDetail = "pipe_alignment_timeout";
                    End("blocked", plan == null ? "no_primitive_plan" : plan.reason ?? "no_primitive_path", frame.tick);
                }
                return Save(frame.tick, actor, new Command());
            }
            LookAhead(actor, live, room, seen, view);
            if (!Running) return Save(frame.tick, actor, new Command());
            var step = Step;
            if (step == null)
            {
                // An empty replan still owes the common settling/waiting path.
                return Save(frame.tick, actor, new Command());
            }
            receipt.kind = step.kind;
            if (!PrimitiveRegistry.Supports(step.kind, live, physics, live.heldItems))
            {
                End("blocked", "primitive_precondition_changed", frame.tick);
                return Save(frame.tick, actor, new Command());
            }
            if (!ValidStep(step) || !PrimitiveRegistry.ValidContext(step, physics))
            {
                Replan("PhysicsShift", actor, live, room, seen, view, physics);
                step = Step;
                if (!Running || step == null)
                    return Save(frame.tick, actor, new Command());
                if (!ValidStep(step) || !PrimitiveRegistry.ValidContext(step, physics))
                {
                    End("blocked", "unsupported_physics", frame.tick);
                    return Save(frame.tick, actor, new Command());
                }
            }
            if (!actor.Consious || actor.inShortcut || actor.grabbedBy != null && actor.grabbedBy.Count != 0)
            {
                if (step.kind == "EnterPipe" && actor.inShortcut) receipt.phase = "in_pipe";
                else End("interrupted", "native_body_unavailable", frame.tick);
                return Save(frame.tick, actor, new Command());
            }
            var input = Execute(actor, live, room, seen, view, step);
            step = Step ?? step;
            if (Running && (!AtRetreatWeaponWaypoint || MovingThroughRetreatWeaponWaypoint) && input != null)
            {
                geometryFailure = MotionFailure(actor, live, room, seen, view, step, input);
                if (geometryFailure != null) { End("blocked", geometryFailure, frame.tick); input = new Command(); }
            }
            if (input != null && ItemTarget)
            {
                if (receipt.phase == "awaiting_native_grasp" && observedItemPosition.HasValue)
                    input = PickupFinish(actor, live, room, seen, view, observedItemPosition.Value);
                input.nativeNavigationItem = receipt.target.id;
            }
            if ((!AtRetreatWeaponWaypoint || MovingThroughRetreatWeaponWaypoint) && frame.retreatPickupEnabled &&
                frame.itemPickupCandidateKnown && frame.itemPickupCandidate != null)
                AddRetreatPickup(actor, frame, live, room, seen, view, step, input);
            if (MovingThroughRetreatWeaponWaypoint && (input == null || input.nativeRetreatPickupItem == null))
                ResolveRetreatWeaponWaypoint(frame.tick, "retreat_weapon_candidate_unavailable");
            return Save(frame.tick, actor, input ?? new Command());
        }

        private bool RetreatWeaponWindowOpen(Observation frame, Room room)
        {
            if (!PrimitivePlanner.CanSeekRetreatWeapon(frame)) return false;
            if (!plan.retreatWeaponPoint.HasValue) return true;
            float remainingTicks = 0f;
            for (int i = receipt.stepIndex; i < plan.retreatWeaponStepCount && i < plan.steps.Length; i++)
            {
                var step = plan.steps[i];
                float remaining = 1f;
                if (i == receipt.stepIndex && ValidStep(step))
                {
                    var from = room.MiddleOfTile(step.takeoffTile[0], step.takeoffTile[1]);
                    var to = room.MiddleOfTile(step.landingTile[0], step.landingTile[1]);
                    var delta = to - from;
                    if (delta.sqrMagnitude > 0f)
                        remaining = 1f - Mathf.Clamp01(Vector2.Dot(RouteHazards.Foot(frame) - from, delta) / delta.sqrMagnitude);
                }
                remainingTicks += step.cost * remaining;
            }
            return PrimitivePlanner.CanReachRetreatWeaponBeforeThreat(frame, plan.retreatWeaponPoint.Value, remainingTicks);
        }

        private bool CanReconsiderRetreat(Player actor, Observation frame, Room room, HashSet<IntVector2> seen, Rect view)
        {
            if (PounceInFlight || RouteHazards.Airborne(frame) ||
                frame.animation == "GetUpOnBeam" || frame.animation == "GetUpToBeamTip") return false;
            if (frame.bodyMode == "CorridorClimb")
                return NativeMovement.CorridorStableSupport(actor, frame, room, tile => KnownTile(room, tile, seen, view));
            return frame.grounded || BeamPose(frame);
        }

        private Command RetreatWeaponWaypointInput(Player actor, Observation frame, Observation live, Room room,
            HashSet<IntVector2> seen, Rect view)
        {
            if (!actor.Consious || actor.inShortcut || live.carried)
            {
                End("interrupted", "native_body_unavailable", frame.tick);
                return new Command();
            }
            if (retreatPickupWindowSince < 0) retreatPickupWindowSince = frame.tick;
            string item = plan.retreatWeapon;
            var support = TargetSupport(live);
            var anchor = support == "floor" ? FloorAnchor(actor, room) : BodyAnchor(actor, live, support);
            var at = room.GetTilePosition(anchor);
            bool supported = live.animation != "GetUpOnBeam" && live.animation != "GetUpToBeamTip" &&
                NativeMovement.BodyStill(actor, live) && KnownOpen(room, at, seen, view) && Supported(actor, live, room, at, support);
            retreatWeaponWaypointSupported |= supported;
            if (!PrimitivePlanner.CanSeekRetreatWeapon(live) ||
                plan.retreatWeaponPoint.HasValue &&
                !PrimitivePlanner.CanReachRetreatWeaponBeforeThreat(live, plan.retreatWeaponPoint.Value, 0f))
            {
                ResolveRetreatWeaponWaypoint(frame.tick, "retreat_weapon_window_closed");
                return null;
            }
            if (frame.tick - retreatPickupWindowSince >= RetreatPickupWindowTicks)
            {
                ResolveRetreatWeaponWaypoint(frame.tick, supported ? "retreat_weapon_candidate_unavailable" : "retreat_weapon_support_timeout");
                return null;
            }
            var weapon = supported && frame.itemPickupCandidateKnown && frame.itemPickupCandidate == item &&
                !ActorInputReceipt.Keys(frame).pickup ? RetreatPickupCandidate(actor, item) : null;
            if (weapon != null && weapon.firstChunk != null && PredatorProfiles.Of(live.danger).Accepts(weapon.GetType().Name))
            {
                var point = weapon.firstChunk.pos;
                var tile = room.GetTilePosition(point);
                if (!view.Contains(point) || !KnownOpen(room, tile, seen, view) ||
                    room.GetTile(tile).Terrain == Room.Tile.TerrainType.ShortcutEntrance ||
                    !SafeRetreatPickup(live, room, view, point) ||
                    !PrimitivePlanner.CanReachRetreatWeaponBeforeThreat(live, point, 0f))
                {
                    ResolveRetreatWeaponWaypoint(frame.tick, "retreat_weapon_pickup_unsafe");
                    return null;
                }
                retreatPickupPoint = point;
                receipt.phase = "awaiting_retreat_weapon_grasp";
                return new Command { pickup = true, nativeRetreatPickupItem = item };
            }
            receipt.phase = supported ? "waiting_for_retreat_weapon_candidate" : "waiting_for_retreat_weapon_support";
            return new Command();
        }

        private void ResolveRetreatWeaponWaypoint(long tick, string reason = null)
        {
            bool atWaypoint = AtRetreatWeaponWaypoint;
            bool movingThrough = MovingThroughRetreatWeaponWaypoint;
            if (reason != null) receipt.retreatWeaponReason = reason;
            retreatWeaponWaypointResolved = retreatWeaponSearchSuppressed = true;
            if (!atWaypoint || movingThrough) return;
            if (receipt.stepIndex == plan.steps.Length)
            {
                if (retreatWeaponWaypointSupported) End("succeeded", "native_plan_completed", tick);
                else { plan = null; receipt.stepIndex = 0; ResetStep(tick); }
            }
            else ResetStep(tick);
        }

        private void AddRetreatPickup(Player actor, Observation frame, Observation live, Room room,
            HashSet<IntVector2> seen, Rect view, PrimitiveStep step, Command input)
        {
            if (!Running || !DefenseRetreat || pipeContinuation || step.kind != "Walk" || receipt.phase != "walking" ||
                step.fromSupport != "floor" || step.toSupport != "floor" || !live.grounded || live.carried ||
                live.submersion > .12f || live.breathControl || live.breathSurfacing || actor.enteringShortCut.HasValue ||
                input == null || input.pickup || input.toss || input.jump || input.y != 0 || input.x == 0 ||
                input.x != Math.Sign(step.landingTile[0] - step.takeoffTile[0]) || ActorInputReceipt.Keys(frame).pickup ||
                plan.retreatWeapon != null && (retreatWeaponWaypointResolved || frame.itemPickupCandidate != plan.retreatWeapon) ||
                retreatWeaponSearchSuppressed && frame.itemPickupCandidate == receipt.retreatWeapon ||
                attemptedRetreatPickups.Contains(frame.itemPickupCandidate) ||
                !PrimitivePlanner.CanSeekRetreatWeapon(live)) return;

            var weapon = RetreatPickupCandidate(actor, frame.itemPickupCandidate);
            if (weapon == null || weapon.firstChunk == null || !PredatorProfiles.Of(live.danger).Accepts(weapon.GetType().Name)) return;
            var point = weapon.firstChunk.pos;
            var tile = room.GetTilePosition(point);
            var rear = room.GetTilePosition(actor.bodyChunks[1].pos);
            var head = room.GetTilePosition(actor.mainBodyChunk.pos);
            if (!view.Contains(point) || !KnownOpen(room, tile, seen, view) ||
                room.GetTile(tile).Terrain == Room.Tile.TerrainType.ShortcutEntrance ||
                tile != rear && tile != head && (!AlongWalk(rear, tile, input.x) && !AlongWalk(head, tile, input.x)) ||
                !SafeRetreatPickup(live, room, view, point)) return;
            if (HasPendingRetreatWeapon && frame.itemPickupCandidate == plan.retreatWeapon &&
                !PrimitivePlanner.CanReachRetreatWeaponBeforeThreat(live, point, 0f)) return;

            input.pickup = true;
            input.nativeRetreatPickupItem = frame.itemPickupCandidate;
        }

        private static bool AlongWalk(IntVector2 actorTile, IntVector2 itemTile, int direction)
        {
            int dx = itemTile.x - actorTile.x;
            return dx * direction >= 0 && Math.Abs(dx) + Math.Abs(itemTile.y - actorTile.y) == 1;
        }

        private static bool SafeRetreatPickup(Observation live, Room room, Rect view, Vector2 point)
        {
            var contact = RouteHazards.Toward(live, "landing", point);
            if (RouteHazards.FindObserved(contact, live, room, view) != null) return false;
            var danger = live.danger;
            if (danger == null || !danger.visible || live.routeThreats != null &&
                live.routeThreats.Exists(threat => threat.id == danger.creatureId)) return true;
            var threatPoint = new Vector2(danger.x, danger.y);
            var threats = new[] { new RouteThreat(danger.creatureId, threatPoint, Vector2.zero) };
            return RouteHazards.Find(contact, live, threats,
                (a, b) => view.Contains(a) && view.Contains(b) && room.VisualContact(a, b)) == null;
        }

        private Command PickupFinish(Player actor, Observation frame, Room room, HashSet<IntVector2> seen, Rect view, Vector2 item)
        {
            if (!Running) return new Command();
            if (NativeMovement.OnVerticalBeam(frame))
            {
                var grip = room.GetTilePosition(actor.mainBodyChunk.pos);
                int y = 0;
                if (item.y > actor.mainBodyChunk.pos.y + 4f &&
                    KnownOpen(room, grip + new IntVector2(0, 1), seen, view) &&
                    (room.GetTile(grip + new IntVector2(0, 1)).verticalBeam ||
                     frame.animation != "BeamTip" && !room.GetTile(grip + new IntVector2(0, 1)).horizontalBeam))
                    y = 1;
                else if (item.y < actor.mainBodyChunk.pos.y - 12f &&
                    KnownOpen(room, grip + new IntVector2(0, -1), seen, view) &&
                    room.GetTile(grip + new IntVector2(0, -1)).verticalBeam)
                    y = -1;
                return new Command { x = 0, y = y, nativeNavigationItem = receipt.target.id };
            }
            var headTile = room.GetTilePosition(actor.mainBodyChunk.pos);
            var rearTile = room.GetTilePosition(actor.bodyChunks[1].pos);
            bool low = item.y < actor.mainBodyChunk.pos.y - frame.physics.headRadius;
            bool high = !actor.standing && item.y > actor.mainBodyChunk.pos.y + frame.physics.headRadius &&
                frame.grounded && !room.GetTile(headTile).AnyBeam &&
                KnownOpen(room, new IntVector2(rearTile.x, rearTile.y + 1), seen, view);
            bool solid = room.GetTile(headTile.x, rearTile.y - 1).Solid && room.GetTile(rearTile.x, rearTile.y - 1).Solid;
            int x = Steer(actor, item.x, false);
            var offset = Vector2.right * x * (frame.physics.headRadius + frame.physics.rearRadius);
            var nextHead = room.GetTilePosition(actor.mainBodyChunk.pos + offset);
            var nextRear = room.GetTilePosition(actor.bodyChunks[1].pos + offset);
            var belowHead = new IntVector2(nextHead.x, rearTile.y - 1); var belowRear = new IntVector2(nextRear.x, rearTile.y - 1);
            if (!frame.grounded || !KnownOpen(room, room.GetTilePosition(actor.mainBodyChunk.pos + offset), seen, view) ||
                !KnownOpen(room, room.GetTilePosition(actor.bodyChunks[1].pos + offset), seen, view) ||
                !KnownTile(room, belowHead, seen, view) || !KnownTile(room, belowRear, seen, view) ||
                !NativeMovement.Floor(room, belowHead) || !NativeMovement.Floor(room, belowRear)) x = 0;
            int pickY = high ? 1 : (low && solid && frame.grounded && BodyValid(actor, frame.physics, room) ? -1 : 0);
            return new Command { x = x, y = pickY,
                nativeNavigationItem = receipt.target.id };
        }

        private Command Execute(Player actor, Observation frame, Room room, HashSet<IntVector2> seen, Rect view, PrimitiveStep step)
        {
            var from = new IntVector2(step.takeoffTile[0], step.takeoffTile[1]);
            var to = new IntVector2(step.landingTile[0], step.landingTile[1]);
            var contract = PrimitiveRegistry.Contract(step.kind);
            if (contract == null) { End("blocked", "unsupported_primitive", frame.tick); return new Command(); }
            if (step.kind == "PounceTo") return ExecutePounce(actor, frame, room, seen, view, step, from, to);
            if (contract.finish == FinishRule.Passage)
            {
                var failure = ObservedTileFailure(room, from, seen, view, "pipe_mouth", true) ??
                    ObservedTileFailure(room, to, seen, view, "pipe_landing", true);
                if (failure != null) { End("blocked", failure, frame.tick); return new Command(); }
            }
            else if (!KnownOpen(room, from, seen, view) || !KnownOpen(room, to, seen, view))
            {
                End("blocked", "landing_unseen_or_blocked", frame.tick);
                return new Command();
            }
            if (step.toSupport == "floor" && !KnownTile(room, to + new IntVector2(0, -1), seen, view) &&
                !new TerrainContact(room, seen, view).HasFloorSlope(to))
            { End("blocked", "landing_support_unseen", frame.tick); return new Command(); }
            var landing = SupportPoint(actor, frame, room, to, step.toSupport);
            int direction = Math.Sign(to.x - from.x);
            bool leavingPole = LeavingSourcePole(actor, room, step);
            bool capture = !leavingPole && CaptureObserved(actor, frame, room, step, seen, view);
            bool dropLanded = OnDropFloor(actor, frame, room, seen, view, step, to);
            bool surface = contract.finish == FinishRule.Surface || capture ||
                contract.Allows(MotionContact.DropFloor) && detached && frame.grounded;
            // A frontier is a request to look again, not a final point
            // requiring a stationary body. Replan from the actual landing
            // once both centers have crossed into the boundary column.
            if (step.kind == "Walk" && from.y == to.y && direction != 0 &&
                plan.status == "frontier" && receipt.stepIndex + 1 == plan.steps.Length &&
                !pipeContinuation && !retreat && (receipt.target.kind == "exit" || receipt.target.kind == "portal") &&
                HasStepInput(frame.tick) && frame.grounded && !BeamPose(frame) && !CorridorPose(frame) &&
                room.GetTilePosition(actor.bodyChunks[1].pos) == to &&
                room.GetTilePosition(actor.mainBodyChunk.pos).x == to.x &&
                Math.Abs(frame.vx) < frame.physics.horizontalAcceleration &&
                Math.Abs(frame.footVx) < frame.physics.horizontalAcceleration &&
                FloorContact(room,actor.bodyChunks[1]) && KnownFloor(room,to,seen,view) &&
                BodyNear(actor,frame,room,to,"floor",LandingTolerance(frame.physics)))
            {
                Advance(frame.tick);
                return new Command();
            }
            // Grip and charge have their own phase timers. A captured landing
            // switches from the flight clock to the existing progress budget.
            bool caughtBeam = capture && BeamSupport(step.toSupport) && BeamPose(frame) && NativeBeamContact(actor, frame, room);
            if (graspSinceTick >= 0 ? frame.tick - graspSinceTick > 80 :
                surface || caughtBeam ? contract.deadline != DeadlineRule.Grip && !dropLanded && TravelExpired(actor, frame, room, step) :
                receipt.phase != "aligning_beam_takeoff" && contract.Expired(step, frame.tick - (launched ? launchTick : stepTick)))
            {
                if (capture && launched && step.kind == "JumpTo" && step.toSupport == "corridor" &&
                    direction != 0 && frame.animation == "LedgeCrawl" &&
                    room.GetTilePosition(actor.mainBodyChunk.pos) == to + new IntVector2(-direction, 0) &&
                    KnownTile(room, to + new IntVector2(0, 1), seen, view) && room.GetTile(to.x, to.y + 1).Solid)
                {
                    // Both chunks can remain upright just outside a low lip despite
                    // native LedgeCrawl. A single native tap lifts the connected
                    // rear; the subsequent horizontal input carries it through.
                    if (!corridorLipRetried && frame.grounded && frame.canJump > 0 && frame.jumpStun == 0)
                    {
                        corridorLipRetried = true;
                        progressTick = launchTick = frame.tick;
                        returnedTick = -1;
                        held = step.holdFrames;
                        receipt.phase = "lifting_corridor_lip";
                        return new Command { x = direction, jump = true };
                    }
                    Replan("corridor_lip_stalled", actor, frame, room, seen, view, frame.physics, step);
                    return new Command();
                }
                End("blocked", graspSinceTick >= 0 ? "native_target_grasp_unconfirmed" : "primitive_timeout", frame.tick);
                return new Command();
            }
            bool entering = NarrowLanding(step) && (BeamPose(frame) ||
                from == to && EnteringBeamCorridor(actor, frame, room, step, to));
            var transfer = entering ? CaptureAxis(step) : Vector2.zero;
            if (entering && transfer == Vector2.zero && receipt.stepIndex + 1 < plan.steps.Length)
                transfer = CaptureAxis(plan.steps[receipt.stepIndex + 1]);
            switch (step.kind)
            {
                case "Walk":
                    if (step.launchMode == RunningDescent.Mode)
                        return ExecuteRunningDescent(actor, frame, room, seen, view, step, from, to, direction);
                    return ExecuteWalk(actor, frame, room, seen, view, step, from, to, landing, capture);

                case "JumpTo":
                    return ExecuteJumpTo(actor, frame, room, seen, view, step, from, to, landing, direction, leavingPole, capture);

                case "ClimbBeam":
                    return ExecuteClimbBeam(actor, frame, room, seen, view, step, from, to, landing, direction, transfer);

                case "DropFromBeam":
                    return ExecuteDrop(actor, frame, room, seen, view, step, from, to, landing, direction, dropLanded);

                case "CrawlCorridor":
                    return ExecuteCorridor(actor, frame, room, seen, view, step, from, to, landing, direction, transfer);

                case "EnterPipe":
                    return ExecutePipe(actor, frame, room, seen, view, step, from);

                default:
                    End("blocked", "unsupported_primitive", frame.tick);
                    return new Command();
            }
        }

        private int SettleFrames { get { return 2 + Mathf.RoundToInt(receipt.target.stability * 4f); } }
        private bool ItemTarget { get { return receipt.target.kind == "food" || receipt.target.kind == "item"; } }
        private void AwaitGrasp(long tick)
        {
            if (graspSinceTick < 0) graspSinceTick = tick;
            receipt.phase = "awaiting_native_grasp";
            if (tick - graspSinceTick > 80) End("blocked", "native_target_grasp_unconfirmed", tick);
        }

        internal bool AwaitingSearch { get { return Running && WaitingForPlanner(plan); } }

        private Command Save(long tick, Player actor, Command input)
        {
            lastTick = tick; lastInput = input;
            receipt.tick = tick;
            if (actor != null && actor.bodyChunks != null && actor.bodyChunks.Length >= 2)
            {
                lastHead = actor.mainBodyChunk.pos; lastRear = actor.bodyChunks[1].pos;
                lastHeadVelocity = actor.mainBodyChunk.vel; lastRearVelocity = actor.bodyChunks[1].vel;
            }
            return input;
        }

        internal void ReconcileTrustedPipeDanger(Observation frame, long previousGeneration)
        {
            if (TrustedPipeTransfer && receipt.generation == previousGeneration && SameActionScene(frame))
                receipt.generation = frame.dangerGeneration;
        }

        internal void ReconcileDefenseDanger(Observation frame, long previousGeneration)
        {
            if (Running && DefenseRetreat && receipt.generation == previousGeneration && SameActionScene(frame))
                receipt.generation = frame.dangerGeneration;
        }

        private bool SameScope(Observation frame)
        {
            return SameActionScene(frame) && frame.dangerGeneration == receipt.generation;
        }

        private bool SameActionScene(Observation frame)
        {
            return frame.slot == receipt.slot && frame.room == receipt.room && frame.epoch == receipt.epoch &&
                frame.storySession == receipt.storySession && frame.actionRevision == receipt.actionRevision;
        }

        private bool HasStepInput(long tick)
        {
            return OwnsFailureInput(confirmedInput, tick) && confirmedInput.tick > (launched ? launchTick : stepTick);
        }

        private bool OwnsFailureInput(ActorInputReceipt input, long tick)
        {
            // Recheck ownership after pipe transitions and defense generation changes.
            return input != null && input.action == receipt.id && input.slot == receipt.slot &&
                input.room == receipt.room && input.epoch == receipt.epoch && input.storySession == receipt.storySession &&
                input.revision == receipt.actionRevision && input.dangerGeneration == receipt.generation &&
                input.tick >= receipt.startedTick && input.tick <= tick;
        }

        private PrimitiveFailureFrame CaptureFailure(string reason, long tick)
        {
            var snapshot = new PrimitiveFailureFrame {
                tick = tick, action = receipt.id, slot = receipt.slot, room = receipt.room, epoch = receipt.epoch,
                storySession = receipt.storySession, generation = receipt.generation, actionRevision = receipt.actionRevision,
                phase = receipt.phase, stepIndex = receipt.stepIndex, stepTick = stepTick, launchTick = launchTick,
                launched = launched, detached = detached, detail = failureDetail ?? receipt.walkSupportDetail ??
                    (plan != null && plan.reason == reason ? plan.failureDetail : null) ?? reason
            };
            var actor = controlledActor;
            if (validatedBodyTick == tick && actor != null && actor.bodyChunks != null && actor.bodyChunks.Length >= 2)
            {
                snapshot.head = PrimitiveFailureChunk.Capture(actor.mainBodyChunk);
                snapshot.rear = PrimitiveFailureChunk.Capture(actor.bodyChunks[1]);
                snapshot.canJump = actor.canJump;
                snapshot.jumpStun = actor.jumpStun;
                snapshot.standing = actor.standing;
                snapshot.bodyMode = actor.bodyMode == null ? null : actor.bodyMode.value;
                snapshot.animation = actor.animation == null ? null : actor.animation.value;
            }
            var input = confirmedInput;
            if (OwnsFailureInput(input, tick))
                snapshot.lastInput = new PrimitiveFailureInput { tick = input.tick, x = input.x, y = input.y, jump = input.jump };
            if (launched && OwnsFailureInput(confirmedJump, tick) && confirmedJump.tick > launchTick)
                snapshot.lastJumpInputTick = confirmedJump.tick;
            return snapshot;
        }

        private void End(string status, string reason, long tick, PrimitiveStep failedStepOverride = null)
        {
            if (!Running) return;
            activeSearch = null;
            var failed = failedStepOverride ?? Step ?? pendingFailureStep;
            pendingFailureStep = null;
            pendingFailureReason = null;
            if (status == "blocked")
            {
                if (ValidStep(failed)) receipt.failedStep = FailedPrimitiveStep.Capture(failed);
                receipt.failureFrame = CaptureFailure(reason, tick);
            }
            localAvoidEdges.Clear();
            receipt.status = status; receipt.reason = reason; receipt.phase = status; receipt.completedTick = tick; lastInput = null;
        }

        internal static NavigationTarget Clone(NavigationTarget target)
        { return target == null ? null : new NavigationTarget { kind = target.kind, id = target.id, room = target.room,
            x = target.x, y = target.y, stability = target.stability,
            avoidEdges = target.avoidEdges == null ? null : Array.ConvertAll(target.avoidEdges, edge => edge.Copy()) }; }

        internal static Observation LiveFrame(Player actor, Observation frame, PhysicsProfile physics)
        {
            var head = actor.mainBodyChunk; var rear = actor.bodyChunks[1];
            var live = new Observation { slot = frame.slot, room = frame.room, tick = frame.tick, epoch = frame.epoch,
                storySession = frame.storySession, dangerGeneration = frame.dangerGeneration, status = frame.status,
#if SLUGCHAT_QA
                sandboxSessionId = frame.sandboxSessionId,
#endif
                actionRevision = frame.actionRevision,
                x = head.pos.x, y = head.pos.y, vx = head.vel.x, vy = head.vel.y,
                footX = rear.pos.x, footY = rear.pos.y, footVx = rear.vel.x, footVy = rear.vel.y,
                standing = actor.standing, peers = frame.peers, animation = actor.animation == null ? null : actor.animation.value,
                bodyMode = actor.bodyMode == null ? null : actor.bodyMode.value, jumpStun = actor.jumpStun, canJump = actor.canJump,
                facing = actor.flipDirection, jumpCharge = actor.superLaunchJump, nativeMotion = frame.nativeMotion,
                appliedInput = frame.appliedInput, appliedInputFinal = frame.appliedInputFinal,
                nativeWallContact = head.ContactPoint.x != 0 || rear.ContactPoint.x != 0,
                physics = physics, habitat = frame.habitat, danger = frame.danger, environment = frame.environment,
                routeThreats = frame.routeThreats, threatMemory = frame.threatMemory, creatureEmergences = frame.creatureEmergences,
                nativeDefensePlan = frame.nativeDefensePlan, nativeShelterReturn = frame.nativeShelterReturn,
                carried = actor.grabbedBy != null && actor.grabbedBy.Count != 0 || actor.onBack != null,
                corridorStableSupport = frame.corridorStableSupport && frame.bodyMode == "CorridorClimb" &&
                    (head.pos - RouteHazards.Head(frame)).sqrMagnitude < 1f && (rear.pos - RouteHazards.Foot(frame)).sqrMagnitude < 1f,
                breathControl = frame.breathControl, breathSurfacing = frame.breathSurfacing,
                submersion = actor.Submersion, heldItems = frame.heldItems, retreatPickupEnabled = frame.retreatPickupEnabled,
                escape = frame.escape, tactics = frame.tactics, courage = frame.courage, loadout = frame.loadout,
                ownEntry = frame.ownEntry, ownArrival = frame.ownArrival,
                ownTunnelEntry = frame.ownTunnelEntry, ownTunnelArrival = frame.ownTunnelArrival };
            NativeMovement.ReadContacts(actor, live);
            NativeMovement.ReadGrabState(actor, live);
            live.settledStand = frame.settledStand && live.bodyMode == "Stand" && live.footContactY < 0 &&
                NativeMovement.BodyStill(actor, live);
            return live;
        }
    }
}
