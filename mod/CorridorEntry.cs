using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal sealed partial class PrimitiveGrid
    {
        private const float ApertureInset = 9f;
        private readonly Dictionary<IntVector2, CorridorEntry> corridorEntries =
            new Dictionary<IntVector2, CorridorEntry>(TileComparer.Instance);
        internal long skippedCorridorCaptures, skippedCorridorLandings;

        private struct CorridorEntry
        {
            internal bool vertical, horizontal;
            internal bool left, right, up, down;
            internal bool leftLip, rightLip;

            internal Vector2 Axis(IntVector2 delta)
            {
                if (vertical || !horizontal && delta.x == 0)
                    return new Vector2(0, delta.y < 0 ? -1 : 1);
                return new Vector2(delta.x < 0 ? -1 : 1, 0);
            }

            internal bool CanCapture(IntVector2 delta)
            {
                // Only the horizontal capture branch requires a raised solid lip.
                // A failed lip check must still allow the generic folded landing.
                if (Axis(delta).x == 0) return true;
                return delta.y > 0 && (delta.x > 0 && leftLip || delta.x < 0 && rightLip);
            }

            internal bool BlockedLanding(IntVector2 delta, PhysicsProfile physics)
            {
                // On the final generic sweep the leading center is at most
                // ApertureInset short of the target. Reject only if the entire
                // possible rear-center interval is inside a closed neighbor.
                float offset = Math.Max(0f, 10f - physics.headRadius);
                float length = physics.bodyLength;
                float reach = length + Math.Max(physics.headRadius, physics.rearRadius);
                if (reach * reach < ApertureInset * ApertureInset + offset * offset) return false;
                var axis = Axis(delta);
                if (axis.x != 0)
                {
                    if (length <= 10f || length + ApertureInset >= 30f) return false;
                    return axis.x > 0 ? !left : !right;
                }
                float distance = length + axis.y * offset;
                if (distance <= 10f || distance >= 30f) return false;
                return axis.y > 0 ? !down : !up;
            }
        }

        private CorridorEntry DescribeEntry(IntVector2 tile)
        {
            var left = tile + new IntVector2(-1, 0);
            var right = tile + new IntVector2(1, 0);
            var up = tile + new IntVector2(0, 1);
            var down = tile + new IntVector2(0, -1);
            bool lip = Known(down) && Tile(down).Solid;
            return new CorridorEntry {
                vertical = Known(left) && Known(right) && Tile(left).Solid && Tile(right).Solid,
                horizontal = Known(up) && Known(down) && Tile(up).Solid && Floor(tile),
                left = Open(left), right = Open(right), up = Open(up), down = Open(down),
                leftLip = lip && Open(left) && Open(down + new IntVector2(-1, 0)),
                rightLip = lip && Open(right) && Open(down + new IntVector2(1, 0))
            };
        }

        private CorridorEntry EntryAt(IntVector2 tile)
        {
            CorridorEntry entry;
            if (!corridorEntries.TryGetValue(tile, out entry)) return DescribeEntry(tile);
            // Include the lip witnesses and the lower slope witness used by Floor.
            Read(tile + new IntVector2(-1, -2));
            Read(tile + new IntVector2(1, 1));
            return entry;
        }
    }
}
