using System;
using System.Collections.Generic;
using RWCustom;

namespace Slugchat
{
    // Ordinary pole-tip launch to a raised flat shelf or a longer uphill lip.
    // Keep the two contact envelopes distinct: the slope needs the full hold.
    internal static class PoleBank
    {
        internal static bool Matches(Room room, IntVector2 from, IntVector2 to,
            Func<IntVector2,bool> known, Func<IntVector2,Room.Tile> read)
        {
            int side = Math.Sign(to.x - from.x), span = Math.Abs(to.x - from.x);
            if (to.y != from.y + 2 || (span != 3 && span != 5)) return false;
            var below = to + new IntVector2(0,-1);
            if (!known(below) || !read(below).Solid || read(below).wormGrass || read(below).AnyWater)
                return false;
            if (span == 5)
            {
                if (!new RisingBank(to,side).Matches(room,known,read)) return false;
            }
            else
            {
                for (int i = 0; i < 3; i++)
                {
                    var baseTile = below + new IntVector2(side*i,0);
                    if (!known(baseTile) || !read(baseTile).Solid || read(baseTile).AnyWater ||
                        read(baseTile).wormGrass) return false;
                    for (int h = 1; h <= 3; h++)
                        if (!Air(baseTile + new IntVector2(0,h),known,read)) return false;
                }
            }
            // Include the entire ascent and flight up to the lip. The
            // receiving slope or flat floor is validated separately above.
            for (int i = 0; i < span; i++)
                for (int h = i == 0 ? 1 : 0; h <= 4; h++)
                    if (!Air(from + new IntVector2(i*side,h),known,read)) return false;
            return true;
        }

        private static bool Air(IntVector2 at, Func<IntVector2,bool> known, Func<IntVector2,Room.Tile> read)
        {
            if (!known(at)) return false;
            var tile = read(at);
            return TerrainContact.DryOpen(tile) && tile.Terrain == Room.Tile.TerrainType.Air &&
                !tile.verticalBeam && !tile.horizontalBeam;
        }
    }

    internal sealed partial class PrimitiveGrid
    {
        private PrimitiveEdge PoleBankJump(PrimitiveNode from, int side, HashSet<IntVector2> ascent)
        {
            for (int span = 3; span <= 5; span += 2)
            {
                var landing = from.tile + new IntVector2(side*span,2);
                var target = new PrimitiveNode(landing,"floor");
                if (!At(landing).Contains(target) || !PoleBank.Matches(room,from.tile,landing,knownTile,readTile)) continue;
                int ticks = span == 3 ? 21 : 38;
                var edge = Edge("JumpTo",from,target,ticks+32,ticks,span == 3 ? 4 : 6);
                edge.step.launchMode = "beam_tip";
                edge.step.tipClearance = new List<IntVector2>(ascent).ToArray();
                return edge;
            }
            return null;
        }
    }

    internal sealed partial class PrimitiveExecutor
    {
        private bool PoleBankValid(Room room, IntVector2 from, IntVector2 to,
            HashSet<IntVector2> seen, UnityEngine.Rect view)
        {
            return PoleBank.Matches(room,from,to,p => ObserveTile(room,p,seen,view),p => room.GetTile(p));
        }
    }
}
