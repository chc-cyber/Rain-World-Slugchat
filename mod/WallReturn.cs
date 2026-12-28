using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    // Leave a sloping shoulder, then press back against the wall to enter
    // a recessed two-tile-high passage. The shaft below the lip is exposed.
    internal static class WallReturn
    {
        internal static bool Clear(IntVector2 p,int side,Func<IntVector2,bool> known,Func<IntVector2,Room.Tile> read)
        {
            if(Math.Abs(side)!=1 || !known(p) || read(p).Terrain!=Room.Tile.TerrainType.Slope) return false;
            for(int x=-1;x<=2;x++)
            for(int y=-5;y<=2;y++)
            {
                var q=p+new IntVector2(x*side,y);
                if(!known(q)) return false;
                var t=read(q);
                var want=x==0&&y==0 || x==-1&&y==1 ? Room.Tile.TerrainType.Slope :
                    x<=0&&(y==-5 || y==-2 || y==-1 || x==-1&&y==0) ?
                    Room.Tile.TerrainType.Solid : Room.Tile.TerrainType.Air;
                if(t.Terrain!=want || t.AnyWater || t.wormGrass || t.verticalBeam || t.horizontalBeam) return false;
            }
            return true;
        }
    }
    internal sealed partial class PrimitiveGrid
    {
        private PrimitiveEdge Recess(PrimitiveNode from)
        {
            for(int d=-1;d<=1;d+=2)
            {
                if(!WallReturn.Clear(from.tile,d,knownTile,readTile)) continue;
                var to=new PrimitiveNode(from.tile+new IntVector2(0,-4),"floor");
                if(!At(to.tile).Contains(to)) continue;
                var edge=Edge("DropFromBeam",from,to,42,28);
                edge.step.inward=new[]{-d,0};
                edge.step.launchMode="wall_return";
                return edge;
            }
            return null;
        }
    }
    internal sealed partial class PrimitiveExecutor
    {
        private Command ReturnToWall(Player actor,Observation frame,Room room,HashSet<IntVector2> seen,Rect view,
            PrimitiveStep step,IntVector2 from,IntVector2 to)
        {
            int d=step.inward!=null&&step.inward.Length==2?-step.inward[0]:0;
            if(!OrdinaryJump.VerticalProfile(frame.physics) || to!=from+new IntVector2(0,-4) ||
                !WallReturn.Clear(from,d,p=>ObserveTile(room,p,seen,view),p=>room.GetTile(p)))
            { End("blocked","wall_return_changed",frame.tick);return new Command(); }
            float outX=(frame.footX-room.MiddleOfTile(from).x)*d;
            if(!launched)
            {
                if(!frame.grounded && frame.tick-stepTick<LaunchWindow) return new Command();
                // The trailing chunk of a prone body may still contact the
                // upper slope of the verified pair. Require native contacts
                // on both adjacent shoulders, not just extra vertical slack.
                bool straddling = frame.bodyMode=="Crawl" && frame.groundedBoth &&
                    frame.headOnSlope==d && frame.footOnSlope==d &&
                    room.GetTilePosition(actor.mainBodyChunk.pos)==from+new IntVector2(0,1) &&
                    room.GetTilePosition(actor.bodyChunks[1].pos)==from+new IntVector2(-d,1);
                if(!frame.grounded || !Supported(actor,frame,room,from,"floor") || Math.Abs(outX)>13 ||
                    !straddling && Math.Abs(frame.footY-room.MiddleOfTile(from).y)>25)
                { Replan("wall_return_start_lost",actor,frame,room,seen,view,frame.physics,step);return new Command(); }
                launched=true;launchTick=frame.tick;
            }
            // At running speed reverse before the rear reaches the outer
            // column. A late turn sails past the recessed floor.
            if(outX>=18f-Math.Max(0f,frame.footVx*d-3f)*2.5f || frame.footY<from.y*20f) detached=true;
            if(detached && frame.grounded && room.GetTilePosition(actor.bodyChunks[1].pos)==to &&
                Supported(actor,frame,room,to,"floor"))
            {
                if(TrySettle(actor,frame,room,seen,view,step,true)) return Continue(actor,frame,room,seen,view,step);
                return new Command();
            }
            receipt.phase=detached?"returning_to_wall":"leaving_wall";
            return new Command{x=detached?-d:d};
        }
    }
}
