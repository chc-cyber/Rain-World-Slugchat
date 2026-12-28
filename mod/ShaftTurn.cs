using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal static class ShaftTurn
    {
        internal const string Mode="shaft_turn";

        // One tile wide vertical throat with a low side entrance. The lower
        // end may continue into a horizontal crawl or a standing passage.
        internal static bool Clear(IntVector2 bottom,int side,Func<IntVector2,bool> known,
            Func<IntVector2,Room.Tile> read)
        {
            if (Math.Abs(side)!=1) return false;
            var throat=bottom+new IntVector2(-side,2);
            if (!known(throat) || !read(throat).Solid) return false;
            for(int x=-1;x<=2;x++)
            for(int j=x==2?2:-1;j<=5;j++)
            {
                var p=bottom+new IntVector2(x*side,j);
                if (!known(p)) return false;
                var t=read(p);
                if(t.wormGrass || t.AnyWater || t.horizontalBeam) return false;
                bool solid=j==-1 || j==5 || x>=1 && j<=2 || x==-1 && (j==2 || j==3);
                if(x==-1 && (j==1 || j==4))
                {
                    if(!t.Solid && t.Terrain!=Room.Tile.TerrainType.Air) return false;
                    continue;
                }
                if(x==0 && t.verticalBeam) return false;
                if(solid?!t.Solid:t.Terrain!=Room.Tile.TerrainType.Air) return false;
            }
            return true;
        }

        internal static bool NarrowDrop(IntVector2 p,int d,Func<IntVector2,bool> known,Func<IntVector2,Room.Tile> read)
        {
            if(Math.Abs(d)!=1) return false;
            var roof=p+new IntVector2(0,2);
            if(!known(roof) || !read(roof).Solid) return false;
            for(int i=-1;i<=2;i++)
            for(int j=i<=0?-1:i==1?-4:-3;j<=2;j++)
            {
                var q=p+new IntVector2(i*d,j);
                if(!known(q)) return false;
                var t=read(q);
                if(t.AnyWater || t.wormGrass || t.AnyBeam) return false;
                bool solid=i<=0 && j==-1 || i==1 && j==-4 || j==2;
                if(solid?!t.Solid:t.Terrain!=Room.Tile.TerrainType.Air) return false;
            }
            var baseTile=p+new IntVector2(d*2,-4);
            var brink=p+new IntVector2(d*3,-1);
            return known(baseTile) && known(brink) && (read(baseTile).Solid && read(brink).Solid ||
                read(baseTile).Terrain==Room.Tile.TerrainType.Air && read(brink).Terrain==Room.Tile.TerrainType.Air);
        }
    }

    internal sealed partial class PrimitiveGrid
    {
        private IEnumerable<PrimitiveEdge> ShaftTurns(PrimitiveNode from)
        {
            if (from.support!="floor" || !OrdinaryJump.VerticalProfile(physics)) yield break;
            for(int d=-1;d<=1;d+=2)
            {
                for(int k=0;k<2;k++)
                {
                    bool up=k==0;
                    var bottom=up?from.tile:from.tile+new IntVector2(d,-3);
                    if (!ShaftTurn.Clear(bottom,up?d:-d,knownTile,readTile)) continue;
                    var to=up?new PrimitiveNode(bottom+new IntVector2(d,3),"floor"):
                        new PrimitiveNode(bottom+new IntVector2(0,1),"corridor");
                    if(!At(to.tile).Contains(to)) continue;
                    var e=Edge("CrawlCorridor",from,to,55);
                    e.step.launchMode=ShaftTurn.Mode;
                    yield return e;
                }
            }
        }
    }

    internal sealed partial class PrimitiveExecutor
    {
        private Command TurnInShaft(Player actor,Observation frame,Room room,HashSet<IntVector2> seen,Rect view,
            PrimitiveStep step,IntVector2 from,IntVector2 to,int d)
        {
            bool up=to.y>from.y;
            var h=room.GetTilePosition(actor.mainBodyChunk.pos);
            var r=room.GetTilePosition(actor.bodyChunks[1].pos);
            if((up && frame.grounded && r==to || !up && frame.bodyMode=="CorridorClimb" && (h==to || r==to)) &&
                TrySettle(actor,frame,room,seen,view,step,false)) return Continue(actor,frame,room,seen,view,step);
            receipt.phase=ShaftTurn.Mode;
            if(up)
            {
                if(frame.grounded && r==to) return new Command();
                return new Command{x=frame.y>=to.y*20f-9f?d:0,y=1};
            }
            if(CorridorPose(frame) && (frame.y+frame.footY)*.5f<=room.MiddleOfTile(to).y+1f) return new Command();
            if(actor.standing || frame.y-frame.footY>6f) return new Command{y=-1};
            return new Command{x=d,y=-1};
        }
    }
}
