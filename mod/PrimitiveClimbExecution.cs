using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal sealed partial class PrimitiveExecutor
    {
        private Command ExecuteClimbBeam(Player actor, Observation frame, Room room, HashSet<IntVector2> seen, Rect view,
            PrimitiveStep step, IntVector2 from, IntVector2 to, Vector2 landing, int direction, Vector2 transfer)
        {
            if (EnteringBeamCorridor(actor, frame, room, step, to))
            {
                if (frame.tick - stepTick > 80)
                {
                    Replan("beam_corridor_transfer_stalled", actor, frame, room, seen, view, frame.physics);
                    return new Command();
                }
                return ExecuteCorridor(actor, frame, room, seen, view, step, from, to, landing, direction, transfer);
            }
            if (BeamPose(frame)) beamLostTick = -1;
            if (frame.animation == "GetUpOnBeam" || frame.animation == "GetUpToBeamTip")
            {
                climbMotionTick = -1;
                progressTick = frame.tick;
                if (standingTick < 0) standingTick = frame.tick;
                receipt.phase = "waiting_beam_ready";
                if (frame.tick - standingTick > 80)
                    Replan("climb_beam_transition_timeout", actor, frame, room, seen, view, frame.physics);
                return new Command();
            }
            standingTick = -1;
            if (TrySettle(actor, frame, room, seen, view, step, false)) return Continue(actor, frame, room, seen, view, step);
            bool horizontal = step.fromSupport == "horizontalBeam" || step.toSupport == "horizontalBeam";
            var platform = to + new IntVector2(0, -1);
            bool oneWayLanding = !horizontal && step.toSupport == "floor" &&
                KnownTile(room, platform, seen, view) && room.GetTile(platform).Terrain == Room.Tile.TerrainType.Floor;
            if (oneWayLanding && platformReleaseTick >= 0)
            {
                receipt.phase = "waiting_for_floor_contact";
                if (frame.tick - platformReleaseTick >= 12)
                    Replan("platform_landing_timeout", actor, frame, room, seen, view, frame.physics);
                return new Command();
            }
            if (ClimbingIntoMouth(actor, frame, room, step, to, seen, view))
            {
                if (frame.tick - stepTick > 80)
                {
                    Replan("beam_corridor_transfer_stalled", actor, frame, room, seen, view, frame.physics);
                    return new Command();
                }
                receipt.phase = "ledge_capture";
                return new Command { x = direction };
            }
            if (!BeamPose(frame))
            {
                if (beamLostTick < 0) beamLostTick = frame.tick;
                climbMotionTick = -1;
                progressTick = frame.tick;
                receipt.phase = oneWayLanding ? "waiting_for_floor_contact" : "waiting_for_beam_contact";
                if (frame.tick - beamLostTick >= (oneWayLanding ? 12 : 3))
                {
                    failureDetail = oneWayLanding ? "beam_platform_contact_timeout" : "beam_contact_timeout";
                    End("blocked", "native_support_lost", frame.tick);
                }
                return new Command();
            }
            var head = actor.mainBodyChunk.pos;
            var rear = actor.bodyChunks[1].pos;
            if (climbMotionTick < 0 || (head - climbHead).sqrMagnitude >= 4f || (rear - climbRear).sqrMagnitude >= 4f)
            {
                climbMotionTick = frame.tick;
                climbHead = head; climbRear = rear;
            }
            long stillTicks = frame.tick - climbMotionTick;
            if (stillTicks >= SettleFrames && receipt.inputTick > 0 && NativeMovement.OnVerticalBeam(frame) &&
                from.x == to.x && to.y > from.y && (step.toSupport == "beam" || step.toSupport == "verticalBeam") &&
                room.GetTilePosition(head) == to && Math.Abs(head.y - landing.y) <= 2f && room.GetTile(to).verticalBeam)
            {
                var above = to + new IntVector2(0, 1);
                if (KnownTile(room, above, seen, view) && !room.GetTile(above).verticalBeam)
                { Advance(frame.tick); return Continue(actor, frame, room, seen, view, step); }
            }
            if (stillTicks >= 18 || TravelExpired(actor, frame, room, step))
            {
                Replan("climb_beam_stalled", actor, frame, room, seen, view, frame.physics);
                return new Command();
            }
            // On a pole, opposite input starts a new climb. Release in
            // the same envelope TrySettle uses, without claiming rest.
            if (receipt.stepIndex + 1 == plan.steps.Length && frame.animation == "ClimbOnBeam" &&
                (step.toSupport == "beam" || step.toSupport == "verticalBeam") &&
                BodyNear(actor, frame, room, to, step.toSupport, LandingTolerance(frame.physics)) &&
                OnTargetPole(actor, room, seen, view, to))
            {
                receipt.phase = "settling";
                return new Command();
            }
            receipt.phase = "climbing";
            var beamAnchor = BodyAnchor(actor, frame, step.toSupport);
            bool contactPending = step.toSupport == "floor" && !FloorContact(room, actor.bodyChunks[1]);
            if (oneWayLanding && contactPending)
            {
                if (rear.y < landing.y) return new Command { y = 1 };
                if (frame.jumpStun != 0) return new Command();
                platformReleaseTick = frame.tick;
                receipt.phase = "detaching";
                return new Command { y = -1, jump = true };
            }
            return new Command { x = transfer.x != 0f ? Math.Sign(transfer.x) : horizontal ? SteerAxis(beamAnchor.x, BodyVelocity(actor).x, landing.x, frame.physics) : 0,
                y = transfer.y != 0f ? Math.Sign(transfer.y) : frame.animation == "HangUnderVerticalBeam" ? 1 : horizontal ? 0 : contactPending ?
                    actor.bodyChunks[1].pos.y >= landing.y ? -1 : 1 :
                    Continuous(step) ? Math.Sign(to.y - from.y) : SteerAxis(beamAnchor.y, BodyVelocity(actor).y, landing.y, frame.physics) };
        }
    }
}
