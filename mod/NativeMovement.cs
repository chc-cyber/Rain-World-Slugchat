using System;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    // Shared body/terrain queries and immediate combat/air-safety helpers.
    // Room travel is executed only by PrimitiveExecutor.
    internal static class NativeMovement
    {
        private static readonly System.Reflection.FieldInfo corridorTurn = CorridorField("corridorTurnDir"),
            horizontalSlide = CorridorField("horizontalCorridorSlideCounter"), verticalSlide = CorridorField("verticalCorridorSlideCounter");
        private static System.Reflection.FieldInfo CorridorField(string name)
        { return typeof(Player).GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic); }

        private static readonly System.Reflection.FieldInfo grabDelay = CorridorField("noGrabCounter"),
            sinceCorridor = CorridorField("timeSinceInCorridorMode");

        internal static void ReadGrabState(Player actor, Observation state)
        {
            // Private native fields can be absent on other game builds.
            state.noGrabCounter = grabDelay == null ? null : grabDelay.GetValue(actor) as int?;
            state.timeSinceInCorridorMode = sinceCorridor == null ? null : sinceCorridor.GetValue(actor) as int?;
        }

        internal static void ReadContacts(Player actor, Observation state)
        {
            if (state == null) return;
            state.headContactY = state.footContactY = null;
            state.headTerrainRadius = state.footTerrainRadius = null;
            state.headOnSlope = state.footOnSlope = null;
            state.grounded = state.groundedBoth = false;
            if (actor == null || actor.bodyChunks == null || actor.bodyChunks.Length < 2 ||
                actor.bodyChunks[0] == null || actor.bodyChunks[1] == null) return;
            state.headContactY = actor.bodyChunks[0].ContactPoint.y;
            state.footContactY = actor.bodyChunks[1].ContactPoint.y;
            state.headTerrainRadius = Mathf.Max(1f, actor.bodyChunks[0].rad * actor.bodyChunks[0].terrainSqueeze);
            state.footTerrainRadius = Mathf.Max(1f, actor.bodyChunks[1].rad * actor.bodyChunks[1].terrainSqueeze);
            state.headOnSlope = actor.bodyChunks[0].onSlope;
            state.footOnSlope = actor.bodyChunks[1].onSlope;
            state.grounded = state.headContactY < 0 || state.footContactY < 0;
            state.groundedBoth = state.headContactY < 0 && state.footContactY < 0;
        }

        internal static bool EscapeSupported(Observation state)
        {
            if (state.bodyMode == "CorridorClimb") return state.corridorStableSupport;
            return state.grounded || state.submersion > .3f || OnVerticalBeam(state) ||
                state.animation == "StandOnBeam" || state.animation == "HangFromBeam";
        }

        internal static bool DryStableSupport(Observation state, bool supported)
        {
            if (state.status != "ready" || state.carried || state.submersion > .12f || state.breathSurfacing) return false;
            if (state.bodyMode == "CorridorClimb") return state.corridorStableSupport;
            return supported && Math.Abs(state.vx) <= 2f && Math.Abs(state.footVx) <= 2f &&
                Math.Abs(state.vy) <= 2f && Math.Abs(state.footVy) <= 2f;
        }

        // Positions are sampled after native collision/connection. Animation
        // forces may leave nonzero velocity at rest; only physical body delta
        // proves stillness. Callers separately prove support and input ownership.
        internal static bool BodyStill(Player actor, Observation state)
        {
            if (actor == null || state == null || state.status != "ready" || !actor.Consious ||
                actor.room == null || state.carried || actor.onBack != null ||
                actor.grabbedBy != null && actor.grabbedBy.Count > 0 ||
                state.submersion > .12f || state.breathSurfacing || actor.inShortcut || actor.enteringShortCut.HasValue ||
                actor.bodyChunks == null || actor.bodyChunks.Length < 2 ||
                actor.bodyChunks[0] == null || actor.bodyChunks[1] == null ||
                actor.input == null || actor.input.Length == 0 ||
                actor.input[0].x != 0 || actor.input[0].y != 0 || actor.input[0].jmp) return false;
            var p = state.physics;
            if (p == null || !p.Usable) return false;
            var head = actor.bodyChunks[0]; var rear = actor.bodyChunks[1];
            float radius = Math.Min(head.rad, rear.rad), largest = Math.Max(head.rad, rear.rad);
            if (!(radius > 0f && largest < Single.PositiveInfinity)) return false;
            float tolerance = Math.Max(.01f, radius * .025f), reach = p.bodyLength + largest;
            return (head.pos - head.lastPos).sqrMagnitude <= tolerance * tolerance &&
                (rear.pos - rear.lastPos).sqrMagnitude <= tolerance * tolerance &&
                (head.pos - rear.pos).sqrMagnitude <= reach * reach;
        }

        internal static bool CorridorStableSupport(Player actor, Observation state, Room room, Func<IntVector2, bool> known)
        {
            if (!BodyStill(actor, state) || room == null || actor.room != room || known == null ||
                state.bodyMode != "CorridorClimb" || actor.bodyMode != Player.BodyModeIndex.CorridorClimb ||
                corridorTurn == null || horizontalSlide == null || verticalSlide == null ||
                corridorTurn.GetValue(actor) != null || (int)horizontalSlide.GetValue(actor) > 0 || (int)verticalSlide.GetValue(actor) > 0) return false;
            var head = actor.bodyChunks[0]; var rear = actor.bodyChunks[1];
            for (int chunkIndex = 0; chunkIndex < 2; chunkIndex++)
            {
                var chunk = actor.bodyChunks[chunkIndex];
                var tile = room.GetTilePosition(chunk.pos);
                if (!InRoom(room, tile) || !known(tile) || room.GetTile(tile).Terrain == Room.Tile.TerrainType.ShortcutEntrance ||
                    !PrimitiveGrid.CorridorContact(room, tile, known)) return false;
                // Exclude an exact boundary touch from the adjacent tile probe;
                // the inset scales with this chunk rather than a tile allowance.
                float radius = chunk.rad * .9999f;
                for (int x = -1; x <= 1; x++)
                for (int y = -1; y <= 1; y++)
                    if (!CorridorIdleClear(room, room.GetTilePosition(chunk.pos + new Vector2(x * radius, y * radius)), known)) return false;
            }
            int samples = Math.Max(1, Mathf.CeilToInt(Vector2.Distance(head.pos, rear.pos) / Math.Min(head.rad, rear.rad)));
            for (int i = 1; i < samples; i++)
                if (!CorridorIdleClear(room, room.GetTilePosition(Vector2.Lerp(head.pos, rear.pos, i / (float)samples)), known)) return false;
            return true;
        }

        // A dry adjacent shortcut mouth is native free space while neither
        // chunk is entering it. Keep this local to the idle corridor proof:
        // general movement Open still reserves mouths for explicit pipe entry.
        private static bool CorridorIdleClear(Room room, IntVector2 tile, Func<IntVector2, bool> known)
        {
            if (!InRoom(room, tile) || !known(tile)) return false;
            var value = room.GetTile(tile);
            return !value.Solid && !value.wormGrass && !value.AnyWater;
        }

        internal static bool OnVerticalBeam(Observation frame)
        {
            return frame.animation == "ClimbOnBeam" || frame.animation == "HangUnderVerticalBeam" ||
                frame.animation == "GetUpToBeamTip" || frame.animation == "BeamTip";
        }

        internal static bool OnHorizontalBeam(Observation frame)
        {
            return frame.animation == "StandOnBeam" || frame.animation == "HangFromBeam" ||
                frame.animation == "GetUpOnBeam";
        }

        internal static bool Floor(Room room, IntVector2 at)
        {
            if (!InRoom(room, at)) return false;
            var tile = room.GetTile(at);
            return !tile.wormGrass && (tile.Solid || tile.Terrain == Room.Tile.TerrainType.Floor ||
                FloorSlope(room, at));
        }

        internal static bool FloorSlope(Room room, IntVector2 at)
        {
            if (!InRoom(room, at) || room.GetTile(at).Terrain != Room.Tile.TerrainType.Slope) return false;
            var slope = room.IdentifySlope(at.x, at.y);
            return slope == Room.SlopeDirection.UpLeft || slope == Room.SlopeDirection.UpRight;
        }

        // Contact and onSlope are sampled after native collision/connection.
        // onSlope proves that the slope solver, rather than a nearby flat wall,
        // produced this contact. Connection correction may subsequently move
        // the center away from plane + 2r, so no invented height epsilon is used.
        internal static bool TryFloorSlopeContact(Room room, Vector2 position, float slopeRadius,
            int? contactY, int? onSlope, Func<IntVector2, bool> known, out IntVector2 slope,
            out float plane, Func<IntVector2, Room.Tile> readTile = null)
        {
            slope = new IntVector2(0, 0);
            plane = 0f;
            if (room == null || contactY != -1 || onSlope != -1 && onSlope != 1 ||
                !(slopeRadius >= 1f) || Single.IsInfinity(slopeRadius) ||
                Single.IsNaN(position.x) || Single.IsNaN(position.y) ||
                Single.IsInfinity(position.x) || Single.IsInfinity(position.y)) return false;
            var at = room.GetTilePosition(position);
            if (!KnownSlopeTile(room, at, known)) return false;
            var current = SlopeTile(room, at, readTile);
            if (current.Solid || current.wormGrass || current.AnyWater) return false;
            var direction = Room.SlopeDirection.Broken;
            var offset = new IntVector2(0, 0);
            bool selected = false;
            if (current.Terrain == Room.Tile.TerrainType.Slope)
            {
                if (!KnownSlopeDirection(room, at, known, readTile, out direction)) return false;
                selected = true;
            }
            else
            {
                // Native checkAgainstSlopesVertically selects left, right,
                // then below/above in this exact order. A geometrically
                // irrelevant neighbor need not be observed to disprove its arm.
                var left = at + new IntVector2(-1, 0);
                if (position.x - slopeRadius <= at.x * 20f)
                {
                    if (!KnownSlopeDirection(room, left, known, readTile, out direction)) return false;
                    if (direction != Room.SlopeDirection.Broken)
                    { offset = new IntVector2(-1, 0); selected = true; }
                }
                if (!selected && position.x + slopeRadius >= (at.x + 1) * 20f)
                {
                    var right = at + new IntVector2(1, 0);
                    if (!KnownSlopeDirection(room, right, known, readTile, out direction)) return false;
                    if (direction != Room.SlopeDirection.Broken)
                    { offset = new IntVector2(1, 0); selected = true; }
                }
                if (!selected && position.y - slopeRadius < at.y * 20f)
                {
                    var below = at + new IntVector2(0, -1);
                    if (!KnownSlopeDirection(room, below, known, readTile, out direction)) return false;
                    offset = new IntVector2(0, -1);
                    selected = direction != Room.SlopeDirection.Broken;
                }
                else if (!selected && position.y + slopeRadius > (at.y + 1) * 20f)
                {
                    var above = at + new IntVector2(0, 1);
                    if (!KnownSlopeDirection(room, above, known, readTile, out direction)) return false;
                    offset = new IntVector2(0, 1);
                    selected = direction != Room.SlopeDirection.Broken;
                }
            }
            if (!selected || direction != Room.SlopeDirection.UpLeft && direction != Room.SlopeDirection.UpRight)
                return false;
            if (onSlope != (direction == Room.SlopeDirection.UpRight ? 1 : -1)) return false;
            slope = at + offset;
            var surface = SlopeTile(room, slope, readTile);
            if (surface.wormGrass) return false;
            plane = FloorSlopePlane(slope, direction, position.x);
            return true;
        }

        internal static float FloorSlopePlane(IntVector2 slope, Room.SlopeDirection direction, float x)
        {
            float localX = x - slope.x * 20f;
            return slope.y * 20f + (direction == Room.SlopeDirection.UpRight ? 20f - localX : localX);
        }

        // Shared surface facts for graph edges and current-body execution.
        // Callers supply observed membership; the optional reader preserves a
        // planner snapshot instead of consulting changed off-view room tiles.
        internal static bool ContinuousFloor(Room room, IntVector2 from, IntVector2 to,
            Func<IntVector2, bool> known, Func<IntVector2, Room.Tile> readTile = null)
        {
            if (room == null || !InRoom(room, from) || !InRoom(room, to) ||
                Math.Abs(to.x - from.x) != 1 || Math.Abs(to.y - from.y) > 1) return false;
            float boundary = Math.Max(from.x, to.x) * 20f;
            float fromPlane, toPlane;
            return TryFloorBoundary(room, from, boundary, known, out fromPlane, readTile) &&
                TryFloorBoundary(room, to, boundary, known, out toPlane, readTile) && fromPlane == toPlane;
        }

        internal static bool TryFloorBoundary(Room room, IntVector2 at, float x, Func<IntVector2, bool> known,
            out float plane, Func<IntVector2, Room.Tile> readTile = null)
        {
            plane = 0f;
            if (room == null || Single.IsNaN(x) || Single.IsInfinity(x) || !KnownSlopeTile(room, at, known))
                return false;
            var current = SlopeTile(room, at, readTile);
            if (current.Solid || current.wormGrass || current.AnyWater) return false;
            var slope = at;
            if (current.Terrain != Room.Tile.TerrainType.Slope)
            {
                slope += new IntVector2(0, -1);
                if (!KnownSlopeTile(room, slope, known)) return false;
                var below = SlopeTile(room, slope, readTile);
                if (below.wormGrass) return false;
                if (below.Terrain != Room.Tile.TerrainType.Slope)
                {
                    if (!below.Solid && below.Terrain != Room.Tile.TerrainType.Floor) return false;
                    plane = at.y * 20f;
                    return true;
                }
            }
            Room.SlopeDirection direction;
            if (!KnownSlopeDirection(room, slope, known, readTile, out direction) ||
                direction != Room.SlopeDirection.UpLeft && direction != Room.SlopeDirection.UpRight) return false;
            plane = FloorSlopePlane(slope, direction, x);
            return true;
        }

        private static bool KnownSlopeTile(Room room, IntVector2 at, Func<IntVector2, bool> known)
        { return InRoom(room, at) && (known == null || known(at)); }

        private static Room.Tile SlopeTile(Room room, IntVector2 at, Func<IntVector2, Room.Tile> readTile)
        { return readTile == null ? room.GetTile(at) : readTile(at); }

        // Follow Room.IdentifySlope's early returns. In particular, a known
        // solid left/bottom pair does not need an unrelated right/top cell.
        internal static bool KnownSlopeDirection(Room room, IntVector2 at, Func<IntVector2, bool> known,
            Func<IntVector2, Room.Tile> readTile, out Room.SlopeDirection direction)
        {
            direction = Room.SlopeDirection.Broken;
            if (!KnownSlopeTile(room, at, known)) return false;
            if (SlopeTile(room, at, readTile).Terrain != Room.Tile.TerrainType.Slope) return true;
            var left = at + new IntVector2(-1, 0);
            if (!KnownSlopeTile(room, left, known)) return false;
            bool leftSolid = SlopeTile(room, left, readTile).Solid;
            if (!leftSolid)
            {
                var right = at + new IntVector2(1, 0);
                if (!KnownSlopeTile(room, right, known)) return false;
                if (!SlopeTile(room, right, readTile).Solid) return true;
            }
            var below = at + new IntVector2(0, -1);
            if (!KnownSlopeTile(room, below, known)) return false;
            if (SlopeTile(room, below, readTile).Solid)
            {
                direction = leftSolid ? Room.SlopeDirection.UpRight : Room.SlopeDirection.UpLeft;
                return true;
            }
            var above = at + new IntVector2(0, 1);
            if (!KnownSlopeTile(room, above, known)) return false;
            if (SlopeTile(room, above, readTile).Solid)
                direction = leftSolid ? Room.SlopeDirection.DownRight : Room.SlopeDirection.DownLeft;
            return true;
        }

        internal static bool Open(Room room, IntVector2 at, Func<IntVector2, bool> observed = null)
        {
            if (!InRoom(room, at) || observed != null && !observed(at)) return false;
            var tile = room.GetTile(at);
            return !tile.Solid && !tile.wormGrass && tile.Terrain != Room.Tile.TerrainType.ShortcutEntrance;
        }

        private static bool InRoom(Room room, IntVector2 at)
        {
            return at.x >= 0 && at.y >= 0 && at.x < room.TileWidth && at.y < room.TileHeight;
        }

        private static IntVector2 Tile(Room room, float x, float y)
        {
            return room.GetTilePosition(new Vector2(x, y));
        }

        internal static Command AlongSupport(Observation frame, Room room, int direction,
            Func<IntVector2, bool> observed = null)
        {
            if (!CanMove(frame) || OnVerticalBeam(frame)) return null;
            if (direction == 0) return new Command();
            direction = Math.Sign(direction);
            var front = Tile(room, frame.x, frame.y);
            var rear = Tile(room, frame.footX, frame.footY);
            if (!InRoom(room, front) || !InRoom(room, rear)) return null;
            if (OnHorizontalBeam(frame))
            {
                var beam = room.GetTile(rear).horizontalBeam ? rear : front;
                var neighbor = new IntVector2(beam.x + direction, beam.y);
                return room.GetTile(beam).horizontalBeam && Open(room, neighbor, observed) &&
                    room.GetTile(neighbor).horizontalBeam ? new Command { x = direction } : null;
            }
            if (!frame.grounded) return null;

            if (!Floor(room, new IntVector2(rear.x, rear.y - 1)) &&
                Floor(room, new IntVector2(front.x, front.y - 1))) rear = front;
            int edge = direction > 0 ? Math.Max(front.x, rear.x) : Math.Min(front.x, rear.x);
            var next = new IntVector2(edge + direction, rear.y);
            var below = new IntVector2(next.x, next.y - 1);
            if (!Open(room, next, observed) || observed != null && !observed(below) || !Floor(room, below)) return null;

            // A crouched cat needs space above both chunks as well as its destination before standing.
            // On a one-tile shelf or in a corridor the same task keeps the body low.
            bool stand = !frame.standing && frame.bodyMode != "CorridorClimb" && !room.GetTile(rear).AnyBeam &&
                Open(room, new IntVector2(rear.x, rear.y + 1), observed) &&
                Open(room, new IntVector2(front.x, rear.y + 1), observed) &&
                Open(room, new IntVector2(next.x, next.y + 1), observed);
            return new Command { x = direction, y = stand ? 1 : 0 };
        }

#if SLUGCHAT_QA
        internal static Command TowardContact(Observation frame, Vector2 target, int travelDirection,
            bool holdJump, bool grabBeam, float? brakeWithRearVelocity = null)
        {
            if (!CanMove(frame) || holdJump && (frame.grounded || frame.environment != null && frame.environment.grip != null) &&
                !EnvironmentCanLaunch(frame)) return null;
            float remaining = (target.x - frame.footX) * travelDirection;
            int x = remaining > 2f ? travelDirection : 0;
            if (grabBeam)
            {
                float offset = target.x - frame.x - 2f * frame.vx;
                x = Math.Abs(offset) < 4f ? 0 : Math.Sign(offset);
            }
            else if (brakeWithRearVelocity.HasValue)
            {
                int lead = frame.environment == null ? 4 : frame.environment.landingLookahead;
                float projected = -remaining + brakeWithRearVelocity.Value * travelDirection * lead;
                x = remaining > 8 || projected < 8 ? travelDirection : projected > 20 ? -travelDirection : 0;
            }
            return new Command { x = x, y = grabBeam && !frame.grounded && !OnVerticalBeam(frame) ? 1 : 0,
                jump = holdJump && frame.jumpStun == 0 && frame.bodyMode != "CorridorClimb" };
        }

        internal static bool EnvironmentCanLaunch(Observation frame)
        {
            var environment = frame.environment;
            if (environment == null) return true;
            if (environment.driftLookahead > 0) return false;
            return !environment.firmTakeoff || frame.groundedBoth || OnVerticalBeam(frame) ||
                OnHorizontalBeam(frame) || environment.grip != null;
        }

#endif

        internal static bool EnvironmentDrift(Observation frame)
        {
            return frame.environment != null && frame.environment.driftLookahead > 0 && frame.submersion <= .12f &&
                (frame.animation == "ZeroGSwim" || frame.environment.grip != null);
        }

        internal static Command SwimForAir(Observation frame, int fallbackX)
        {
            float shift = frame.airRouteX.HasValue ? frame.airRouteX.Value - frame.x : 0;
            int surface = frame.environment == null ? 1 : frame.environment.surfaceDirection;
            return new Command { x = frame.airRouteX.HasValue ? (Math.Abs(shift) > 7 ? Math.Sign(shift) : 0) : fallbackX,
                y = Math.Abs(shift) > 12 ? 0 : surface };
        }

        internal static void Use(Observation frame, Command input)
        {
            frame.navX = input.x;
            frame.navY = input.y;
            frame.navJump = input.jump;
        }

        private static bool CanMove(Observation frame)
        {
            return !frame.carried && frame.bodyMode != "Stunned";
        }
    }
}
