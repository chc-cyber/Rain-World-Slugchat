using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    // A query is bound to a single source of knowledge. The graph supplies its
    // cached snapshot readers (including invalidation tracking). Live checks
    // read native tiles only inside the current view or the observed set.
    internal struct TerrainContact
    {
        private readonly Room room;
        private readonly Func<IntVector2, bool> known;
        private readonly Func<IntVector2, Room.Tile> read;
        private readonly HashSet<IntVector2> seen;
        private readonly Rect view;
        private readonly bool live;

        internal TerrainContact(Room room, Func<IntVector2, bool> known, Func<IntVector2, Room.Tile> read)
            : this()
        { this.room = room; this.known = known; this.read = read; }

        internal TerrainContact(Room room, HashSet<IntVector2> seen, Rect view) : this()
        { this.room = room; this.seen = seen; this.view = view; live = true; }

        internal static bool InBounds(Room room, IntVector2 at)
        { return room != null && at.x >= 0 && at.y >= 0 && at.x < room.TileWidth && at.y < room.TileHeight; }

        internal static bool Known(Room room, IntVector2 at, HashSet<IntVector2> seen, Rect view)
        {
            return InBounds(room, at) && (seen != null && seen.Contains(at) || view.Contains(room.MiddleOfTile(at)));
        }

        internal bool IsKnown(IntVector2 at)
        {
            return live ? Known(room, at, seen, view) : InBounds(room, at) && (known == null || known(at));
        }

        private Room.Tile Read(IntVector2 at)
        { return read == null ? room.GetTile(at) : read(at); }

        // Occupancy, support and native contact are distinct. A floor is
        // crossable from beneath. A mouth may be occupied without authorizing entry.
        internal static bool DryOpen(Room.Tile tile)
        { return !tile.Solid && !tile.wormGrass && !tile.AnyWater; }

        internal static bool FlatSupport(Room.Tile tile)
        { return tile.Solid || tile.Terrain == Room.Tile.TerrainType.Floor; }

        internal static bool Upward(Room.SlopeDirection face)
        { return face == Room.SlopeDirection.UpLeft || face == Room.SlopeDirection.UpRight; }

        internal bool HasFloorSlope(IntVector2 at)
        {
            Room.SlopeDirection face;
            return KnownSlopeDirection(at, out face) && Upward(face);
        }

        internal bool TryFloorBoundary(IntVector2 at, float x, out float plane)
        {
            plane = 0f;
            if (room == null || Single.IsNaN(x) || Single.IsInfinity(x) || !IsKnown(at))
                return false;
            var current = Read(at);
            if (!DryOpen(current)) return false;
            var slope = at;
            if (current.Terrain != Room.Tile.TerrainType.Slope)
            {
                slope += new IntVector2(0, -1);
                if (!IsKnown(slope)) return false;
                var below = Read(slope);
                if (below.wormGrass) return false;
                if (below.Terrain != Room.Tile.TerrainType.Slope)
                {
                    if (!FlatSupport(below)) return false;
                    plane = at.y * 20f;
                    return true;
                }
            }
            Room.SlopeDirection direction;
            if (!KnownSlopeDirection(slope, out direction) || !Upward(direction)) return false;
            plane = NativeMovement.FloorSlopePlane(slope, direction, x);
            return true;
        }

        // Follow Room.IdentifySlope's early returns. In particular, a known
        // solid left/bottom pair does not need an unrelated right/top cell.
        internal bool KnownSlopeDirection(IntVector2 at, out Room.SlopeDirection direction)
        {
            direction = Room.SlopeDirection.Broken;
            if (!IsKnown(at)) return false;
            if (Read(at).Terrain != Room.Tile.TerrainType.Slope) return true;
            var left = at + new IntVector2(-1, 0);
            if (!IsKnown(left)) return false;
            bool leftSolid = Read(left).Solid;
            if (!leftSolid)
            {
                var right = at + new IntVector2(1, 0);
                if (!IsKnown(right)) return false;
                if (!Read(right).Solid) return true;
            }
            var below = at + new IntVector2(0, -1);
            if (!IsKnown(below)) return false;
            if (Read(below).Solid)
            {
                direction = leftSolid ? Room.SlopeDirection.UpRight : Room.SlopeDirection.UpLeft;
                return true;
            }
            var above = at + new IntVector2(0, 1);
            if (!IsKnown(above)) return false;
            if (Read(above).Solid)
                direction = leftSolid ? Room.SlopeDirection.DownRight : Room.SlopeDirection.DownLeft;
            return true;
        }
    }
}
