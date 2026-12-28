using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal sealed partial class PrimitiveGrid
    {
        // Climbing all the way onto a free tip changes the native jump to a
        // standing impulse one cell above the last vertical beam.
        private IEnumerable<PrimitiveEdge> TipGrips(PrimitiveNode from)
        {
            // Only the ordinary dry profile has native tip launch/capture replays.
            if (!OrdinaryJump.VerticalProfile(physics)) yield break;
            var cap = from.tile + new IntVector2(0, 1);
            if (!Open(cap) || Tile(cap).verticalBeam || Tile(cap).horizontalBeam ||
                !HeadClear(cap) || !Known(from.tile + new IntVector2(0,-1)) ||
                !Tile(from.tile + new IntVector2(0,-1)).verticalBeam) yield break;
            var rear = room.MiddleOfTile(cap);
            var head = rear + Vector2.up * physics.bodyLength;
            var ascent = new HashSet<IntVector2>(TileComparer.Instance);
            if (!SweepChunks(room.MiddleOfTile(from.tile), head,
                room.MiddleOfTile(from.tile) - Vector2.up * physics.bodyLength, rear, ascent)) yield break;
            int hold = Math.Max(1, Mathf.CeilToInt(physics.jumpHoldBoost / physics.jumpBoostDecay));
            // A native upward grab catches the underside of a suspended
            // pole after one free body length and one jump from the tip.
            var up = new IntVector2(0,1);
            var high = cap + up + up + up;
            if (Open(high) && !Tile(high).verticalBeam && !Tile(high).horizontalBeam) high += up;
            var pole = new PrimitiveNode(high, "beam");
            if (Open(cap+up) && !Tile(cap+up).verticalBeam && !Tile(cap+up).horizontalBeam &&
                Open(cap+up+up) && !Tile(cap+up+up).verticalBeam && !Tile(cap+up+up).horizontalBeam &&
                Open(high) && Tile(high).verticalBeam && Open(high+up) && Tile(high+up).verticalBeam &&
                At(high).Contains(pole))
            {
                var path = new HashSet<IntVector2>(ascent, TileComparer.Instance);
                var grip = room.MiddleOfTile(high);
                if (SweepChunks(head, grip, rear, grip - Vector2.up * physics.bodyLength, path))
                {
                    var edge = Edge("JumpTo",from,pole,48,high.y-from.tile.y == 5 ? 16 : 14,5);
                    edge.step.launchMode = "beam_tip";
                    edge.step.tipClearance = new List<IntVector2>(path).ToArray();
                    yield return edge;
                }
            }
            for (int side = -1; side <= 1; side += 2)
            {
                var bank = PoleBankJump(from, side, ascent);
                if (bank != null) yield return bank;
                var aperture = TipMouthJump(from, side, ascent);
                if (aperture != null) yield return aperture;
                var path = new HashSet<IntVector2>(ascent, TileComparer.Instance);
                var flight = physics.BeginBeamJump(rear, side);
                int budget = physics.FlightBudget(flight);
                for (int tick = 1; tick <= budget; ++tick)
                {
                    physics.AdvanceFlight(flight, hold, null);
                    if (!SweepChunks(flight.previousHead,flight.preConnectionHead,flight.previousRear,flight.preConnectionRear,path) ||
                        !SweepChunks(flight.preConnectionHead,flight.head,flight.preConnectionRear,flight.rear,path)) break;
                    var at = room.GetTilePosition(flight.head);
                    if (at.y < from.tile.y)
                    {
                        var lower=FallingBar(from,side,hold,tick,budget,flight,path);
                        if (lower!=null) yield return lower;
                        break;
                    }
                    if (!Open(at)) break;
                    bool vertical = Tile(at).verticalBeam;
                    if (!vertical && !Tile(at).horizontalBeam) continue;
                    if (tick <= hold || Math.Abs(at.x - from.tile.x) < 2) break;
                    var target = new PrimitiveNode(at, vertical ? "beam" : "horizontalBeam");
                    if (!At(at).Contains(target)) break;
                    var axis = new IntVector2(side,0);
                    if (vertical)
                    {
                        if (at.y <= from.tile.y || !Open(at + new IntVector2(0,1)) ||
                            !Tile(at + new IntVector2(0,1)).verticalBeam) break;
                    }
                    else if (flight.headVelocity.y >= 0 || !Open(at-axis) || !Tile(at-axis).horizontalBeam ||
                        !Open(at+axis) || !Tile(at+axis).horizontalBeam) break;
                    var snap = room.MiddleOfTile(at);
                    if (!SweepChunks(flight.head,snap,flight.rear,snap-Vector2.up*physics.bodyLength,path)) break;
                    var edge = Edge("JumpTo",from,target,tick+32,tick,hold);
                    edge.step.launchMode = "beam_tip";
                    edge.step.tipClearance = new List<IntVector2>(path).ToArray();
                    yield return edge;
                    break;
                }
            }
        }
    }
}
