using System;
using RWCustom;

namespace Slugchat
{
    // Native hang tests the head cell on ascent, before the rear chunk
    // reaches the bar. Require the entire column including the upper buffer.
    internal static class BarRise
    {
        internal static bool Clear(IntVector2 from, bool floor, Func<IntVector2,bool> known, Func<IntVector2,Room.Tile> read)
        {
            var target=from+new IntVector2(0,3);
            if(!known(target) || !read(target).horizontalBeam) return false;
            for(int y=0;y<=4;y++)
            {
                var p=from+new IntVector2(0,y);
                if(!known(p))return false;
                var t=read(p);
                if(!TerrainContact.DryOpen(t) || t.Terrain!=Room.Tile.TerrainType.Air ||
                    t.verticalBeam || t.horizontalBeam!=(y==3 || y==0 && !floor))return false;
            }
            var below=from+new IntVector2(0,-1);
            if(floor && (!known(below) || !read(below).Solid))return false;
            for(int side=-1;side<=1;side+=2)
            {
                // Standing up from a hang swings both chunks outside the
                // source column. Do not start the transfer against a wall.
                if(!floor)
                    for(int dy=-1;dy<=2;dy++)
                    {
                        var swing=from+new IntVector2(side,dy);
                        if(!known(swing) || !TerrainContact.DryOpen(read(swing)) ||
                            read(swing).Terrain!=Room.Tile.TerrainType.Air) return false;
                    }
            }
            for(int side=-1;side<=1;side+=2)
            {
                var near=target+new IntVector2(side,0);
                if(known(near) && TerrainContact.DryOpen(read(near)) && read(near).horizontalBeam)return true;
            }
            return false;
        }
    }
}
