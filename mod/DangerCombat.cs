using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    public sealed partial class Observation
    {
        internal int appliedRescueRetreatX;
        internal int RescueRetreatX { get { return nativeNavigationRetreat ? appliedRescueRetreatX : navX; } }
    }

    public sealed class CombatTrajectory
    {
        public float launchX, launchY, velocityX, velocityY, missDistance, radius;
        public float crossingX, crossingY, targetX, targetY;
        public int ticks;
        public bool intersects;
#if SLUGCHAT_QA
        internal Vector2 impactVelocity;
#endif
    }

    public sealed partial class Plugin
    {
        private Player combatActor { get { return CurrentRole.combatActor; } set { CurrentRole.combatActor = value; } }
        private Room combatRoom { get { return CurrentRole.combatRoom; } set { CurrentRole.combatRoom = value; } }
        private Creature attemptedRescue { get { return CurrentRole.attemptedRescue; } set { CurrentRole.attemptedRescue = value; } }

        private bool CombatScene(Observation s)
        {
            if (room == null || s.habitat == null) return false;
            return s.sessionMode == "story" || s.sessionMode == "sandbox";
        }

        private bool SeeCombatPartner()
        {
            if (leader == null || leader.room != room || leader.inShortcut || leader.bodyChunks.Length != 2) return false;
            foreach (var chunk in leader.bodyChunks)
                if (!Visible(room, chunk.pos)) return false;
            return true;
        }

        private Creature ReadCombatPartner(Observation s)
        {
            if (!CombatScene(s)) return null;
            if (combatActor != body || combatRoom != room)
            {
                combatActor = body;
                combatRoom = room;
                attemptedRescue = null;
            }
            s.combat = new CombatObservation();
#if SLUGCHAT_QA
            if (allowQaCombatWeapon && room.game.session is SandboxGameSession)
            {
                s.combat.qaActorClass = body.slugcatStats.name.value;
                var placed = qaPredator == null ? null : qaPredator.realizedCreature as Lizard;
                if (placed != null && !placed.slatedForDeletetion && SeeItem(placed))
                {
                    s.combat.qaPlacedTargetId = ItemId(placed);
                    s.combat.qaPlacedTargetDead = placed.dead;
                }
            }
#endif
            if (!SeeCombatPartner()) return null;
            if (leader.bodyChunks[0].ContactPoint.y < 0 || leader.bodyChunks[1].ContactPoint.y < 0)
                s.nativePartnerFoot = leader.bodyChunks[1].pos;
            s.combat.partnerId = ItemId(leader);
            s.combat.partnerAlive = !leader.dead;
            Creature captor = null;
            foreach (var grasp in leader.grabbedBy)
            {
                var grabber = grasp == null ? null : grasp.grabber;
                if (!(grabber is Lizard) || !NativeCapture.Holds(grasp, leader)) continue;
                if (grabber.room != room || grabber.inShortcut || grabber.firstChunk == null ||
                    !Visible(room, grabber.firstChunk.pos)) return null;
                // When two captors hold the same victim a single throw cannot be safely scoped.
                if (captor != null && captor != grabber) return null;
                captor = grabber;
            }
            s.combat.partnerHeld = captor != null;
            s.combat.captorId = ItemId(captor);
            if (captor != null)
            {
                s.combat.captorX = captor.firstChunk.pos.x;
                s.combat.captorY = captor.firstChunk.pos.y;
            }
            if (captor == null && !NativeCapture.Grips(attemptedRescue, leader)) attemptedRescue = null;
            return !leader.dead && captor != null &&
                !captor.dead && ThreatRelationResolver.IsHostile(captor, body) ? captor : null;
        }

        private sealed class CombatShot
        {
            internal Creature target;
            internal Weapon weapon;
            internal int direction;
            internal CombatTrajectory trajectory;
        }

        internal static CounterReason RescueWindowBlock(Observation s, Danger observed)
        {
            if (s.combat == null || s.combat.partnerAlive != true || s.combat.partnerHeld != true ||
                s.danger == null || s.combat.captorId == null || s.combat.captorId != s.danger.creatureId)
                return CounterReason.rescue_target_changed;
            if (observed == null || !observed.visible || observed.creatureId != s.combat.captorId)
                return CounterReason.target_unwitnessed;
            if (!DangerLevels.IsEmergency(observed)) return CounterReason.not_emergency;
            return DefensiveCounter.FrameBlock(s, false);
        }

        private static CombatShot RejectRescue(Observation s, CounterReason reason)
        {
            s.combat.rescueBlock = reason.ToString();
            return null;
        }

        private CombatShot FindRescueThrow(Observation s)
        {
            s.appliedRescueRetreatX = control.AppliedRetreatX(s);
            var block = RescueWindowBlock(s, recentDanger);
            if (block != CounterReason.none) return RejectRescue(s, block);
            var target = s.encounterThreat;
            if (!(target is Lizard) || target != observedPredator || !target.Consious ||
                ItemId(target) != s.combat.captorId || !NativeCapture.Grips(target, leader))
                return RejectRescue(s, CounterReason.rescue_target_changed);
            if (attemptedRescue == target || !control.CounterAvailable(s))
                return RejectRescue(s, CounterReason.attempt_unavailable);
            if (!s.nextThrowHand.HasValue) return RejectRescue(s, CounterReason.no_throw_hand);

            var weapon = ItemInHand(body, s.nextThrowHand.Value) as Weapon;
            if (!EncounterWeapon(weapon) || weapon.room != room || !CanThrowItem(body, weapon))
                return RejectRescue(s, CounterReason.unsupported_weapon);
            if (!CanThrowAfterRetreat(s, snapshot, control.ConsumedInput))
                return RejectRescue(s, CounterReason.retreat_control_required);
            block = CounterReason.no_safe_trajectory;
            CombatTrajectory forecast;
            var shot = FindWeaponTrajectory(target, weapon, weapon is Spear, true, out forecast,
                rejected: reason => { if (reason > block) block = reason; });
            if (shot == null)
            {
                s.combat.trajectory = forecast;
                return RejectRescue(s, block);
            }
            if (!RescueAim(body, shot.direction)) return RejectRescue(s, CounterReason.native_pose_changed);
            return shot;
        }

        private CombatShot FindWeaponTrajectory(Creature target, Weapon weapon, bool plainSpear, bool rescue,
            out CombatTrajectory best, Player hunter = null, Action<CounterReason> rejected = null,
            bool hunting = false, string huntRegion = null)
        {
            best = null;
            var shooter = hunter ?? body;
            var current = shooter.room;
            var lizard = target as Lizard;
            Vector2 origin = shooter.mainBodyChunk.pos;
            if (RejectTrajectory(!Visible(current, origin), CounterReason.origin_unseen, rejected)) return null;
            var displacement = Vector2.ClampMagnitude(origin - shooter.mainBodyChunk.lastPos, 9f);
            var expectedBody = origin + displacement;
            var head = target.firstChunk;
            // Facing is locked to the currently witnessed target side. Predicted movement
            // and alternate body chunks may refine collision, never reverse the release.
            int targetDirection = Math.Sign(head.pos.x - origin.x);
            if (targetDirection == 0) return null;
            bool localCounter = hunter != null && !hunting;
            for (int candidate = rescue && plainSpear ? 1 : 0; candidate < target.bodyChunks.Length; candidate++)
            {
                // Prefer a body angle, but an armored head cannot veto self-defense.
                int i = localCounter && plainSpear ? (candidate + 1) % target.bodyChunks.Length : candidate;
#if SLUGCHAT_QA
                if (huntRegion == "body" && i == 0 || huntRegion == "mouth" && i != 0) continue;
#endif
                var chunk = target.bodyChunks[i];
                float dx = chunk.pos.x - expectedBody.x;
                int side = targetDirection;
                bool inRange = CombatThrowDistance(dx, localCounter, hunting);
                if (RejectTrajectory(!inRange, CounterReason.distance_out_of_range, rejected)) continue;
                bool seen = Visible(current, chunk.pos);
#if SLUGCHAT_QA
                seen = seen && (huntRegion == null || current.VisualContact(origin, chunk.pos));
#endif
                if (RejectTrajectory(!seen, CounterReason.target_chunk_unseen, rejected)) continue;
                if (!rescue && weapon is Rock)
                {
                    float height = chunk.pos.y - expectedBody.y;
                    bool rockInReach = hunting || localCounter ? Math.Abs(height) <= 24f : RockThrowInReach(dx, height);
                    if (RejectTrajectory(!rockInReach, CounterReason.distance_out_of_range, rejected)) continue;
                }
                // Player.ThrowObject offsets the release by (direction * 10, 4).
                var launch = expectedBody + new Vector2(side * 10, 4);
                if (RejectTrajectory(!Visible(current, launch) || !ThrowTerrainClear(current, origin, launch),
                    CounterReason.launch_blocked, rejected)) continue;
                var lane = launch + Vector2.up * 6f;
                bool alliesClear = hunter != null ? RoleAlliesClearOfThrow(shooter, current, lane, side, weapon is Rock, origin.x, weapon is Spear, target) :
                    AlliesClearOfThrow(lane, side, weapon is Spear, target);
                if (RejectTrajectory(!alliesClear, CounterReason.ally_blocks_throw, rejected)) continue;
                float force = Mathf.Lerp(1f, 1.5f, shooter.Adrenaline);
                float skill = !plainSpear ? 1f : shooter.slugcatStats.throwingSkill == 0 ? .77f :
                    shooter.slugcatStats.throwingSkill >= 2 ? 1.2f : 1f;
                var velocity = new Vector2((shooter.mainBodyChunk.vel.x * .2f + side * 40f * force) * skill,
                                           shooter.mainBodyChunk.vel.y * .5f + (plainSpear ? 1.5f : 3f));
                var prediction = ForecastThrow(launch, velocity, weapon.gravity, weapon.airFriction,
                    chunk.pos, chunk.vel, Math.Max(1, chunk.rad + weapon.firstChunk.rad),
                    (from, to) => Visible(current, to) && ThrowTerrainClear(current, from, to), rejected);
                if (prediction != null && (best == null || prediction.missDistance < best.missDistance)) best = prediction;
                if (prediction == null || !prediction.intersects) continue;
                Vector2 aim = new Vector2(prediction.targetX, prediction.targetY);
                if (RejectTrajectory(!Visible(current, aim), CounterReason.aim_point_unseen, rejected)) continue;
                bool headFirst = hunting && (head.pos.x - launch.x) * side > 0 &&
                    (target.bodyChunks[1].pos.x - head.pos.x) * side > 4f;
#if SLUGCHAT_QA
                if (huntRegion == "mouth")
                {
                    if (RejectTrajectory(lizard == null || !TrainingMouthAccepts(lizard, prediction.impactVelocity),
                        CounterReason.armored_body_blocks_throw, rejected)) continue;
                }
                else
#endif
                if (!localCounter && plainSpear && lizard != null && (rescue || headFirst || HeadFacesThrow(lizard, side)))
                {
                    if (RejectTrajectory(i == 0, CounterReason.armored_body_blocks_throw, rejected)) continue;
                    var shield = ForecastThrow(launch, velocity, weapon.gravity, weapon.airFriction,
                        head.pos, head.vel, head.rad + weapon.firstChunk.rad + (hunting ? 5f : 2f), (from, to) => true);
                    if (RejectTrajectory(shield != null && shield.intersects && shield.ticks <= prediction.ticks &&
                        (shield.crossingX - prediction.crossingX) * side <= 0,
                        CounterReason.armored_body_blocks_throw, rejected)) continue;
                }
                return new CombatShot { target = target, weapon = weapon, direction = side, trajectory = prediction };
            }
            return null;
        }

        private static bool ThrowTerrainClear(Room current, Vector2 from, Vector2 to)
        {
            return !current.GetTile(from).Solid && !current.GetTile(to).Solid &&
                !SharedPhysics.ExactTerrainRayTracePos(current, from, to).HasValue;
        }

        private static bool RejectTrajectory(bool blocked, CounterReason reason, Action<CounterReason> rejected)
        {
            if (blocked && rejected != null) rejected(reason);
            return blocked;
        }

        internal static bool WeaponCanHitPlayers(Room current, bool isSpear)
        {
            // Rain World Weapon.HitThisObject only exempts Player-thrown Spears from hitting Players;
            // Rocks always hit and stun teammates regardless of Options.friendlyFire.
            if (!isSpear) return true;
            if (current != null && current.game != null && current.game.IsArenaSession)
            {
                var arena = current.game.GetArenaGameSession;
                if (arena != null && arena.arenaSitting != null && arena.arenaSitting.gameTypeSetup != null)
                    return arena.arenaSitting.gameTypeSetup.spearsHitPlayers;
            }
            if (ModManager.CoopAvailable && !object.ReferenceEquals(Custom.rainWorld, null) && Custom.rainWorld.options != null)
                return Custom.rainWorld.options.friendlyFire;
            // Conservative fallback when RainWorld/Options is uninitialized (offline fixtures).
            return true;
        }

        private static bool FriendlyCreaturesClearCorridor(Room current, Player shooter, Vector2 fromPos,
            int direction, float targetDist, Creature explicitTarget)
        {
            if (current == null || current.physicalObjects == null) return true;
            for (int layerIndex = 0; layerIndex < current.physicalObjects.Length; layerIndex++)
            {
                var layer = current.physicalObjects[layerIndex];
                if (layer == null) continue;
                for (int o = 0; o < layer.Count; o++)
                {
                    var c = layer[o] as Creature;
                    if (c == null || c == shooter || c == explicitTarget || c is Player ||
                        c.dead || c.inShortcut || c.slatedForDeletetion || c.room != current || c.bodyChunks == null)
                        continue;
                    if (!ThreatRelationResolver.IsProtectedFriendlyCreature(c, shooter)) continue;
                    for (int i = 0; i < c.bodyChunks.Length; i++)
                    {
                        var chunk = c.bodyChunks[i];
                        if (chunk == null) continue;
                        float along = (chunk.pos.x - fromPos.x) * direction;
                        float dy = Math.Abs(chunk.pos.y - fromPos.y);
                        float clearance = chunk.rad + 19f;
                        if (along > -clearance && along <= targetDist + 24f && dy <= Math.Max(28f, clearance))
                            return false;
                    }
                }
            }
            return true;
        }

        private static bool FriendlyCreaturesClearLane(Room current, Player shooter, Vector2 origin,
            int direction, Creature explicitTarget)
        {
            if (current == null || current.physicalObjects == null) return true;
            for (int layerIndex = 0; layerIndex < current.physicalObjects.Length; layerIndex++)
            {
                var layer = current.physicalObjects[layerIndex];
                if (layer == null) continue;
                for (int o = 0; o < layer.Count; o++)
                {
                    var c = layer[o] as Creature;
                    if (c == null || c == shooter || c == explicitTarget || c is Player ||
                        c.dead || c.inShortcut || c.slatedForDeletetion || c.room != current || c.bodyChunks == null)
                        continue;
                    if (!ThreatRelationResolver.IsProtectedFriendlyCreature(c, shooter)) continue;
                    for (int i = 0; i < c.bodyChunks.Length; i++)
                    {
                        var chunk = c.bodyChunks[i];
                        if (chunk == null) continue;
                        if (AllyCouldEnterThrowLane(origin, direction, chunk.pos, chunk.vel, chunk.rad))
                            return false;
                    }
                }
            }
            return true;
        }

        private bool RoleAlliesClearOfThrow(Player shooter, Room current, Vector2 origin, int direction, bool rock, float actorX,
            bool isSpear = false, Creature explicitTarget = null)
        {
            if (WeaponCanHitPlayers(current, isSpear))
            {
                var players = current.game.Players;
                if (players == null) return false;
                foreach (var entity in players)
                {
                    if (entity == shooter.abstractCreature || entity.pos.room != current.abstractRoom.index) continue;
                    var ally = entity.realizedCreature as Player;
                    if (ally == null || ally.room != current || ally.inShortcut) return false;
                    foreach (var chunk in ally.bodyChunks)
                        if (!Visible(current, chunk.pos) ||
                            (rock && !BehindRockThrow(actorX, chunk.pos.x, direction)) ||
                            AllyCouldEnterThrowLane(origin, direction, chunk.pos, chunk.vel, chunk.rad)) return false;
                }
            }
            return FriendlyCreaturesClearLane(current, shooter, origin, direction, explicitTarget);
        }

        private static CombatTrajectory ForecastThrow(Vector2 launch, Vector2 velocity, float gravity, float airFriction,
            Vector2 target, Vector2 targetVelocity, float radius, Func<Vector2, Vector2, bool> clear,
            Action<CounterReason> rejected = null)
        {
            return ForecastThrowSteps(launch, velocity, gravity, airFriction, target, targetVelocity, radius, clear, rejected, 15);
        }

        private static CombatTrajectory ForecastThrowSteps(Vector2 launch, Vector2 velocity, float gravity, float airFriction,
            Vector2 target, Vector2 targetVelocity, float radius, Func<Vector2, Vector2, bool> clear,
            Action<CounterReason> rejected, int maxSteps, float targetGravity = 0f)
        {
            var from = launch;
            var targetVel = targetVelocity;
            var aim = target + targetVel;
            var speed = velocity;
            CombatTrajectory best = null;
            for (int step = 1; step <= maxSteps; step++)
            {
                var to = from + speed;
                var relative = from - aim;
                var change = speed - targetVel;
                float at = change.sqrMagnitude > .01f ? Mathf.Clamp01(-Vector2.Dot(relative, change) / change.sqrMagnitude) : 0;
                float miss = (relative + change * at).magnitude;
                bool hit = miss <= radius;
                if (hit && relative.sqrMagnitude > radius * radius && change.sqrMagnitude > .01f)
                {
                    float b = Vector2.Dot(relative, change);
                    float discriminant = b * b - change.sqrMagnitude * (relative.sqrMagnitude - radius * radius);
                    at = Mathf.Clamp01((-b - Mathf.Sqrt(Math.Max(0f, discriminant))) / change.sqrMagnitude);
                }
                var crossing = Vector2.Lerp(from, to, at);
                if (RejectTrajectory(!clear(from, hit ? crossing : to),
                    CounterReason.trajectory_obstructed, rejected)) return best;
                if (best == null || miss < best.missDistance)
                {
                    var where = aim + targetVel * at;
                    best = new CombatTrajectory { launchX = launch.x, launchY = launch.y, velocityX = velocity.x,
                        velocityY = velocity.y, missDistance = miss, radius = radius, crossingX = crossing.x,
                        crossingY = crossing.y, targetX = where.x, targetY = where.y, ticks = step,
#if SLUGCHAT_QA
                        intersects = miss <= radius, impactVelocity = speed };
#else
                        intersects = miss <= radius };
#endif
                }
                if (best.intersects) return best;
                from = to;
                if (targetGravity != 0f) targetVel.y -= targetGravity;
                aim += targetVel;
                speed = speed * airFriction - Vector2.up * gravity;
            }
            if (rejected != null) rejected(CounterReason.trajectory_miss);
            return best;
        }

        private void CommitRescueThrow(Observation s, CombatShot shot)
        {
            s.combat.choice = "rescue";
            s.combat.itemId = ItemId(shot.weapon);
            s.combat.hand = s.nextThrowHand;
            s.combat.targetId = s.danger.creatureId;
            s.combat.trajectory = shot.trajectory;
            var plan = s.counterPlan = new CounterPlan { choice = s.combat.choice, itemId = s.combat.itemId,
                itemType = shot.weapon.abstractPhysicalObject.type.value, targetId = s.combat.targetId,
                hand = s.nextThrowHand.Value, direction = shot.direction };
            // ThrowObject runs after checkInput has disposed the shooter's role scope.
            var role = CurrentRole;
            plan.verify = () =>
            {
                if (role.snapshot != s || role.predator != shot.target) return CounterReason.rescue_target_changed;
                using (new RoleScope(this, role))
                    return RescueInputBlock(s, plan, new Vector2(shot.trajectory.targetX, shot.trajectory.targetY));
            };
        }

        internal static bool RescueAim(Player actor, int direction)
        {
            if (!GroundWeaponContact(actor)) return false;
            if (actor.bodyMode == Player.BodyModeIndex.Stand)
                return Math.Abs(actor.mainBodyChunk.pos.x - actor.bodyChunks[1].pos.x) <= 8f;
            // A grounded crawl is usable only if it already points at the captor.
            return (actor.bodyMode == Player.BodyModeIndex.Crawl || actor.bodyMode == Player.BodyModeIndex.Default) &&
                CounterAimReady(actor, direction);
        }

        private CounterReason RescueInputBlock(Observation frame, CounterPlan plan, Vector2 aim)
        {
            if (body == null || room == null || body.room != room || body.inShortcut || !body.Consious ||
                body.grabbedBy.Count != 0 || body.Submersion >= .05f ||
                !RescueAim(body, plan.direction)) return CounterReason.native_pose_changed;
            var target = observedPredator;
            if (target == null || target.dead || !target.Consious || target.room != room || target.firstChunk == null)
                return CounterReason.target_unavailable;
            if (!Visible(room, target.firstChunk.pos)) return CounterReason.target_not_visible;
            if (ItemId(target) != plan.targetId) return CounterReason.target_identity_changed;
            var foot = room.GetTilePosition(body.bodyChunks[1].pos);
            if (frame.RescueRetreatX == 0 || !EscapeFloor(foot.x + frame.RescueRetreatX, foot.y))
                return CounterReason.retreat_control_required;
            if (NativeThrowHand(body) != plan.hand) return CounterReason.throw_hand_changed;
            var item = ItemInHand(body, plan.hand);
            if (item == null || item.room != room || ItemId(item) != plan.itemId) return CounterReason.weapon_changed;
            if (!SeeCombatPartner() || ItemId(leader) != frame.combat.partnerId || !(target is Lizard) ||
                !NativeCapture.Grips(target, leader) || leader.dead)
                return CounterReason.rescue_target_changed;
            var launch = body.mainBodyChunk.pos + new Vector2(plan.direction * 10, 4);
            if ((aim.x - launch.x) * plan.direction <= 0 ||
                (target.firstChunk.pos.x - body.mainBodyChunk.pos.x) * plan.direction <= 10) return CounterReason.native_aim_changed;
            if (!Visible(room, launch) || room.GetTile(launch).Solid) return CounterReason.launch_blocked;
            if (!Visible(room, aim) || !room.VisualContact(launch, aim)) return CounterReason.target_line_blocked;
            return AlliesClearOfThrow(launch + Vector2.up * 6, plan.direction, item is Spear, target) ? CounterReason.none : CounterReason.ally_blocks_throw;
        }

        private static bool HeadFacesThrow(Lizard target, int direction)
        {
            Vector2 facing = target.firstChunk.Rotation;
            if (facing.sqrMagnitude < .5f) return true;
            float angle = Vector2.Angle(Vector2.right * direction, -facing);
            return angle <= target.lizardParams.headShieldAngle + 20f * target.JawOpen + 8f;
        }

        private static bool CanThrowAfterRetreat(Observation current, Observation previous, Command consumed)
        {
            return current.navigation == "danger_retreat" && current.RescueRetreatX != 0 && previous != null &&
                previous.defenseActive && previous.navigation == "danger_retreat" && previous.danger != null &&
                previous.danger.episode == current.danger.episode &&
                previous.danger.creatureId == current.danger.creatureId && consumed != null && !consumed.toss &&
                (consumed.x != 0 || consumed.y != 0 || consumed.jump);
        }

        private static bool CombatThrowDistance(float horizontal, bool localSpear, bool hunting)
        {
            float distance = Math.Abs(horizontal);
            // Local self-defense uses the native flight forecast for its upper reach.
            return distance >= (hunting || localSpear ? 21f : 35f) && (localSpear || distance <= 120f);
        }

        private bool AlliesClearOfThrow(Vector2 origin, int direction, bool isSpear = false, Creature explicitTarget = null)
        {
            if (WeaponCanHitPlayers(room, isSpear))
            {
                var players = room.game.Players;
                if (players == null) return false;
                if (players.Count == 1)
                {
                    if (leader != null) return false;
                }
                else
                {
                    if (players.Count != 2 || !SeeCombatPartner()) return false;
                    foreach (var chunk in leader.bodyChunks)
                        if (AllyCouldEnterThrowLane(origin, direction, chunk.pos, chunk.vel, chunk.rad)) return false;
                }
            }
            return FriendlyCreaturesClearLane(room, body, origin, direction, explicitTarget);
        }

        private static bool AllyCouldEnterThrowLane(Vector2 origin, int direction, Vector2 position, Vector2 velocity, float radius)
        {
            Vector2 now = position - origin;
            Vector2 next = now + velocity * 15f;
            float clearance = radius + 19f;
            return Math.Max(now.x * direction, next.x * direction) >= -clearance &&
                Math.Min(now.y, next.y) <= -6f + clearance && Math.Max(now.y, next.y) >= -6f - clearance;
        }

        internal sealed class ActiveCombatShot
        {
            internal int direction;
            internal int hand;
            internal CombatWeaponSpec spec;
            internal bool allyBlocked;
            internal bool armoredHeadBlocked;
            internal bool outOfRange;
            internal bool noLineOfSight;
            internal bool verticalMiss;
            internal bool needsCrouch;
            internal string rejectDetail;
            internal float distance;
            internal Vector2 targetPos;

            internal bool CanFire
            {
                get
                {
                    return !outOfRange && !verticalMiss && !noLineOfSight && !allyBlocked && !armoredHeadBlocked;
                }
            }
        }

        internal static bool ActiveCombatAlliesClear(Room current, Player shooter, Vector2 fromPos,
            int direction, float targetDist, bool isSpear = false, Creature explicitTarget = null)
        {
            if (current == null) return true;
            if (WeaponCanHitPlayers(current, isSpear) && current.game != null && current.game.Players != null)
            {
                foreach (var entity in current.game.Players)
                {
                    if (entity == null || shooter != null && entity == shooter.abstractCreature) continue;
                    if (entity.pos.room != current.abstractRoom.index) continue;
                    var ally = entity.realizedCreature as Player;
                    if (ally == null || ally == shooter || ally.room != current || ally.inShortcut || ally.dead) continue;
                    if (ally.bodyChunks == null) continue;
                    for (int i = 0; i < ally.bodyChunks.Length; i++)
                    {
                        var chunk = ally.bodyChunks[i];
                        if (chunk == null) continue;
                        float along = (chunk.pos.x - fromPos.x) * direction;
                        float dy = Math.Abs(chunk.pos.y - fromPos.y);
                        float clearance = chunk.rad + 19f;
                        if (along > -clearance && along <= targetDist + 24f && dy <= Math.Max(28f, clearance))
                            return false;
                    }
                }
            }
            return FriendlyCreaturesClearCorridor(current, shooter, fromPos, direction, targetDist, explicitTarget);
        }

        private static Vector2 TargetBulkVelocity(Creature target, out float targetGravity)
        {
            targetGravity = 0f;
            Vector2 comVel = Vector2.zero;
            float totalMass = 0f;
            bool grounded = false;
            if (target.bodyChunks != null && target.bodyChunks.Length > 0)
            {
                for (int i = 0; i < target.bodyChunks.Length; i++)
                {
                    var chunk = target.bodyChunks[i];
                    if (chunk == null) continue;
                    float mass = chunk.mass > 0f ? chunk.mass : 1f;
                    comVel += chunk.vel * mass;
                    totalMass += mass;
                    if (chunk.ContactPoint.y < 0) grounded = true;
                }
            }
            if (totalMass > 0f) comVel /= totalMass;
            else if (target.mainBodyChunk != null) comVel = target.mainBodyChunk.vel;

            bool canFly = target.Template != null && target.Template.canFly;
            if (!canFly && grounded)
            {
                comVel.y = Mathf.Clamp(comVel.y, -Math.Abs(comVel.x), Math.Abs(comVel.x));
                targetGravity = 0f;
            }
            else if (!canFly)
            {
                targetGravity = target.room != null ? target.gravity : 0f;
            }
            return comVel;
        }

        private static bool ForecastActiveHit(Room current, Vector2 fromPos, Vector2 launch, int dir,
            Player actor, Creature target, CombatWeaponSpec spec, int hand, bool assumeStationary = false)
        {
            bool plainSpear = spec.typeName == "Spear";
            Weapon weapon = null;
            if (actor != null && actor.grasps != null && hand >= 0 && hand < actor.grasps.Length &&
                actor.grasps[hand] != null)
                weapon = actor.grasps[hand].grabbed as Weapon;
            float roomGravity = current != null ? current.gravity : 1f;
            float baseGravity = weapon != null ? weapon.gravity : 0.9f * roomGravity;
            float gravity = weapon is Spear || plainSpear ? Math.Max(0f, baseGravity - 0.45f) : baseGravity;
            float airFriction = weapon != null ? weapon.airFriction : 0.999f;
            float weaponRad = weapon != null && weapon.firstChunk != null ? weapon.firstChunk.rad : 3f;
            float playerRadiusBonus = actor != null ? 5f : 0f;
            float force = actor == null ? 1f : Mathf.Lerp(1f, 1.5f, actor.Adrenaline);
            float skill = !plainSpear || actor == null || actor.slugcatStats == null ? 1f :
                actor.slugcatStats.throwingSkill == 0 ? .77f :
                actor.slugcatStats.throwingSkill >= 2 ? 1.2f : 1f;
            float baseVx = !assumeStationary && actor != null && actor.mainBodyChunk != null ? actor.mainBodyChunk.vel.x * .2f : 0f;
            float baseVy = !assumeStationary && actor != null && actor.mainBodyChunk != null ? actor.mainBodyChunk.vel.y * .5f : 0f;
            var velocity = new Vector2((baseVx + dir * 40f * force) * skill, baseVy + (plainSpear ? 1.5f : 3f));

            float targetGravity;
            Vector2 bulkVel = TargetBulkVelocity(target, out targetGravity);
            Func<Vector2, Vector2, bool> clear = (from, to) => ThrowTerrainClear(current, from, to);
            if (target.bodyChunks != null && target.bodyChunks.Length > 0)
            {
                for (int i = 0; i < target.bodyChunks.Length; i++)
                {
                    var chunk = target.bodyChunks[i];
                    if (chunk == null) continue;
                    var pred = ForecastThrowSteps(launch, velocity, gravity, airFriction,
                        chunk.pos, bulkVel, Math.Max(1f, chunk.rad + weaponRad + playerRadiusBonus), clear, null, 22, targetGravity);
                    if (pred != null && pred.intersects) return true;
                }
                return false;
            }
            var main = target.mainBodyChunk;
            if (main == null) return false;
            var singlePred = ForecastThrowSteps(launch, velocity, gravity, airFriction,
                main.pos, bulkVel, Math.Max(1f, main.rad + weaponRad + playerRadiusBonus), clear, null, 22, targetGravity);
            return singlePred != null && singlePred.intersects;
        }

        internal static ActiveCombatShot EvaluateActiveCombatShot(Room current, Player actor,
            Creature target, CombatWeaponSpec spec, int hand)
        {
            var fromPos = actor.mainBodyChunk.pos;
            return EvaluateActiveCombatShotFrom(current, actor, fromPos, target, spec, hand, true);
        }

        internal static ActiveCombatShot EvaluateActiveCombatShotFrom(Room current, Player actor,
            Vector2 fromPos, Creature target, CombatWeaponSpec spec, int hand, bool allowCrouch = false,
            bool assumeStationary = false)
        {
            var targetChunk = target.mainBodyChunk;
            var targetPos = targetChunk.pos;
            float dx = targetPos.x - fromPos.x;
            float absDx = Math.Abs(dx);
            int dir = dx >= 0f ? 1 : -1;
            bool inRange = absDx >= spec.safeMinRange && absDx <= spec.maxRange;
            var shot = new ActiveCombatShot
            {
                direction = dir,
                hand = hand,
                spec = spec,
                distance = absDx,
                targetPos = targetPos,
                outOfRange = !inRange
            };
            if (!inRange)
            {
                shot.rejectDetail = "out_of_range";
                return shot;
            }

            var launch = fromPos + new Vector2(dir * 10f, 4f);
            bool launchOk = ThrowTerrainClear(current, fromPos, launch);
            bool anyVisual = false;
            BodyChunk clearChunk = null;
            if (current.VisualContact(fromPos, targetChunk.pos))
            {
                anyVisual = true;
                if (launchOk && ThrowTerrainClear(current, launch, targetChunk.pos))
                    clearChunk = targetChunk;
            }
            if (clearChunk == null && target.bodyChunks != null)
            {
                for (int i = 0; i < target.bodyChunks.Length; i++)
                {
                    var chunk = target.bodyChunks[i];
                    if (chunk == null || chunk == targetChunk) continue;
                    if ((chunk.pos.x - fromPos.x) * dir <= 0f) continue;
                    if (current.VisualContact(fromPos, chunk.pos))
                    {
                        anyVisual = true;
                        if (launchOk && ThrowTerrainClear(current, launch, chunk.pos))
                        {
                            clearChunk = chunk;
                            break;
                        }
                    }
                }
            }
            if (clearChunk == null)
            {
                shot.noLineOfSight = true;
                shot.rejectDetail = !anyVisual ? "los_visual" : (!launchOk ? "los_launch" : "los_line");
                return shot;
            }
            if (clearChunk != targetChunk)
            {
                shot.targetPos = clearChunk.pos;
                shot.distance = Math.Abs(clearChunk.pos.x - fromPos.x);
                absDx = shot.distance;
            }

            bool hit = ForecastActiveHit(current, fromPos, launch, dir, actor, target, spec, hand, assumeStationary);
            string missDetail = "vertical_miss_no_crouch";
            if (!hit && allowCrouch && actor != null && actor.bodyMode == Player.BodyModeIndex.Stand &&
                GroundWeaponContact(actor) && actor.bodyChunks != null && actor.bodyChunks.Length > 1 &&
                actor.bodyChunks[1] != null)
            {
                var crouchLaunch = new Vector2(fromPos.x + dir * 10f, actor.bodyChunks[1].pos.y + 4f);
                if (!ThrowTerrainClear(current, fromPos, crouchLaunch))
                {
                    missDetail = "vertical_miss_crouch_launch_blocked";
                }
                else if (ForecastActiveHit(current, fromPos, crouchLaunch, dir, actor, target, spec, hand, true))
                {
                    hit = true;
                    shot.needsCrouch = true;
                    launch = crouchLaunch;
                }
                else
                {
                    missDetail = "vertical_miss_stand_and_crouch";
                }
            }
            if (!hit)
            {
                shot.verticalMiss = true;
                shot.rejectDetail = missDetail;
                return shot;
            }

            if (!ActiveCombatAlliesClear(current, actor, launch, dir, absDx, spec.typeName == "Spear", target))
            {
                shot.allyBlocked = true;
                shot.rejectDetail = "ally_blocked";
            }

            var lizard = target as Lizard;
            if (spec.blockedByArmoredHead && lizard != null && HeadFacesThrow(lizard, dir))
            {
                shot.armoredHeadBlocked = true;
                if (shot.rejectDetail == null) shot.rejectDetail = "armored_head";
            }
            return shot;
        }

        private static bool IsValidCandidateShot(ActiveCombatShot shot, bool spacingBack)
        {
            return shot != null && !shot.outOfRange && !shot.verticalMiss &&
                !shot.noLineOfSight && !shot.allyBlocked &&
                (spacingBack || !shot.armoredHeadBlocked);
        }

        internal static NavigationTarget FindActiveCombatPosition(Room current, Player actor,
            Creature target, CombatWeaponSpec spec, HashSet<IntVector2> known, Observation frame,
            bool spacingBack = false, float desiredMinDist = 0f)
        {
            if (current == null || actor == null || target == null || spec == null || frame == null ||
                actor.mainBodyChunk == null || target.mainBodyChunk == null) return null;
            var actorTile = current.GetTilePosition(actor.mainBodyChunk.pos);
            var targetPos = target.mainBodyChunk.pos;
            float actorSide = actor.mainBodyChunk.pos.x - targetPos.x;
            float minDist = spacingBack ? Math.Max(spec.safeMinRange + 20f, desiredMinDist) : spec.safeMinRange + 20f;
            float maxDist = Math.Max(minDist + 20f, spec.maxRange - 20f);
            float preferredDist = spacingBack ? Math.Min(maxDist, minDist + 60f) : 190f;
            float standOffset = frame.physics != null && frame.physics.bodyLength > 0f && frame.physics.rearRadius > 0f
                ? frame.physics.rearRadius + frame.physics.bodyLength - 10f : 15f;
            float crouchOffset = frame.physics != null && frame.physics.rearRadius > 0f
                ? frame.physics.rearRadius - 10f : -2f;
            IntVector2? best = null;
            float bestScore = float.MaxValue;

            IEnumerable<IntVector2> candidates = known != null && known.Count > 0 ? (IEnumerable<IntVector2>)known : null;
            if (candidates == null) return null;
            foreach (var tile in candidates)
            {
                if (tile.x <= 0 || tile.x >= current.TileWidth - 1 || tile.y <= 0 || tile.y >= current.TileHeight - 1)
                    continue;
                var cell = current.GetTile(tile);
                if (cell.Solid || cell.wormGrass || cell.AnyWater) continue;
                var below = current.GetTile(tile.x, tile.y - 1);
                bool standableFloor = NativeMovement.Floor(current, new IntVector2(tile.x, tile.y - 1)) && !below.wormGrass;
                bool onHBeam = cell.horizontalBeam;
                bool onVBeam = cell.verticalBeam;
                if (!standableFloor && !onHBeam && !onVBeam) continue;
                var above = current.GetTile(tile.x, tile.y + 1);
                if (above.Solid && !onVBeam && !standableFloor) continue;

                var center = current.MiddleOfTile(tile);
                // Hard invariant: never pick a firing tile across the target's body (no charging past its jaws).
                if (actorSide != 0f && (center.x - targetPos.x) * actorSide <= 0f) continue;

                float absDx = Math.Abs(targetPos.x - center.x);
                if (absDx < minDist || absDx > maxDist) continue;
                int moveDist = Math.Abs(tile.x - actorTile.x) + Math.Abs(tile.y - actorTile.y);
                float distPenalty = Math.Abs(absDx - preferredDist) * 0.1f;
                float score = moveDist + distPenalty;

                // Keep candidate selection cheap by comparing score before raytracing.
                if (score >= bestScore) continue;
                bool valid = false;
                if (!above.Solid && (standableFloor || onHBeam))
                {
                    var standPos = new Vector2(center.x, center.y + standOffset);
                    valid = IsValidCandidateShot(EvaluateActiveCombatShotFrom(current, actor, standPos, target, spec, 0, false, true), spacingBack);
                }
                if (!valid && standableFloor)
                {
                    var crouchPos = new Vector2(center.x, center.y + crouchOffset);
                    valid = IsValidCandidateShot(EvaluateActiveCombatShotFrom(current, actor, crouchPos, target, spec, 0, false, true), spacingBack);
                }
                if (!valid && onVBeam)
                {
                    valid = IsValidCandidateShot(EvaluateActiveCombatShotFrom(current, actor, center, target, spec, 0, false, true), spacingBack);
                }
                if (!valid) continue;
                bestScore = score;
                best = tile;
            }
            if (!best.HasValue) return null;
            return new NavigationTarget
            {
                kind = "point",
                room = frame.room,
                x = best.Value.x,
                y = best.Value.y
            };
        }

    }
}
