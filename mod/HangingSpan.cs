using System;
using RWCustom;

namespace Slugchat
{
    // Parallel hanging poles under a low roof. The rear may be below the
    // receiving tip when the native head catches the suspended pole.
    internal static class HangingSpan
    {
        internal static int CatchRow(IntVector2 from,int d,Func<IntVector2,bool> known,Func<IntVector2,Room.Tile> read)
        {
            var end=from+new IntVector2(6*d,0);
            if(Math.Abs(d)!=1 || !known(end) || !read(end).verticalBeam) return -1;
            var lower=end+new IntVector2(0,-1);
            if(!known(lower)) return -1;
            int catchY=read(lower).verticalBeam?-1:0;
            for(int i=0;i<=6;i++)
            for(int j=-2;j<=3;j++)
            {
                var p=from+new IntVector2(i*d,j);
                if(!known(p)) return -1;
                var t=read(p);
                var expected=j==3 && (i==0 || i==6)?Room.Tile.TerrainType.Solid:
                    j==3 && (i==1 || i==5)?Room.Tile.TerrainType.Slope:Room.Tile.TerrainType.Air;
                if(t.AnyWater || t.wormGrass || t.Terrain!=expected || t.horizontalBeam ||
                    t.verticalBeam!=(j<3 && (i==0 && j>=-1 || i==6 && j>=catchY)) &&
                    !(i==0 && j==-2)) return -1;
            }
            // The rear swings below the tip during HangUnderVerticalBeam.
            for(int x=5;x<=7;x++)
            {
                var rear=from+new IntVector2(x*d,catchY-2);
                if(!known(rear) || !TerrainContact.DryOpen(read(rear)) ||
                    read(rear).Terrain!=Room.Tile.TerrainType.Air) return -1;
            }
            return from.y+catchY;
        }
    }
}
