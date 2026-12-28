using System;
using RWCustom;

namespace Slugchat
{
    // Short vertical jump from a semisolid pair to the center of a bar,
    // then a separate jump from StandOnBeam onto the rising shoulder.
    internal static class BarShelf
    {
        internal static int Direction(IntVector2 bar,Func<IntVector2,bool> known,Func<IntVector2,Room.Tile> read)
        {
            if (!known(bar) || !read(bar).horizontalBeam) return 0;
            for (int d=-1;d<=1;d+=2)
                if (Clear(bar,d,known,read)) return d;
            return 0;
        }

        private static bool Clear(IntVector2 bar,int d,Func<IntVector2,bool> known,Func<IntVector2,Room.Tile> read)
        {
            for (int x=-1;x<=3;x++)
            for (int y=x<2?-3:1;y<=5;y++)
            {
                var p=bar+new IntVector2(x*d,y);
                if (!known(p)) return false;
                var t=read(p);
                var expected=x>=2 && y<x ? Room.Tile.TerrainType.Solid :
                    x>=2 && y==x ? Room.Tile.TerrainType.Slope :
                    y==-3 && x>=0 ? Room.Tile.TerrainType.Floor : Room.Tile.TerrainType.Air;
                if (t.Terrain!=expected || t.AnyWater || t.wormGrass || t.verticalBeam ||
                    t.horizontalBeam!=(y==0)) return false;
            }
            return true;
        }
    }

    internal sealed partial class PrimitiveGrid
    {
        private PrimitiveEdge ShelfJump(PrimitiveNode from)
        {
            bool floor=from.support=="floor";
            var bar=floor?from.tile+new IntVector2(0,2):from.tile;
            int d=BarShelf.Direction(bar,knownTile,readTile);
            if (d==0) return null;
            var to=floor?new PrimitiveNode(bar,"horizontalBeam"):new PrimitiveNode(bar+new IntVector2(2*d,2),"floor");
            if(!At(to.tile).Contains(to)) return null;
            var e=Edge("JumpTo",from,to,floor?18:38,floor?10:22,6);
            e.step.launchMode=floor?"bar_rise":"bar_shelf";
            return e;
        }
    }
}
