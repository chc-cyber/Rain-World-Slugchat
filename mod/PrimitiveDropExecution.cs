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
            if (step.launchMode=="wall_return")
                return ReturnToWall(actor,frame,room,seen,view,step,from,to);
            if (step.launchMode=="passage_drop")
                return PassageMove(actor,frame,room,seen,view,step,from,to,direction);
            if (step.launchMode == "edge_drop")
                return WalkOffLedge(actor, frame, room, seen, view, step, from, to);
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
                // Another body can arrest the fall while steering already
                // considers X centered. Keep the confirmed outward axis only
                // while the rear is still on the lip and the next cell is open.
                if (OwnedEgress && outward != 0 && frame.peers != null && frame.tick - launchTick >= 4 &&
                    (frame.bodyMode == "Crawl" || frame.bodyMode == "Default") && frame.footContactY < 0 && frame.headContactY == 0 &&
                    Math.Abs(frame.vy) < 1f && Math.Abs(frame.footVy) < 1f &&
                    room.GetTilePosition(actor.bodyChunks[1].pos).y == from.y &&
                    Math.Abs(actor.bodyChunks[1].pos.x - room.MiddleOfTile(from).x) <= 10f + frame.physics.rearRadius &&
                    ObservedGroundContact(actor, room, seen, view) &&
                    room.GetTilePosition(actor.mainBodyChunk.pos) == new IntVector2(to.x, from.y) &&
                    KnownFloor(room, to, seen, view) && ClearDropSide(room, to, outward, seen, view))
                {
                    foreach (var peer in frame.peers)
                        if (peer != null && peer.visible && peer.slot != frame.slot &&
                            (OccupiesLanding(peer.x, peer.y, landing) || OccupiesLanding(peer.footX, peer.footY, landing)))
                        {
                            receipt.phase = "clearing_occupied_lip";
                            dropX = outward;
                            break;
                        }
                }
            }
            return new Command { x = dropX, y = frame.bodyMode == "CorridorClimb" && step.inward != null ? step.inward[1] : 0 };
        }

        private static bool OccupiesLanding(float? x, float? y, Vector2 landing)
        {
            return x.HasValue && y.HasValue && (new Vector2(x.Value, y.Value) - landing).sqrMagnitude <= 24f * 24f;
        }

        private bool ClearDropSide(Room room, IntVector2 to, int direction, HashSet<IntVector2> seen, Rect view)
        {
            var side = to + new IntVector2(direction, 0);
            var above = side + new IntVector2(0, 1);
            var below = side + new IntVector2(0, -1);
            if (!KnownOpen(room, side, seen, view) || !KnownOpen(room, above, seen, view) ||
                !ObserveTile(room, side, seen, view) || !ObserveTile(room, above, seen, view) ||
                room.GetTile(side).Terrain != Room.Tile.TerrainType.Air || room.GetTile(above).Terrain != Room.Tile.TerrainType.Air ||
                !ObserveTile(room, below, seen, view)) return false;
            // Do not push past a peer into an unobserved shaft.
            return KnownFloor(room, side, seen, view) ||
                room.GetTile(below).Terrain != Room.Tile.TerrainType.ShortcutEntrance &&
                KnownFloor(room, below, seen, view) && ObserveTile(room, below + new IntVector2(0, -1), seen, view);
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
