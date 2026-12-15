using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal sealed partial class PrimitiveExecutor
    {
        private Command ExecuteDrop(Player actor, Observation frame, Room room, HashSet<IntVector2> seen, Rect view,
            PrimitiveStep step, IntVector2 from, IntVector2 to, Vector2 landing, int direction, bool dropLanded)
        {
            if (step.launchMode == "platform_drop")
                return DropThroughPlatform(actor, frame, room, seen, view, step, from, to);
            if (!detached)
            {
                if (BeamPose(frame) && !AtTakeoff(actor, frame, room, from, step.fromSupport))
                {
                    receipt.phase = "aligning_detach";
                    var anchor = BodyAnchor(actor, frame, step.fromSupport);
                    var velocity = BodyVelocity(actor);
                    return new Command { x = step.fromSupport == "horizontalBeam" ?
                            SteerAxis(anchor.x, velocity.x, room.MiddleOfTile(from).x, frame.physics) : 0,
                        y = step.fromSupport == "horizontalBeam" ? 0 : SteerAxis(anchor.y, velocity.y, room.MiddleOfTile(from).y, frame.physics) };
                }
                receipt.phase = "detaching";
                if (BeamPose(frame))
                {
                    if (frame.jumpStun != 0) return new Command();
                    // Player.Jump: ClimbOnBeam branches on x; horizontal poles drop on down+jump.
                    // Pulse the edge, allowing a retry if native input did not detach on the first tick.
                    bool pulse = (held++ & 1) == 0;
                    return step.fromSupport == "horizontalBeam" ? new Command { y = -1, jump = pulse } :
                        new Command { x = direction, y = direction == 0 ? -1 : 0, jump = pulse };
                }
                detached = launched = true; launchTick = frame.tick;
            }
            // A leading contact can cross into the neighboring cell a few
            // ticks before the rear settles on the planned floor.
            if (dropLanded && room.GetTilePosition(actor.mainBodyChunk.pos) != to &&
                room.GetTilePosition(actor.bodyChunks[1].pos) != to)
            {
                Replan("native_support_changed", actor, frame, room, seen, view, frame.physics);
                return new Command();
            }
            if (TrySettle(actor, frame, room, seen, view, step, true, dropLanded)) return Continue(actor, frame, room, seen, view, step);
            if (dropLanded)
            {
                // Brake on the observed support so native BodyStill can be confirmed.
                if (returnedTick < 0) returnedTick = frame.tick;
                receipt.phase = "settling_drop";
                if (frame.tick - returnedTick > 18)
                    Replan("drop_landing_unsettled", actor, frame, room, seen, view, frame.physics);
                return new Command();
            }
            returnedTick = -1;
            receipt.phase = "falling";
            int dropX = Steer(actor, landing.x, true);
            if (NarrowSource(step))
            {
                int outward = step.inward == null ? direction : step.inward[0];
                // Native contact owns tail contraction. Keep the planned
                // outward input until both chunks leave the source lip.
                if (CorridorPose(frame) && !Supported(actor, frame, room, to, "floor")) dropX = outward;
                if (dropX * outward < 0) dropX = 0;
            }
            return new Command { x = dropX, y = frame.bodyMode == "CorridorClimb" && step.inward != null ? step.inward[1] : 0 };
        }

        private bool OnDropFloor(Player actor, Observation frame, Room room, HashSet<IntVector2> seen, Rect view,
            PrimitiveStep step, IntVector2 to)
        {
            if (!detached || step.kind != "DropFromBeam" || step.toSupport != "floor" ||
                frame.bodyMode != "Crawl" || !frame.grounded) return false;
            var anchor = room.GetTilePosition(FloorAnchor(actor, room));
            return anchor.y == to.y && Math.Abs(anchor.x - to.x) <= 1 &&
                room.GetTilePosition(actor.mainBodyChunk.pos).y == to.y && room.GetTilePosition(actor.bodyChunks[1].pos).y == to.y &&
                room.GetTile(anchor).Terrain != Room.Tile.TerrainType.ShortcutEntrance &&
                KnownFloor(room, anchor, seen, view) && Supported(actor,frame,room,anchor,"floor");
        }
    }
}
