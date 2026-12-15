using System;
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
                bool alliesClear = hunter != null ? RoleAlliesClearOfThrow(shooter, current, lane, side, weapon is Rock, origin.x) :
                    AlliesClearOfThrow(lane, side);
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

        private bool RoleAlliesClearOfThrow(Player shooter, Room current, Vector2 origin, int direction, bool rock, float actorX)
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
            return true;
        }

        private static CombatTrajectory ForecastThrow(Vector2 launch, Vector2 velocity, float gravity, float airFriction,
            Vector2 target, Vector2 targetVelocity, float radius, Func<Vector2, Vector2, bool> clear,
            Action<CounterReason> rejected = null)
        {
            var from = launch;
            var aim = target + targetVelocity;
            var speed = velocity;
            CombatTrajectory best = null;
            for (int step = 1; step <= 15; step++)
            {
                var to = from + speed;
                var relative = from - aim;
                var change = speed - targetVelocity;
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
                    var where = aim + targetVelocity * at;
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
                aim += targetVelocity;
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
            return AlliesClearOfThrow(launch + Vector2.up * 6, plan.direction) ? CounterReason.none : CounterReason.ally_blocks_throw;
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

        private bool AlliesClearOfThrow(Vector2 origin, int direction)
        {
            var players = room.game.Players;
            if (players == null) return false;
            if (players.Count == 1) return leader == null;
            if (players.Count != 2 || !SeeCombatPartner()) return false;
            foreach (var chunk in leader.bodyChunks)
                if (AllyCouldEnterThrowLane(origin, direction, chunk.pos, chunk.vel, chunk.rad)) return false;
            return true;
        }

        private static bool AllyCouldEnterThrowLane(Vector2 origin, int direction, Vector2 position, Vector2 velocity, float radius)
        {
            Vector2 now = position - origin;
            Vector2 next = now + velocity * 15f;
            float clearance = radius + 19f;
            return Math.Max(now.x * direction, next.x * direction) >= -clearance &&
                Math.Min(now.y, next.y) <= -6f + clearance && Math.Max(now.y, next.y) >= -6f - clearance;
        }

    }
}
