using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal sealed partial class PrimitiveGrid
    {
        // Continue the existing swept tip jump below the source. Stop at
        // the first possible grip, even if it is not a safe receiving bar.
        private PrimitiveEdge FallingBar(PrimitiveNode from, int side, int hold, int tick, int budget,
            PhysicsProfile.FlightState flight, HashSet<IntVector2> path)
        {
            for (;tick<=budget;++tick)
            {
                var at=room.GetTilePosition(flight.head);
                if (flight.headVelocity.y>=0 || flight.headVelocity.y < -22f || !Open(at) || Tile(at).verticalBeam)
                    return null;
                if (Tile(at).horizontalBeam)
                {
                    var axis=new IntVector2(side,0);
                    var to=new PrimitiveNode(at,"horizontalBeam");
                    if (!At(at).Contains(to) || !Open(at-axis) || Tile(at-axis).horizontalBeam ||
                        !Open(at+axis) || !Tile(at+axis).horizontalBeam ||
                        !Open(at+axis+axis) || !Tile(at+axis+axis).horizontalBeam)
                        return null;
                    var snap=room.MiddleOfTile(at);
                    if (!SweepChunks(flight.head,snap,flight.rear,snap-Vector2.up*physics.bodyLength,path))
                        return null;
                    var edge=Edge("JumpTo",from,to,tick+32,tick,hold);
                    edge.step.launchMode="beam_tip";
                    edge.step.tipClearance=new List<IntVector2>(path).ToArray();
                    return edge;
                }
                physics.AdvanceFlight(flight,hold,null);
                if (!SweepChunks(flight.previousHead,flight.preConnectionHead,flight.previousRear,flight.preConnectionRear,path) ||
                    !SweepChunks(flight.preConnectionHead,flight.head,flight.preConnectionRear,flight.rear,path)) return null;
            }
            return null;
        }
    }

    internal sealed partial class PrimitiveExecutor
    {
        private bool ReceivingBar(Room room, IntVector2 to, int side, HashSet<IntVector2> seen, Rect view)
        {
            if (side == 0) return false;
            for (int i = -1; i <= 2; ++i)
            {
                var tile = to + new IntVector2(i * side, 0);
                if (!KnownOpen(room,tile,seen,view) || room.GetTile(tile).horizontalBeam != (i >= 0))
                    return false;
            }
            return !room.GetTile(to).verticalBeam;
        }
    }
}
