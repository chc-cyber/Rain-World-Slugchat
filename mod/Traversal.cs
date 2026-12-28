using System;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    public sealed partial class Plugin
    {

        private void UpdateBreathPlan(Observation state, Room current, Observation previous, ref bool recovering)
        {
            var environment = state.environment;
            if (previous == null || previous.epoch != state.epoch || previous.room != state.room ||
                previous.storySession != state.storySession || previous.status != "ready") recovering = false;
            if (!environment.preferSurface || !state.waterSurface.HasValue ||
                state.submersion <= .12f && !recovering)
            {
                recovering = false;
                return;
            }

            var origin = new Vector2(state.x, state.y);
            int direction = environment.surfaceDirection;
            float surface = state.waterSurface.Value;
            float? surfaceX = current == viewRoom ?
                FindAirColumn(current, playerView, origin, direction, ref surface) : null;
            float depth = Math.Max(0, (surface - state.y) * direction);
            float horizontal = surfaceX.HasValue ? Math.Abs(surfaceX.Value - state.x) : 0;
            float airLoss = 0;
            float risePerTick = 0;
            if (previous != null && previous.epoch == state.epoch && previous.room == state.room &&
                previous.storySession == state.storySession && previous.slot == state.slot &&
                previous.submersion > .75f && state.submersion > .75f && state.tick > previous.tick)
            {
                float elapsed = state.tick - previous.tick;
                airLoss = (previous.air - state.air) / elapsed;
                if (ActorInputReceipt.Keys(previous).y == direction) risePerTick = direction * (state.y - previous.y) / elapsed;
            }
            state.breathReserve = EnvironmentHazards.BreathReserve(depth, horizontal, airLoss, risePerTick,
                environment.oxygenReserve.Value);
            state.airRouteX = surfaceX;
            if (state.air < state.breathReserve.Value) recovering = true;
            if (state.submersion < .75f && state.air >= Math.Max(.85f, state.breathReserve.Value)) recovering = false;
            state.breathSurfacing = recovering;
        }

        private static float? FindAirColumn(Room current, Rect view, Vector2 origin, int direction, ref float surface)
        {
            if (!view.Contains(origin)) return null;
            float level;
            // Tile centres give the body room to rise and keep the target steady as it swims sideways.
            var originTile = current.GetTilePosition(origin);
            float? target = null;
            float best = float.MaxValue;
            if (AirColumnClear(current, view, origin, origin.x, direction, out level))
            {
                surface = level;
                target = origin.x;
                best = Math.Max(0, (level - origin.y) * direction);
            }
            for (int offset = -6; offset <= 6; offset++)
            {
                int column = originTile.x + offset;
                if (column < 0 || column >= current.TileWidth) continue;
                float x = current.MiddleOfTile(column, originTile.y).x;
                float sideways = Math.Abs(x - origin.x) * 1.25f;
                if (sideways >= best || !AirColumnClear(current, view, origin, x, direction, out level)) continue;
                float distance = Math.Max(0, (level - origin.y) * direction) + sideways;
                if (distance >= best) continue;
                best = distance;
                target = x;
                surface = level;
            }
            return target;
        }

        private static bool AirColumnClear(Room current, Rect view, Vector2 origin, float x, int direction, out float level)
        {
            var shoulder = new Vector2(x, origin.y);
            level = current.FloatWaterLevel(shoulder);
            float y = origin.y + direction * Math.Max(0, (level - origin.y) * direction + 9f);
            if (!view.Contains(shoulder) || !current.VisualContact(origin, shoulder)) return false;
            for (int side = -1; side <= 1; side++)
            {
                var start = new Vector2(x + 6 * side, shoulder.y);
                var end = new Vector2(start.x, y);
                if (!view.Contains(start) || !view.Contains(end) || current.GetTile(end).Solid || current.PointSubmerged(end) ||
                    !current.VisualContact(start, end)) return false;
            }
            return true;
        }

        private static void SurfaceForAir(Observation state, int fallbackX)
        {
            NativeMovement.Use(state, NativeMovement.SwimForAir(state, fallbackX));
        }

        private static bool DefendBreath(Observation frame, EscapeRun escape)
        {
            if (!frame.breathSurfacing || frame.carried) return false;
            if (escape.Committed) escape.Invalidate(frame.tick, "breath_recovery");
            frame.navigation = "surface_for_air";
            frame.nativeRouteIntent = null;
            SurfaceForAir(frame, 0);
            escape.Publish(frame, "executing", "breath_recovery");
            frame.counterDecision = new CounterDecision { status = "rejected", reason = CounterReason.breath_recovery.ToString(),
                targetId = frame.danger == null ? null : frame.danger.creatureId, hand = frame.nextThrowHand };
            return true;
        }

        private static string BodyStatus(RainWorldGame game, Player actor)
        {
            if (actor.dead) return "dead";
            if (game.GamePaused) return "paused";
            if (actor.room == null || actor.inShortcut) return "transition";
            if (!actor.Consious) return "stunned";
            return actor.controller == null ? "ready" : "scripted";
        }

        private static IntVector2 ReadBodyFrame(Player actor, Observation state)
        {
            state.physics = PhysicsProfile.Capture(actor);
            var room = actor.room;
            var chunk = actor.mainBodyChunk;
            var tile = room.GetTilePosition(chunk.pos);
            state.room = room.abstractRoom.name;
            state.x = chunk.pos.x; state.y = chunk.pos.y;
            state.vx = chunk.vel.x; state.vy = chunk.vel.y;
            state.solidLeft = room.GetTile(tile.x - 1, tile.y).Solid;
            state.solidRight = room.GetTile(tile.x + 1, tile.y).Solid;
            state.food = actor.FoodInStomach;
            ReadMotion(actor, state);
            state.corridorAtRest = false;
            state.corridorStableSupport = state.bodyMode == "CorridorClimb" && NativeMovement.ReadCorridorSupport(actor, state, room,
                p => state.viewRoom == state.room && state.viewLeft.HasValue && state.viewRight.HasValue &&
                    state.viewBottom.HasValue && state.viewTop.HasValue &&
                    new Rect(state.viewLeft.Value, state.viewBottom.Value, state.viewRight.Value - state.viewLeft.Value,
                        state.viewTop.Value - state.viewBottom.Value).Contains(room.MiddleOfTile(p)), out state.corridorAtRest);
            return tile;
        }

        private static void ReadMotion(Player actor, Observation state)
        {
            var foot = actor.bodyChunks[1];
            state.footX = foot.pos.x;
            state.footY = foot.pos.y;
            state.footVx = foot.vel.x;
            state.footVy = foot.vel.y;
            NativeMovement.ReadContacts(actor, state);
            state.submersion = actor.Submersion;
            state.air = actor.airInLungs;
            state.animation = actor.animation.value;
            state.bodyMode = actor.bodyMode.value;
            state.environment = EnvironmentHazards.Observe(actor, state.room == state.viewRoom);
            state.facing = actor.flipDirection;
            state.jumpCharge = actor.superLaunchJump;
            state.jumpStun = actor.jumpStun;
            state.canJump = actor.canJump;
            NativeMovement.ReadGrabState(actor, state);
            state.mushroomTicks = actor.mushroomCounter;
            state.adrenaline = actor.Adrenaline;
            state.nativeWallContact = foot.ContactPoint.x != 0 || actor.mainBodyChunk.ContactPoint.x != 0;
            state.runTicks = actor.initSlideCounter;
            state.turnTicks = actor.slideCounter;
            state.standing = actor.standing;
            state.carried = actor.onBack != null || actor.grabbedBy.Count > 0;
            if (actor.room.abstractRoom.shelter)
            {
                state.restReady = actor.readyForWin;
                state.restCharge = actor.forceSleepCounter;
            }
            if (actor.room.waterObject != null) state.waterSurface = actor.room.FloatWaterLevel(actor.mainBodyChunk.pos);
        }

        private bool YieldAtPartnerWall(Observation state, Player follower, Player partner)
        {
            if (!state.partnerDx.HasValue || Math.Abs(state.partnerDx.Value) > 110f || !state.grounded ||
                state.carried || state.submersion > .12f || state.breathSurfacing || partner == null ||
                !partner.Consious || partner.onBack != null || partner.grabbedBy.Count != 0 || partner.Submersion > .12f)
                return false;

            var head = follower.mainBodyChunk;
            var tail = follower.bodyChunks[1];
            var otherHead = partner.mainBodyChunk;
            var otherTail = partner.bodyChunks[1];
            if (Math.Abs(Math.Min(head.pos.y, tail.pos.y) - Math.Min(otherHead.pos.y, otherTail.pos.y)) > 18f)
                return false;

            int side = Math.Sign(otherHead.pos.x + otherTail.pos.x - head.pos.x - tail.pos.x);
            if (side == 0) return false;
            var front = (otherHead.pos.x - otherTail.pos.x) * side >= 0 ? otherHead : otherTail;
            var ahead = front.pos + Vector2.right * (side * (front.rad + 14f));
            Room current = follower.room;
            if (!Visible(current, front.pos) || !Visible(current, ahead) ||
                front.ContactPoint.x != side && !current.GetTile(ahead).Solid) return false;

            float ownEdge = Math.Max(side * head.pos.x + head.rad, side * tail.pos.x + tail.rad);
            float otherEdge = Math.Min(side * otherHead.pos.x - otherHead.rad, side * otherTail.pos.x - otherTail.rad);
            // A stationary partner facing a wall still has space behind it.
            // Keep the 36px clearance plus one tile and closing-speed allowance.
            if (CanApproachWallPartner(otherEdge - ownEdge, side, head.vel.x, otherHead.vel.x)) return false;
            state.followWallSide = side;
            state.navigation = "yield_partner_wall";
            // Hold the clearance while the partner is against the wall. A retreat
            // must stay on visible floor and must not use a shortcut entrance.
            if (otherEdge - ownEdge < 36f && ClearWallYield(current, head, tail, -side))
            {
                var at = current.GetTilePosition(tail.pos);
                QueueNativeNavigation(state, follower,
                    new NavigationTarget { kind = "point", x = at.x - side, y = at.y }, "follow");
            }
            return true;
        }

        private bool ClearWallYield(Room current, BodyChunk head, BodyChunk tail, int direction)
        {
            var foot = head.ContactPoint.y < 0 && (tail.ContactPoint.y >= 0 || head.pos.y < tail.pos.y) ? head : tail;
            float floorY = foot.pos.y - foot.rad - 3f;
            float travel = 16f + Math.Min(12f, Math.Max(0f, direction * tail.vel.x * 2f));
            for (int i = 0; i < 2; i++)
            {
                var chunk = i == 0 ? head : tail;
                for (float offset = chunk.rad; ; offset = Math.Min(offset + 10f, chunk.rad + travel))
                {
                    Vector2 point = chunk.pos + Vector2.right * (direction * offset);
                    var support = new Vector2(point.x, floorY);
                    if (!Visible(current, point) || !Visible(current, support)) return false;
                    var space = current.GetTile(point);
                    var below = current.GetTile(support);
                    if (space.Solid || space.AnyWater || space.Terrain == Room.Tile.TerrainType.ShortcutEntrance ||
                        below.wormGrass || !(below.Solid || below.Terrain == Room.Tile.TerrainType.Floor)) return false;
                    if (offset >= chunk.rad + travel) break;
                }
            }
            return true;
        }

        private bool HasFloor(int x, int y) { return HasFloor(room, x, y); }

        private static bool HasFloor(Room current, int x, int y)
        {
            return NativeMovement.Floor(current, new IntVector2(x, y));
        }

#if SLUGCHAT_QA
        private bool ClearJumpLane(Room current, Player actor, int x, int y)
        {
            var target = new IntVector2(x, y);
            var tile = current.GetTile(target);
            return Visible(current, current.MiddleOfTile(target)) && !tile.Solid && !current.GetTile(x, y + 1).Solid &&
                !tile.wormGrass && tile.Terrain != Room.Tile.TerrainType.ShortcutEntrance &&
                current.VisualContact(actor.mainBodyChunk.pos, current.MiddleOfTile(target));
        }
#endif

    }
}
