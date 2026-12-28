using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal sealed partial class PrimitiveExecutor
    {
        private bool WaitForFloorContact(Player actor, Observation frame, Room room, HashSet<IntVector2> seen, Rect view, PrimitiveStep step)
        {
            // Body connections can lift both native contacts for a tick after
            // crawling onto a floor. Keep the native centers authoritative and
            // wait without asserting support, launching or restarting progress.
            if (launched || floorContactTick < 0 || frame.tick - floorContactTick > 2 ||
                frame.tick - lastTick != 1 || Deviated(actor, frame.tick) ||
                step.fromSupport != "floor" && step.toSupport != "floor" && step.kind != "EnterPipe") return false;
            foreach (var chunk in actor.bodyChunks)
            {
                float plane;
                var at = room.GetTilePosition(chunk.pos);
                if (!NativeMovement.TryFloorBoundary(room, at, chunk.pos.x,
                        p => KnownTile(room, p, seen, view), out plane)) continue;
                receipt.phase = "waiting_for_floor_contact";
                return true;
            }
            return false;
        }

        private static Vector2 SupportPoint(Player actor, Observation frame, Room room, IntVector2 tile, string support)
        {
            var point = room.MiddleOfTile(tile); float plane;
            var rear = actor.bodyChunks[1];
            if (support == "floor" && NativeMovement.TryFloorBoundary(room, tile, Mathf.Clamp(rear.pos.x, tile.x * 20f, (tile.x + 1) * 20f), p => true, out plane))
                point.y = plane + Mathf.Max(1f, rear.rad * rear.terrainSqueeze) *
                    (NativeMovement.FloorSlope(room, tile) || NativeMovement.FloorSlope(room, tile + new IntVector2(0, -1)) ? 2f : 1f);
            return point;
        }

        private static bool DownToPole(PrimitiveStep step)
        {
            return step.kind == "CrawlCorridor" && step.fromSupport == "corridor" &&
                (step.toSupport == "beam" || step.toSupport == "verticalBeam") &&
                step.takeoffTile[0] == step.landingTile[0] && step.takeoffTile[1] > step.landingTile[1];
        }

        private static bool OnTargetPole(Player actor, Room room, HashSet<IntVector2> seen, Rect view, IntVector2 end)
        {
            var grip = room.GetTilePosition(actor.mainBodyChunk.pos);
            if (grip.x != end.x) return false;
            for (int y = Math.Min(grip.y, end.y); y <= Math.Max(grip.y, end.y); y++)
            {
                var tile = new IntVector2(end.x, y);
                if (!KnownOpen(room, tile, seen, view) || !room.GetTile(tile).verticalBeam) return false;
            }
            return true;
        }

        // A leading chunk can enter the planned passage before the midpoint
        // reaches its landing tolerance. Keep driving the same edge until the
        // normal settle/transfer check accepts it.
        private static bool EnteringBeamCorridor(Player actor, Observation frame, Room room,
            PrimitiveStep step, IntVector2 end)
        {
            return step.toSupport == "corridor" && BeamSupport(step.fromSupport) &&
                AllowsContact(step, MotionContact.BeamToCorridor) &&
                frame.bodyMode == "CorridorClimb" && CorridorContact(room, end) &&
                (room.GetTilePosition(actor.mainBodyChunk.pos) == end ||
                 room.GetTilePosition(actor.bodyChunks[1].pos) == end);
        }

        private static bool LeavingSourcePole(Player actor, Room room, PrimitiveStep step)
        {
            if (step.kind != "JumpTo" || step.takeoffTile[0] == step.landingTile[0] ||
                (String.IsNullOrEmpty(step.launchMode) ? step.InferredLaunchMode() : step.launchMode) != "vertical_beam") return false;
            var from = new IntVector2(step.takeoffTile[0], step.takeoffTile[1]);
            // Native side jumps must clear the source pole before up can request a new grip.
            return Math.Abs(actor.mainBodyChunk.pos.x - room.MiddleOfTile(from).x) < 12f;
        }

        private static bool AllowsContact(PrimitiveStep step, MotionContact contact)
        {
            var contract = PrimitiveRegistry.Contract(step.kind);
            return contract != null && contract.Allows(contact);
        }

        private static bool SurfaceStep(PrimitiveStep step)
        {
            var contract = ValidStep(step) ? PrimitiveRegistry.Contract(step.kind) : null;
            return contract != null && contract.finish == FinishRule.Surface;
        }

        private static bool CaptureObserved(Player actor, Observation frame, Room room, PrimitiveStep step, HashSet<IntVector2> seen, Rect view)
        {
            if (ValidStep(step) && frame.animation == "LedgeGrab")
                return LedgeGrabContact(actor, frame, room, step, seen, view);
            if (ValidStep(step) && AllowsContact(step, MotionContact.BeamCapture) && BeamSupport(step.toSupport) && BeamPose(frame))
            {
                var beam = new IntVector2(step.landingTile[0], step.landingTile[1]);
                if (!BodyValid(actor, frame.physics, room) || !NativeBeamContact(actor, frame, room)) return false;
                if (step.toSupport == "beam" || step.toSupport == "verticalBeam")
                    return PrimitiveGrid.SameVerticalPoleOrUnder(room, room.GetTilePosition(actor.mainBodyChunk.pos), beam,
                        p => KnownOpen(room, p, seen, view),
                        p => KnownOpen(room, p, seen, view) && !room.GetTile(p).verticalBeam) ||
                        BodyNear(actor, frame, room, beam, step.toSupport, ApproachTolerance(frame.physics));
                return BodyNear(actor, frame, room, beam, step.toSupport, ApproachTolerance(frame.physics));
            }
            if (!ValidStep(step) || frame.animation != "LedgeCrawl" && !(NarrowLanding(step) && CorridorPose(frame))) return false;
            var tile = frame.animation == "LedgeCrawl" && step.kind == "Walk" ?
                new IntVector2(step.takeoffTile[0], step.takeoffTile[1]) : new IntVector2(step.landingTile[0], step.landingTile[1]);
            var head = actor.mainBodyChunk; var rear = actor.bodyChunks[1];
            var center = room.MiddleOfTile(tile);
            float reach = frame.physics.bodyLength + Math.Max(frame.physics.headRadius, frame.physics.rearRadius);
            var axis = CaptureAxis(step);
            if (axis.sqrMagnitude == 0f || !BodyValid(actor, frame.physics, room) ||
                Math.Abs(head.pos.x - center.x) > reach || Math.Abs(head.pos.y - center.y) > reach ||
                Vector2.Dot(head.pos - rear.pos, axis) < -rear.rad) return false;
            if (step.toSupport == "floor")
                return head.pos.y >= rear.pos.y && NativeMovement.Floor(room, tile + new IntVector2(0, -1));
            return NarrowLanding(step) && CorridorPose(frame) &&
                (frame.animation == "LedgeCrawl" || BodyNear(actor, frame, room, tile, step.toSupport, LandingTolerance(frame.physics)) &&
                    (CorridorContact(room, room.GetTilePosition(head.pos)) || CorridorContact(room, room.GetTilePosition(rear.pos))));
        }

        private static bool LedgeGrabContact(Player actor, Observation frame, Room room, PrimitiveStep step, HashSet<IntVector2> seen, Rect view)
        {
            if (step.toSupport != "floor" && step.toSupport != "corridor" || !AllowsContact(step, MotionContact.Ledge)) return false;
            if (frame.bodyMode != "Default" && frame.bodyMode != "WallClimb") return false;
            if (step.kind == "JumpTo" && (step.inward == null || step.inward.Length != 2 ||
                Math.Abs(step.inward[0]) != 1 || step.inward[1] != 0)) return false;
            int side = CaptureDirection(step);
            if (side == 0 || actor.flipDirection != side) return false;
            var lip = step.kind == "Walk" ? new IntVector2(step.takeoffTile[0], step.takeoffTile[1]) :
                new IntVector2(step.landingTile[0], step.landingTile[1]);
            var wall = lip + new IntVector2(0, -1); var outside = wall + new IntVector2(-side, 0);
            if (!KnownOpen(room, lip, seen, view) || !KnownTile(room, wall, seen, view) || !room.GetTile(wall).Solid ||
                !KnownOpen(room, outside, seen, view) || !KnownOpen(room, outside + new IntVector2(-side, 0), seen, view) ||
                !KnownOpen(room, outside + new IntVector2(0, -2), seen, view)) return false;
            var head = actor.mainBodyChunk; var rear = actor.bodyChunks[1];
            return BodyValid(actor, frame.physics, room) &&
                KnownOpen(room, room.GetTilePosition(head.pos), seen, view) && KnownOpen(room, room.GetTilePosition(rear.pos), seen, view);
        }

        private static bool NarrowLanding(PrimitiveStep step) { return step.toSupport == "corridor" || step.toSupport == "pipe"; }
        private static bool NarrowSource(PrimitiveStep step) { return step.fromSupport == "corridor" || step.fromSupport == "pipe"; }
        private static bool CorridorPose(Observation frame)
        { return frame.bodyMode == "CorridorClimb" || frame.bodyMode == "Crawl" || frame.animation == "LedgeCrawl"; }

        private bool AtLanding(Player actor, Observation frame, Room room, PrimitiveStep step)
        {
            var tile = new IntVector2(step.landingTile[0], step.landingTile[1]);
            return AtLanding(actor, frame, room, tile, step.toSupport);
        }

        private bool AtLanding(Player actor, Observation frame, Room room, IntVector2 tile, string support)
        {
            return NativeMovement.BodyStill(actor, frame) &&
                BodyNear(actor, frame, room, tile, support, LandingTolerance(frame.physics)) && Supported(actor, frame, room, tile, support);
        }

        private static bool AtTakeoff(Player actor, Observation frame, Room room, IntVector2 tile, string support, bool coyote = false)
        {
            // StandOnBeam places the rear on the bar and the head above it.
            // The midpoint height is not the horizontal takeoff anchor.
            if (support == "horizontalBeam" && frame.animation == "StandOnBeam")
            {
                var rear = actor.bodyChunks[1].pos;
                // The rear may trail in the adjacent cell on a continuous bar.
                var anchor = new Vector2(BodyAnchor(actor, frame, support).x, rear.y);
                return room.GetTilePosition(anchor) == tile && BodyValid(actor, frame.physics, room) &&
                    room.GetTile(tile).horizontalBeam && room.GetTile(rear).horizontalBeam;
            }
            return BodyNear(actor, frame, room, tile, support, BeamSupport(support) ? LandingTolerance(frame.physics) : TakeoffTolerance(frame.physics)) &&
                (coyote || Supported(actor, frame, room, tile, support));
        }

        private bool AtTarget(Player actor, Observation frame, Room room, NavigationTarget target)
        {
            return AtLanding(actor, frame, room, new IntVector2(target.x, target.y), TargetSupport(frame));
        }

        private static string TargetSupport(Observation frame)
        { return NativeMovement.OnHorizontalBeam(frame) ? "horizontalBeam" : BeamPose(frame) ? "beam" :
            frame.bodyMode == "CorridorClimb" || !frame.grounded && CorridorPose(frame) ? "corridor" : "floor"; }
        private static bool BeamSupport(string support)
        { return support == "beam" || support == "verticalBeam" || support == "horizontalBeam"; }
        private static bool HorizontalBody(Player actor, Observation frame, Room room, IntVector2 tile, string support)
        {
            if (support == "horizontalBeam") return true;
            if (BeamSupport(support)) return false;
            if (support == "pipe" || support == "corridor")
            {
                bool vertical = room.GetTile(tile.x - 1, tile.y).Solid && room.GetTile(tile.x + 1, tile.y).Solid;
                bool horizontal = room.GetTile(tile.x, tile.y - 1).Solid && room.GetTile(tile.x, tile.y + 1).Solid;
                if (horizontal != vertical) return horizontal;
            }
            var delta = actor.mainBodyChunk.pos - actor.bodyChunks[1].pos;
            return CorridorPose(frame) && Math.Abs(delta.x) >= Math.Min(frame.physics.headRadius, frame.physics.rearRadius);
        }

        private static bool BodyNear(Player actor, Observation frame, Room room, IntVector2 tile, string support, float tolerance)
        {
            var head = actor.mainBodyChunk; var rear = actor.bodyChunks[1];
            float length = frame.physics.bodyLength;
            if (!BodyValid(actor, frame.physics, room)) return false;
            if (BeamSupport(support) && frame.animation == "HangUnderVerticalBeam" &&
                room.GetTilePosition(head.pos) + new IntVector2(0, 1) == tile && NativeBeamContact(actor, frame, room)) return true;
            if (support == "horizontalBeam" && frame.animation == "HangFromBeam" &&
                room.GetTilePosition(head.pos) == tile && room.GetTile(tile).horizontalBeam)
            {
                var bar = SupportPoint(actor, frame, room, tile, support);
                if (Math.Abs(head.pos.x - bar.x) <= tolerance && Math.Abs(head.pos.y - bar.y) <= tolerance)
                    return true;
            }
            if (support == "floor" && SlopeLanding(actor, room, tile, tolerance)) return true;
            if (support == "floor" && tolerance == LandingTolerance(frame.physics) && (FloorContact(room, head) || FloorContact(room, rear)) &&
                room.GetTilePosition(FloorAnchor(actor, room)).y != tile.y) return false;
            var center = SupportPoint(actor, frame, room, tile, support); var middle = (head.pos + rear.pos) * .5f;
            float slopeMargin = support == "floor" && NativeMovement.FloorSlope(room, tile) ? rear.rad : 0f;
            float verticalTolerance = tolerance + slopeMargin;
            float middleTolerance = tolerance <= LandingTolerance(frame.physics) ?
                Math.Min(tolerance, Math.Max(Math.Max(head.rad, rear.rad), length * .6f)) : tolerance;
            if (BeamSupport(support))
                // Occupy the target tile with the midpoint before settling. The
                // leading chunk may already overlap the next row at the start.
                return Math.Abs(middle.x - center.x) <= middleTolerance && Math.Abs(middle.y - center.y) <= middleTolerance &&
                    Math.Abs(head.pos.x - center.x) <= tolerance + length * .5f && Math.Abs(rear.pos.x - center.x) <= tolerance + length * .5f &&
                    Math.Abs(head.pos.y - center.y) <= tolerance + length * .5f && Math.Abs(rear.pos.y - center.y) <= tolerance + length * .5f;
            if (HorizontalBody(actor, frame, room, tile, support))
                return Math.Abs(middle.x - center.x) <= middleTolerance &&
                    Math.Abs(head.pos.x - center.x) <= tolerance + length * .5f && Math.Abs(rear.pos.x - center.x) <= tolerance + length * .5f &&
                    (support == "floor" ? Math.Abs(FloorAnchor(actor, room).y - center.y) <= verticalTolerance &&
                        Math.Min(head.pos.y, rear.pos.y) >= center.y - verticalTolerance && Math.Max(head.pos.y, rear.pos.y) <= center.y + length + Math.Max(head.rad, rear.rad) + (slopeMargin > 0f ? verticalTolerance : 0f) :
                        Math.Abs(head.pos.y - center.y) <= tolerance && Math.Abs(rear.pos.y - center.y) <= tolerance);
            if (support == "pipe" || support == "corridor")
                return Math.Abs(middle.y - center.y) <= middleTolerance &&
                    Math.Abs(head.pos.y - center.y) <= tolerance + length * .5f && Math.Abs(rear.pos.y - center.y) <= tolerance + length * .5f &&
                    Math.Abs(head.pos.x - center.x) <= tolerance && Math.Abs(rear.pos.x - center.x) <= tolerance;
            return Math.Abs(head.pos.x - center.x) <= tolerance && Math.Abs(rear.pos.x - center.x) <= tolerance &&
                Math.Abs(rear.pos.y - center.y) <= verticalTolerance && head.pos.y >= center.y - verticalTolerance &&
                head.pos.y <= center.y + length + Math.Max(head.rad, rear.rad) + (slopeMargin > 0f ? verticalTolerance : 0f);
        }
        private static bool Supported(Player actor, Observation frame, Room room, IntVector2 tile, string support)
        {
            var head = actor.mainBodyChunk; var rear = actor.bodyChunks[1];
            if (BeamSupport(support)) return BeamPose(frame) && NativeBeamContact(actor, frame, room);
            if ((support == "corridor" || support == "pipe") && CorridorPose(frame) &&
                (CorridorContact(room, room.GetTilePosition(head.pos)) || CorridorContact(room, room.GetTilePosition(rear.pos)))) return true;
            // Native dual contacts remain authoritative after the common position,
            // body-length and two-circle collision checks (including native slopes).

            return FloorContact(room, rear) || FloorContact(room, head);
        }
        private static bool FloorContact(Room room, BodyChunk chunk)
        {
            if (chunk.ContactPoint.y >= 0) return false;
            IntVector2 slope; float plane;
            if (NativeMovement.TryFloorSlopeContact(room, chunk.pos, Mathf.Max(1f, chunk.rad * chunk.terrainSqueeze),
                chunk.ContactPoint.y, chunk.onSlope, null, out slope, out plane)) return true;
            var at = room.GetTilePosition(chunk.pos);
            // CheckVerticalCollision uses this horizontal footprint, including
            // a lip in the adjacent column while the chunk center is over air.
            float radius = Mathf.Max(1f, chunk.rad * chunk.terrainSqueeze);
            int left = Mathf.FloorToInt((chunk.pos.x - radius + 1f) / 20f);
            int right = Mathf.FloorToInt((chunk.pos.x + radius - 1f) / 20f);
            for (int x = left; x <= right; x++)
                if (NativeMovement.Floor(room, new IntVector2(x, at.y - 1)) &&
                    !NativeMovement.FloorSlope(room, new IntVector2(x, at.y - 1))) return true;
            return false;
        }
        private static bool SlopeLanding(Player actor, Room room, IntVector2 target, float tolerance)
        {
            // Native slope contact can belong to the neighboring tile, with
            // the two centers at different heights along that same surface.
            for (int i = 0; i < 2; i++)
            {
                var contact = actor.bodyChunks[i]; var other = actor.bodyChunks[1 - i];
                IntVector2 slope, otherSlope; float plane, otherPlane;
                if (!NativeMovement.TryFloorSlopeContact(room, contact.pos, Mathf.Max(1f, contact.rad * contact.terrainSqueeze),
                    contact.ContactPoint.y, contact.onSlope, null, out slope, out plane) ||
                    slope != target && slope + new IntVector2(0, 1) != target ||
                    Math.Abs(contact.pos.x - room.MiddleOfTile(target).x) > tolerance) continue;
                float radius = Mathf.Max(1f, other.rad * other.terrainSqueeze);
                if (NativeMovement.TryFloorSlopeContact(room, other.pos, radius, other.ContactPoint.y, other.onSlope,
                    null, out otherSlope, out otherPlane) && otherSlope == slope ||
                    other.pos.y >= plane - contact.onSlope * (other.pos.x - contact.pos.x) + 2f * radius) return true;
            }
            return false;
        }
        private static Vector2 FloorAnchor(Player actor, Room room)
        { return FloorContact(room, actor.mainBodyChunk) && (!FloorContact(room, actor.bodyChunks[1]) ||
            actor.mainBodyChunk.pos.y < actor.bodyChunks[1].pos.y) ? actor.mainBodyChunk.pos : actor.bodyChunks[1].pos; }
        private static bool CorridorContact(Room room, IntVector2 tile)
        {
            return room.GetTile(tile).Terrain == Room.Tile.TerrainType.ShortcutEntrance ||
                PrimitiveGrid.CorridorContact(room, tile, p => true);
        }
        private static bool NativeBeamContact(Player actor, Observation frame, Room room)
        {
            return room.GetTile(actor.mainBodyChunk.pos).AnyBeam || room.GetTile(actor.bodyChunks[1].pos).AnyBeam ||
                frame.animation == "HangUnderVerticalBeam" && room.GetTile(actor.mainBodyChunk.pos + Vector2.up * 20f).verticalBeam;
        }

        private static bool BeamPose(Observation frame)
        { return NativeMovement.OnVerticalBeam(frame) || NativeMovement.OnHorizontalBeam(frame); }
    }
}
