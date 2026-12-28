using System;
using RWCustom;

namespace Slugchat
{
    // Jump sideways from the last cell of a pole. The native jump keeps
    // the outward lean. Keep the whole flight and both grab columns dry.
    internal static class PoleSpan
    {
        internal static bool Clear(IntVector2 p,int d,Func<IntVector2,bool> known,Func<IntVector2,Room.Tile> read)
        {
            var end=p+new IntVector2(7*d,-2);
            if(Math.Abs(d)!=1 || !known(end) || !read(end).verticalBeam)return false;
            var baseTile=end+new IntVector2(0,-2);
            var lip=baseTile+new IntVector2(-d,0);
            if(!known(baseTile) || read(baseTile).Terrain!=Room.Tile.TerrainType.Solid ||
                !known(lip) || !TerrainContact.DryOpen(read(lip)) || read(lip).Terrain!=Room.Tile.TerrainType.Air)return false;
            for(int i=0;i<=7;++i)
                for(int j=-3;j<=4;++j)
                {
                    var tile=p+new IntVector2(i*d,j);
                    if(!known(tile))return false;
                    var t=read(tile);
                    if(!TerrainContact.DryOpen(t) || t.Terrain!=Room.Tile.TerrainType.Air ||
                        t.horizontalBeam || t.verticalBeam!=(i==0 && j<=0 || i==7))return false;
                }
            return true;
        }
    }
}
