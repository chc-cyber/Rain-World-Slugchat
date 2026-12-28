using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal static class RunningDescent
    {
        internal const string Mode = "running_descent";

        // A flat run ends in a one-tile lower tread, a single open shaft
        // and a landing level with the tread. A descending approach is
        // usable only if it levels out for at least four full columns.
        internal static bool Find(Room room, IntVector2 from, int d, Func<IntVector2,bool> known,
            Func<IntVector2,Room.Tile> read, out IntVector2 to)
        {
            to = from;
            if (Math.Abs(d) != 1) return false;
            int flat = 0, y = from.y;
            for (int i = 0; i <= 10; i++)
            {
                var p = new IntVector2(from.x + i*d,y);
                var below = p + new IntVector2(0,-1);
                if (!Air(p,known,read) || !Air(p + new IntVector2(0,1),known,read) ||
                    !Dry(below,known,read)) return false;
                if (read(below).Terrain == Room.Tile.TerrainType.Solid)
                {
                    flat++;
                    continue;
                }
                var baseTile = below + new IntVector2(0,-1);
                if (i == 0 || !Dry(baseTile,known,read) || read(baseTile).Terrain != Room.Tile.TerrainType.Solid)
                    return false;
                if (flat >= 4 && Air(below,known,read))
                {
                    for (int k = 1; k <= 2; k++)
                    {
                        var foot = below + new IntVector2(k*d,0);
                        for (int h = 0; h <= 2; h++)
                            if (!Air(foot + new IntVector2(0,h),known,read)) return false;
                        var support = foot + new IntVector2(0,-1);
                        if (!Dry(support,known,read) || read(support).Terrain != (k == 1 ?
                            Room.Tile.TerrainType.Air : Room.Tile.TerrainType.Solid)) return false;
                        to = foot;
                    }
                    return true;
                }
                if (from.y - y >= 2 || !Air(below,known,read) &&
                    (read(below).Terrain != Room.Tile.TerrainType.Slope ||
                     !NativeMovement.ContinuousFloor(room,p-new IntVector2(d,0),below,known,read))) return false;
                y--;
                flat = 0;
            }
            return false;
        }

        private static bool Dry(IntVector2 p, Func<IntVector2,bool> known, Func<IntVector2,Room.Tile> read)
        { return known(p) && !read(p).AnyWater && !read(p).wormGrass; }

        private static bool Air(IntVector2 p, Func<IntVector2,bool> known, Func<IntVector2,Room.Tile> read)
        { return Dry(p,known,read) && read(p).Terrain == Room.Tile.TerrainType.Air; }
    }

    internal sealed partial class PrimitiveGrid
    {
        private PrimitiveEdge RunningDescentEdge(PrimitiveNode from, int d)
        {
            IntVector2 end;
            if (!OrdinaryJump.Profile(physics) ||
                !RunningDescent.Find(room,from.tile,d,knownTile,readTile,out end)) return null;
            var to = new PrimitiveNode(end,"floor");
            if (!At(end).Contains(to)) return null;
            var edge = Edge("Walk",from,to,Math.Abs(from.tile.x-end.x)*20f/physics.runSpeed);
            edge.step.launchMode = RunningDescent.Mode;
            return edge;
        }
    }

    internal sealed partial class PrimitiveExecutor
    {
        private Command ExecuteRunningDescent(Player actor, Observation frame, Room room, HashSet<IntVector2> seen,
            Rect view, PrimitiveStep step, IntVector2 from, IntVector2 to, int direction)
        {
            if (TrySettle(actor, frame, room, seen, view, step, false))
                return Continue(actor, frame, room, seen, view, step);
            var rear = actor.bodyChunks[1];
            float remaining = (room.MiddleOfTile(to).x - rear.pos.x) * direction;
            if (!actor.standing && frame.grounded && remaining > 105 && frame.bodyMode == "Crawl" &&
                KnownOpen(room,room.GetTilePosition(rear.pos) + new IntVector2(0,1),seen,view) &&
                KnownOpen(room,room.GetTilePosition(actor.mainBodyChunk.pos) + new IntVector2(0,1),seen,view))
            {
                receipt.phase = "standing_for_descent";
                return new Command { x = direction, y = 1 };
            }
            // Check speed on supported runway, before momentum commits either chunk.
            if (remaining >= 70 && remaining <= 90 &&
                (!frame.grounded || !actor.standing || rear.vel.x * direction < 3.6f))
            {
                Replan("running_descent_speed_lost", actor, frame, room, seen, view, frame.physics, step);
                return new Command();
            }
            if (remaining < -10 || rear.pos.y < to.y * 20f || frame.tick - stepTick > 80)
            {
                Replan("running_descent_deviated", actor, frame, room, seen, view, frame.physics, step);
                return new Command();
            }
            receipt.phase = RunningDescent.Mode;
            return new Command { x = direction };
        }
    }
}
