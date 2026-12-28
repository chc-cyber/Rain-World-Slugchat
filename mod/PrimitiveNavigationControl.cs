using System;
using System.Diagnostics;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    public sealed partial class Observation
    {
        public PhysicsProfile physics;
        public PrimitiveNavigationReceipt primitiveNavigation;
        public bool primitiveNavigationSupported;
        internal NavigationTarget nativeNavigation;
        internal PrimitivePlan nativeNavigationPlan;
        internal string nativeNavigationSource;
        internal bool nativeNavigationRetreat;
        internal EscapeRun nativeEscapeRun;
        internal DefensePlanContext nativeDefensePlan;
        internal ShelterReturnHint nativeShelterReturn;
        internal Vector2? nativeRetreatAlly;
        internal Landmark[] nativeRetreatWeapons;
        internal long? nativeEscapeStartedTick, nativeDefenseRequestedTick;
    }

    public sealed partial class Command
    {
        public NavigationTarget navigation;
    }

    public sealed class RoomFrontier
    {
        public string direction, support;
        public int tileX, tileY, unknownAdjacentCount;
        public PrimitivePlan primitivePlan;
    }

    public sealed partial class Habitat
    {
        public long entityVersion;
        public bool plannerPending, exitsPending;
        public long plannerSince;

        internal Habitat ResumeSurvey()
        {
            var copy = (Habitat)MemberwiseClone();
            copy.visible = Array.ConvertAll(visible, item => item.ForPlanning());
            return copy;
        }
        public RoomFrontier[] frontiers = new RoomFrontier[0];

        internal Habitat WithNavigationMark(Landmark oldMark, Landmark newMark)
        {
            var copy = (Habitat)MemberwiseClone();
            copy.visible = (Landmark[])visible.Clone();
            for (int i = 0; i < copy.visible.Length; i++) if (ReferenceEquals(copy.visible[i], oldMark)) copy.visible[i] = newMark;
            return copy;
        }
    }
    public sealed partial class Landmark
    {
        internal float? pickupRadius;
        internal Landmark ForPlanning() { return (Landmark)MemberwiseClone(); }

        internal Landmark WithNavigationPosition(Room room, UnityEngine.Vector2 position)
        {
            var copy = (Landmark)MemberwiseClone();
            var tile = room.GetTilePosition(position);
            copy.x = position.x; copy.y = position.y; copy.tileX = tile.x; copy.tileY = tile.y;
            if (mobile) copy.foodApproach = null;
            return copy;
        }
    }

    public sealed partial class Plugin
    {
        private Command RunPrimitiveNavigation(Player actor, PrimitiveExecutor executor, Observation frame)
        {
            var role = RoleFor(actor);
            var observed = role == null ? null : role.known;
            var view = RoleView(actor);
            executor.SampleRetreatWeapons = () => ObserveRetreatWeapons(actor, view);
            executor.SampleTarget = wanted =>
            {
                if (frame.habitat == null || frame.habitat.visible == null) return null;
                var mark = Array.Find(frame.habitat.visible, item => item.itemId == wanted.id || item.creatureId == wanted.id);
                var actual = mark == null ? null : FindNavigationItem(actor, wanted.id, view);
                return actual == null ? null : mark.WithNavigationPosition(actor.room, actual.firstChunk.pos);
            };
            return executor.Next(actor, frame, actor.room, observed ?? new HashSet<IntVector2>(), view.Bounds);
        }
    }

    internal sealed partial class Control
    {
        private readonly PrimitiveExecutor primitiveExecutor = new PrimitiveExecutor();
        private PrimitivePlan primitiveSelectedPlan;

        internal void SetNativeNavigation(Observation frame, NavigationTarget target, string source,
            bool retreat = false, PrimitivePlan plan = null)
        {
            // This is a game-thread planning annotation, not another input writer.
            frame.nativeNavigation = PrimitiveExecutor.Clone(target);
            frame.nativeNavigationSource = source;
            frame.nativeNavigationRetreat = retreat;
            frame.nativeNavigationPlan = plan;
        }

        internal PrimitiveNavigationReceipt ReadPrimitiveNavigation(Observation frame)
        {
            lock (gate)
            {
                var result = primitiveExecutor.Read();
                if (result != null) result.tick = frame.tick;
                return result != null && result.slot == frame.slot && result.storySession == frame.storySession ? result : null;
            }
        }

        private Reply AcceptNavigation(long client, Command request)
        {
            if (ActionScriptRunning) return Error("action_script_running");
#if SLUGCHAT_QA
            if (huntOrder != null) return Error("hunt_active");
#endif
            if (chat.ActiveRendezvous(AgreementSlot) != 0) return Error("companion_rendezvous");
            if (intent != "manual") return Error("companion_" + intent);
            if (latest.status != "ready") return Error(latest.status);
            long now = Stopwatch.GetTimestamp();
            if (request.epoch != epoch || request.tick > latest.tick || request.tick < latest.tick - 20 ||
                now - publishedAt > Stopwatch.Frequency / 2) return Error("stale_observation");
            if (request.dangerGeneration.HasValue && request.dangerGeneration.Value != latest.dangerGeneration)
                return Error("stale_danger_generation");
            if (request.actionRevision.HasValue && request.actionRevision.Value != actionRevision)
                return Error("stale_action_revision");
            if (latest.defenseActive || DangerLevels.IsEmergency(latest.danger)) return Error("danger_active");
            if (CanRecoverBreath(latest)) return Error("breath_recovery_active");
            if (owner != 0 && owner != client && now < deadline) return Error("slot_busy");
            var target = request.navigation;
            if (!ValidNavigationTarget(target, latest) || request.x != 0 || request.y != 0 || request.jump ||
                request.pickup || request.toss || request.motionProfile != null || request.flatFloor != null ||
                request.corridor != null || request.mobileTarget != null || UsesEquipmentInput(request)) return Error("invalid_navigation");
            bool renewal = owner == client && action != null && action.navigation != null &&
                PrimitiveExecutor.SameTarget(action.navigation, target) && action.epoch == request.epoch &&
                action.dangerGeneration == latest.dangerGeneration && action.actionRevision == actionRevision;
            var previousNavigation = primitiveExecutor.Read();
            if (previousNavigation != null && previousNavigation.status != "running") renewal = false;
            if (!renewal)
            {
                if (activeCombat.Running) ExitCombat("interrupted", "cancelled", latest.tick);
                primitiveExecutor.Interrupt("navigation_replaced", latest.tick);
                if (movement != null) movement.Interrupt("navigation_replaced");
                movement = null;
                activeId = ++nextId;
            }
            request.navigation = PrimitiveExecutor.Clone(target);
            request.avoidDanger = true;
            request.dangerGeneration = latest.dangerGeneration;
            request.actionRevision = actionRevision;
            action = request;
            owner = client;
            remaining = 0;
            deadline = now + 2 * Stopwatch.Frequency;
            return new Reply { ok = true, id = activeId };
        }

        private static bool ValidNavigationTarget(NavigationTarget target, Observation state)
        {
            return target != null && !String.IsNullOrEmpty(target.kind) && target.kind.Length <= 40 &&
                (target.id == null || target.id.Length <= 160) && target.room == state.room && target.x >= 0 && target.y >= 0 &&
                target.x < 10000 && target.y < 10000 && !float.IsNaN(target.stability) && !float.IsInfinity(target.stability) &&
                target.stability >= 0f && target.stability <= 1f && (target.avoidEdges == null ||
                Array.TrueForAll(target.avoidEdges, edge => edge != null && edge.Valid()));
        }

        private Command ReadPrimitiveInput(Observation frame, NavigationTarget target, string source, bool retreat,
            PrimitivePlan initial, Func<PrimitiveExecutor, Observation, Command> run, long id = 0,
            Func<RouteIntent, bool, RouteHazardObservation> live = null,
            Func<RouteHazardObservation, Command> recover = null)
        {
            if (target == null || run == null)
            {
                primitiveExecutor.Interrupt("game_thread_navigation_unavailable", frame.tick);
                return Neutral;
            }
            var previous = primitiveExecutor.Read();
            bool continuingRetreat = primitiveExecutor.DefenseRetreat && primitiveExecutor.Running && source == "defense" &&
                PrimitiveExecutor.SameTarget(previous.target, target);
            if (!continuingRetreat && (!primitiveExecutor.Matches(frame, target) || previous.source != source ||
                previous.status != "running" && (id != 0 && id != previous.id ||
                    initial != null && !ReferenceEquals(initial, primitiveSelectedPlan) ||
                    source == "defense" && target.kind == "retreat" && frame.nativeDefenseRequestedTick.GetValueOrDefault() > previous.startedTick)))
            {
                primitiveExecutor.Start(id == 0 ? ++nextId : id, frame, target, initial, retreat, source);
                primitiveSelectedPlan = initial;
            }
            consumed = run(primitiveExecutor, frame) ?? Neutral;
            return CheckPrimitiveInput(frame, retreat, live, recover);
        }

        private Command ReadPrimitiveContinuation(Observation frame, Func<PrimitiveExecutor, Observation, Command> run,
            Func<RouteIntent, bool, RouteHazardObservation> live, Func<RouteHazardObservation, Command> recover,
            bool retreat = false)
        {
            if (run == null) return Neutral;
            consumed = run(primitiveExecutor, frame) ?? Neutral;
            if (!primitiveExecutor.Running) { owner = 0; action = null; }
            return CheckPrimitiveInput(frame, retreat, live, recover);
        }

        private Command CheckPrimitiveInput(Observation frame, bool retreat,
            Func<RouteIntent, bool, RouteHazardObservation> live, Func<RouteHazardObservation, Command> recover)
        {
            consumedAction = primitiveExecutor.Id;
            applied = consumedAction;
            // Native suction has already committed the entry. Route hazards can
            // still guard ordinary approach and egress movement.
            if (primitiveExecutor.CommittedPipeIngress) return consumed;
            var pending = primitiveExecutor.PendingHazard;
            if (pending != null)
                return consumed = primitiveExecutor.SteeringAroundHazard && recover != null ? recover(pending) ?? Neutral : Neutral;
            var route = primitiveExecutor.CurrentRoute(frame);
            if (route != null)
            {
                var request = new Command { routeIntent = route, avoidDanger = true };
#if SLUGCHAT_QA
                if (retreat) primitiveExecutor.PrepareRiskProbe(route, frame, consumed);
#endif
                var hazard = CheckRoute(request, consumed, false, consumedAction, live, retreat);
#if SLUGCHAT_QA
                qaRiskSample = route.riskProbe;
#endif
                if (hazard != null && !(hazard.airborne && hazard.finishAirborneEdge))
                {
                    if (primitiveExecutor.ReplanForHazard(frame, hazard))
                    {
                        if (hazard.airborne && primitiveExecutor.PendingHazard == null) return HoldForRoute(recover, hazard);
                        return consumed = hazard.airborne && recover != null ? recover(hazard) ?? Neutral : Neutral;
                    }
                    primitiveExecutor.Interrupt(RouteHazards.Blocked, frame.tick);
                    return consumed = HoldForRoute(recover, hazard);
                }
            }
            return consumed;
        }

        // Follow updates its destination every observation. Defer a moving point
        // through launch/flight, and preserve the route across a local tunnel.
        // Dispatch still goes through the normal input, scope and hazard checks.
        private void PreserveFollowStep(Observation frame)
        {
            if (intent != "follow" || frame.status != "ready" || frame.carried || frame.breathSurfacing ||
                frame.defenseActive || primitiveExecutor.Source != "follow" || !primitiveExecutor.Running ||
                frame.nativeNavigation != null && frame.nativeNavigationSource != "follow") return;
            bool ingress = primitiveExecutor.CommittedPipeIngress;
            bool clearing = !primitiveExecutor.ContinuingPipe && frame.navigation == "clear_arrival_exit" &&
                frame.ownTunnelArrival != null && frame.ownTunnelArrival.action == primitiveExecutor.Id;
            bool airborneFollow = !String.IsNullOrEmpty(frame.bodyMode) && ActorAirborne(frame) &&
                frame.navigation == "following" && primitiveExecutor.Running && primitiveExecutor.Source == "follow";
            bool moving = (frame.navigation == "following" && frame.nativeNavigation != null &&
                frame.nativeNavigation.kind == "point" && primitiveExecutor.CommittedFlight) ||
                airborneFollow;
            if (!ingress && !clearing && !moving) return;
            var current = primitiveExecutor.Read();
            if (!primitiveExecutor.Matches(frame, current.target)) return;
            if (!ingress && clearing && (current.arrival == null || current.arrival.id != frame.ownTunnelArrival.id)) return;
            if (moving && current.target.kind != "point") return;
            if (!PrimitiveExecutor.SameTarget(frame.nativeNavigation, current.target))
                SetNativeNavigation(frame, current.target, "follow");
            if (ingress || airborneFollow) frame.navigation = frame.behavior = behavior = "following";
        }

        private void PublishPrimitiveNavigation(Observation frame)
        {
            primitiveExecutor.Observe(frame);
            bool hadTrustedPipe = primitiveExecutor.TrustedPipeTransfer;
            // Arrival is a native transport fact. Reconcile only after Publish
            // has finalized this frame's epoch, action revision and danger scope.
            if (primitiveExecutor.ReconcileArrivalScope(frame) && action != null && action.navigation != null &&
                primitiveExecutor.Id == activeId)
            {
                if (action.epoch != frame.epoch || action.navigation.room != frame.room)
                    action.navigation = action.navigation.WithoutAvoidEdges();
                if (action.navigation.room == frame.room) action.epoch = frame.epoch;
            }
            if (frame.status != "ready" && frame.status != "transition")
                primitiveExecutor.Interrupt("native_body_unavailable", frame.tick);
            PreserveFollowStep(frame);
            if (frame.nativeNavigation == null && (action == null || action.navigation == null) &&
                !hadTrustedPipe && !primitiveExecutor.EnteringPipe)
                primitiveExecutor.Interrupt("navigation_target_released", frame.tick);
            frame.primitiveNavigationSupported = true;
            frame.primitiveNavigation = ReadPrimitiveNavigation(frame);
        }
    }
}
