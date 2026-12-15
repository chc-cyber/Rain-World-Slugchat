using System;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal static partial class PrimitivePlanner
    {
        private static bool ClearRefugePath(Session session, PrimitiveNode node)
        {
            var grid = session.grid;
            while (!node.Equals(session.start))
            {
                var parent = session.parents[node];
                if (!RouteHazards.ClearEscapeEdge(session.latest.routeThreats, grid.room, parent.tile,
                    node.tile, grid.VisualContact, true)) return false;
                node = parent;
            }
            return true;
        }

        // A local advantage, never a claim that a predator cannot reach the room.
        internal static float RefugeBonus(Observation frame, PrimitiveGrid grid, PrimitiveNode node, Vector2 point, bool roomInView)
        {
            bool pole = node.support == "beam" || node.support == "horizontalBeam";
            if ((!pole && node.support != "corridor") || frame.routeThreats == null ||
                frame.routeThreats.Count == 0 || !grid.Open(node.tile)) return 0f;

            if (pole)
            {
                // A platform beside the pole gives a ground pursuer a foothold.
                for (int dx = -1; dx <= 1; dx++)
                    for (int dy = 0; dy <= 2; dy++)
                    {
                        var p = node.tile + new IntVector2(dx, -dy);
                        if (!grid.Known(p) || !grid.Known(p + new IntVector2(0, -1)) ||
                            grid.Open(p) && grid.Floor(p)) return 0f;
                    }
            }

            float bonus = 100f;
            foreach (var threat in frame.routeThreats)
            {
                var t = threat.template;
                if (t == null || t.pathingPreferencesTiles == null ||
                    t.pathingPreferencesTiles.Length <= (int)AItile.Accessibility.Air) return 0f;
                bool aerial = t.canFly || t.AccessibilityResistance(AItile.Accessibility.Air).Allowed;
                if (pole)
                {
                    if (aerial || t.AccessibilityResistance(AItile.Accessibility.Climb).Allowed ||
                        t.AccessibilityResistance(AItile.Accessibility.Wall).Allowed ||
                        t.AccessibilityResistance(AItile.Accessibility.Ceiling).Allowed) return 0f;
                    bonus = Math.Min(bonus, Mathf.Clamp((point.y - threat.position.y - 60f) * 1.5f, 0f, 100f));
                    continue;
                }

                // Require actual paired walls and a solid between this pursuer and the cat.
                // Unknown cells and an unobstructed line down the passage give no credit.
                if (!Shielded(grid, node.tile, threat.position)) return 0f;
                bool restricted = !t.AccessibilityResistance(AItile.Accessibility.Corridor).Allowed;
                // Native clearance callbacks may inspect neighbours beyond the camera.
                if (roomInView && grid.FullyObserved && grid.room.readyForAI && grid.room.aimap != null)
                    restricted = !grid.room.aimap.TileAccessibleToCreature(node.tile, t);
                bonus = Math.Min(bonus, restricted ? 100f : aerial ? 45f : 0f);
            }
            return bonus;
        }

        private static bool Shielded(PrimitiveGrid grid, IntVector2 tile, Vector2 source)
        {
            var center = grid.room.MiddleOfTile(tile);
            var delta = source - center;
            var normal = Math.Abs(delta.x) > Math.Abs(delta.y) ? new IntVector2(1, 0) : new IntVector2(0, 1);
            return delta.sqrMagnitude > 60f * 60f && Math.Abs(delta.x) != Math.Abs(delta.y) &&
                grid.Known(tile + normal) && grid.Known(tile - normal) &&
                grid.Tile(tile + normal).Solid && grid.Tile(tile - normal).Solid;
        }
    }
}
