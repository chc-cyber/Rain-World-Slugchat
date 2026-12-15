using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal static class GateNavigation
    {
        // RegionGate.DetectZone IL_0037/0070 uses this native eight-tile airlock width.
        // Height and path feasibility always come from the observed primitive graph.
        internal static int Zone(int width, int x)
        { int center = width / 2; return x < center - 8 ? 0 : x < center ? 1 : x < center + 8 ? 2 : 3; }

        internal static void Plan(Observation frame, Room room, HashSet<IntVector2> seen, Rect view,
            GateState gate, bool throughRight)
        {
            gate.targetTile = null;
            if (gate.loadingWorld)
            {
                gate.primitivePlan = new PrimitivePlan { status = "waiting", reason = "gate_world_loading", physics = frame.physics, steps = new PrimitiveStep[0] };
                return;
            }
            bool crossing = gate.phase == "MiddleOpen" || gate.phase == "ClosingMiddle" || gate.phase == "OpeningSide" || gate.phase == "Closed";
            int targetZone = crossing ? (throughRight ? 3 : 0) : (gate.zone < 2 ? 1 : 2);
            int center = room.TileWidth / 2;
            int anchor = targetZone == 0 ? center - 12 : targetZone == 1 ? center - 4 : targetZone == 2 ? center + 4 : center + 12;
            int row = room.GetTilePosition(new Vector2(frame.footX, frame.footY)).y;
            int margin = frame.physics == null ? 1 : Math.Max(1, Mathf.CeilToInt(Math.Max(frame.physics.headRadius, frame.physics.rearRadius) / 20f));
            var target = new NavigationTarget { kind = "point", room = frame.room, x = Math.Max(0, Math.Min(room.TileWidth - 1, anchor)), y = row };
            gate.primitivePlan = PrimitivePlanner.Plan(frame, room, seen, view, target, false, null, null,
                p => Zone(room.TileWidth, p.x - margin) == targetZone && Zone(room.TileWidth, p.x + margin) == targetZone);
            var plan = gate.primitivePlan;
            if (plan.status == "complete")
                gate.targetTile = plan.steps.Length == 0 ? new[] { room.GetTilePosition(new Vector2(frame.footX, frame.footY)).x, row } :
                    plan.steps[plan.steps.Length - 1].landingTile;
        }
    }

    public sealed partial class Plugin
    {
        private void ReadGateNavigation(Player actor, GateState gate)
        {
            if (actor == null || actor.room == null || actor.bodyChunks == null || actor.bodyChunks.Length < 2) return;
            var head = actor.mainBodyChunk; var foot = actor.bodyChunks[1];
            var frame = new Observation
            {
                status = "ready",
                room = actor.room.abstractRoom.name,
                viewRoom = actor.room.abstractRoom.name,
                x = head.pos.x,
                y = head.pos.y,
                footX = foot.pos.x,
                footY = foot.pos.y,
                vx = head.vel.x,
                vy = head.vel.y,
                footVx = foot.vel.x,
                footVy = foot.vel.y,
                grounded = head.ContactPoint.y < 0 || foot.ContactPoint.y < 0,
                groundedBoth = head.ContactPoint.y < 0 && foot.ContactPoint.y < 0,
                bodyMode = actor.bodyMode.value,
                animation = actor.animation.value,
                physics = PhysicsProfile.Capture(actor),
                tick = tick,
                standing = actor.standing
            };
            GateNavigation.Plan(frame, actor.room, known, RoleView(actor).Bounds, gate, actor.room.regionGate.letThroughDir);
        }
    }
}
