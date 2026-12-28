using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal sealed partial class PrimitiveExecutor
    {
        internal bool ReplanForHazard(Observation frame, RouteHazardObservation hazard)
        {
            if (!Running || !DefenseRetreat || pendingHazard != null || controlledActor == null ||
                hazard == null || hazard.reason != RouteHazards.Blocked) return false;
            var step = Step;
            var pickupPoint = AtRetreatWeaponWaypoint && !MovingThroughRetreatWeaponWaypoint ?
                retreatPickupPoint ?? plan.retreatWeaponPoint : null;
            if (!pickupPoint.HasValue && !ValidStep(step)) return false;
            if (pickupPoint.HasValue)
            {
                var room = controlledActor.room;
                var from = room.GetTilePosition(controlledActor.bodyChunks[1].pos);
                var to = room.GetTilePosition(pickupPoint.Value);
                if (frame.nativeEscapeRun != null) frame.nativeEscapeRun.RememberBlock(frame, from, to, hazard);
                if (step == null && receipt.stepIndex > 0) step = plan.steps[receipt.stepIndex - 1];
            }
            else
            {
                var from = new IntVector2(step.takeoffTile[0], step.takeoffTile[1]);
                var to = new IntVector2(step.landingTile[0], step.landingTile[1]);
                if (step.kind == "EnterPipe" && step.inward != null && step.inward.Length == 2)
                {
                    to = from;
                    from -= new IntVector2(step.inward[0], step.inward[1]);
                }
                else if (SurfaceStep(step))
                {
                    var anchor = step.kind == "ClimbBeam" ? controlledActor.mainBodyChunk : controlledActor.bodyChunks[1];
                    var at = controlledActor.room.GetTilePosition(anchor.pos);
                    if (at != to) from = at;
                }
                if (frame.nativeEscapeRun != null) frame.nativeEscapeRun.RememberBlock(frame, from, to, hazard);
            }
            if (HasPendingRetreatWeapon) receipt.retreatWeaponReason = hazard.reason;
            retreatWeaponSearchSuppressed = true;
            if (!TrySpendReplan(RouteHazards.Blocked, controlledActor, frame.tick, step)) return true;
            pendingHazard = hazard;
            hazardStep = step;
            hazardTick = frame.tick;
            receipt.phase = hazard.airborne ? "waiting_for_hazard_support" : "route_hazard_replanning";
            lastInput = null;
            return true;
        }

        private static bool WaitingForDoor(PrimitivePlan candidate)
        {
            return candidate != null && candidate.status == "waiting" && candidate.reason == "waiting_for_shelter_door";
        }

        private static bool WaitingForSupport(PrimitivePlan candidate)
        {
            return candidate != null && candidate.status == "waiting" && candidate.reason == "waiting_for_support";
        }

        private void ResetReplanStage()
        {
            receipt.stageReplans = receipt.localReplans = 0;
            lastReplanPosition = null;
            localAvoidEdges.Clear();
        }

        private static Vector2 ReplanPosition(Player actor)
        {
            return (actor.mainBodyChunk.pos + actor.bodyChunks[1].pos) * .5f;
        }

        private void ConfirmReplanProgress(Player actor)
        {
            if (lastReplanPosition.HasValue &&
                (ReplanPosition(actor) - lastReplanPosition.Value).sqrMagnitude >= ReplanProgressDistance * ReplanProgressDistance)
            {
                receipt.localReplans = 0;
                lastReplanPosition = null;
            }
        }

        private bool TrySpendReplan(string reason, Player actor, long tick, PrimitiveStep failedStep)
        {
            if (receipt.stageReplans >= MaxStageReplans || receipt.localReplans >= MaxLocalReplans)
            {
                receipt.replanLimit = receipt.stageReplans >= MaxStageReplans ? "stage" : "local";
                End("blocked", reason == "jump_landed_before_capture" ? reason : "native_replan_limit", tick, failedStep);
                return false;
            }
            receipt.localReplans++;
            receipt.stageReplans++;
            receipt.replans++;
            receipt.lastReplanReason = reason;
            receipt.lastReplanTick = tick;
            lastReplanPosition = ReplanPosition(actor);
            return true;
        }

        private void Replan(string reason, Player actor, Observation frame, Room room, HashSet<IntVector2> seen, Rect view, PhysicsProfile physics,
            PrimitiveStep failedStepOverride = null)
        {
            if (!Running || !TrySpendReplan(reason, actor, frame.tick, failedStepOverride)) return;
            if (AvoidsFailedTakeoff(reason))
            {
                var failed = failedStepOverride ?? Step;
                if (ValidStep(failed) && (failed.kind == "JumpTo" || failed.kind == "PounceTo") &&
                    !localAvoidEdges.Exists(edge => edge.Matches(failed.kind, failed.takeoffTile, failed.landingTile)))
                {
                    var edge = FailedPrimitiveStep.Capture(failed);
                    edge.excluded = true;
                    localAvoidEdges.Add(edge);
                }
            }
            ReplacePlan(reason, actor, frame, room, seen, view, physics, failedStepOverride);
        }

        private static bool AvoidsFailedTakeoff(string reason)
        {
            return reason == "tip_jump_returned_to_source" || reason == "no_native_launch" || reason == "same_column_launch_stalled" ||
                reason == BeamTakeoffAlignmentObstructed || reason == BeamTakeoffTrajectoryUnreachable ||
                reason == "pounce_prepare_timeout" || reason == "pounce_takeoff_position_deviation" ||
                reason == "pounce_takeoff_pose_deviation";
        }

        private static bool WaitingForPlanner(PrimitivePlan value)
        { return value != null && value.status == "waiting" && value.reason == "waiting_for_planner"; }

        private bool WaitForPlan(long tick)
        {
            if (WaitingForPlanner(plan))
            {
                if (plannerWaitSince < 0) plannerWaitSince = tick;
                receipt.phase = "waiting_for_planner";
                if (pipeContinuation) egressPending = true;
                if (tick - plannerWaitSince >= 120) End("blocked", "waiting_for_planner_timeout", tick);
                return true;
            }
            if (!WaitingForDoor(plan)) return false;
            if (doorWaitSince < 0) doorWaitSince = tick;
            receipt.phase = "waiting_for_shelter_door";
            if (tick - doorWaitSince >= 320) End("blocked", "waiting_for_shelter_door_timeout", tick);
            return true;
        }

        private PrimitivePlan PlanRoute(Observation frame, Room room, HashSet<IntVector2> seen, Rect view)
        {
            var target = receipt.target;
            if (target != null && localAvoidEdges.Count != 0)
            {
                // The search policy is private to this action stage. Renewals still match the caller's target.
                target = Clone(target);
                int callerEdges = target.avoidEdges == null ? 0 : target.avoidEdges.Length;
                var edges = new NavigationEdge[callerEdges + localAvoidEdges.Count];
                if (callerEdges != 0) target.avoidEdges.CopyTo(edges, 0);
                localAvoidEdges.CopyTo(edges, callerEdges);
                target.avoidEdges = edges;
            }
            if (!DefenseRetreat && (NavigationBudget.Current != null || exploredFrontiers.Count != 0) && Planner == PrimitivePlanner.Plan)
                return PrimitivePlanner.ActivePlan(ref activeSearch, frame, room, seen, view, target, false, target.avoidEdges, retreat, reached: exploredFrontiers);
            if (!DefenseRetreat) return Planner(frame, room, seen, view, target, retreat);
            frame.nativeRetreatWeapons = null;
            if (!retreatWeaponSearchSuppressed && SampleRetreatWeapons != null && PrimitivePlanner.CanSeekRetreatWeapon(frame))
            {
                var candidates = SampleRetreatWeapons();
                if (candidates != null) frame.nativeRetreatWeapons = Array.FindAll(candidates,
                    item => !attemptedRetreatPickups.Contains(item.itemId));
            }
            if (NavigationBudget.Current != null && DefensePlanner == PrimitivePlanner.PlanDefense)
                return PrimitivePlanner.ActivePlan(ref activeSearch, frame, room, seen, view, target, false,
                    target.avoidEdges, true, frame.nativeDefensePlan);
            return DefensePlanner(frame, room, seen, view, target, frame.nativeDefensePlan);
        }

        private PrimitivePlan PlanPipeEgress(Observation frame, Room room, HashSet<IntVector2> seen, Rect view)
        {
            var edges = localAvoidEdges.Count == 0 ? null : localAvoidEdges.ToArray();
            if (DefenseRetreat && NavigationBudget.Current != null && frame.nativeDefensePlan != null &&
                DefenseEgressPlanner == PrimitivePlanner.PlanDefenseEgress)
                return PrimitivePlanner.ActivePlan(ref activeSearch, frame, room, seen, view, null, true,
                    edges, false, frame.nativeDefensePlan);
            if (!DefenseRetreat && NavigationBudget.Current != null && EgressPlanner == PrimitivePlanner.PlanEgress)
                return PrimitivePlanner.ActivePlan(ref activeSearch, frame, room, seen, view, null, true, edges);
            return DefenseRetreat && frame.nativeDefensePlan != null ?
                DefenseEgressPlanner(frame, room, seen, view, frame.nativeDefensePlan, edges) : EgressPlanner(frame, room, seen, view, edges);
        }

        private void CaptureRetreatDestination(Observation frame)
        {
            retreatWeaponWaypointResolved = retreatWeaponWaypointSupported = false;
            if (!DefenseRetreat || pipeContinuation || plan == null || plan.steps == null) return;
            receipt.retreatScore = plan.retreatScore;
            receipt.protectionSelection = plan.protecting ? plan.protection.reason :
                plan.protection != null && plan.protection.active ? "ordinary_retreat" : null;
            receipt.retreatOpportunity = plan.retreatOpportunity;
            if (plan.status == "hold")
            {
                receipt.retreatDestination = null;
                End("holding", "safe_hold", frame.tick);
                return;
            }
            if (plan.retreatWeapon != null)
            {
                receipt.retreatWeapon = plan.retreatWeapon;
                receipt.retreatWeaponReason = null;
            }
            if (plan.steps.Length == 0)
            {
                if (plan.retreatWeaponStepCount != 0 || !plan.retreatWeaponPoint.HasValue) return;
                var support = TargetSupport(frame);
                var at = BeamSupport(support) ? RouteHazards.Head(frame) : RouteHazards.Foot(frame);
                receipt.retreatDestination = new PrimitiveRetreatDestination {
                    tileX = Mathf.FloorToInt(at.x / 20f), tileY = Mathf.FloorToInt(at.y / 20f), support = support };
                return;
            }
            var step = plan.steps[plan.steps.Length - 1];
            if (!ValidStep(step)) return;
            bool exit = step.kind == "EnterPipe" && step.toSupport == "pipe";
            var tile = exit ? step.takeoffTile : step.landingTile;
            var marks = frame.habitat == null ? null : frame.habitat.visible;
            var mark = !exit || marks == null ? null : Array.Find(marks,
                item => item.kind == "exit" && item.tileX == tile[0] && item.tileY == tile[1]);
            var hint = frame.nativeDefensePlan != null && frame.nativeDefensePlan.MatchesShelter(mark, frame.room) ?
                frame.nativeShelterReturn : null;
            receipt.retreatDestination = new PrimitiveRetreatDestination { tileX = tile[0], tileY = tile[1],
                support = step.toSupport, exit = exit, towardShelter = hint != null, shelterHint = hint };
        }

        private string pendingLaunchDetail;

        private void ReplacePlan(string reason, Player actor, Observation frame, Room room, HashSet<IntVector2> seen, Rect view,
            PhysicsProfile physics, PrimitiveStep failedStepOverride)
        {
            activeSearch = null;
            lastInput = null;
            var previousStep = failedStepOverride ?? Step;
            var live = LiveFrame(actor, frame, physics);
            plan = pipeContinuation ? PlanPipeEgress(live, room, seen, view) : PlanRoute(live, room, seen, view);
            CaptureRetreatDestination(live);
            if (!Running) return;
            // Capture the failed launch before ResetStep clears its timestamps
            // when the search has already ruled out all alternative edges.
            if (reason == "no_native_launch" && (plan == null || plan.status == "unresolved"))
            {
                CheckReplacement(reason, previousStep, frame.tick);
                if (!Running) return;
            }
            receipt.stepIndex = 0;
            ResetStep(frame.tick);
            lastTick = -1;
            if (WaitingForPlanner(plan))
            {
                pendingFailureStep = previousStep;
                pendingFailureReason = reason;
                pendingLaunchDetail = reason == "no_native_launch" ? failureDetail : null;
            }
            if (WaitingForDoor(plan)) doorPlanTick = frame.tick;
            if (WaitForPlan(frame.tick)) return;
            if (WaitingForSupport(plan))
            {
                if (pipeContinuation) egressPending = true;
                else if (supportWaitSince < 0) supportWaitSince = frame.tick;
                receipt.phase = pipeContinuation ? "waiting_for_egress_support" : "waiting_for_support";
            }
            else CheckReplacement(reason, previousStep, frame.tick);
        }

        private void CheckReplacement(string reason, PrimitiveStep previousStep, long tick)
        {
            if (WaitingForDoor(plan) || WaitingForSupport(plan)) return;
            if (plan == null || plan.steps == null || plan.steps.Length == 0 && plan.status != "complete" && plan.status != "waiting")
            {
                if (pipeContinuation && plan != null && plan.status == "waiting") { egressPending = true; return; }
                string failure = plan == null ? reason : plan.reason ?? reason;
                if ((reason == RouteHazards.Blocked || AvoidsFailedTakeoff(reason)) &&
                    (failure == "no_safer_reachable_support" || failure == "no_path_in_current_graph"))
                {
                    // Next clears per-frame detail. Restore only the original cause
                    // of this deferred search; the terminal pose/tick remain live.
                    if (reason == "no_native_launch" && pendingFailureReason == reason &&
                        ReferenceEquals(previousStep, pendingFailureStep))
                        failureDetail = pendingLaunchDetail;
                    receipt.replanFailureReason = failure;
                    failure = reason;
                }
                End("blocked", failure, tick, previousStep);
            }
        }
    }
}
