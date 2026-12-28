using System;
using System.Collections.Generic;
using UnityEngine;
using RWCustom;

namespace Slugchat
{
    // Empirical ordinary-profile jumps, mirrored in the direction of travel.
    // Clearance includes the rise, the ledge crawl and the receiving runway.
    internal static class RunningGap
    {
        internal static bool Clear(IntVector2 from, int side, bool grip,
            Func<IntVector2,bool> known, Func<IntVector2,Room.Tile> read)
        {
            int span=grip?5:4;
            if (side==0) return false;
            for (int dx=0; dx<=span+2; dx++)
            {
                int low=dx==0 ? -1 : dx<span ? (grip ? 0 : -1) : grip ? 1 : -2;
                int high=grip ? 3 : dx==0 ? 1 : 2;
                for (int dy=low; dy<=high; dy++)
                {
                    var p=from+new IntVector2(side*dx,dy);
                    if (!known(p)) return false;
                    var tile=read(p);
                    if (tile.AnyWater || tile.wormGrass) return false;
                    if (dx==0 && dy==-1 || dx>=span && dy==low)
                    {
                        if (!tile.Solid && !(grip && dx>span && tile.Terrain==Room.Tile.TerrainType.Floor)) return false;
                    }
                    else if (tile.Terrain!=Room.Tile.TerrainType.Air || tile.horizontalBeam ||
                        tile.verticalBeam!=(grip && dx==span && dy>=2)) return false;
                }
            }
            return true;
        }
    }

    internal sealed partial class PrimitiveGrid
    {
        private PrimitiveEdge RunningJump(PrimitiveNode from,int side)
        {
            var gap=from.tile+new IntVector2(side,-1);
            if (!Known(gap) || Tile(gap).Terrain!=Room.Tile.TerrainType.Air) return null;
            for (int variant=0; variant<2; ++variant)
            {
                bool grip=variant==0;
                var at=from.tile+new IntVector2(side*(grip?5:4),grip?2:-1);
                var to=new PrimitiveNode(at,grip?"beam":"floor");
                if (!Known(at) || !At(at).Contains(to) || !RunningGap.Clear(from.tile,side,grip,Known,Tile)) continue;
                var edge=Edge("JumpTo",from,to,grip?52:34,grip?32:17,grip?6:2);
                edge.step.launchMode="running_grip";
                return edge;
            }
            return null;
        }

        internal Vector2 RunningTakeoffOrigin(IntVector2 from, int side, bool uphill)
        {
            bool slopeLip = FloorSlope(from) || FloorSlope(from + new IntVector2(0, -1));
            float takeoffX = room.MiddleOfTile(from).x + (slopeLip ? side * 4f : side * 6f);
            float takeoffY = from.y * 20f + physics.rearRadius;
            if (slopeLip)
            {
                float rearPlane;
                float rearProbeX = room.MiddleOfTile(from).x - side * physics.rearRadius;
                if (NativeMovement.TryFloorBoundary(room, from, rearProbeX, knownTile, out rearPlane, readTile))
                    takeoffY = rearPlane + physics.rearRadius;
                else
                    takeoffY -= 3f;
                if (uphill)
                    takeoffY = Math.Max(takeoffY, from.y * 20f + physics.rearRadius - 4f);
            }
            return new Vector2(takeoffX, takeoffY);
        }

        private IEnumerable<PrimitiveEdge> RunningLedge(PrimitiveNode from, int side)
        {
            if (from.support != "floor" || side == 0 || !OrdinaryJump.Profile(physics) || !HeadClear(from.tile)) yield break;
            if (FloorSlope(from.tile) && At(from.tile + new IntVector2(0, 1)).Exists(n => n.support == "floor")) yield break;
            bool slopeLip = FloorSlope(from.tile) || FloorSlope(from.tile + new IntVector2(0, -1));
            var back1 = from.tile + new IntVector2(-side, 0);
            if (!ContinuousFloor(back1, from.tile))
            {
                var highBack = from.tile + new IntVector2(-side, 1);
                var lowBack = from.tile + new IntVector2(-side, -1);
                if (slopeLip && ContinuousFloor(highBack, from.tile))
                    back1 = highBack;
                else if (ContinuousFloor(lowBack, from.tile))
                    back1 = lowBack;
                else
                    yield break;
            }
            bool uphill = back1.y < from.tile.y;
            bool back1Slope = FloorSlope(back1) || FloorSlope(back1 + new IntVector2(0, -1));
            var back2 = back1 + new IntVector2(-side, 0);
            if (!ContinuousFloor(back2, back1))
            {
                var lowBack2 = back1 + new IntVector2(-side, -1);
                var highBack2 = back1 + new IntVector2(-side, 1);
                if (ContinuousFloor(lowBack2, back1))
                    back2 = lowBack2;
                else if (back1Slope && ContinuousFloor(highBack2, back1))
                    back2 = highBack2;
                else
                    yield break;
            }
            if (!Open(back1) || !HeadClear(back1) || !Open(back2) || !HeadClear(back2))
                yield break;
            var ahead = from.tile + new IntVector2(side, 0);
            if (!Open(ahead) || ContinuousFloor(from.tile, ahead)) yield break;

            var origin = RunningTakeoffOrigin(from.tile, side, uphill);
            int maxHold = Math.Max(1, Mathf.CeilToInt(physics.jumpHoldBoost / physics.jumpBoostDecay));

            for (int dy = 1; dy <= 3; dy++)
            {
                int y = from.tile.y + dy;
                if (y < 0 || y >= room.TileHeight) continue;
                for (int dx = 2; dx <= 6; dx++)
                {
                    int x = from.tile.x + side * dx;
                    if (x < 0 || x >= room.TileWidth) continue;
                    var to = new PrimitiveNode(new IntVector2(x, y), "floor");
                    if (!At(to.tile).Contains(to) || !Ledge(from, to)) continue;
                    int standingFlight;
                    IntVector2 standingAxis;
                    if (ContactLedgeTrajectory(from, to, maxHold, out standingFlight, out standingAxis)) continue;
                    for (int hold = maxHold; hold >= 1; hold--)
                    {
                        int flight;
                        IntVector2 captureAxis;
                        if (!ContactLedgeTrajectory(from, to, hold, out flight, out captureAxis, origin, true))
                            continue;
                        var edge = Edge("JumpTo", from, to, flight + 24, flight, hold);
                        edge.step.launchMode = "running_ledge";
                        edge.step.inward = new[] { captureAxis.x, captureAxis.y };
                        yield return edge;
                        break;
                    }
                }
            }

            for (int dy = -3; dy <= 0; dy++)
            {
                int y = from.tile.y + dy;
                if (y < 0 || y >= room.TileHeight) continue;
                for (int dx = 3; dx <= 7; dx++)
                {
                    int x = from.tile.x + side * dx;
                    if (x < 0 || x >= room.TileWidth) continue;
                    if (dx == 4 && dy == -1 && RunningGap.Clear(from.tile, side, false, Known, Tile)) continue;
                    var to = new PrimitiveNode(new IntVector2(x, y), "floor");
                    if (!At(to.tile).Contains(to) || !Floor(to.tile) || !HeadClear(to.tile)) continue;
                    int standingFlight;
                    if (Trajectory(from, to, false, maxHold, out standingFlight)) continue;
                    for (int hold = maxHold; hold >= 1; hold--)
                    {
                        int flight;
                        if (!RunningFloorTrajectory(to, origin, side, hold, out flight)) continue;
                        var edge = Edge("JumpTo", from, to, flight + 22, flight, hold);
                        edge.step.launchMode = "running_floor";
                        yield return edge;
                        break;
                    }
                }
            }

            for (int dy = -2; dy <= 3; dy++)
            {
                int y = from.tile.y + dy;
                if (y < 0 || y >= room.TileHeight) continue;
                for (int dx = 3; dx <= 7; dx++)
                {
                    int x = from.tile.x + side * dx;
                    if (x < 0 || x >= room.TileWidth) continue;
                    if (dx == 5 && dy == 2 && RunningGap.Clear(from.tile, side, true, Known, Tile)) continue;
                    var tilePos = new IntVector2(x, y);
                    var vBeam = new PrimitiveNode(tilePos, "beam");
                    if (At(tilePos).Contains(vBeam))
                    {
                        int standingFlight;
                        IntVector2 standingAxis;
                        if (!BeamCaptureTrajectory(from, vBeam, maxHold, out standingFlight, out standingAxis))
                        {
                            int chosenHold;
                            int flight = ResolveBeamHold(physics, room, tilePos,
                                () => physics.BeginRunningJump(origin, side), maxHold,
                                p => Known(p) && !Tile(p).verticalBeam,
                                (h0, h1, r0, r1) => SweepChunks(h0, h1, r0, r1),
                                out chosenHold, Open, false);
                            if (flight > 0)
                            {
                                var edge = Edge("JumpTo", from, vBeam, flight + 22, flight, chosenHold);
                                edge.step.launchMode = "running_beam";
                                edge.step.inward = new[] { 0, 1 };
                                yield return edge;
                            }
                        }
                    }
                    var hBeam = new PrimitiveNode(tilePos, "horizontalBeam");
                    if (At(tilePos).Contains(hBeam))
                    {
                        int standingFlight;
                        if (!Trajectory(from, hBeam, false, maxHold, out standingFlight))
                        {
                            for (int hold = maxHold; hold >= 1; hold--)
                            {
                                int flight;
                                if (!RunningHorizontalBeamTrajectory(hBeam, origin, side, hold, out flight)) continue;
                                var edge = Edge("JumpTo", from, hBeam, flight + 22, flight, hold);
                                edge.step.launchMode = "running_beam";
                                edge.step.inward = new[] { 0, 1 };
                                yield return edge;
                                break;
                            }
                        }
                    }
                }
            }
        }

        private bool RunningFloorTrajectory(PrimitiveNode to, Vector2 origin, int side, int hold, out int flight)
        {
            trajectoryChecks++;
            flight = 0;
            var state = physics.BeginRunningJump(origin, side);
            int budget = physics.FlightBudget(state);
            float minX = to.tile.x * 20f, maxX = (to.tile.x + 1) * 20f;
            var aheadTile = to.tile + new IntVector2(side, 0);
            bool safeAhead = ContinuousFloor(to.tile, aheadTile) || (Known(aheadTile) && Tile(aheadTile).Solid);
            for (int tick = 1; tick <= budget; tick++)
            {
                physics.AdvanceFlight(state, hold, null);
                bool descending = state.rearVelocity.y <= 0f && state.rear.y <= state.previousRear.y;
                if (descending && state.rear.x >= minX && state.rear.x <= maxX)
                {
                    float plane;
                    if (NativeMovement.TryFloorBoundary(room, to.tile, state.rear.x, knownTile, out plane, readTile))
                    {
                        float prevBottom = state.previousRear.y - physics.rearRadius;
                        float currBottom = state.rear.y - physics.rearRadius;
                        if (prevBottom >= plane - 1f && currBottom <= plane + 1f)
                        {
                            var settledRear = new Vector2(state.rear.x, plane + physics.rearRadius);
                            var settledHead = new Vector2(state.head.x, Math.Max(state.head.y, settledRear.y + 4f));
                            bool headOk = SweepChunks(state.previousHead, state.head, state.previousRear, settledRear);
                            if (headOk && ChunkClear(settledRear, physics.rearRadius, false) &&
                                ChunkClear(settledHead, physics.headRadius, false))
                            {
                                bool nearHalf = (state.rear.x - room.MiddleOfTile(to.tile).x) * side <= 2f;
                                if (safeAhead || nearHalf)
                                {
                                    flight = tick;
                                    return true;
                                }
                                return false;
                            }
                        }
                    }
                }
                if (!SweepChunks(state.previousHead, state.preConnectionHead, state.previousRear, state.preConnectionRear) ||
                    !SweepChunks(state.preConnectionHead, state.head, state.preConnectionRear, state.rear))
                    return false;
                if (state.rearVelocity.y < 0f && state.rear.y < (to.tile.y - 1) * 20f)
                    break;
            }
            return false;
        }

        private bool RunningHorizontalBeamTrajectory(PrimitiveNode to, Vector2 origin, int side, int hold, out int flight)
        {
            trajectoryChecks++;
            flight = 0;
            if (!Known(to.tile) || !Tile(to.tile).horizontalBeam) return false;
            var state = physics.BeginRunningJump(origin, side);
            int budget = physics.FlightBudget(state);
            var destination = room.MiddleOfTile(to.tile);
            for (int tick = 1; tick <= budget; tick++)
            {
                physics.AdvanceFlight(state, hold, null);
                if (!SweepChunks(state.previousHead, state.preConnectionHead, state.previousRear, state.preConnectionRear) ||
                    !SweepChunks(state.preConnectionHead, state.head, state.preConnectionRear, state.rear))
                    return false;
                if (room.GetTilePosition(state.head) == to.tile)
                {
                    if (!SweepChunks(state.head, destination, state.rear, state.rear))
                        return false;
                    flight = tick;
                    return true;
                }
                if (state.rearVelocity.y < 0f && state.head.y < (to.tile.y - 1) * 20f)
                    break;
            }
            return false;
        }
    }

    internal sealed partial class PrimitiveExecutor
    {
        private Command RunningLaunch(Player actor,Observation frame,Room room,HashSet<IntVector2> seen,
            Rect view,PrimitiveStep step,IntVector2 from,IntVector2 to,int side)
        {
            bool grip=step.toSupport=="beam";
            if (!launched)
            {
                if (!OrdinaryJump.Profile(frame.physics) ||
                    to!=from+new IntVector2(side*(grip?5:4),grip?2:-1) ||
                    !RunningGap.Clear(from,side,grip,p=>ObserveTile(room,p,seen,view),p=>room.GetTile(p)))
                { End("blocked","running_gap_changed",frame.tick);return new Command(); }
                float center=room.MiddleOfTile(from).x;
                float offset=(frame.x-center)*side;
                float speed=frame.vx*side;
                if (!frame.grounded)
                {
                    if (receipt.phase!="waiting_for_running_support") jumpReadySince=frame.tick;
                    receipt.phase="waiting_for_running_support";
                    if (frame.tick-jumpReadySince<LaunchWindow && frame.tick-stepTick<=32) return new Command();
                }
                if (!frame.grounded || offset>11f || offset< -24f || frame.tick-stepTick>32)
                { Replan("running_start_lost",actor,frame,room,seen,view,frame.physics,step);return new Command(); }
                receipt.phase="running_start";
                if (!actor.standing) return new Command{y=1};
                if (offset>2 && speed<2.5f) return new Command{x=-side};
                if (offset<6 || speed<3.5f) return new Command{x=side};
                if (speed>4.5f || frame.footVx*side<3f || frame.footVx*side>4.5f ||
                    Math.Abs(frame.x-frame.footX)>4 || Math.Abs(frame.footY-from.y*20-8)>2)
                { Replan("running_takeoff_unstable",actor,frame,room,seen,view,frame.physics,step);return new Command(); }
                if (frame.canJump<=0 || frame.jumpStun!=0 || ActorInputReceipt.Keys(frame).jump)
                    return new Command();
                launched=true; launchTick=frame.tick; held=1; launchInput=null;
                receipt.phase="launch";
                return new Command{x=side,jump=true};
            }
            long age=frame.tick-launchTick;
            if (!frame.grounded) detached=true;
            if (age>step.flightTicks+5 || BeamPose(frame)) return null;
            if (!detached && age>=LaunchWindow) return null;
            if (detached && frame.grounded)
            {
                if (!grip && (frame.footX-room.MiddleOfTile(to).x)*side>=-6f) return null;
                if (grip && frame.animation!="LedgeCrawl" && frame.animation!="StandUp") return null;
            }
            receipt.phase="running_flight";
            return new Command{x=side,y=1,jump=held++<step.holdFrames && HasStepInput(frame.tick)};
        }

        private Command RunningLedgeLaunch(Player actor, Observation frame, Room room, HashSet<IntVector2> seen,
            Rect view, PrimitiveStep step, IntVector2 from, IntVector2 to, int side)
        {
            if (!launched)
            {
                bool validTarget;
                if (step.launchMode == "running_floor")
                    validTarget = KnownFloor(room, to, seen, view);
                else if (step.launchMode == "running_beam")
                    validTarget = step.toSupport == "horizontalBeam" ? room.GetTile(to).horizontalBeam : room.GetTile(to).verticalBeam;
                else
                {
                    var wall = to + new IntVector2(0, -1);
                    validTarget = KnownTile(room, wall, seen, view) && room.GetTile(wall).Solid;
                }
                if (!OrdinaryJump.Profile(frame.physics) || side == 0 ||
                    !KnownOpen(room, to, seen, view) || !validTarget)
                { End("blocked", step.launchMode + "_changed", frame.tick); return new Command(); }
                bool slopeLip = NativeMovement.FloorSlope(room, from) || NativeMovement.FloorSlope(room, from + new IntVector2(0, -1));
                float center = room.MiddleOfTile(from).x;
                float offset = (frame.x - center) * side;
                float speed = frame.vx * side;
                if (!frame.grounded)
                {
                    if (receipt.phase != "waiting_for_running_support") jumpReadySince = frame.tick;
                    receipt.phase = "waiting_for_running_support";
                    if (frame.tick - jumpReadySince < LaunchWindow && frame.tick - stepTick <= 48) return new Command();
                }
                if (!frame.grounded || offset > (slopeLip ? 14f : 11f) || offset < -36f || frame.tick - stepTick > 48)
                { Replan("running_start_lost", actor, frame, room, seen, view, frame.physics, step); return new Command(); }
                receipt.phase = "running_start";
                float launchOffset = slopeLip ? 0f : 6f;
                float minSpeed = slopeLip ? 3.1f : 3.5f;
                float backupStop = -18f;
                if (!actor.standing) return new Command { y = 1 };
                if (offset > backupStop && (speed <= 0.1f || offset > launchOffset - 4f && speed < 2.5f))
                    return new Command { x = -side };
                if (offset < launchOffset || speed < minSpeed)
                    return new Command { x = side };
                if (frame.canJump <= 0 || frame.jumpStun != 0 || ActorInputReceipt.Keys(frame).jump)
                    return new Command { x = side };
                launched = true; launchTick = frame.tick; held = 1; launchInput = null;
                receipt.phase = "launch";
                return new Command { x = side, jump = true };
            }
            long age = frame.tick - launchTick;
            if (!frame.grounded) detached = true;
            if (age > step.flightTicks + 8 || (!detached && age >= LaunchWindow))
                return null;
            if (step.launchMode == "running_floor")
            {
                if (detached && frame.grounded && (frame.footX - room.MiddleOfTile(to).x) * side >= -6f)
                    return null;
            }
            else if (step.launchMode == "running_beam")
            {
                if (BeamPose(frame)) return null;
            }
            else
            {
                if (frame.animation == "LedgeGrab" || frame.animation == "LedgeCrawl" ||
                    (detached && frame.grounded && room.GetTilePosition(actor.bodyChunks[1].pos).y >= to.y))
                    return null;
            }
            receipt.phase = "running_flight";
            int flyY = step.launchMode == "running_beam" &&
                WantBeamGrip(actor, frame, room, step, from, to, room.MiddleOfTile(to), side, false, false, false) ? 1 : 0;
            return new Command { x = side, y = flyY, jump = held++ < step.holdFrames && HasStepInput(frame.tick) };
        }
    }
}
