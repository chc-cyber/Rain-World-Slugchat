using System;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    // A short, ascending approach to a flat bank. Only the recorded surface
    // may contact the body. Unknown cells never authorize the transition.
    internal sealed class RisingBank
    {
        internal readonly IntVector2 low, landing;
        internal readonly int direction;
        internal RisingBank(IntVector2 low, int direction)
        {
            this.low = low;
            this.direction = direction;
            landing = low + new IntVector2(direction * 2, 2);
        }

        internal bool Contains(IntVector2 p)
        {
            return p == low || p == low + new IntVector2(direction, 1);
        }

        internal bool Matches(Room room, Func<IntVector2,bool> known, Func<IntVector2,Room.Tile> read)
        {
            for (int i = 0; i < 5; i++)
            {
                var ground = low + new IntVector2(i * direction, Math.Min(1, i));
                if (!known(ground)) return false;
                var tile = read(ground);
                if (tile.AnyWater || tile.wormGrass) return false;
                if (i < 2)
                {
                    Room.SlopeDirection face;
                    if (!NativeMovement.KnownSlopeDirection(room, ground, known, read, out face) ||
                        face != (direction == 1 ? Room.SlopeDirection.UpLeft : Room.SlopeDirection.UpRight))
                        return false;
                }
                else if (!tile.Solid) return false;
                for (int h = 1; h <= 3; h++)
                {
                    var above = ground + new IntVector2(0,h);
                    if (!known(above)) return false;
                    var air = read(above);
                    if (air.Terrain != Room.Tile.TerrainType.Air || air.AnyWater || air.wormGrass) return false;
                }
            }
            return true;
        }

        internal bool Contact(Room room, BodyChunk chunk, Func<IntVector2,bool> known)
        {
            IntVector2 slope;
            float plane;
            return NativeMovement.TryFloorSlopeContact(room, chunk.pos, Mathf.Max(1f, chunk.rad * chunk.terrainSqueeze),
                chunk.ContactPoint.y, chunk.onSlope, known, out slope, out plane) && Contains(slope);
        }
    }
}
