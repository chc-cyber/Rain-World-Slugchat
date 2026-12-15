using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Slugchat
{
    internal sealed partial class Control
    {
        private readonly IncidentTimeline incidentTimeline = new IncidentTimeline();
    }

    public sealed class NativeIncidentSample
    {
        public long tick, epoch, storySession, dangerGeneration, actionRevision, monotonicTicks;
        public string room, viewRoom, status, animation, bodyMode, intent, navigation, escapePhase, escapeReason;
        public string escapeRouteKey, escapeRouteState, escapeRouteReason, escapeBlockedRouteKey, escapeBlockedRouteReason;
        public int slot, saveSlot, seed, jumpStun;
        public string campaign;
        public int? rainTicks, food;
        public float? x, y, footX, footY, vx, vy, submersion;
        public bool grounded, carried, defenseActive, breathControl;
        public Danger danger;
        public BeamAscentObservation beamAscent;
        public BeamExitBlock beamExitBlock;
        public FlatFloorReceipt flatFloor;
        public RouteHazardObservation routeHazard;
        public CaptureObservation capture;
        public SelfRescueObservation selfRescue;
        public ActorInputReceipt intendedInput, appliedInput;
    }

    public sealed class NativeIncidentWindow
    {
        public NativeIncidentSample[] samples;
        public long frequency;
        public bool limited, archived;
    }

    public sealed class NativeIncidentEvent
    {
        public long seq, tick, epoch, storySession, dangerGeneration, monotonicTicks;
        public long? detectionSeq, detectionTick, detectionMonotonicTicks, distanceStartTick, episode;
        public int slot;
        public string kind, room, status, reason, threatId;
        public float? startDistance, distance, distanceGain;
        public float? actorX, actorY;
        public Danger danger;
        public RouteHazardObservation routeHazard;
        public CaptureGrip capture;
        public CounterDecision counterDecision;
        public CounterObservation counter;
        public CounterRejection lastCounterRejection;
        public ActorInputReceipt appliedInput;
        internal bool recoveryApplied;
    }

    public sealed class CounterRejection
    {
        public long seq, tick, storySession, epoch, episode;
        public int slot;
        public string room;
        public CounterDecision decision;
    }

    public sealed class NativeIncidentEventWindow
    {
        public string stream, campaign;
        public int saveSlot, seed, slot;
        public long storySession, oldest, latest, frequency, sampledMonotonicTicks;
        public bool dropped;
        public NativeIncidentEvent[] events;
    }

    internal sealed class IncidentTimeline
    {
        private const int Capacity = 480, WindowLimit = 200, Archives = 4;
        private const int EventCapacity = 64, EventPage = 16, ActorCapacity = 4, QuietTicks = 8;
        private const int SeparationTicks = 8, SeparationWindow = 40, SeparationIncreases = 4;
        private const float SeparationGain = 30f, SeparationRange = 60f, DistanceNoise = 1.5f;
        private readonly Queue<NativeIncidentSample> samples = new Queue<NativeIncidentSample>(Capacity);
        private readonly Queue<NativeIncidentSample[]> archived = new Queue<NativeIncidentSample[]>(Archives);
        private readonly List<ActorEvents> actorEvents = new List<ActorEvents>(ActorCapacity);
        private ActorEvents activeEvents;
        private NativeIncidentSample last;

        private static Danger ObservedDanger(Observation frame)
        { return frame.incidentDangerSampled ? frame.incidentObservedDanger : frame.danger; }

        private sealed class ActorEvents
        {
            internal readonly string stream = Guid.NewGuid().ToString("N");
            internal readonly string campaign;
            internal readonly int saveSlot, seed, slot;
            internal readonly Queue<NativeIncidentEvent> edges = new Queue<NativeIncidentEvent>(EventCapacity);
            internal readonly Queue<NativeIncidentEvent> dangerEdges = new Queue<NativeIncidentEvent>(EventCapacity);
            internal long story, seq, lastObservedTick = -1;
            internal string room;
            internal bool lost, activeIncident;
            internal long? quietSince, lastLossStory;
            internal NativeIncidentEvent emergency, blocked, grabbed;
            internal long defenseInputFor, blockedInputFor, selfRescueInputFor;
            private long blockTick, lastImmediateTick, distanceStartTick = -1, distanceTick;
            private float startDistance, furthestDistance;
            private int distanceIncreases;
            private NativeIncidentEvent separationFrom;
            private NativeIncidentEvent lastCounterDecision, lastCounterAttempt;
            private CounterRejection lastCounterRejection;
            private string lastVisibleRisk;
            private bool separated;

            internal ActorEvents(string campaign, int saveSlot, int seed, int slot)
            { this.campaign = campaign; this.saveSlot = saveSlot; this.seed = seed; this.slot = slot; }

            internal bool Matches(string name, int save, int world, int seat)
            { return campaign == name && saveSlot == save && seed == world && slot == seat; }

            internal void ClearEncounter()
            {
                ClearRisk();
                ResetSeparation();
                blocked = null;
                lastCounterDecision = lastCounterAttempt = null;
                lastCounterRejection = null;
            }

            private void ClearRisk()
            {
                activeIncident = false;
                quietSince = null;
                dangerEdges.Clear();
                emergency = grabbed = null;
                lastVisibleRisk = null;
            }

            private void ResetSeparation()
            {
                separationFrom = null;
                distanceStartTick = -1;
                separated = false;
            }

            private void ChangeScene(string nextRoom)
            {
                // A transfer or replacement gives no evidence about an old grasp or a distance trend.
                grabbed = emergency = blocked = null;
                lastCounterDecision = lastCounterAttempt = null;
                lastCounterRejection = null;
                quietSince = null;
                ResetSeparation();
                room = nextRoom;
            }

            internal NativeIncidentEvent Add(Observation frame, string kind, long tick, long stamp,
                CaptureGrip grip = null, RouteHazardObservation hazard = null, ActorInputReceipt applied = null,
                NativeIncidentEvent detected = null, long? storySession = null, string reason = null,
                string threatId = null, CounterDecision decision = null, CounterObservation counter = null)
            {
                var edge = new NativeIncidentEvent { seq = ++seq, kind = kind, tick = tick,
                    epoch = frame.epoch, storySession = storySession ?? frame.storySession, dangerGeneration = frame.dangerGeneration,
                    room = frame.room, slot = frame.slot, status = frame.status, monotonicTicks = stamp,
                    actorX = frame.room == null || frame.viewRoom != frame.room ? (float?)null : frame.x,
                    actorY = frame.room == null || frame.viewRoom != frame.room ? (float?)null : frame.y,
                    reason = reason, threatId = threatId, counterDecision = decision, counter = counter,
                    danger = ObservedDanger(frame), routeHazard = hazard, capture = grip, appliedInput = applied,
                    detectionSeq = detected == null ? (long?)null : detected.seq,
                    detectionTick = detected == null ? (long?)null : detected.tick,
                    detectionMonotonicTicks = detected == null ? (long?)null : detected.monotonicTicks };
                if (edges.Count == EventCapacity) edges.Dequeue();
                edges.Enqueue(edge);
                return edge;
            }

            internal NativeIncidentEvent DangerEdge(Observation frame, string kind, long stamp)
            {
                var danger = ObservedDanger(frame);
                foreach (var edge in dangerEdges)
                    if (edge.kind == kind && edge.room == frame.room && edge.danger.episode == danger.episode &&
                        edge.danger.creatureId == danger.creatureId && (kind != "emergency" ||
                        edge.dangerGeneration == frame.dangerGeneration)) return edge;
                var detected = Add(frame, kind, frame.tick, stamp);
                if (dangerEdges.Count == EventCapacity) dangerEdges.Dequeue();
                dangerEdges.Enqueue(detected);
                return detected;
            }

            internal void Active()
            {
                activeIncident = true;
                quietSince = null;
            }

            internal void ObserveCounter(Observation frame, long stamp)
            {
                var danger = frame.danger;
                long? episode = danger == null ? (long?)null : danger.episode;
                if (lastCounterRejection != null && DangerLevels.IsEmergency(danger) &&
                    (lastCounterRejection.episode != episode || lastCounterRejection.decision.targetId != danger.creatureId))
                    lastCounterRejection = null;
                var decision = frame.counterDecision;
                if (decision != null && (lastCounterDecision == null || lastCounterDecision.epoch != frame.epoch ||
                    lastCounterDecision.dangerGeneration != frame.dangerGeneration ||
                    lastCounterDecision.episode != episode ||
                    lastCounterDecision.counterDecision.status != decision.status ||
                    lastCounterDecision.counterDecision.reason != decision.reason ||
                    lastCounterDecision.counterDecision.targetId != decision.targetId ||
                    lastCounterDecision.counterDecision.weapon != decision.weapon ||
                    lastCounterDecision.counterDecision.hand != decision.hand))
                {
                    var edge = lastCounterDecision = Add(frame, "counter_decision", frame.tick, stamp,
                        threatId: decision.targetId, decision: decision);
                    edge.episode = episode;
                    if (episode.HasValue && decision.targetId != null && decision.targetId == danger.creatureId &&
                        decision.reason != null && (decision.status == "rejected" || decision.status == "no_candidate"))
                        lastCounterRejection = new CounterRejection { seq = edge.seq, tick = edge.tick, episode = episode.Value,
                            slot = edge.slot, epoch = edge.epoch, storySession = edge.storySession, room = edge.room,
                            decision = edge.counterDecision };
                }
                if (decision == null) lastCounterDecision = null;
                var counter = frame.counter;
                if (counter != null && (lastCounterAttempt == null || lastCounterAttempt.counter.id != counter.id ||
                    lastCounterAttempt.counter.phase != counter.phase))
                    lastCounterAttempt = Add(frame, "counter_attempt", frame.tick, stamp, reason: counter.reason,
                        threatId: counter.targetId, counter: counter, applied: frame.appliedInputFinal &&
                            counter.inputTick == frame.tick ? frame.appliedInput : null);
                if (frame.escape != null)
                    frame.escape.lastCounterRejection = RejectionFor(frame, frame.escape.targetId, frame.escape.episode);
            }

            internal CounterRejection RejectionFor(Observation frame, string target, long? episode)
            {
                var rejection = lastCounterRejection;
                return rejection != null && rejection.decision.targetId == target && rejection.episode == episode &&
                    rejection.slot == frame.slot && rejection.storySession == frame.storySession && rejection.epoch == frame.epoch &&
                    rejection.room == frame.room ? rejection : null;
            }

            internal NativeIncidentEvent Block(Observation frame, RouteHazardObservation hazard, long stamp)
            {
                if (hazard == null || hazard.reason != RouteHazards.Blocked) return null;
                if (blocked != null && blocked.epoch == frame.epoch && blocked.room == frame.room &&
                    hazard.atTick - blockTick <= QuietTicks && SameRouteBlock(blocked.routeHazard, hazard))
                {
                    blockTick = Math.Max(blockTick, hazard.atTick);
                    return blocked;
                }
                blockTick = hazard.atTick;
                return blocked = Add(frame, "blocked", hazard.atTick, stamp, hazard: hazard);
            }

            private static bool SameRouteBlock(RouteHazardObservation first, RouteHazardObservation second)
            {
                return first.kind == second.kind && first.creatureId == second.creatureId &&
                    first.segmentIndex == second.segmentIndex && first.airborne == second.airborne &&
                    first.finishAirborneEdge == second.finishAirborneEdge;
            }

            internal NativeIncidentEvent RecoveryBlock(Observation frame, RouteHazardObservation hazard)
            {
                NativeIncidentEvent matched = null;
                foreach (var edge in edges)
                {
                    if (edge.kind != "blocked" || edge.storySession != frame.storySession || edge.epoch != frame.epoch ||
                        edge.room != frame.room || edge.tick > hazard.atTick) continue;
                    if (ReferenceEquals(edge.routeHazard, hazard)) return edge;
                    // Repeated detections can share one edge for the same physical obstruction.
                    if (SameRouteBlock(edge.routeHazard, hazard)) matched = edge;
                }
                return matched;
            }

            private static bool SameGrip(CaptureGrip first, CaptureGrip second)
            {
                return second != null && first.captorId == second.captorId && first.victimId == second.victimId;
            }

            internal void Grip(Observation frame, CaptureGrip grip, long tick, long stamp)
            {
                if (grabbed != null && SameGrip(grabbed.capture, grip)) return;
                if (grabbed != null) Add(frame, "released", tick, stamp, grip: grabbed.capture, detected: grabbed,
                    reason: "native_grip_ended", threatId: grabbed.capture.captorId);
                grabbed = grip == null ? null : Add(frame, "grabbed", tick, stamp, grip: grip);
                if (grabbed != null) Active();
            }

            private static bool Sees(Danger danger, string creatureId)
            {
                return creatureId != null && danger != null && danger.visible && danger.openLine &&
                    danger.creatureId == creatureId;
            }

            private void FollowSeparation(Observation frame, Danger observed, NativeIncidentEvent onset, bool wasActive,
                bool immediate, RouteHazardObservation hazard, long stamp)
            {
                if (immediate)
                {
                    if (onset != null && Sees(observed, onset.danger.creatureId))
                    {
                        var danger = onset.danger;
                        lastVisibleRisk = danger.creatureId;
                        if (!wasActive || separationFrom == null || separationFrom.danger.episode != danger.episode ||
                            separationFrom.danger.creatureId != danger.creatureId)
                        {
                            separationFrom = onset;
                            separated = false;
                        }
                        lastImmediateTick = frame.tick;
                    }
                    distanceStartTick = -1;
                    return;
                }
                if (separationFrom == null || separated || frame.tick - lastImmediateTick > SeparationWindow) return;
                var from = separationFrom.danger;
                if (!Sees(observed, from.creatureId) || from.episode != observed.episode)
                {
                    distanceStartTick = -1;
                    return;
                }

                float dx = frame.x - observed.x, dy = frame.y - observed.y;
                float distance = (float)Math.Sqrt(dx * dx + dy * dy);
                if (distanceStartTick < 0 || frame.tick != distanceTick + 1 || distance + DistanceNoise < furthestDistance)
                {
                    distanceStartTick = frame.tick;
                    startDistance = furthestDistance = distance;
                    distanceIncreases = 0;
                }
                else if (distance >= furthestDistance + 1f) distanceIncreases++;
                distanceTick = frame.tick;
                furthestDistance = Math.Max(furthestDistance, distance);
                float gain = distance - startDistance;
                if (frame.tick - distanceStartTick < SeparationTicks || distanceIncreases < SeparationIncreases ||
                    distance < SeparationRange || gain < SeparationGain) return;
                var edge = Add(frame, "separated", frame.tick, stamp, hazard: hazard, detected: separationFrom,
                    reason: "observed_distance_gain", threatId: from.creatureId);
                edge.distanceStartTick = distanceStartTick;
                edge.startDistance = startDistance;
                edge.distance = distance;
                edge.distanceGain = gain;
                separated = true;
            }

            internal void Observe(Observation frame, long stamp)
            {
                if (frame.incidentBodyChanged) ChangeScene(frame.room);
                if (frame.status == "death_screen" && frame.soloPreviousStorySession.HasValue && frame.slot == 1 &&
                    frame.coopSettlement == null && lastLossStory != frame.soloPreviousStorySession)
                {
                    lastLossStory = frame.soloPreviousStorySession;
                    Add(frame, "dead", frame.tick, stamp, storySession: lastLossStory);
                }
                if (frame.status == "dead")
                {
                    if (!lost)
                    {
                        lastLossStory = frame.storySession;
                        Add(frame, "dead", frame.tick, stamp,
                            grip: grabbed == null ? null : grabbed.capture, detected: grabbed ?? emergency);
                        ClearEncounter();
                    }
                    lost = true;
                    return;
                }
                if (frame.room == null || (frame.status != "ready" && frame.status != "stunned" &&
                    frame.status != "scripted"))
                {
                    distanceStartTick = -1;
                    quietSince = null;
                    return;
                }
                lost = false;
                if (lastObservedTick == frame.tick && room == frame.room) return;
                if (lastObservedTick + 1 != frame.tick) quietSince = null;
                lastObservedTick = frame.tick;
                if (room != frame.room) ChangeScene(frame.room);
                bool wasActive = activeIncident;
                var danger = ObservedDanger(frame);
                bool closing = danger != null && danger.visible &&
                    (danger.reason == "approach" || danger.reason == "closing" || danger.reason == "fast_approach" ||
                     danger.reason == "constricted_approach" || danger.reason == "visible_lunge_windup" ||
                     danger.openLine && danger.approach >= 1.1f && danger.witnessedApproach >= .9f);
                var approaching = closing ? DangerEdge(frame, "closing", stamp) : null;
                Block(frame, frame.routeHazard, stamp);
                emergency = DangerLevels.IsEmergency(danger) ? DangerEdge(frame, "emergency", stamp) : null;
                ObserveCounter(frame, stamp);
                var capture = frame.capture == null ? null : frame.capture.self;
                if (frame.captureSelfObserved || capture != null) Grip(frame, capture, frame.tick, stamp);
                bool immediate = closing || emergency != null || grabbed != null;
                FollowSeparation(frame, danger, approaching ?? emergency, wasActive, immediate, frame.routeHazard, stamp);
                if (immediate) Active();
                else if (activeIncident)
                {
                    if (!frame.incidentDangerSampled && frame.status != "ready" && danger == null)
                    { quietSince = null; return; }
                    if (!quietSince.HasValue) quietSince = frame.tick;
                    if (frame.tick - quietSince.Value >= QuietTicks)
                    {
                        string reason = lastVisibleRisk != null && !Sees(danger, lastVisibleRisk) ? "lost_sight" : "local_risk_quiet";
                        string target = lastVisibleRisk;
                        long? episode = separationFrom == null ? (long?)null : separationFrom.danger.episode;
                        if (frame.escape != null && (target == null || target == frame.escape.targetId))
                        {
                            target = frame.escape.targetId;
                            episode = frame.escape.episode;
                        }
                        var clear = Add(frame, "clear", frame.tick, stamp, hazard: frame.routeHazard,
                            reason: reason, threatId: target);
                        clear.episode = episode;
                        clear.lastCounterRejection = RejectionFor(frame, target, episode);
                        ClearRisk();
                    }
                }
            }
        }

        private static void Identity(Observation frame, out string campaign, out int? save, out int? seed)
        {
            var habitat = frame.habitat;
            var settlement = frame.coopSettlement;
            if (habitat != null && !string.IsNullOrEmpty(habitat.campaign))
            { campaign = habitat.campaign; save = habitat.saveSlot; seed = habitat.seed; return; }
            if (frame.slot == 1 && !string.IsNullOrEmpty(frame.soloCampaign))
            { campaign = frame.soloCampaign; save = frame.soloSaveSlot; seed = frame.soloSeed; return; }
            if (settlement != null)
            { campaign = settlement.campaign; save = settlement.saveSlot; seed = settlement.seed; return; }
            campaign = null;
            save = seed = null;
        }

        private ActorEvents EventsFor(Observation frame, string campaign, int? save, int? seed)
        {
            if (string.IsNullOrEmpty(campaign) || !save.HasValue || !seed.HasValue || frame.slot < 1 || frame.slot > 4)
                return null;
            if (activeEvents == null || !activeEvents.Matches(campaign, save.Value, seed.Value, frame.slot))
            {
                var actor = actorEvents.Find(candidate => candidate.Matches(campaign, save.Value, seed.Value, frame.slot));
                if (actor == null) actor = new ActorEvents(campaign, save.Value, seed.Value, frame.slot);
                else actorEvents.Remove(actor);
                if (actorEvents.Count == ActorCapacity) actorEvents.RemoveAt(0);
                actorEvents.Add(actor);
                activeEvents = actor;
            }
            if (activeEvents.story != frame.storySession)
            {
                activeEvents.story = frame.storySession;
                activeEvents.room = null;
                activeEvents.lastObservedTick = -1;
                activeEvents.lost = false;
                activeEvents.ClearEncounter();
            }
            return activeEvents;
        }

        private ActorEvents CurrentEvents(Observation frame)
        {
            if (activeEvents == null || frame.slot != activeEvents.slot || frame.storySession != activeEvents.story)
                return null;
            string name;
            int? save, seed;
            Identity(frame, out name, out save, out seed);
            return name == activeEvents.campaign && save == activeEvents.saveSlot && seed == activeEvents.seed ?
                activeEvents : null;
        }

        internal NativeIncidentEventWindow ReadEvents(Observation frame, Command request)
        {
            var source = CurrentEvents(frame);
            if (source == null) return null;
            long after = request.incidentStream == source.stream ? request.incidentAfter.GetValueOrDefault() : 0;
            long oldest = source.edges.Count == 0 ? source.seq + 1 : source.edges.Peek().seq;
            var events = new List<NativeIncidentEvent>();
            foreach (var edge in source.edges)
                if (edge.seq > after)
                {
                    events.Add(edge);
                    if (events.Count == EventPage) break;
                }
            return new NativeIncidentEventWindow { stream = source.stream, storySession = source.story,
                campaign = source.campaign, saveSlot = source.saveSlot, seed = source.seed, slot = source.slot,
                oldest = oldest, latest = source.seq, dropped = after < oldest - 1, frequency = Stopwatch.Frequency,
                sampledMonotonicTicks = Stopwatch.GetTimestamp(), events = events.ToArray() };
        }

        internal void RecordRouteBlock(Observation frame, RouteHazardObservation hazard)
        {
            var actor = CurrentEvents(frame);
            if (actor != null) actor.Block(frame, hazard, Stopwatch.GetTimestamp());
        }

        internal void RecordCounter(Observation frame)
        {
            var actor = CurrentEvents(frame);
            if (actor != null) actor.ObserveCounter(frame, Stopwatch.GetTimestamp());
        }

        internal void RecordFinalInput(Observation frame, ActorInputReceipt applied, ActorInputReceipt intended,
            RouteHazardObservation recovery = null)
        {
            bool veto = applied.reason == RouteHazards.Blocked;
            bool defense = applied.source == "defense" || applied.source == "defensive_counter";
            bool airSteering = recovery != null && recovery.airborne && !recovery.finishAirborneEdge &&
                applied.source == "route_recovery" && applied.reason == "route_air_steering" && applied.x != 0 &&
                applied.x == intended.x;
            if (!veto && !defense && !airSteering) return;
            var actor = CurrentEvents(frame);
            if (actor == null) return;
            if (veto && actor.blocked != null &&
                actor.blocked.epoch == frame.epoch && actor.blockedInputFor != actor.blocked.seq &&
                applied.x == 0 && applied.y == 0 && !applied.jump && !applied.pickup && !applied.toss)
            {
                var detected = actor.blocked;
                actor.blockedInputFor = detected.seq;
                actor.Add(frame, "blocked_input", applied.tick, Stopwatch.GetTimestamp(), hazard: detected.routeHazard,
                    applied: applied, detected: detected);
            }
            if (airSteering)
            {
                var detected = actor.RecoveryBlock(frame, recovery);
                if (detected != null && applied.tick >= detected.tick && !detected.recoveryApplied)
                {
                    detected.recoveryApplied = true;
                    actor.Add(frame, "route_recovery_input", applied.tick, Stopwatch.GetTimestamp(), hazard: recovery,
                        applied: applied, detected: detected, reason: applied.reason, threatId: recovery.creatureId);
                }
            }
            var emergency = actor.emergency;
            if (defense && emergency != null && emergency.dangerGeneration == applied.dangerGeneration &&
                emergency.epoch == frame.epoch && actor.defenseInputFor != emergency.seq &&
                (applied.x != 0 && applied.x == intended.x || applied.y != 0 && applied.y == intended.y ||
                 applied.jump && intended.jump || applied.pickupBySource || applied.tossBySource))
            {
                actor.defenseInputFor = emergency.seq;
                actor.Add(frame, "defense_input", applied.tick, Stopwatch.GetTimestamp(), applied: applied, detected: emergency);
            }
        }

        internal void RecordSelfRescueInput(Observation frame, CaptureGrip grip, ActorInputReceipt applied)
        {
            var actor = CurrentEvents(frame);
            if (actor == null || grip == null) return;
            long stamp = Stopwatch.GetTimestamp();
            actor.Grip(frame, grip, applied.tick, stamp);
            if (actor.selfRescueInputFor == actor.grabbed.seq) return;
            actor.selfRescueInputFor = actor.grabbed.seq;
            actor.Add(frame, "self_rescue_input", applied.tick, stamp, grip: grip, applied: applied, detected: actor.grabbed);
        }

        private static bool SameActor(NativeIncidentSample sample, string campaign, int? save, int? seed, int slot)
        {
            return sample.campaign == campaign && sample.saveSlot == save && sample.seed == seed && sample.slot == slot;
        }

        private NativeIncidentSample[] Archived(long story, string campaign, int? save, int? seed, int slot)
        {
            foreach (var window in archived)
                if (window[0].storySession == story && SameActor(window[0], campaign, save, seed, slot)) return window;
            return null;
        }

        private void Freeze(NativeIncidentSample frame)
        {
            if (Archived(frame.storySession, frame.campaign, frame.saveSlot, frame.seed, frame.slot) != null) return;
            var retained = new List<NativeIncidentSample>();
            foreach (var sample in samples)
                if (sample.storySession == frame.storySession && SameActor(sample, frame.campaign, frame.saveSlot, frame.seed, frame.slot))
                    retained.Add(sample);
            if (retained.Count == 0) return;
            if (archived.Count == Archives) archived.Dequeue();
            archived.Enqueue(retained.ToArray());
        }

        internal void Record(Observation frame, ActorInputReceipt intended, ActorInputReceipt applied)
        {
            var habitat = frame.habitat;
            string campaign;
            int? save, seed;
            Identity(frame, out campaign, out save, out seed);
            if (string.IsNullOrEmpty(campaign) && last != null &&
                last.storySession == frame.storySession && last.slot == frame.slot)
            {
                campaign = last.campaign;
                save = last.saveSlot;
                seed = last.seed;
            }
            if (string.IsNullOrEmpty(campaign) || !save.HasValue || !seed.HasValue) return;
            long stamp = Stopwatch.GetTimestamp();
            var events = EventsFor(frame, campaign, save, seed);
            if (events != null) events.Observe(frame, stamp);
            bool hasBody = frame.room != null;
            bool loss = frame.status == "dead" || frame.status == "death_screen" && frame.coopSettlement == null;
            bool sameStory = last != null && last.storySession == frame.storySession && SameActor(last, campaign, save, seed, frame.slot);
            bool sameScene = sameStory && last.epoch == frame.epoch;
            if (sameScene && last.status == frame.status && (loss || !hasBody || last.tick == frame.tick)) return;
            if (last != null && !sameStory) Freeze(last);
            var next = new NativeIncidentSample { tick = frame.tick, epoch = frame.epoch, storySession = frame.storySession,
                dangerGeneration = frame.dangerGeneration, actionRevision = frame.actionRevision,
                monotonicTicks = stamp, slot = frame.slot, campaign = campaign,
                saveSlot = save.Value, seed = seed.Value, room = frame.room, viewRoom = frame.viewRoom,
                status = frame.status, animation = frame.animation, bodyMode = frame.bodyMode, intent = frame.intent,
                navigation = frame.navigation, grounded = frame.grounded, carried = frame.carried,
                defenseActive = frame.defenseActive, breathControl = frame.breathControl, jumpStun = frame.jumpStun,
                danger = frame.danger, beamAscent = frame.beamAscent,
                beamExitBlock = frame.beamExitBlock, flatFloor = frame.flatFloor, routeHazard = frame.routeHazard,
                selfRescue = frame.selfRescue,
                escapePhase = frame.escape == null ? null : frame.escape.phase,
                escapeReason = frame.escape == null ? null : frame.escape.reason,
                escapeRouteKey = frame.escape == null ? null : frame.escape.routeKey,
                escapeRouteState = frame.escape == null ? null : frame.escape.routeState,
                escapeRouteReason = frame.escape == null ? null : frame.escape.routeReason,
                escapeBlockedRouteKey = frame.escape == null ? null : frame.escape.blockedRouteKey,
                escapeBlockedRouteReason = frame.escape == null ? null : frame.escape.blockedRouteReason,
                rainTicks = habitat == null ? (int?)null : habitat.rainTicks,
                food = hasBody ? (int?)frame.food : null, intendedInput = intended, appliedInput = applied };
            if (frame.capture != null && frame.capture.self != null) next.capture = new CaptureObservation { self = frame.capture.self };
            if (hasBody)
            {
                next.x = frame.x; next.y = frame.y; next.footX = frame.footX; next.footY = frame.footY;
                next.vx = frame.vx; next.vy = frame.vy; next.submersion = frame.submersion;
            }
            if (samples.Count == Capacity) samples.Dequeue();
            samples.Enqueue(next);
            last = next;
            if (loss) Freeze(next);
        }

        internal NativeIncidentWindow Read(Observation frame, Command request)
        {
            string campaign;
            int? save, seed;
            Identity(frame, out campaign, out save, out seed);
            if (string.IsNullOrEmpty(campaign) || !save.HasValue || !seed.HasValue || request.target != frame.slot ||
                request.expectedCampaign != campaign || request.expectedSaveSlot != save || request.expectedSeed != seed)
                return null;
            var result = new List<NativeIncidentSample>();
            long story = request.incidentStorySession ?? frame.storySession;
            int limit = Math.Max(1, Math.Min(WindowLimit, request.incidentLimit ?? WindowLimit));
            var window = Archived(story, campaign, save, seed, frame.slot);
            IEnumerable<NativeIncidentSample> source = window == null ? (IEnumerable<NativeIncidentSample>)samples : window;
            foreach (var sample in source)
                if (sample.storySession == story && SameActor(sample, campaign, save, seed, frame.slot) &&
                    (!request.incidentStartTick.HasValue || sample.tick >= request.incidentStartTick.Value) &&
                    (!request.incidentEndTick.HasValue || sample.tick <= request.incidentEndTick.Value))
                    result.Add(sample);
            bool limited = result.Count > limit;
            if (limited) result.RemoveRange(0, result.Count - limit);
            return new NativeIncidentWindow { samples = result.ToArray(), frequency = Stopwatch.Frequency,
                limited = limited, archived = window != null };
        }
    }
}
