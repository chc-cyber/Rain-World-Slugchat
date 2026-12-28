using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal sealed partial class PrimitiveExecutor
    {
        private Command ExecuteCorridor(Player actor, Observation frame, Room room, HashSet<IntVector2> seen, Rect view,
            PrimitiveStep step, IntVector2 from, IntVector2 to, Vector2 landing, int direction, Vector2 transfer)
        {
            if(step.launchMode==ShaftTurn.Mode)
                return TurnInShaft(actor,frame,room,seen,view,step,from,to,direction);
            // At a closed shaft bottom the leading chunk contacts the floor
            // while the rear is still in the shaft. Waiting for both to be
            // level would keep pressing down forever.
            if (from.x == to.x && from.y > to.y && frame.bodyMode == "CorridorClimb" &&
                step.toSupport == "floor" && HasStepInput(frame.tick) && receipt.stepIndex + 1 < plan.steps.Length &&
                room.GetTilePosition(actor.mainBodyChunk.pos) == to && actor.mainBodyChunk.ContactPoint.y < 0 &&
                room.GetTilePosition(actor.bodyChunks[1].pos) == to + new IntVector2(0,1) &&
                KnownFloor(room,to,seen,view))
            {
                var next = plan.steps[receipt.stepIndex + 1];
                if (ValidStep(next) && next.kind == "CrawlCorridor" && next.toSupport == "corridor" &&
                    next.takeoffTile[0] == to.x && next.takeoffTile[1] == to.y && next.landingTile[1] == to.y &&
                    Math.Abs(next.landingTile[0] - to.x) == 1 &&
                    SurfaceFailure(actor,frame,room,seen,view,next) == null)
                {
                    Advance(frame.tick);
                    return Continue(actor,frame,room,seen,view,step);
                }
            }
            if (DownToPole(step) && !CorridorPose(frame))
            {
                var grip = CaptureCorridorPole(actor, frame, room, seen, view, step, to);
                if (grip != null) return grip;
            }
            bool pullingOut = ShaftExitPending(actor, frame, room, step);
            if (!pullingOut && TrySettle(actor, frame, room, seen, view, step, false)) return Continue(actor, frame, room, seen, view, step);
            if (!CorridorPose(frame) && !BeamPose(frame) && !frame.grounded && !pullingOut)
            {
                if (WaitForFloorContact(actor, frame, room, seen, view, step)) return new Command();
                // Keep the matched passage through the short mode change from
                // tunnel crawl to native floor contact. SurfaceFailure still
                // validates this edge on each neutral frame.
                bool egress = pipeContinuation && arrivalScopeAdopted && receipt.arrival != null &&
                    receipt.arrival.action == receipt.id && receipt.stepIndex + 1 == plan.steps.Length;
                // A room-local crawl can also leave CorridorClimb just before
                // both chunks settle. Require the rear at the planned floor
                // and the head on its continuous extension, never over a gap.
                var head = room.GetTilePosition(actor.mainBodyChunk.pos);
                // A wall above a low opening can catch the head while the
                // rear is already inside. Never count the side contact as floor.
                if (!pipeContinuation && HasStepInput(frame.tick) && frame.bodyMode == "WallClimb" &&
                    step.fromSupport == "floor" && step.toSupport == "corridor" &&
                    to == from + new IntVector2(direction, 0) && direction != 0 &&
                    head == from + new IntVector2(0, 1) && actor.mainBodyChunk.ContactPoint.x == direction &&
                    room.GetTilePosition(actor.bodyChunks[1].pos) == to &&
                    KnownOpen(room, to, seen, view) && KnownFloor(room, to, seen, view) &&
                    KnownTile(room, to + new IntVector2(0, 1), seen, view) && room.GetTile(to.x, to.y + 1).Solid)
                {
                    if (WaitForPipeContact(frame.tick))
                    {
                        receipt.phase = "waiting_for_corridor_entry_contact";
                        return new Command();
                    }
                    failureDetail = "corridor_entry_contact_timeout";
                    End("blocked", "native_support_lost", frame.tick);
                    return new Command();
                }
                // Both chunks may leave the tunnel in one tile before the
                // native floor contacts arrive. Do not manufacture grounding.
                if (step.fromSupport == "corridor" && step.toSupport == "floor" &&
                    from.y == to.y && direction != 0 && HasStepInput(frame.tick) &&
                    head == to && room.GetTilePosition(actor.bodyChunks[1].pos) == to &&
                    KnownFloor(room,to,seen,view) && KnownOpen(room,to,seen,view) &&
                    WaitForPipeContact(frame.tick))
                {
                    receipt.phase = "waiting_for_corridor_floor";
                    return new Command();
                }
                bool crossing = !pipeContinuation && receipt.inputTick > 0 &&
                    step.kind == "CrawlCorridor" && from.y == to.y && direction != 0 &&
                    room.GetTilePosition(actor.bodyChunks[1].pos) == to &&
                    head == to + new IntVector2(direction, 0) &&
                    NativeMovement.ContinuousFloor(room, to, head, p => KnownTile(room, p, seen, view));
                // During horizontal egress onto a descending ramp the head
                // may leave corridor mode before either chunk contacts ground.
                if (step.fromSupport == "corridor" && step.toSupport == "floor" && direction != 0 &&
                    from.y == to.y && HasStepInput(frame.tick) && head == to &&
                    room.GetTilePosition(actor.bodyChunks[1].pos) == from &&
                    KnownFloor(room,from,seen,view) && KnownFloor(room,to,seen,view) &&
                    NativeMovement.FloorSlope(room,to + new IntVector2(0,-1)) &&
                    WaitForPipeContact(frame.tick))
                {
                    receipt.phase = "waiting_for_ramp_contact";
                    return new Command();
                }
                if ((egress || crossing) && step.fromSupport == "corridor" && step.toSupport == "floor" &&
                    KnownFloor(room, to, seen, view) &&
                    BodyNear(actor, frame, room, to, "floor", ApproachTolerance(frame.physics)))
                {
                    if (WaitForPipeContact(frame.tick)) return new Command();
                    failureDetail = egress ? "pipe_egress_contact_timeout" : "corridor_floor_contact_timeout";
                }
                else failureDetail = "corridor_no_native_contact";
                End("blocked", "native_support_lost", frame.tick); return new Command();
            }
            // At a T-junction CorridorClimb can persist even though the
            // graph models the junction as a floor. Follow the validated
            // outgoing axis instead of braking to rest inside the tunnel.
            if (frame.bodyMode == "CorridorClimb" && HasStepInput(frame.tick) &&
                step.fromSupport == "corridor" && step.toSupport == "floor" &&
                from.y == to.y && direction != 0 && receipt.stepIndex + 1 < plan.steps.Length &&
                KnownFloor(room,to,seen,view) && KnownOpen(room,to,seen,view))
            {
                var next = plan.steps[receipt.stepIndex + 1];
                var rear = room.GetTilePosition(actor.bodyChunks[1].pos);
                var front = room.GetTilePosition(actor.mainBodyChunk.pos);
                var ahead = to + new IntVector2(direction,0);
                if (ValidStep(next) && next.takeoffTile[0] == to.x && next.takeoffTile[1] == to.y &&
                    rear == to && (front == to || front == ahead) &&
                    KnownOpen(room,front,seen,view) && SurfaceFailure(actor,frame,room,seen,view,next) == null)
                {
                    // A vertical opening above a continuous tunnel makes
                    // one graph cell a floor. The body can stay in crawl
                    // mode across it and must not wait for floor contact.
                    if (next.kind == "CrawlCorridor" && next.toSupport == "corridor" &&
                        next.landingTile[0] == ahead.x && next.landingTile[1] == ahead.y &&
                        front == ahead && KnownFloor(room,ahead,seen,view) &&
                        CorridorContact(room,ahead) && Continuous(step))
                    {
                        Advance(frame.tick);
                        return Continue(actor,frame,room,seen,view,step);
                    }
                    if (next.kind == "CrawlCorridor" && next.toSupport == "corridor" &&
                        next.landingTile[0] == to.x && next.landingTile[1] == to.y+1 &&
                        KnownOpen(room,to + new IntVector2(0,1),seen,view))
                    {
                        receipt.phase = "turning_up_corridor";
                        return new Command { x = front == ahead ? -direction : 0, y = 1 };
                    }
                    // MergeRuns can combine several level walk cells. Only
                    // clear the throat into the immediately adjacent cell.
                    if (next.kind == "Walk" && next.fromSupport == "floor" && next.toSupport == "floor" &&
                        String.IsNullOrEmpty(next.launchMode) && (next.landingTile[0] - to.x) * direction > 0 &&
                        next.landingTile[1] == ahead.y && front == to && KnownOpen(room,ahead,seen,view) &&
                        NativeMovement.ContinuousFloor(room,to,ahead,p => ObserveTile(room,p,seen,view)))
                    {
                        receipt.phase = "clearing_corridor";
                        return new Command { x = direction };
                    }
                }
            }
            if (frame.bodyMode == "CorridorClimb" && HasStepInput(frame.tick) &&
                step.fromSupport == "corridor" && step.toSupport == "floor" &&
                from.y == to.y && direction != 0 && Steer(actor, landing.x, false) == 0 &&
                KnownFloor(room, to, seen, view) && KnownOpen(room, to, seen, view))
            {
                var rear = room.GetTilePosition(actor.bodyChunks[1].pos);
                var front = room.GetTilePosition(actor.mainBodyChunk.pos);
                var ahead = to + new IntVector2(direction, 0);
                if (rear == from && front == to && !CorridorContact(room, to) &&
                    KnownOpen(room, ahead, seen, view) && KnownFloor(room, ahead, seen, view) &&
                    NativeMovement.ContinuousFloor(room, to, ahead, p => ObserveTile(room, p, seen, view)))
                {
                    receipt.phase = "clearing_corridor";
                    return new Command { x = direction };
                }
            }
            // A braking reversal in a one-tile throat ejects the
            // leading chunk. Release input inside the landing envelope
            // and let TrySettle confirm native stillness on later ticks.
            if (receipt.stepIndex + 1 == plan.steps.Length &&
                EnteringBeamCorridor(actor, frame, room, step, to) &&
                BodyNear(actor, frame, room, to, "corridor", LandingTolerance(frame.physics)))
            {
                receipt.phase = "settling";
                return new Command();
            }
            receipt.phase = pullingOut ? "clearing_shaft" : "crawling";
            bool flowing = Continuous(step);
            return new Command { x = transfer.x != 0f ? Math.Sign(transfer.x) : direction == 0 ? 0 : flowing ? direction : Steer(actor, landing.x, false),
                y = transfer.y != 0f ? Math.Sign(transfer.y) : pullingOut ? 1 : to.y == from.y ? 0 : flowing ? Math.Sign(to.y - from.y) :
                    SteerAxis(BodyAnchor(actor, frame, step.toSupport).y, BodyVelocity(actor).y, landing.y, frame.physics) };
        }

        private Command CaptureCorridorPole(Player actor, Observation frame, Room room, HashSet<IntVector2> seen,
            Rect view, PrimitiveStep step, IntVector2 to)
        {
            if (!room.GetTile(to).verticalBeam)
            { End("blocked", "landing_support_changed", frame.tick); return new Command(); }
            var head = actor.mainBodyChunk.pos;
            var rear = actor.bodyChunks[1].pos;
            var center = room.MiddleOfTile(to);
            bool connected = OnTargetPole(actor, room, seen, view, to);
            bool attached = NativeMovement.OnVerticalBeam(frame) && connected;
            if (attached && BodyNear(actor, frame, room, to, step.toSupport, LandingTolerance(frame.physics)))
                return null; // Only the normal transfer/settle checks can finish this edge.
            if (corridorGrabTick < 0) corridorGrabTick = frame.tick;
            if (frame.tick - corridorGrabTick >= 12 || !attached && (BeamPose(frame) || frame.grounded))
            {
                Replan("corridor_beam_capture_missed", actor, frame, room, seen, view, frame.physics, step);
                return new Command();
            }
            if (attached)
            {
                receipt.phase = "aligning_corridor_grip";
                return new Command { y = SteerAxis((head.y + rear.y) * .5f, BodyVelocity(actor).y, center.y, frame.physics) };
            }
            // Do not press up inside the shaft or reach for a disconnected pole.
            if (!connected || Math.Abs(head.y - center.y) > ApproachTolerance(frame.physics))
            { receipt.phase = "waiting_for_corridor_support"; return new Command(); }
            if (frame.noGrabCounter > 0 || frame.timeSinceInCorridorMode < 20 &&
                rear.y > head.y && room.GetTilePosition(rear).x == to.x)
            { receipt.phase = "waiting_for_native_grip"; return new Command(); }
            receipt.phase = "capturing_corridor_beam";
            return new Command { y = 1 };
        }
    }
}
