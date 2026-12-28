using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal static class PoleCorner
    {
        internal const string Mode = "pole_corner";

        // Jump outward below a capped pole, catch the lower bar, pull up
        // and jump again. Reserve both grips and the entire head sweep.
        internal static bool Clear(IntVector2 from, int d, Func<IntVector2,bool> known, Func<IntVector2,Room.Tile> read)
        {
            if (Math.Abs(d) != 1) return false;
            from+=new IntVector2(0,1);
            for (int i=0; i<=5; i++)
            for (int j=-2; j<=4; j++)
            {
                if (i==0 && j>1) continue;
                var p=from+new IntVector2(i*d,j);
                if (!known(p)) return false;
                var t=read(p);
                if (i==0 && j==1)
                {
                    if (!t.Solid) return false;
                    continue;
                }
                if (!TerrainContact.DryOpen(t) || t.Terrain!=Room.Tile.TerrainType.Air ||
                    t.verticalBeam!=(i==0) || t.horizontalBeam!=(i>0 && (j==1 || j==3))) return false;
            }
            return true;
        }
    }

    internal sealed partial class PrimitiveGrid
    {
        private PrimitiveEdge CornerJump(PrimitiveNode from,int d)
        {
            if (!OrdinaryJump.Profile(physics) || !PoleCorner.Clear(from.tile,d,knownTile,readTile)) return null;
            var end=new PrimitiveNode(from.tile+new IntVector2(4*d,4),"horizontalBeam");
            if (!At(end.tile).Contains(end)) return null;
            var edge=Edge("JumpTo",from,end,45,36,6);
            edge.step.launchMode=PoleCorner.Mode;
            return edge;
        }
    }

    internal sealed partial class PrimitiveExecutor
    {
        private Command ExecuteCorner(Player actor, Observation frame, Room room, HashSet<IntVector2> seen,
            Rect view, PrimitiveStep step, IntVector2 from, IntVector2 to, int d)
        {
            if (!OrdinaryJump.Profile(frame.physics) || to!=from+new IntVector2(4*d,4) ||
                !PoleCorner.Clear(from,d,p=>ObserveTile(room,p,seen,view),p=>room.GetTile(p)))
            { End("blocked","pole_corner_changed",frame.tick); return new Command(); }
            var head=room.GetTilePosition(actor.mainBodyChunk.pos);
            if (!launched)
            {
                if (frame.animation!="ClimbOnBeam" || head.x!=from.x)
                { Replan("pole_corner_support_changed",actor,frame,room,seen,view,frame.physics,step); return new Command(); }
                receipt.phase="aligning_corner";
                float y=frame.y-room.MiddleOfTile(from).y;
                if (y>2.75f) return new Command{y=-1};
                if (y<1.85f || actor.mainBodyChunk.pos.y-actor.mainBodyChunk.lastPos.y<1f || (frame.x-room.MiddleOfTile(from).x)*d<4f || frame.vy<=0f || actor.input[0].jmp)
                    return new Command{x=d,y=1};
                launched=true; launchTick=frame.tick; held=0; launchInput=null;
                receipt.phase="launch";
                return new Command{x=d,y=1,jump=true};
            }
            if (!detached && held==0 && frame.tick-launchTick>11)
            { Replan("pole_corner_missed_bar",actor,frame,room,seen,view,frame.physics,step); return new Command(); }
            if (!detached)
            {
                int offset=(head.x-from.x)*d;
                if (frame.animation=="HangFromBeam" && head.y==from.y+2 && offset>=1 && offset<=5)
                {
                    receipt.phase="turning_on_bar";
                    return new Command{y=held++<2?0:1};
                }
                if (frame.animation=="StandOnBeam" && held>=2 && offset>=1 && offset<=5 && HasStepInput(frame.tick))
                {
                    detached=true; held=1;
                    receipt.phase="jumping_from_bar";
                    return new Command{x=(frame.x-room.MiddleOfTile(to).x)*d < -27f ? d : 0,y=1,jump=true};
                }
                receipt.phase="reaching_lower_bar";
                return new Command{x=frame.tick-launchTick<2?d:0,y=1};
            }
            if (frame.animation=="HangFromBeam" && head==to)
            {
                if (TrySettle(actor,frame,room,seen,view,step,true))
                    return Continue(actor,frame,room,seen,view,step);
                return new Command();
            }
            receipt.phase="reaching_upper_bar";
            return new Command{y=1,jump=held++<step.holdFrames};
        }
    }
}
