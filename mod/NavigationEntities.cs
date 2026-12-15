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
            internal float? x, y;
            internal bool? pickable, attached;
            internal bool mobile, predator;

            internal bool Matches(Landmark mark)
            {
                return id == (mark.itemId ?? mark.creatureId) && kind == mark.kind &&
                    type == mark.itemType && mode == mark.weaponMode && tileX == mark.tileX &&
                    tileY == mark.tileY && x == mark.x && y == mark.y &&
                    pickable == mark.equipmentPickable && attached == mark.attached &&
                    mobile == mark.mobile && predator == mark.predator;
            }
        }

        private readonly List<Sample> samples = new List<Sample>();
        private readonly Dictionary<IntVector2, IntVector2> stances =
            new Dictionary<IntVector2, IntVector2>(TileComparer.Instance);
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
                            x = mark.x, y = mark.y, pickable = mark.equipmentPickable,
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
            }
        }

        internal void GeometryChanged() { stances.Clear(); }

        internal IntVector2 PickupStance(PrimitiveGrid grid, IntVector2 item)
        {
            IntVector2 best;
            if (stances.TryGetValue(item, out best)) return best;
            best = item;
            float closest = float.MaxValue;
            var point = grid.room.MiddleOfTile(item);
            foreach (var node in grid.nodes)
            {
                var center = grid.room.MiddleOfTile(node.tile);
                float distance = UnityEngine.Vector2.Distance(center, point);
                if (distance <= 35f && distance < closest && grid.VisualContact(center, point))
                {
                    closest = distance;
                    best = node.tile;
                }
            }
            stances[item] = best;
            return best;
        }
    }
}
