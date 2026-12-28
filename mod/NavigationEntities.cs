using System;
using System.Collections.Generic;
using RWCustom;

namespace Slugchat
{
    // Keep value snapshots: the game may mutate objects between two captures.
    internal sealed class NavigationEntities
    {
        private struct Sample
        {
            internal string id, kind, type, mode;
            internal int tileX, tileY;
            internal float? x, y, pickupRadius;
            internal bool? pickable, attached;
            internal bool mobile, predator;

            internal bool Matches(Landmark mark)
            {
                return id == (mark.itemId ?? mark.creatureId) && kind == mark.kind &&
                    type == mark.itemType && mode == mark.weaponMode && tileX == mark.tileX &&
                    tileY == mark.tileY && x == mark.x && y == mark.y && pickupRadius == mark.pickupRadius &&
                    pickable == mark.equipmentPickable && attached == mark.attached &&
                    mobile == mark.mobile && predator == mark.predator;
            }
        }

        private readonly List<Sample> samples = new List<Sample>();
        private readonly Dictionary<IntVector2, IntVector2> stances =
            new Dictionary<IntVector2, IntVector2>(TileComparer.Instance);
        private readonly Dictionary<IntVector2, List<IntVector2>> stanceLists =
            new Dictionary<IntVector2, List<IntVector2>>(TileComparer.Instance);
        internal const float NativeGraspRange = 35f;

        // Player.PickupCandidate uses DistLess(head, chunk, 40 + chunk.rad).
        // Keep the planning allowance for predicted poses, not the measured head.
        internal static float LiveRange(Landmark mark)
        {
            float range = GraspRange(mark);
            return mark != null && (mark.pickupRadius > 0f || mark.foodCreatureType == "Fly" ||
                mark.itemType == "DangleFruit" || mark.itemType == "Rock" || mark.itemType == "Spear") ? range + 4f : range;
        }

        internal static float GraspRange(Landmark mark)
        {
            if (mark == null) return NativeGraspRange;
            if (mark.pickupRadius > 0f) return 36f + mark.pickupRadius.Value;
            if (mark.itemType == "DangleFruit") return 44f; // 40 + 8 - 4
            if (mark.itemType == "Rock" || mark.itemType == "Spear") return 41f; // 40 + 5 - 4
            if (mark.foodCreatureType == "Fly") return 42f;
            return 36f;
        }

        internal static bool CanBeamTip(PrimitiveGrid grid, IntVector2 tile)
        {
            var cap = tile + new IntVector2(0, 1);
            return grid.Known(tile) && grid.Tile(tile).verticalBeam &&
                grid.Open(cap) && !grid.Tile(cap).verticalBeam && !grid.Tile(cap).horizontalBeam &&
                grid.HeadClear(cap);
        }

        internal static UnityEngine.Vector2 SupportHeadPoint(PrimitiveGrid grid, PrimitiveNode node, bool beamTip = false)
        {
            var center = grid.room.MiddleOfTile(node.tile);
            if (node.support == "floor")
                return new UnityEngine.Vector2(center.x, node.tile.y * 20f + grid.physics.rearRadius + grid.physics.bodyLength);
            if (node.support == "beam" && beamTip)
                return new UnityEngine.Vector2(center.x, (node.tile.y + 1) * 20f + 10f + grid.physics.bodyLength);
            if (node.support == "horizontalBeam")
                return new UnityEngine.Vector2(center.x, center.y + grid.physics.bodyLength);
            return center;
        }

        internal static bool StaticGraspable(PrimitiveGrid grid, PrimitiveNode node,
            UnityEngine.Vector2 itemPoint, float range, out bool needsBeamTip)
        {
            needsBeamTip = false;
            var center = grid.room.MiddleOfTile(node.tile);
            if (UnityEngine.Vector2.Distance(center, itemPoint) <= range && grid.VisualContact(center, itemPoint))
                return true;
            var head = SupportHeadPoint(grid, node, false);
            if (UnityEngine.Vector2.Distance(head, itemPoint) <= range && grid.VisualContact(head, itemPoint))
                return true;
            if (node.support == "beam" && CanBeamTip(grid, node.tile))
            {
                var tipHead = SupportHeadPoint(grid, node, true);
                if (UnityEngine.Vector2.Distance(tipHead, itemPoint) <= range && grid.VisualContact(tipHead, itemPoint))
                {
                    needsBeamTip = true;
                    return true;
                }
            }
            return false;
        }
        internal long version { get; private set; }

        internal void Update(Landmark[] visible)
        {
            int index = 0;
            bool changed = false;
            if (visible != null)
                foreach (var mark in visible)
                {
                    if (mark == null || (mark.itemId == null && mark.creatureId == null)) continue;
                    if (index == samples.Count || !samples[index].Matches(mark))
                    {
                        changed = true;
                        var sample = new Sample {
                            id = mark.itemId ?? mark.creatureId, kind = mark.kind, type = mark.itemType,
                            mode = mark.weaponMode, tileX = mark.tileX, tileY = mark.tileY,
                            x = mark.x, y = mark.y, pickupRadius = mark.pickupRadius, pickable = mark.equipmentPickable,
                            attached = mark.attached, mobile = mark.mobile, predator = mark.predator
                        };
                        if (index == samples.Count) samples.Add(sample);
                        else samples[index] = sample;
                    }
                    index++;
                }
            if (index < samples.Count)
            {
                samples.RemoveRange(index, samples.Count - index);
                changed = true;
            }
            if (changed)
            {
                version++;
                stances.Clear();
                stanceLists.Clear();
            }
        }

        internal void GeometryChanged() { stances.Clear(); stanceLists.Clear(); }

        internal List<IntVector2> PickupStances(PrimitiveGrid grid, IntVector2 item)
        {
            List<IntVector2> list;
            if (stanceLists.TryGetValue(item, out list)) return list;
            list = FindPickupStances(grid, grid.room.MiddleOfTile(item), NativeGraspRange);
            stanceLists[item] = list;
            return list;
        }

        internal List<IntVector2> PickupStances(PrimitiveGrid grid, UnityEngine.Vector2 point, float range = NativeGraspRange)
        {
            return FindPickupStances(grid, point, range);
        }

        private static List<IntVector2> FindPickupStances(PrimitiveGrid grid, UnityEngine.Vector2 point, float range)
        {
            var ranked = new List<KeyValuePair<float, IntVector2>>();
            var seen = new HashSet<IntVector2>(TileComparer.Instance);
            foreach (var node in grid.nodes)
            {
                if (seen.Contains(node.tile)) continue;
                bool tip;
                if (StaticGraspable(grid, node, point, range, out tip))
                {
                    var head = SupportHeadPoint(grid, node, tip);
                    float distance = UnityEngine.Vector2.Distance(head, point);
                    seen.Add(node.tile);
                    ranked.Add(new KeyValuePair<float, IntVector2>(distance, node.tile));
                }
            }
            ranked.Sort((a, b) => a.Key.CompareTo(b.Key));
            var result = new List<IntVector2>(ranked.Count);
            foreach (var pair in ranked) result.Add(pair.Value);
            return result;
        }

        internal IntVector2 PickupStance(PrimitiveGrid grid, IntVector2 item)
        {
            IntVector2 best;
            if (stances.TryGetValue(item, out best)) return best;
            var list = PickupStances(grid, item);
            best = list.Count > 0 ? list[0] : item;
            stances[item] = best;
            return best;
        }
    }
}
