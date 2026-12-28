using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    // A low, two-cell-high passage ends above an open shaft. Check both
    // directions separately: dropping onto a bank and jumping back from a bar.
    internal static class PassageLip
    {
        internal static bool Clear(IntVector2 lip, int side, bool rising,
            Func<IntVector2,bool> known, Func<IntVector2,Room.Tile> read)
        {
            if (Math.Abs(side)!=1) return false;
            var edge=lip+new IntVector2(0,-1);
            var tip=lip+new IntVector2(5*side,-2);
            if (!known(edge) || !read(edge).Solid || !known(tip) || !read(tip).horizontalBeam) return false;
            for (int x=-1; x<=6; ++x)
            for (int y=x<=0?-1:rising?-3:-8; y<=(x<=0?2:rising?3:1); ++y)
            {
                var p=lip+new IntVector2(x*side,y);
                if (!known(p)) return false;
                var t=read(p);
                if (t.AnyWater || t.wormGrass) return false;
                if (x<=0 && (y==-1 || y==2) || x>=4 && y==-8)
                {
                    if (!t.Solid && !(x>=6 && y==-8 && t.Terrain==Room.Tile.TerrainType.Floor)) return false;
                }
                else if (t.Terrain!=Room.Tile.TerrainType.Air || t.verticalBeam ||
                    t.horizontalBeam!=(x>=5 && y==-2)) return false;
            }
            return true;
        }
    }

    internal sealed partial class PrimitiveGrid
    {
        private PrimitiveEdge PassageTransfer(PrimitiveNode from,bool rising)
        {
            for(int d=-1;d<=1;d+=2)
            {
                var lip=rising?from.tile+new IntVector2(-5*d,2):from.tile;
                if (!PassageLip.Clear(lip,d,rising,knownTile,readTile)) continue;
                var to=new PrimitiveNode(rising?lip:lip+new IntVector2(4*d,-7),"floor");
                if (!At(to.tile).Contains(to)) continue;
                var edge=Edge(rising?"JumpTo":"DropFromBeam",from,to,rising?55:36,rising?40:24,rising?6:0);
                edge.step.launchMode=rising?"bar_lip":"passage_drop";
                return edge;
            }
            return null;
        }
    }

    internal sealed partial class PrimitiveExecutor
    {
        private Command PassageMove(Player actor,Observation frame,Room room,HashSet<IntVector2> seen,Rect view,
            PrimitiveStep step,IntVector2 from,IntVector2 to,int direction)
        {
            bool up=step.launchMode=="bar_lip";
            int side=up?-direction:direction;
            var lip=up?to:from;
            if (!OrdinaryJump.Profile(frame.physics) || (up?from:to)!=lip+new IntVector2((up?5:4)*side,up?-2:-7) ||
                !PassageLip.Clear(lip,side,up,p=>ObserveTile(room,p,seen,view),p=>room.GetTile(p)))
            { End("blocked","passage_lip_changed",frame.tick);return new Command(); }
            if (!launched)
            {
                var center=room.MiddleOfTile(from);
                float dx=(frame.footX-center.x)*direction;
                receipt.phase="aligning_passage";
                if (up)
                {
                    if (frame.animation=="HangFromBeam") return new Command{y=(held++&1)==0?1:0};
                    if (frame.animation=="GetUpOnBeam" || frame.jumpStun!=0 || actor.input[0].jmp) return new Command();
                    if (frame.animation!="StandOnBeam" || dx>10 || dx< -26 || Math.Abs(frame.footY-center.y)>10f)
                    { Replan("bar_lip_support_changed",actor,frame,room,seen,view,frame.physics,step);return new Command(); }
                    if (dx<4 || frame.vx*direction<2) return new Command{x=direction};
                }
                else
                {
                    if (!frame.grounded && frame.tick-stepTick<LaunchWindow) return new Command();
                    if (!frame.grounded || !Supported(actor,frame,room,from,"floor"))
                    { Replan("passage_drop_support_changed",actor,frame,room,seen,view,frame.physics,step);return new Command(); }
                    if (!actor.standing || Math.Abs(dx)>6 || Math.Abs(frame.footVx)>1)
                        return new Command{x=Steer(actor,center.x,false),y=actor.standing?0:1};
                }
                launched=true;launchTick=frame.tick;held=1;launchInput=null;
                receipt.phase=up?"launch":"leaving_passage";
                return new Command{x=direction,jump=up};
            }
            if (!frame.grounded && !BeamPose(frame)) detached=true;
            if (detached && frame.grounded && Supported(actor,frame,room,to,"floor") &&
                BodyNear(actor,frame,room,to,"floor",LandingTolerance(frame.physics)))
            {
                if ((room.GetTilePosition(actor.bodyChunks[1].pos).x-to.x)*direction<0)
                    return new Command{x=direction};
                if (TrySettle(actor,frame,room,seen,view,step,true)) return Continue(actor,frame,room,seen,view,step);
                return new Command();
            }
            receipt.phase="passage_flight";
            return new Command{x=direction,jump=up && held++<step.holdFrames && HasStepInput(frame.tick)};
        }
    }
}
