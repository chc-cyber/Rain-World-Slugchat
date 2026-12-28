using System;
using System.Collections.Generic;
using RWCustom;

namespace Slugchat
{
    // Two dry pole-tip trajectories. The short one reaches the lip near the apex,
    // the long one uses the full boost and catches the lip on descent.
    internal static class TipMouth
    {
        internal static bool Matches(Room room, IntVector2 from, IntVector2 to,
            Func<IntVector2,bool> known, Func<IntVector2,Room.Tile> read)
        {
            int distance = Math.Abs(to.x - from.x), side = Math.Sign(to.x - from.x);
            if (distance == 3 ? to.y != from.y + 3 : distance != 5 || to.y != from.y + 2) return false;
            var mouth = to + new IntVector2(side,0);
            var up = new IntVector2(0,1);
            if (!known(mouth) || !known(mouth-up-up) || !TerrainContact.DryOpen(read(mouth)) || read(mouth).Terrain != Room.Tile.TerrainType.ShortcutEntrance ||
                !room.shortCutsReady || room.shortcuts == null || !known(to) || !known(to-up) || !known(to+up) ||
                !read(to-up).Solid || !read(to+up).Solid || !TerrainContact.DryOpen(read(to)) ||
                read(to).Terrain != Room.Tile.TerrainType.Air) return false;
            bool exit = false;
            foreach (var pipe in room.shortcuts)
            {
                if (pipe.StartTile == mouth && pipe.shortCutType == ShortcutData.Type.RoomExit) exit = true;
                if (pipe.StartTile == mouth - up - up && (pipe.shortCutType == ShortcutData.Type.RoomExit ||
                    pipe.shortCutType == ShortcutData.Type.Normal)) return false;
            }
            if (!exit) return false;
            // The connected body's approach fits in this dry rectangle.
            // Its lower edge includes the rear at launch and the adjacent
            // columns during the grab. The lip itself is a contact, not air.
            for (int i=0; i<distance; i++)
                for (int j=i==0 ? 1 : 0; j<=(distance == 3 ? 3 : 4); j++)
                {
                    var p = from + new IntVector2(side*i,j);
                    if (!known(p)) return false;
                    var t = read(p);
                    if (!TerrainContact.DryOpen(t) || t.Terrain != Room.Tile.TerrainType.Air ||
                        t.verticalBeam || t.horizontalBeam) return false;
                }
            return true;
        }
    }

    internal sealed partial class PrimitiveGrid
    {
        private PrimitiveEdge TipMouthJump(PrimitiveNode from, int side, HashSet<IntVector2> ascent)
        {
            for (int distance=3; distance<=5; distance+=2)
            {
                var lip = from.tile + new IntVector2(side*distance,distance == 3 ? 3 : 2);
                if (!TipMouth.Matches(room,from.tile,lip,knownTile,readTile) ||
                    ShortcutDirection(lip+new IntVector2(side,0)) != new IntVector2(-side,0)) continue;
                var target = new PrimitiveNode(lip,"corridor");
                if (!At(lip).Contains(target)) continue;
                int ticks = distance == 3 ? 17 : 26;
                var edge = Edge("JumpTo",from,target,ticks+32,ticks,distance == 3 ? 3 : 6);
                edge.step.launchMode = "beam_tip";
                edge.step.tipClearance = new List<IntVector2>(ascent).ToArray();
                edge.step.inward = new[]{side,0};
                return edge;
            }
            return null;
        }
    }

    internal sealed partial class PrimitiveExecutor
    {
        private bool TipMouthValid(Room room, IntVector2 from, IntVector2 to,
            HashSet<IntVector2> seen, UnityEngine.Rect view)
        {
            return TipMouth.Matches(room,from,to,p => ObserveTile(room,p,seen,view),p => room.GetTile(p));
        }
    }
}
