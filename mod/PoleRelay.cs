using System;
using RWCustom;

namespace Slugchat
{
    // A lateral release retains the outward lean. The lower bank needs
    // braking room, while the short hop catches the first suspended pole.
    internal static class PoleRelay
    {
        internal const string Mode = "pole_relay";
        internal static bool Clear(IntVector2 from,int side,bool catchPole,
            Func<IntVector2,bool> known,Func<IntVector2,Room.Tile> read)
        {
            int span=catchPole?4:7;
            var to=from+new IntVector2(side*span,catchPole?1:-4);
            if (Math.Abs(side)!=1 || !known(to) || (catchPole ? !read(to).verticalBeam :
                !known(to+new IntVector2(0,-1)) || !read(to+new IntVector2(0,-1)).Solid)) return false;
            for (int i=0;i<=(catchPole?4:9);i++)
            {
                // Native head peaks two columns out and descends below
                // the launch row before reaching the sixth column.
                int high=catchPole || i<=4 ? 2 : i==5 ? 1 : 0;
                int low=catchPole ? -1 : i<=3 ? -2 : i<7 ? -5 : -4;
                for(int j=low;j<=high;j++)
                {
                    var p=from+new IntVector2(side*i,j);
                    if(!known(p)) return false;
                    var t=read(p);
                    if(!TerrainContact.DryOpen(t) || t.Terrain!=Room.Tile.TerrainType.Air ||
                        t.horizontalBeam || t.verticalBeam!=(i==0 || catchPole && i==4 && j>=1))return false;
                }
                if(!catchPole && i>=7)
                {
                    var floor=from+new IntVector2(side*i,-5);
                    if(!known(floor) || !read(floor).Solid)return false;
                }
            }
            return true;
        }
    }

    internal sealed partial class PrimitiveGrid
    {
        private PrimitiveEdge RelayJump(PrimitiveNode from,int side,bool pole)
        {
            var end=from.tile+new IntVector2(side*(pole?4:7),pole?1:-4);
            var target=new PrimitiveNode(end,pole?"beam":"floor");
            if(!At(end).Contains(target) || !PoleRelay.Clear(from.tile,side,pole,knownTile,readTile))return null;
            var edge=Edge("JumpTo",from,target,pole?25:40,pole?13:25,1);
            edge.step.launchMode=PoleRelay.Mode;
            return edge;
        }
    }
}
