using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal sealed partial class PrimitiveExecutor
    {
        private const int LaunchWindow = 6;
        private ActorInputReceipt launchInput;
        private long jumpReadySince;

        private Command ExecuteJumpTo(Player actor, Observation frame, Room room, HashSet<IntVector2> seen, Rect view,
            PrimitiveStep step, IntVector2 from, IntVector2 to, Vector2 landing, int direction, bool leavingPole, bool capture)
        {
            string launchMode = String.IsNullOrEmpty(step.launchMode) ? step.InferredLaunchMode() : step.launchMode;
            bool raisedFromFloor = launchMode == "floor_raised_beam" && step.fromSupport == "floor";
            // MovementUpdate can grab the pole before Player.Jump reads the floor pose.
            bool columnJump = raisedFromFloor && direction == 0;
            if (!launched)
            {
                if ((step.toSupport == "beam" || step.toSupport == "verticalBeam") && !room.GetTile(to).verticalBeam)
                { End("blocked", "landing_support_changed", frame.tick); return new Command(); }
                if (BeamPose(frame) && frame.jumpStun != 0) return new Command();
                // Native get-up animations consume the input before Jump.
                // Do not start the launch clock until that transition ends.
                if (frame.animation == "GetUpOnBeam" || frame.animation == "GetUpToBeamTip")
                { receipt.phase = "waiting_beam_ready"; return new Command(); }
                if (launchMode == "horizontal_beam" && frame.animation == "HangFromBeam" ||
                    BeamSupport(step.fromSupport) && frame.animation == "HangUnderVerticalBeam")
                { receipt.phase = "climbing_on_beam"; return new Command { y = frame.animation == "HangFromBeam" && (held++ & 1) != 0 ? 0 : 1 }; }
                if (receipt.phase != "waiting_for_jump_ready") jumpReadySince = frame.tick;
                receipt.phase = "aligning_takeoff";
                if (step.fromSupport == "floor" && frame.grounded && CorridorPose(frame))
                {
                    var approach = AlignCorridorTakeoff(actor, frame, room, seen, view, from);
                    if (approach != null) return approach;
                }
                if (frame.bodyMode == "CorridorClimb")
                {
                    if (returnedTick < 0) returnedTick = frame.tick;
                    receipt.phase = "waiting_for_corridor_release";
                    if (frame.tick - returnedTick >= 3)
                        Replan("corridor_takeoff_support_retained", actor, frame, room, seen, view, frame.physics);
                    return new Command();
                }
                returnedTick = -1;
                bool needsStand = !actor.standing || actor.slideCounter > 0 && actor.slideCounter < 10;
                // On an uphill crawl the standing flag can precede the actual
                // turn. A jump here is consumed by StandUp while still inverted.
                if (step.fromSupport == "floor" && step.toSupport == "corridor" && to.y > from.y &&
                    frame.y < frame.footY) needsStand = true;
                // A later reversal can impose a fresh slide lock after successful alignment frames.
                if (!needsStand) standingTick = -1;
                if (!BeamPose(frame) && needsStand && frame.grounded &&
                    BodyNear(actor, frame, room, from, step.fromSupport, ApproachTolerance(frame.physics)))
                    return StandForJump(actor, frame, room, seen, view, from);
                bool airborne = !frame.grounded && !BeamPose(frame);
                bool coyote = airborne && step.fromSupport == "floor" && frame.canJump > 0;
                bool atTakeoff = AtTakeoff(actor, frame, room, from, step.fromSupport, coyote);
                if (BeamPose(frame) && launchMode == "vertical_beam" && !atTakeoff)
                    return new Command { y = SteerAxis(BodyAnchor(actor, frame, step.fromSupport).y,
                        BodyVelocity(actor).y, room.MiddleOfTile(from).y, frame.physics) };
                if (airborne && (!coyote || !atTakeoff || frame.jumpStun != 0 ||
                    raisedFromFloor && !CanLaunchToBeam(actor, frame, room, seen, view, step, to, direction)))
                {
                    if (coyote) { receipt.phase = "waiting_for_takeoff_envelope"; return new Command(); }
                    if (WaitForFloorContact(actor, frame, room, seen, view, step)) return new Command();
                    // A short raised lip can shed contact during alignment.
                    // Recollect support under this action's bounded wait, with
                    // no airborne launch or assertion that the pipe was taken.
                    if (step.fromSupport == "floor" && step.toSupport == "corridor" &&
                        Math.Abs(to.x - from.x) == 1 && to.y > from.y &&
                        KnownFloor(room, from, seen, view) && KnownFloor(room, to, seen, view) &&
                        BodyNear(actor, frame, room, from, "floor", ApproachTolerance(frame.physics)))
                    {
                        Replan("corridor_takeoff_contact_gap", actor, frame, room, seen, view, frame.physics, step);
                        return new Command();
                    }
                    End("blocked", "takeoff_support_lost", frame.tick); return new Command();
                }
                if (raisedFromFloor && !airborne && (!atTakeoff ||
                    !CanLaunchToBeam(actor, frame, room, seen, view, step, to, direction)))
                    return AlignBeamLaunch(actor, frame, room, seen, view, from, atTakeoff);
                IntVector2 slope;
                float plane;
                if (!atTakeoff && step.fromSupport == "floor" && frame.grounded &&
                    !KnownFloor(room, room.GetTilePosition(actor.bodyChunks[1].pos), seen, view) &&
                    frame.footTerrainRadius.HasValue && NativeMovement.TryFloorSlopeContact(room,
                        actor.bodyChunks[1].pos, frame.footTerrainRadius.Value, frame.footContactY,
                        frame.footOnSlope, p => KnownTile(room,p,seen,view), out slope, out plane) &&
                    slope != from && slope + new IntVector2(0,1) != from)
                {
                    Replan("takeoff_slope_changed", actor, frame, room, seen, view, frame.physics, step);
                    return new Command();
                }
                if (!atTakeoff)
                    return new Command { x = Steer(actor, room.MiddleOfTile(from).x, false, TakeoffTolerance(frame.physics)) };
                // Floor contact alone does not arm Player.Jump. Let an old held
                // button release before spending the defense action's launch edge.
                if (DefenseRetreat && step.fromSupport == "floor" && frame.grounded && !BeamPose(frame) &&
                    (frame.canJump <= 0 || frame.jumpStun != 0 || actor.input[0].jmp))
                {
                    receipt.phase = "waiting_for_jump_ready";
                    if (frame.tick - jumpReadySince >= LaunchWindow)
                    {
                        failureDetail = frame.jumpStun != 0 ? "takeoff_jump_stun" :
                            frame.canJump <= 0 ? "takeoff_can_jump_expired" : "takeoff_jump_held";
                        Replan("no_native_launch", actor, frame, room, seen, view, frame.physics, step);
                    }
                    return new Command();
                }
                if (frame.jumpStun != 0) return new Command();
                if (frame.grounded && !BeamPose(frame) && needsStand)
                    return StandForJump(actor, frame, room, seen, view, from);
                launched = true; launchTick = frame.tick; held = 1;
                launchInput = null;
                receipt.phase = "launch";
                return new Command { x = direction, y = columnJump || launchMode == "vertical_beam" && direction != 0 ? 0 : BeamSupport(step.toSupport) ? 1 :
                    step.inward == null ? 0 : step.inward[1], jump = true };
            }
            if (DefenseRetreat && !detached && frame.tick > launchTick)
            {
                var applied = frame.appliedInput;
                if (frame.appliedInputFinal && applied != null && applied.tick == frame.tick &&
                    applied.room == frame.room && applied.epoch == frame.epoch && applied.slot == frame.slot &&
                    applied.storySession == frame.storySession &&
                    (applied.action != receipt.id || applied.source != "defense"))
                {
                    End("interrupted", "launch_control_changed", frame.tick);
                    return new Command();
                }
                if (frame.tick == launchTick + 1 && OwnsFailureInput(confirmedInput, frame.tick) &&
                    confirmedInput.tick == frame.tick &&
                    confirmedInput.source == "defense" && confirmedInput.reason == "danger_retreat")
                    launchInput = confirmedInput;
                // A held follow-up after an unconfirmed or suppressed press
                // could become an unowned second rising edge on the floor.
                if (frame.grounded && (!OwnsFailureInput(launchInput, frame.tick) || !launchInput.jump))
                    held = Math.Max(held, step.holdFrames);
            }
            if (columnJump && NativeMovement.OnVerticalBeam(frame) && OnTargetPole(actor, room, seen, view, to))
            {
                // An early native grip on the connected pole can climb to the
                // capture envelope. Never pulse jump again while attached.
                held = Math.Max(held, step.holdFrames);
                if (!capture || frame.grounded)
                {
                    if (frame.tick - launchTick >= Math.Max(18, step.flightTicks + 14))
                    {
                        Replan("same_column_launch_stalled", actor, frame, room, seen, view, frame.physics, step);
                        return new Command();
                    }
                    receipt.phase = "climbing_to_capture";
                    return new Command { y = 1 };
                }
            }
            if (!frame.grounded && (!BeamPose(frame) || capture && BeamSupport(step.toSupport))) detached = true;
            if (detached && receipt.inputTick > 0 && BeamSupport(step.toSupport) && capture && NextClimbsFrom(to, step.toSupport))
            { Advance(frame.tick); return Continue(actor, frame, room, seen, view, step); }
            // Native capture owns the body transition; the target stays observed.
            bool ledgeReady = KnownOpen(room, to, seen, view);
            if (ledgeReady && detached && receipt.inputTick > 0 && receipt.stepIndex + 1 < plan.steps.Length && CorridorLanding(actor, frame, room, step))
            {
                Advance(frame.tick);
                return Continue(actor, frame, room, seen, view, step);
            }
            if (ledgeReady && detached && !leavingPole && TrySettle(actor, frame, room, seen, view, step, true)) return Continue(actor, frame, room, seen, view, step);
            if (capture)
            {
                receipt.phase = BeamSupport(step.toSupport) ? "beam_capture" : "ledge_capture";
                // Holding up after the final lower grip prevents BodyStill from
                // confirming arrival. Keep steering until the target is occupied.
                if (Source == "follow" && detached && ledgeReady && from.y > to.y &&
                    (step.fromSupport == "floor" || step.fromSupport == "horizontalBeam") &&
                    receipt.stepIndex + 1 == plan.steps.Length && step.toSupport == "horizontalBeam" &&
                    frame.animation == "HangFromBeam" && room.GetTilePosition(actor.mainBodyChunk.pos) == to &&
                    Supported(actor, frame, room, to, step.toSupport))
                    return new Command();
                return new Command { x = ledgeReady && Supported(actor, frame, room, to, step.toSupport) ? Steer(actor, landing.x, false) : CaptureDirection(step),
                    y = BeamSupport(step.toSupport) ? 1 : step.inward == null ? 0 : step.inward[1],
                    jump = held++ < Math.Max(1, step.holdFrames) && !frame.grounded };
            }
            if (detached && BeamSupport(step.toSupport) && frame.grounded)
            {
                if (!ObservedGroundContact(actor, room, seen, view))
                    End("blocked", "beam_capture_landing_unconfirmed", frame.tick);
                else Replan("jump_landed_before_capture", actor, frame, room, seen, view, frame.physics, step);
                return new Command();
            }
            // The tail can touch the launch floor while the head is
            // already pushing horizontally against the aperture.
            bool atCorridorLip = step.toSupport == "corridor" && direction != 0 &&
                room.GetTilePosition(actor.mainBodyChunk.pos) == to + new IntVector2(-direction, 0);
            if (!atCorridorLip && detached && frame.grounded && !BodyNear(actor, frame, room, to, step.toSupport, LandingTolerance(frame.physics)) &&
                AtTakeoff(actor, frame, room, from, step.fromSupport))
            {
                if (returnedTick < 0) returnedTick = frame.tick;
                receipt.phase = "confirming_failed_jump";
                if (frame.tick - returnedTick >= SettleFrames) End("blocked", "jump_returned_to_takeoff", frame.tick);
                return new Command();
            }
            returnedTick = -1;
            if (!detached && frame.tick - launchTick >= LaunchWindow)
            {
                bool confirmed = DefenseRetreat && OwnsFailureInput(launchInput, frame.tick);
                failureDetail = !DefenseRetreat ? "launch_not_detached" : !confirmed ? "launch_input_unconfirmed" :
                    launchInput.jump ? "launch_pressed_not_detached" : "launch_input_suppressed";
                if (columnJump) Replan("same_column_launch_stalled", actor, frame, room, seen, view, frame.physics, step);
                else if (confirmed && launchInput.jump)
                    Replan("no_native_launch", actor, frame, room, seen, view, frame.physics, step);
                else End("blocked", "no_native_launch", frame.tick);
                return new Command();
            }
            if (frame.tick - launchTick > Math.Max(18, step.flightTicks + 14) && !frame.grounded)
            {
                // A vine animation is evidence of an interrupted jump, never
                // proof of beam capture. Let the normal planner own support
                // waits, exclusion edges and the remaining replan budget.
                var rearTile = room.GetTilePosition(actor.bodyChunks[1].pos);
                bool vine = BeamSupport(step.toSupport) && actor.animation == Player.AnimationIndex.VineGrab;
                bool overrun = step.fromSupport == "floor" && step.toSupport == "floor" &&
                    (rearTile.x - to.x) * direction > 0 && rearTile.y >= to.y &&
                    (KnownFloor(room, rearTile, seen, view) ||
                     KnownFloor(room, rearTile + new IntVector2(0, -1), seen, view));
                if (detached && HasStepInput(frame.tick) && (vine || overrun))
                    Replan(vine ? "jump_interrupted_by_vine" : "jump_overshot_floor", actor, frame, room, seen, view, frame.physics, step);
                else End("blocked", "trajectory_deviation", frame.tick);
                return new Command();
            }
            receipt.phase = "flight";
            return new Command { x = leavingPole ? direction : step.inward != null && step.inward.Length == 2 && step.inward[0] != 0 ? step.inward[0] :
                NarrowLanding(step) && (step.inward == null || step.inward[0] != 0) &&
                    Math.Abs(actor.mainBodyChunk.pos.x - landing.x) <= frame.physics.bodyLength + frame.physics.headRadius + frame.physics.rearRadius ?
                    InwardX(step, direction) : raisedFromFloor ?
                    frame.physics.BeamSteer(BodyAnchor(actor, frame, step.toSupport).x, BodyVelocity(actor).x, landing.x, true) : Steer(actor, landing.x, true),
                y = leavingPole || DeferFollowBeamGrip(actor, frame, room, step, from, to) || columnJump && (!detached ||
                    actor.mainBodyChunk.pos.y < landing.y - ApproachTolerance(frame.physics)) ? 0 : BeamSupport(step.toSupport) ? 1 : step.inward == null ? 0 : step.inward[1],
                jump = held++ < Math.Max(1, step.holdFrames) && (!frame.grounded || !detached) };
        }

        private bool CanLaunchToBeam(Player actor, Observation frame, Room room, HashSet<IntVector2> seen,
            Rect view, PrimitiveStep step, IntVector2 target, int direction)
        {
            var head = actor.mainBodyChunk;
            var rear = actor.bodyChunks[1];
            var state = frame.physics.BeginBeamJump(rear.pos, direction, head.pos, head.vel.x, rear.vel.x);
            return PrimitiveGrid.PredictBeamGrip(frame.physics, room, target, state, step.holdFrames,
                frame.physics.FlightBudget(state), p => KnownOpen(room, p, seen, view) && !room.GetTile(p).verticalBeam,
                (oldHead, h, oldRear, r) => OpenCenterPath(room, seen, view, oldHead, h) &&
                    OpenCenterPath(room, seen, view, oldRear, r)) > 0;
        }

        private bool OpenCenterPath(Room room, HashSet<IntVector2> seen, Rect view, Vector2 from, Vector2 to)
        {
            var first = room.GetTilePosition(from);
            var last = room.GetTilePosition(to);
            if (!KnownOpen(room, last, seen, view)) return false;
            // The start was checked at the preceding integration or observation.
            if (Math.Abs(first.x - last.x) + Math.Abs(first.y - last.y) <= 1) return true;
            beamPathTiles.Clear();
            SharedPhysics.RayTracedTilesArray(from, to, beamPathTiles);
            foreach (var tile in beamPathTiles) if (!KnownOpen(room, tile, seen, view)) return false;
            return true;
        }

        private Command AlignBeamLaunch(Player actor, Observation frame, Room room, HashSet<IntVector2> seen,
            Rect view, IntVector2 from, bool atTakeoff)
        {
            var head = actor.mainBodyChunk;
            var rear = actor.bodyChunks[1];
            float x = room.MiddleOfTile(from).x;
            float offset = Math.Max(Math.Abs(head.pos.x - x), Math.Abs(rear.pos.x - x));
            float speed = Math.Max(Math.Abs(head.vel.x), Math.Abs(rear.vel.x));
            float distance = offset + speed * Math.Max(1, Step.flightTicks);
            receipt.phase = "aligning_beam_takeoff";
            float center = (head.pos.x + rear.pos.x) * .5f;
            int align = frame.physics.BeamSteer(center, BodyVelocity(actor).x, x, false);
            if (align == 0 && speed < frame.physics.horizontalAcceleration)
                align = Math.Sign(x - center);
            var next = room.GetTilePosition(rear.pos + Vector2.right * align * frame.physics.runSpeed);
            var floor = next + new IntVector2(0, -1);
            bool clear = KnownOpen(room, next, seen, view) && KnownOpen(room, room.GetTilePosition(head.pos + Vector2.right * align * frame.physics.runSpeed), seen, view) &&
                (KnownTile(room, floor, seen, view) && NativeMovement.Floor(room, floor) || NativeMovement.FloorSlope(room, next));
            if (!clear) align = 0;
            if (align == 0 && speed < frame.physics.horizontalAcceleration || Stalled(frame, distance, frame.physics.runSpeed))
            {
                string reason = !clear ? BeamTakeoffAlignmentObstructed :
                    atTakeoff ? BeamTakeoffTrajectoryUnreachable : "beam_takeoff_alignment_stalled";
                Replan(reason, actor, frame, room, seen, view, frame.physics);
                return new Command();
            }
            return new Command { x = align };
        }

        private Command AlignCorridorTakeoff(Player actor, Observation frame, Room room, HashSet<IntVector2> seen,
            Rect view, IntVector2 from)
        {
            var head = room.GetTilePosition(actor.mainBodyChunk.pos);
            var rear = room.GetTilePosition(actor.bodyChunks[1].pos);
            var above = new IntVector2(0,1);
            // The leading chunk can still be pinned under the corridor roof
            // even when the rear is already in the launch column.
            var approach = from;
            if (head.y == from.y && head.x != from.x &&
                (frame.bodyMode == "CorridorClimb" || !KnownOpen(room, head + above, seen, view)))
                approach = head;
            else if (rear.y == from.y && rear.x != from.x && !KnownOpen(room, rear + above, seen, view))
                approach = rear;
            if (approach.x == from.x)
            {
                if (head == from && !KnownOpen(room, from + above, seen, view))
                {
                    End("blocked", KnownTile(room, from + above, seen, view) ?
                        "ordinary_jump_requires_standing" : "takeoff_headroom_unseen", frame.tick);
                    return new Command();
                }
                return null;
            }
            int direction = Math.Sign(from.x - approach.x);
            var next = approach + new IntVector2(direction,0);
            var offset = Vector2.right * direction * frame.physics.runSpeed;
            if (!KnownOpen(room, next, seen, view) || !KnownFloor(room, next, seen, view) ||
                !KnownOpen(room, room.GetTilePosition(actor.mainBodyChunk.pos + offset), seen, view) ||
                !KnownOpen(room, room.GetTilePosition(actor.bodyChunks[1].pos + offset), seen, view))
            {
                Replan("corridor_takeoff_approach_obstructed", actor, frame, room, seen, view, frame.physics);
                return new Command();
            }
            standingTick = -1;
            receipt.phase = "aligning_corridor_takeoff";
            return new Command { x = direction };
        }

        private Command StandForJump(Player actor, Observation frame, Room room, HashSet<IntVector2> seen, Rect view, IntVector2 from)
        {
            if (standingTick < 0) standingTick = frame.tick;
            var head = actor.bodyChunks[1].pos + Vector2.up * frame.physics.bodyLength;
            if (!KnownOpen(room, room.GetTilePosition(head), seen, view))
            { End("blocked", "ordinary_jump_requires_standing", frame.tick); return new Command(); }
            float span = frame.physics.bodyLength + frame.physics.headRadius + frame.physics.rearRadius;
            if (frame.tick - standingTick > span * 2f / frame.physics.runSpeed + SettleFrames)
            { End("blocked", "native_standing_unconfirmed", frame.tick); return new Command(); }
            receipt.phase = "standing_for_jump";
            int x = frame.grounded && SlopeLanding(actor, room, from, TakeoffTolerance(frame.physics)) &&
                AtTakeoff(actor, frame, room, from, "floor") ? 0 :
                Steer(actor, room.MiddleOfTile(from).x, false, TakeoffTolerance(frame.physics));
            var offset = Vector2.right * x * frame.physics.runSpeed;
            var nextRear = room.GetTilePosition(actor.bodyChunks[1].pos + offset);
            var foot = nextRear + new IntVector2(0, -1);
            bool supported = KnownTile(room, foot, seen, view) && NativeMovement.Floor(room, foot) ||
                KnownTile(room, nextRear, seen, view) && NativeMovement.FloorSlope(room, nextRear);
            if (!supported ||
                !KnownOpen(room, room.GetTilePosition(actor.mainBodyChunk.pos + offset), seen, view) ||
                !KnownOpen(room, nextRear, seen, view)) x = 0;
            return new Command { x = x, y = 1 };
        }

        private int InwardX(PrimitiveStep step, int fallback)
        {
            if (step.inward != null && step.inward.Length == 2) return step.inward[0];
            if (receipt.stepIndex + 1 < plan.steps.Length)
            {
                var next = plan.steps[receipt.stepIndex + 1];
                if (next.kind == "EnterPipe" && next.inward != null) return next.inward[0];
                if (ValidStep(next) && next.kind == "CrawlCorridor") return Math.Sign(next.landingTile[0] - next.takeoffTile[0]);
            }
            return fallback;
        }
        private bool CorridorLanding(Player actor, Observation frame, Room room, PrimitiveStep step)
        {
            if (!NarrowLanding(step) || !CorridorPose(frame)) return false;
            var at = room.GetTilePosition(actor.mainBodyChunk.pos);
            var tile = new IntVector2(step.landingTile[0], step.landingTile[1]);
            if (at != tile || !BodyNear(actor, frame, room, tile, step.toSupport, LandingTolerance(frame.physics))) return false;
            var delta = actor.mainBodyChunk.pos - actor.bodyChunks[1].pos;
            var axis = CaptureAxis(step);
            // Capture is led by the head; the connected rear must follow behind,
            // not already occupy the far side of a supposedly inward transfer.
            return Vector2.Dot(delta, axis) >= -actor.bodyChunks[1].rad;
        }
    }
}
