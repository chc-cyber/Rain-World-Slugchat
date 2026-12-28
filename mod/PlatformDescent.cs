using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal sealed partial class PrimitiveGrid
    {
        // DownOnFours turns the connected pair sideways. Require a full
        // three-column platform, clear fall and solid catch on either side.
        internal static int PlatformLanding(IntVector2 start, PhysicsProfile physics,
            Func<IntVector2,bool> known, Func<IntVector2,Room.Tile> read)
        {
            var platform = start + new IntVector2(0,-1);
            if (!known(platform) || read(platform).Terrain != Room.Tile.TerrainType.Floor ||
                physics.bodyLength + Math.Max(physics.headRadius,physics.rearRadius) > 30f) return -1;
            for (int y=start.y+1; y>=0; --y)
            {
                // Bound the vertical speed even without air friction. Leave
                // space for the head above the rear and for initial velocity.
                float distance = (start.y-y)*20f + physics.bodyLength;
                if (2f*physics.effectiveGravity*distance + 36f > 27f*27f) return -1;
                int solids=0;
                for (int x=start.x-1; x<=start.x+1; ++x)
                {
                    var tile=new IntVector2(x,y);
                    if (!known(tile)) return -1;
                    var t=read(tile);
                    if (t.wormGrass || t.AnyWater) return -1;
                    if (y==platform.y)
                    {
                        if (t.Terrain!=Room.Tile.TerrainType.Floor) return -1;
                    }
                    else if (t.Solid) solids++;
                    else if (t.Terrain!=Room.Tile.TerrainType.Air) return -1;
                }
                if (solids!=0) return solids==3 && y<platform.y-1 ? y+1 : -1;
            }
            return -1;
        }

        private PrimitiveEdge PlatformDescent(PrimitiveNode from)
        {
            int y=PlatformLanding(from.tile,physics,Known,Tile);
            if (y<0) return LedgeDescent(from);
            foreach (var to in At(new IntVector2(from.tile.x,y)))
                if (to.support=="floor")
                {
                    int ticks=Mathf.CeilToInt(Mathf.Sqrt(40f*(from.tile.y-y)/physics.effectiveGravity));
                    var edge=Edge("DropFromBeam",from,to,20+ticks,ticks);
                    edge.step.launchMode="platform_drop";
                    return edge;
                }
            return null;
        }

        internal List<PrimitiveEdge> WithShaftExits(PrimitiveNode from,List<PrimitiveEdge> edges)
        {
            var above=from.tile+new IntVector2(0,1);
            if (!Open(above) || Tile(above).Terrain!=Room.Tile.TerrainType.Air || !HeadClear(above)) return edges;
            var result=new List<PrimitiveEdge>(edges);
            for (int side=-1;side<=1;side+=2)
            {
                var wall=from.tile+new IntVector2(side,0);
                if (!Known(wall) || !Tile(wall).Solid) return edges;
                foreach (var to in At(above+new IntVector2(side,0)))
                    if (to.support=="floor")
                    {
                        var edge=Edge("CrawlCorridor",from,to,20f);
                        edge.step.launchMode="shaft_side_exit";
                        result.Add(edge);
                    }
            }
            return result;
        }
    }

    internal sealed partial class PrimitiveExecutor
    {
        private Command DropThroughPlatform(Player actor,Observation frame,Room room,HashSet<IntVector2> seen,
            Rect view,PrimitiveStep step,IntVector2 from,IntVector2 to)
        {
            if (from.x!=to.x || to.y<0 || PrimitiveGrid.PlatformLanding(from,frame.physics,
                p=>ObserveTile(room,p,seen,view),p=>room.GetTile(p))!=to.y)
            {
                End("blocked","platform_descent_changed",frame.tick);
                return new Command();
            }
            if (!launched)
            {
                if (!frame.grounded || !Supported(actor,frame,room,from,"floor") ||
                    !BodyNear(actor,frame,room,from,"floor",ApproachTolerance(frame.physics)))
                {
                    Replan("native_support_changed",actor,frame,room,seen,view,frame.physics);
                    return new Command();
                }
                float center=room.MiddleOfTile(from).x;
                if (Math.Abs(frame.x-center)>6f || Math.Abs(frame.footX-center)>6f ||
                    Math.Abs(BodyVelocity(actor).x)>1f || !actor.standing || frame.footY<from.y*20f ||
                    frame.footY>from.y*20f+20f)
                {
                    receipt.phase="aligning_platform_drop";
                    return new Command{x=Steer(actor,center,false),y=actor.standing?0:1};
                }
                launched=true;
                launchTick=frame.tick;
            }
            if (frame.footY<from.y*20f && frame.y<from.y*20f) detached=true;
            if (!detached)
            {
                receipt.phase="dropping_through_platform";
                return new Command{y=-1};
            }
            receipt.phase="falling";
            if (frame.grounded && Supported(actor,frame,room,to,"floor"))
            {
                if (!BodyNear(actor,frame,room,to,"floor",LandingTolerance(frame.physics)))
                    Replan("native_support_changed",actor,frame,room,seen,view,frame.physics);
                else if (TrySettle(actor,frame,room,seen,view,step,true))
                    return Continue(actor,frame,room,seen,view,step);
            }
            return new Command();
        }
    }
}
