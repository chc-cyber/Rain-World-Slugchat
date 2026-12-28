using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal sealed partial class PrimitiveExecutor
    {
        // Native collision owns body shape. The executor observes tile facts.
        private bool ObserveTile(Room room, IntVector2 tile, HashSet<IntVector2> seen, Rect view)
        {
            if (!KnownTile(room, tile, seen, view)) return false;
            bool solid = room.GetTile(tile).Solid, prior;
            if (observedSolids.TryGetValue(tile, out prior) && prior != solid) return false;
            observedSolids[tile] = solid;
            return true;
        }

        private string ObservedTileFailure(Room room, IntVector2 tile, HashSet<IntVector2> seen, Rect view, string location, bool requireOpen = false)
        {
            if (!KnownTile(room, tile, seen, view)) return location + "_unseen";
            if (!ObserveTile(room, tile, seen, view)) return location + "_solidity_changed";
            if (requireOpen && !KnownOpen(room, tile, seen, view))
            {
                var terrain = room.GetTile(tile);
                return location + (terrain.Solid ? "_solid" : terrain.wormGrass ? "_worm_grass" : "_water");
            }
            return null;
        }

        private static bool ObservedGroundContact(Player actor, Room room, HashSet<IntVector2> seen, Rect view)
        {
            foreach (var chunk in actor.bodyChunks)
            {
                if (chunk.ContactPoint.y >= 0) continue;
                var at = room.GetTilePosition(chunk.pos);
                if (KnownFloor(room, at, seen, view)) return true;
                // A native floor contact can be on the adjacent lip under this chunk.
                float radius = Mathf.Max(1f, chunk.rad * chunk.terrainSqueeze);
                int left = Mathf.FloorToInt((chunk.pos.x - radius + 1f) / 20f);
                int right = Mathf.FloorToInt((chunk.pos.x + radius - 1f) / 20f);
                for (int x = left; x <= right; x++)
                    if (x != at.x && KnownFloor(room, new IntVector2(x, at.y), seen, view)) return true;
            }
            return false;
        }

        private string BodySpaceFailure(Player actor, Observation frame, Room room, HashSet<IntVector2> seen, Rect view, float spanMultiplier = 1f)
        {
            if (!BodyValid(actor, frame.physics, room, spanMultiplier)) return "live_body_span_invalid";
            foreach (var chunk in actor.bodyChunks)
            {
                var at = room.GetTilePosition(chunk.pos);
                var failure = ObservedTileFailure(room, at, seen, view, "live_body_center", true);
                if (failure != null) return failure;
                foreach (var offset in Custom.fourDirections)
                {
                    var neighbor = at + offset;
                    if (KnownTile(room, neighbor, seen, view))
                    {
                        if (!ObserveTile(room, neighbor, seen, view)) return "live_body_neighbor_solidity_changed";
                    }
                    else if (CorridorPose(frame) && CorridorContact(room, at)) return "live_body_corridor_neighbor_unseen";
                }
                if (chunk.ContactPoint.y < 0)
                {
                    float radius = Mathf.Max(1f, chunk.rad * chunk.terrainSqueeze);
                    int left = Mathf.FloorToInt((chunk.pos.x - radius + 1f) / 20f), right = Mathf.FloorToInt((chunk.pos.x + radius - 1f) / 20f);
                    for (int x = left; x <= right; x++)
                    {
                        failure = ObservedTileFailure(room, new IntVector2(x, at.y - 1), seen, view, "live_body_contact_tile");
                        if (failure != null) return failure;
                    }
                }
                if (frame.animation == "HangUnderVerticalBeam" && chunk == actor.mainBodyChunk)
                {
                    failure = ObservedTileFailure(room, at + new IntVector2(0, 1), seen, view, "live_body_overhead_beam_tile");
                    if (failure != null) return failure;
                }
            }
            return null;
        }

        private string MotionFailure(Player actor, Observation frame, Room room, HashSet<IntVector2> seen, Rect view,
            PrimitiveStep step, Command input)
        {
            if (!ValidStep(step)) return "live_motion_invalid_step";
            if (step.kind == "Walk" || step.kind == "CrawlCorridor")
            {
                var failure = SurfaceFailure(actor, frame, room, seen, view, step, true);
                if (failure != null) return failure;
            }
            if (step.kind != "Walk" || step.launchMode == RunningDescent.Mode || input.jump || input.x == 0 || !frame.grounded) return null;
            var to = new IntVector2(step.landingTile[0], step.landingTile[1]);
            float targetX = room.MiddleOfTile(to).x;
            bool descending = step.fromSupport == "floor" && step.toSupport == "floor" &&
                to.y < step.takeoffTile[1] && input.x == Math.Sign(to.x - step.takeoffTile[0]);
            bool unknownAhead = false;
            foreach (var chunk in actor.bodyChunks)
            {
                if (chunk.ContactPoint.y >= 0) continue;
                float remaining = Math.Max(0f, (targetX - chunk.pos.x) * input.x);
                var at = room.GetTilePosition(chunk.pos + Vector2.right * input.x * Math.Min(frame.physics.runSpeed, remaining));
                var below = at + new IntVector2(0, -1);
                if (KnownTile(room, below, seen, view) && NativeMovement.Floor(room, below) ||
                    KnownTile(room, at, seen, view) && NativeMovement.FloorSlope(room, at)) return null;
                // Match FloorContact's horizontal footprint so Crawl/edge chunks
                // contacting a lip or slope face are not falsely rejected.
                float radius = Mathf.Max(1f, chunk.rad * chunk.terrainSqueeze);
                float projectedX = chunk.pos.x + input.x * Math.Min(frame.physics.runSpeed, remaining);
                int footLeft = Mathf.FloorToInt((projectedX - radius + 1f) / 20f);
                int footRight = Mathf.FloorToInt((projectedX + radius - 1f) / 20f);
                for (int x = footLeft; x <= footRight; x++)
                {
                    var probe = new IntVector2(x, at.y);
                    var probeBelow = new IntVector2(x, at.y - 1);
                    if (x == at.x) continue;
                    if (KnownTile(room, probeBelow, seen, view) && NativeMovement.Floor(room, probeBelow) ||
                        KnownTile(room, probe, seen, view) && NativeMovement.FloorSlope(room, probe)) return null;
                }
                // A jump can hand off on native rear contact with the near
                // corner of the first tread. The center has not crossed the
                // seam yet. Only continue toward the adjacent verified tread.
                var start = new IntVector2(step.takeoffTile[0], step.takeoffTile[1]);
                if (chunk == actor.bodyChunks[1] && to.y == start.y &&
                    Math.Sign(to.x - start.x) == input.x && at == start - new IntVector2(input.x, 0) &&
                    room.GetTilePosition(chunk.pos) == at && KnownOpen(room, at, seen, view) &&
                    KnownOpen(room, below, seen, view) && KnownFloor(room, below, seen, view) &&
                    KnownOpen(room, start, seen, view) && KnownFloor(room, start, seen, view) &&
                    Math.Abs(chunk.pos.x - room.MiddleOfTile(start).x) <= 10f + chunk.rad &&
                    chunk.pos.y >= start.y * 20f && chunk.pos.y <= start.y * 20f + chunk.rad + 1f)
                    return null;
                // On a planned descent the forward projection can already be over
                // the lower tread while this native contact is still on the lip.
                if (descending && at.y == step.takeoffTile[1] &&
                    at.x >= Math.Min(step.takeoffTile[0], to.x) && at.x <= Math.Max(step.takeoffTile[0], to.x) &&
                    KnownOpen(room, at, seen, view) && KnownFloor(room, below, seen, view)) return null;
                // The uphill slope can still support the head across a column
                // boundary while the rear is already in the planned tread.
                // Check the actual contact and the entire next seam, not an
                // arbitrary lower floor under the projected head.
                if (descending && chunk == actor.mainBodyChunk &&
                    below == new IntVector2(step.takeoffTile[0], step.takeoffTile[1]) &&
                    room.GetTilePosition(actor.bodyChunks[1].pos) == below &&
                    KnownOpen(room, at, seen, view) && KnownOpen(room, below, seen, view) &&
                    NativeMovement.ContinuousFloor(room, below, to, p => KnownTile(room, p, seen, view)))
                {
                    IntVector2 slope;
                    float plane;
                    if (NativeMovement.TryFloorSlopeContact(room, chunk.pos, Mathf.Max(1f, chunk.rad * chunk.terrainSqueeze),
                        chunk.ContactPoint.y, chunk.onSlope, p => KnownTile(room, p, seen, view), out slope, out plane) &&
                        slope == at - new IntVector2(input.x, 0)) return null;
                }
                if (!KnownTile(room, at, seen, view) || !KnownTile(room, below, seen, view)) unknownAhead = true;
                else if (failureDetail == null)
                    failureDetail = "walk_forward_" + (chunk == actor.mainBodyChunk ? "head" : "rear") +
                        "_gap:" + at.x + "," + at.y;
            }
            return unknownAhead ? "walk_forward_support_unseen" : "walk_forward_support_missing";
        }

        private bool TravelExpired(Player actor, Observation frame, Room room, PrimitiveStep step)
        {
            var to = new IntVector2(step.landingTile[0], step.landingTile[1]);
            var landing = room.MiddleOfTile(to);
            float distance;
            if (step.kind == "CrawlCorridor" && step.landingTile[1] > step.takeoffTile[1])
            {
                bool platform = step.toSupport == "floor" && room.GetTile(step.landingTile[0], step.landingTile[1] - 1).Terrain == Room.Tile.TerrainType.Floor;
                float level = platform ? step.landingTile[1] * 20f : landing.y;
                float headLeft = Math.Max(0f, level + (platform ? frame.physics.headRadius : 0f) - actor.mainBodyChunk.pos.y);
                float rearLeft = Math.Max(0f, level + (platform ? frame.physics.rearRadius : 0f) - actor.bodyChunks[1].pos.y);
                distance = Math.Max(Math.Max(headLeft, rearLeft), Math.Abs(BodyAnchor(actor, frame, step.toSupport).x - landing.x));
            }
            else distance = Math.Max(Vector2.Distance(actor.mainBodyChunk.pos, landing), Vector2.Distance(actor.bodyChunks[1].pos, landing));
            if (step.toSupport == "horizontalBeam" && frame.animation == "HangFromBeam" &&
                room.GetTilePosition(actor.mainBodyChunk.pos) == to &&
                Supported(actor, frame, room, to, step.toSupport) &&
                BodyNear(actor, frame, room, to, step.toSupport, LandingTolerance(frame.physics)))
            {
                var head = actor.mainBodyChunk;
                var rear = actor.bodyChunks[1];
                float stillTol = Math.Max(.01f, Math.Min(head.rad, rear.rad) * .025f);
                float g = Math.Max(0f, actor.gravity);
                float rod = Math.Max(1f, Vector2.Distance(head.pos, rear.pos));
                float dx = rear.pos.x - head.pos.x;
                float swingSpeed = Mathf.Sqrt((rear.pos - rear.lastPos).sqrMagnitude + (g / rod) * dx * dx);
                if (swingSpeed < bestSwingSpeed - stillTol * .25f)
                {
                    bestSwingSpeed = swingSpeed;
                    progressTick = frame.tick;
                }
            }
            float speed = frame.physics.runSpeed * (step.kind == "ClimbBeam" || step.kind == "CrawlCorridor" ||
                (BeamSupport(step.toSupport) && BeamPose(frame)) ? .5f : 1f);
            float path = Vector2.Distance(room.MiddleOfTile(new IntVector2(step.takeoffTile[0], step.takeoffTile[1])), landing);
            return Stalled(frame, distance, speed, path);
        }

        private bool Stalled(Observation frame, float distance, float speed, float path = 0f)
        {
            float unit = Math.Min(frame.physics.headRadius, frame.physics.rearRadius);
            if (distance < bestDistance - unit * .25f)
            { bestDistance = distance; progressTick = frame.tick; }
            float span = frame.physics.bodyLength + frame.physics.headRadius + frame.physics.rearRadius;
            float stall = span * 2f / speed + SettleFrames;
            return frame.tick - stepTick > path / speed + stall && frame.tick - progressTick > stall;
        }

        private string SurfaceFailure(Player actor, Observation frame, Room room, HashSet<IntVector2> seen, Rect view, PrimitiveStep step, bool resume = false)
        {
            var source = new IntVector2(step.takeoffTile[0], step.takeoffTile[1]);
            var to = new IntVector2(step.landingTile[0], step.landingTile[1]);
            var span = to - source;
            if (step.kind == "Walk" && step.launchMode == RunningDescent.Mode)
            {
                IntVector2 end;
                if (!OrdinaryJump.Profile(frame.physics)) return "running_descent_profile_changed";
                if (!RunningDescent.Find(room, source, Math.Sign(span.x), p => KnownTile(room,p,seen,view),
                    p => room.GetTile(p), out end) || end != to) return "running_descent_terrain_changed";
                return BodySpaceFailure(actor, frame, room, seen, view);
            }
            if(step.launchMode==ShaftTurn.Mode)
            {
                bool up=span.y==3;
                var bottom=up?source:to+new IntVector2(0,-1);
                if(!OrdinaryJump.VerticalProfile(frame.physics) || !up && span.y!=-2 ||
                    !ShaftTurn.Clear(bottom,up?span.x:-span.x,p=>KnownTile(room,p,seen,view),p=>room.GetTile(p)))
                    return "shaft_turn_changed";
                return BodySpaceFailure(actor,frame,room,seen,view);
            }
            if (step.launchMode == "shaft_side_exit")
            {
                if (!pipeContinuation || !arrivalScopeAdopted || receipt.arrival == null ||
                    receipt.arrival.action != receipt.id || source.x != receipt.arrival.tileX ||
                    source.y != receipt.arrival.tileY + 1 || Math.Abs(span.x) != 1 || span.y != 1)
                    return "shaft_exit_scope_changed";
                var corner = source + new IntVector2(0, 1);
                for (int height = 0; height <= 1; height++)
                {
                    var up = new IntVector2(0, height);
                    var failure = ObservedTileFailure(room, corner + up, seen, view, "shaft_turn", true) ??
                        ObservedTileFailure(room, to + up, seen, view, "shaft_landing", true);
                    if (failure != null) return failure;
                }
                if (room.GetTile(corner).Terrain != Room.Tile.TerrainType.Air) return "shaft_turn_changed";
            }
            var axis = new IntVector2(Math.Sign(span.x), Math.Sign(span.y));
            bool diagonal = axis.x != 0 && axis.y != 0;
            if (diagonal && (step.toSupport != "floor" || Math.Abs(span.x) != Math.Abs(span.y))) return "live_surface_invalid_diagonal";
            int total = Math.Max(Math.Abs(span.x), Math.Abs(span.y)), start = 0;
            if (resume)
            {
                var offset = room.GetTilePosition(BodyAnchor(actor, frame, step.toSupport)) - source;
                int x = offset.x * axis.x, y = offset.y * axis.y;
                start = Math.Max(0, Math.Min(total, diagonal ? Math.Min(x, y) : x + y));
            }
            for (int i = start; i <= total; i++)
            {
                var tile = source + new IntVector2(axis.x * i, axis.y * i);
                var failure = ObservedTileFailure(room, tile, seen, view, "live_surface_tile", true);
                if (failure != null) return failure;
                string support = tile == to ? step.toSupport : tile == source ? step.fromSupport :
                    step.kind == "CrawlCorridor" ? "corridor" : step.toSupport;
                if (support == "floor")
                {
                    failure = ObservedTileFailure(room, tile + new IntVector2(0, -1), seen, view, "live_surface_floor_tile");
                    if (failure != null) return failure;
                    if (!KnownFloor(room, tile, seen, view)) return "live_surface_floor_missing";
                }
                else if (BeamSupport(support))
                {
                    if (!room.GetTile(tile).AnyBeam) return "live_surface_beam_missing";
                }
                else if (support == "pipe")
                {
                    if (room.GetTile(tile).Terrain != Room.Tile.TerrainType.ShortcutEntrance &&
                        !PrimitiveGrid.CorridorContact(room, tile, p => KnownTile(room, p, seen, view))) return "live_surface_pipe_missing";
                }
                else if (support == "corridor")
                {
                    if (!PrimitiveGrid.CorridorContact(room, tile, p => KnownTile(room, p, seen, view)) &&
                        !KnownFloor(room, tile, seen, view)) return "live_surface_corridor_missing";
                }
                else return "live_surface_support_unrecognized";
                if (i > start && step.fromSupport == "floor" && step.toSupport == "floor" && !NativeMovement.ContinuousFloor(room,
                    tile - axis, tile, p => KnownTile(room, p, seen, view))) return "live_surface_floor_discontinuous";
            }
            return BodySpaceFailure(actor, frame, room, seen, view);
        }

        private static bool KnownFloor(Room room, IntVector2 tile, HashSet<IntVector2> seen, Rect view)
        {
            float plane;
            return new TerrainContact(room, seen, view).TryFloorBoundary(tile, room.MiddleOfTile(tile).x, out plane);
        }

        private static bool KnownTile(Room room, IntVector2 tile, HashSet<IntVector2> seen, Rect view)
        { return TerrainContact.Known(room, tile, seen, view); }

        private static bool BodyValid(Player actor, PhysicsProfile physics, Room room, float spanMultiplier = 1f)
        {
            float reach = (physics.bodyLength + physics.headRadius + physics.rearRadius) * spanMultiplier;
            return (actor.mainBodyChunk.pos - actor.bodyChunks[1].pos).sqrMagnitude <= reach * reach;
        }

        private bool Deviated(Player actor, long tick)
        {
            if (tick - lastTick != 1) return false;
            return (actor.mainBodyChunk.pos - lastHead - lastHeadVelocity).magnitude > 28f ||
                (actor.bodyChunks[1].pos - lastRear - lastRearVelocity).magnitude > 28f ||
                (actor.mainBodyChunk.vel - lastHeadVelocity).magnitude > 22f ||
                (actor.bodyChunks[1].vel - lastRearVelocity).magnitude > 22f;
        }

        private static bool PhysicsChanged(PhysicsProfile before, PhysicsProfile after)
        {
            return !PhysicsProfile.SameCapabilities(before, after);
        }

        private static bool ValidStep(PrimitiveStep step)
        { return step != null && step.takeoffTile != null && step.takeoffTile.Length == 2 && step.landingTile != null && step.landingTile.Length == 2; }

        private static bool KnownOpen(Room room, IntVector2 tile, HashSet<IntVector2> seen, Rect view)
        { return PrimitivePlanner.IsKnownOpen(room, tile, seen, view); }
    }
}
