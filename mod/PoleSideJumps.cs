using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal sealed partial class PrimitiveGrid
    {
        // Player.Jump on a vertical pole gives both chunks more horizontal
        // speed than a standing run. Only extend beyond the ordinary envelope
        // where the connected trajectory actually reaches the landing.
        private IEnumerable<PrimitiveEdge> PoleSideJumps(PrimitiveNode from)
        {
            foreach(var tip in TipGrips(from)) yield return tip;
            var center = room.MiddleOfTile(from.tile);
            var rear = center - Vector2.up * (physics.bodyLength * .5f);
            if (!ChunkClear(rear, physics.rearRadius, false) ||
                !ChunkClear(rear + Vector2.up * physics.bodyLength, physics.headRadius, false)) yield break;
            for (int side = -1; side <= 1; side += 2)
            {
                var corner=CornerJump(from,side);
                if (corner!=null) yield return corner;
                if (OrdinaryJump.Profile(physics) && PoleSpan.Clear(from.tile,side,knownTile,readTile))
                {
                    var far=new PrimitiveNode(from.tile+new IntVector2(7*side,-2),"beam");
                    if (At(far.tile).Contains(far))
                    {
                        var span=Edge("JumpTo",from,far,43,24,1);
                        span.step.launchMode="pole_span";
                        yield return span;
                    }
                }
                int row=OrdinaryJump.Profile(physics)?HangingSpan.CatchRow(from.tile,side,knownTile,readTile):-1;
                if(row>=0)
                {
                    var grip=new PrimitiveNode(new IntVector2(from.tile.x+6*side,row),"beam");
                    if (At(grip.tile).Contains(grip))
                    {
                        var hop=Edge("JumpTo",from,grip,38,23,1);
                        hop.step.launchMode="hanging_span";
                        yield return hop;
                    }
                }
                var aperture = PoleAperture(from, side);
                if (aperture != null) yield return aperture;
                var lip = from.tile + new IntVector2(side * 2, 1);
                if (Corridor(lip) && Floor(lip) && Ledge(from, new PrimitiveNode(lip, "floor")))
                {
                    int ticks = PoleLip(rear, lip, side);
                    if (ticks > 0)
                    {
                        var entry = Edge("JumpTo", from, new PrimitiveNode(lip, "corridor"), ticks + 8, ticks);
                        entry.step.launchMode = entry.step.InferredLaunchMode();
                        entry.step.inward = new[] { side, 0 };
                        yield return entry;
                    }
                }
                var state = physics.BeginFlight(2, rear, side, 0f);
                int budget = physics.FlightBudget(state);
                for (int t = 1; t <= budget; t++)
                {
                    physics.AdvanceFlight(state, 0, null);
                    if (state.rearVelocity.y < 0f)
                    {
                        var foot = room.GetTilePosition(state.previousRear - Vector2.up * physics.rearRadius);
                        float plane = foot.y * 20f + physics.rearRadius;
                        var below = foot + new IntVector2(0,-1);
                        if (state.rear.y <= plane && Known(below) && Tile(below).Solid)
                        {
                            var target = new PrimitiveNode(foot, "floor");
                            float span = Math.Abs(foot.x - from.tile.x) * 20f;
                            if (foot.y >= from.tile.y || span <= physics.runSpeed * t || !At(foot).Contains(target)) break;
                            // Only bridge a gap to a platform beyond running reach.
                            // Leave space to brake and reject a narrow isolated post.
                            var forward = new IntVector2(side, 0);
                            if (!At(foot + forward).Contains(new PrimitiveNode(foot + forward, "floor")) ||
                                !Floor(foot + forward)) break;
                            var near = foot - forward;
                            while (Math.Abs(near.x - from.tile.x) * 20f > physics.runSpeed * t &&
                                At(near).Contains(new PrimitiveNode(near, "floor"))) near -= forward;
                            if (!Open(near) || !Open(near + new IntVector2(0,-1)) || Floor(near)) break;
                            float fraction = Mathf.InverseLerp(state.previousRear.y, state.rear.y, plane);
                            var r = Vector2.Lerp(state.previousRear, state.rear, fraction);
                            var h = Vector2.Lerp(state.previousHead, state.head, fraction);
                            if (room.GetTilePosition(r) != foot || !SweepChunks(state.previousHead,h,state.previousRear,r)) break;
                            var edge = Edge("JumpTo", from, target, t + 8, t);
                            edge.step.launchMode = edge.step.InferredLaunchMode();
                            yield return edge;
                            break;
                        }
                    }
                    if (!SweepChunks(state.previousHead,state.preConnectionHead,state.previousRear,state.preConnectionRear) ||
                        !SweepChunks(state.preConnectionHead,state.head,state.preConnectionRear,state.rear)) break;
                }
            }
        }

        private int PoleLip(Vector2 rear, IntVector2 lip, int side)
        {
            var target = room.MiddleOfTile(lip);
            float face = target.x - side * 10f;
            var axis = new Vector2(side, 0);
            var state = physics.BeginFlight(2, rear, side, 0f);
            var roof = lip + new IntVector2(0,1);
            var outsideRoof = roof - new IntVector2(side,0);
            var poleRoof = outsideRoof - new IntVector2(side,0);
            if (!Known(roof) || !Known(outsideRoof) || !Known(poleRoof) ||
                !Tile(roof).Solid || !Tile(outsideRoof).Solid || !Tile(poleRoof).Solid) return 0;
            float ceiling = roof.y * 20f - physics.headRadius;
            Action<PhysicsProfile.FlightState,bool> resolve = (current, after) => {
                if (after) return;
                if (current.head.y > ceiling)
                {
                    current.head.y = ceiling;
                    current.headVelocity.y = 0;
                }
                current.rear = LedgeWallContact(current.rear, physics.rearRadius, lip.x, face, side);
            };
            for (int t = 1; t <= physics.FlightBudget(state); t++)
            {
                physics.AdvanceFlight(state, 0, resolve);
                var head = state.head;
                var tail = state.rear;
                head.y = Math.Min(head.y, ceiling);
                tail = LedgeWallContact(tail, physics.rearRadius, lip.x, face, side);
                if (!SweepChunks(state.previousHead,state.preConnectionHead,state.previousRear,state.preConnectionRear) ||
                    !SweepChunks(state.preConnectionHead,head,state.preConnectionRear,tail)) break;
                if ((head.x-face)*side >= -physics.headRadius && head.y >= lip.y*20f + physics.headRadius &&
                    tail.y < lip.y*20f && Math.Abs(tail.x - (face-side*physics.rearRadius)) <= CaptureEpsilon &&
                    CapturePose(head,tail,axis) && SweepChunks(head,target,head-axis*physics.bodyLength,target-axis*physics.bodyLength))
                    return t;
                if (head.y < lip.y*20f && state.headVelocity.y <= 0f) break;
                state.head = head;
                state.rear = tail;
            }
            return 0;
        }
    }
}
