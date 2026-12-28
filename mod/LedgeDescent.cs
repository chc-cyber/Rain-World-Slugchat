using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal sealed partial class PrimitiveGrid
    {
        // Walk straight off a dry solid lip into a two-cell-wide clear shaft.
        // Retain braking room beyond the receiving pair and cap vertical speed.
        internal static int LedgeLanding(IntVector2 from, int side, PhysicsProfile physics,
            Func<IntVector2,bool> known, Func<IntVector2,Room.Tile> read)
        {
            var support = from + new IntVector2(0,-1);
            if (!known(support) || !read(support).Solid || read(support).AnyWater || read(support).wormGrass ||
                physics.effectiveGravity < .85f || physics.effectiveGravity > 1f || physics.runSpeed < 3f || physics.runSpeed > 4.5f ||
                physics.headRadius > 10f || physics.rearRadius > 10f || physics.bodyLength > 18f) return -1;
            // With two cells of headroom a standing jump hits the roof.
            // A single step down needs only the lower braking margin.
            var roof = from + new IntVector2(0,2);
            bool lowCeiling = known(roof) && read(roof).Solid &&
                known(roof + new IntVector2(side,0)) && read(roof + new IntVector2(side,0)).Solid;
            bool upperMargin = false;
            for (int y=from.y+1; y>=0; y--)
            {
                float distance = (from.y-y)*20f + physics.bodyLength;
                if (2f*physics.effectiveGravity*distance + 36f > 20f*20f) return -1;
                int solids=0;
                for (int i=y>=from.y ? 0 : 1; i<=2; ++i)
                {
                    var p=new IntVector2(from.x+i*side,y);
                    if (!known(p)) return -1;
                    var t=read(p);
                    if (t.AnyWater || t.wormGrass) return -1;
                    if (t.Solid) solids++;
                    else if (t.Terrain!=Room.Tile.TerrainType.Air) return -1;
                }
                if (solids!=0)
                    return solids==2 && (lowCeiling && from.y-y==2 || upperMargin && from.y-y>=5) ? y+1 : -1;
                var margin=new IntVector2(from.x+3*side,y);
                if (!known(margin)) return -1;
                var beyond=read(margin);
                bool clear=beyond.Terrain==Room.Tile.TerrainType.Air && TerrainContact.DryOpen(beyond);
                if (y==from.y+1)
                {
                    upperMargin=clear;
                    if (lowCeiling && beyond.Solid) continue;
                }
                if (!clear) return -1;
            }
            return -1;
        }

        // Additional dry stair profiles. Probe all four columns down to the
        // first solid, including the braking margin and both body chunks.
        // Ordinary gravity limits even a missed inner tread to seven cells.
        private static int StairLanding(IntVector2 from, int side, PhysicsProfile physics,
            Func<IntVector2,bool> known, Func<IntVector2,Room.Tile> read)
        {
            if (!OrdinaryJump.Profile(physics)) return -1;
            int inner=0, landing=0, margin=0;
            for (int i=0; i<=3; i++)
            {
                int x=from.x+i*side;
                int y=from.y+(i==3 ? 0 : 1);
                for (;; y--)
                {
                    var p=new IntVector2(x,y);
                    if (!known(p)) return -1;
                    var t=read(p);
                    if (t.AnyWater || t.wormGrass) return -1;
                    if (t.Solid) break;
                    if (t.Terrain!=Room.Tile.TerrainType.Air || y<from.y-7) return -1;
                }
                if (i==0 && y+1!=from.y) return -1;
                if (i==1)
                {
                    inner=y+1;
                    if (inner>=from.y) return -1;
                }
                if (i==2) landing=y+1;
                if (i==3) margin=y+1;
            }
            int drop=from.y-landing;
            if (drop==1 && inner==landing)
            {
                // A continuous descending staircase, not an isolated spike.
                var back=from+new IntVector2(-side,-1);
                if (!known(back) || !read(back).Solid) return -1;
                if (margin==landing-1) return landing;
                if (margin!=landing) return -1;
                var next=new IntVector2(from.x+4*side,landing-1);
                var below=next+new IntVector2(0,-1);
                return known(next) && read(next).Terrain==Room.Tile.TerrainType.Air && TerrainContact.DryOpen(read(next)) &&
                    known(below) && read(below).Solid ? landing : -1;
            }
            if (drop==3 && inner==landing && margin==landing) return landing;
            // The receiving bank rises one step from the bottom of the shaft.
            return drop>=4 && drop<=6 && inner==landing-1 &&
                margin>=landing && margin<=landing+1 ? landing : -1;
        }

        internal static int StepLanding(IntVector2 from, int side, PhysicsProfile physics,
            Func<IntVector2,bool> known, Func<IntVector2,Room.Tile> read)
        {
            int flat=LedgeLanding(from,side,physics,known,read);
            return flat>=0 ? flat : StairLanding(from,side,physics,known,read);
        }
        private PrimitiveEdge LedgeDescent(PrimitiveNode from)
        {
            for (int side=-1; side<=1; side+=2)
            {
                int y=StepLanding(from.tile,side,physics,Known,Tile);
                if (y<0) continue;
                foreach (var to in At(new IntVector2(from.tile.x+2*side,y)))
                    if (to.support=="floor")
                    {
                        int ticks=Mathf.CeilToInt(Mathf.Sqrt(40f*(from.tile.y-y)/physics.effectiveGravity));
                        var edge=Edge("DropFromBeam",from,to,20+ticks,ticks);
                        edge.step.launchMode="edge_drop";
                        return edge;
                    }
            }
            return null;
        }
    }

    internal sealed partial class PrimitiveExecutor
    {
        private Command WalkOffLedge(Player actor, Observation frame, Room room, HashSet<IntVector2> seen,
            Rect view, PrimitiveStep step, IntVector2 from, IntVector2 to)
        {
            int side=Math.Sign(to.x-from.x);
            if (Math.Abs(to.x-from.x)!=2 || to.y<0 || PrimitiveGrid.StepLanding(from,side,frame.physics,
                p=>ObserveTile(room,p,seen,view),p=>room.GetTile(p))!=to.y)
            {
                End("blocked","ledge_descent_changed",frame.tick);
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
                if (!actor.standing || Math.Abs(frame.footX-center)>7f || Math.Abs(frame.x-center)>7f ||
                    Math.Abs(frame.vx)>5f || Math.Abs(frame.footVx)>5f)
                {
                    receipt.phase="aligning_edge_drop";
                    return new Command{x=Steer(actor,center,false),y=actor.standing?0:1};
                }
                launched=true;
                launchTick=frame.tick;
            }
            if (frame.footY<from.y*20f) detached=true;
            if (!detached)
            {
                receipt.phase="leaving_ledge";
                return new Command{x=side};
            }
            receipt.phase="falling";
            if (frame.grounded && Supported(actor,frame,room,to,"floor"))
            {
                if (!BodyNear(actor,frame,room,to,"floor",LandingTolerance(frame.physics)))
                    Replan("native_support_changed",actor,frame,room,seen,view,frame.physics);
                else if (TrySettle(actor,frame,room,seen,view,step,true))
                    return Continue(actor,frame,room,seen,view,step);
                return new Command();
            }
            // Brake towards the inside of the outer tile before rear contact.
            return new Command{x=Steer(actor,room.MiddleOfTile(to).x-side*4f,true,1.5f)};
        }
    }
}
