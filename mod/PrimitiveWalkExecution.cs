using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal sealed partial class PrimitiveExecutor
    {
        private Command ExecuteWalk(Player actor, Observation frame, Room room, HashSet<IntVector2> seen, Rect view,
            PrimitiveStep step, IntVector2 from, IntVector2 to, Vector2 landing, bool capture)
        {
            if (TrySettle(actor, frame, room, seen, view, step, false)) return Continue(actor, frame, room, seen, view, step);
            if (!frame.grounded && !BeamPose(frame) && !capture)
                return WalkWithoutContact(actor, frame, room, seen, view, from, to, landing.x);
            receipt.phase = "walking";
            return new Command { x = capture && !frame.grounded ? CaptureDirection(step) : Steer(actor, landing.x, false) };
        }

        private Command WalkWithoutContact(Player actor, Observation frame, Room room, HashSet<IntVector2> seen,
            Rect view, IntVector2 from, IntVector2 to, float targetX)
        {
            long elapsed = floorContactTick < 0 ? -1 : frame.tick - floorContactTick;
            var rear = actor.bodyChunks[1];
            var at = room.GetTilePosition(rear.pos);
            bool onRoute = at.x >= Math.Min(from.x, to.x) && at.x <= Math.Max(from.x, to.x);
            float plane;
            bool targetFloor = NativeMovement.TryFloorBoundary(room, to,
                Mathf.Clamp(rear.pos.x, to.x * 20f, (to.x + 1) * 20f), p => KnownTile(room, p, seen, view), out plane);
            string detail;
            if (walkLandingDeadline >= 0) detail = "no_observed_floor_below";
            else if (Deviated(actor, frame.tick)) detail = "unexpected_body_motion";
            else if (to.y < from.y)
            {
                if (!targetFloor) detail = "no_observed_landing_floor";
                else if (!onRoute) detail = "outside_descent_span";
                else if (elapsed < 0 && frame.canJump > 0)
                {
                    // A newly signed walk can start inside the native coyote interval.
                    receipt.phase = "descending_walk";
                    return new Command { x = Steer(actor, targetX, true) };
                }
                else if (elapsed < 0) detail = "no_prior_floor_contact";
                else
                {
                    // Measure from the last supported height so the deadline does not shrink mid-fall.
                    float height = Mathf.Max(0f, floorContactRearY - plane);
                    int fallTicks = WalkFallTicks(height, frame.physics);
                    if (elapsed <= fallTicks)
                    {
                        receipt.phase = "descending_walk";
                        return new Command { x = Steer(actor, targetX, true) };
                    }
                    detail = "descent_window_expired";
                }
            }
            else if (frame.canJump > 0 || elapsed >= 0 && elapsed <= 2)
            {
                var ahead = at + new IntVector2(Math.Sign(to.x - from.x), 0);
                if (KnownFloor(room, at, seen, view) || KnownFloor(room, room.GetTilePosition(actor.mainBodyChunk.pos), seen, view) ||
                    onRoute && at.x != to.x && KnownFloor(room, ahead, seen, view))
                {
                    receipt.phase = "waiting_for_floor_contact";
                    return new Command();
                }
                detail = "no_observed_nearby_floor";
            }
            else detail = elapsed < 0 ? "no_prior_floor_contact" : "floor_contact_window_expired";
            if (targetFloor && detail != "descent_window_expired")
            {
                foreach (var chunk in actor.bodyChunks)
                {
                    float landingPlane;
                    if (!ObservedFloorBelow(room, seen, view, chunk.pos, out landingPlane)) continue;
                    float gravity = Mathf.Max(.1f, frame.physics.effectiveGravity);
                    float heightAboveFloor = Mathf.Max(0f, chunk.pos.y - landingPlane);
                    float remaining = (chunk.vel.y + Mathf.Sqrt(chunk.vel.y * chunk.vel.y + 2f * gravity * heightAboveFloor)) / gravity;
                    if (remaining > 40f)
                    {
                        detail = "landing_outside_fall_window";
                        continue;
                    }
                    if (walkLandingDeadline < 0)
                    {
                        long start = floorContactTick >= 0 ? floorContactTick : frame.tick;
                        int remainingTicks = Mathf.Clamp(Mathf.CeilToInt(remaining) + 4, 12, 40);
                        walkLandingDeadline = Math.Min(start + 40, frame.tick + remainingTicks);
                    }
                    if (frame.tick <= walkLandingDeadline)
                    {
                        receipt.phase = "waiting_for_walk_landing";
                        return new Command();
                    }
                    detail = "walk_landing_window_expired";
                    break;
                }
            }
            receipt.ticksWithoutFloor = elapsed < 0 ? (long?)null : elapsed;
            receipt.walkSupportDetail = detail;
            End("blocked", "walk_support_lost", frame.tick);
            return new Command();
        }

        private static int WalkFallTicks(float height, PhysicsProfile physics)
        {
            return Mathf.Clamp(Mathf.CeilToInt(Mathf.Sqrt(2f * Mathf.Max(0f, height) /
                Mathf.Max(.1f, physics.effectiveGravity))) + 4, 12, 40);
        }

        private static bool ObservedFloorBelow(Room room, HashSet<IntVector2> seen, Rect view, Vector2 position, out float plane)
        {
            var tile = room.GetTilePosition(position);
            while (KnownOpen(room, tile, seen, view))
            {
                if (NativeMovement.TryFloorBoundary(room, tile, position.x, p => KnownTile(room, p, seen, view), out plane))
                    return true;
                if (room.GetTile(tile).Terrain != Room.Tile.TerrainType.Air) break;
                tile.y--;
            }
            plane = 0f;
            return false;
        }
    }
}
