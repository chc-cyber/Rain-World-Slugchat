using System;
using System.Collections.Generic;
using UnityEngine;

namespace Slugchat
{
    public sealed partial class Plugin
    {
        private bool TryCautionCounter(Observation frame, Player actor, Room current, Control driver)
        {
            if (!driver.DefendsAgainstDanger || !driver.CounterThreat(frame) || DangerLevels.IsEmergency(frame.danger) ||
                frame.breathControl || frame.breathSurfacing) return false;
            string previous = frame.navigation;
            frame.navigation = "danger_hold";
            if (TryLocalCounter(frame, actor, current, driver)) return true;
            frame.navigation = previous;
            return false;
        }

        private bool TryLocalCounter(Observation frame, Player actor, Room current, Control driver)
        {
            var decision = frame.counterDecision = new CounterDecision { targetId = frame.danger == null ? null :
                frame.danger.creatureId, hand = frame.nextThrowHand };
            var target = frame.encounterThreat;
            if (target == null) return decision.Reject(CounterReason.no_target, "no_candidate");
            bool turnOnly = frame.animation == "CrawlTurn" && target.firstChunk != null &&
                driver.ContinuingCounterTurn(frame, Math.Sign(target.firstChunk.pos.x - actor.mainBodyChunk.pos.x));
            var block = DefensiveCounter.FrameBlock(frame, true, turnOnly);
            if (block != CounterReason.none) return decision.Reject(block);
            if (!frame.nextThrowHand.HasValue) return decision.Reject(CounterReason.no_throw_hand, "no_candidate");
            if (!WitnessedCounterTarget(frame)) return decision.Reject(CounterReason.target_unwitnessed);
            if (!driver.CounterAvailable(frame)) return decision.Reject(CounterReason.attempt_unavailable);

            int nativeHand = frame.nextThrowHand.Value;
            int hand = nativeHand;
            if (!turnOnly && driver.PrefersCounterSpear(frame) && ItemInHand(actor, nativeHand) is Rock)
                for (int other = 0; other < actor.grasps.Length; other++)
                    if (ItemInHand(actor, other) != null && ItemInHand(actor, other).GetType() == typeof(Spear) &&
                        CanThrowItem(actor, ItemInHand(actor, other))) { hand = other; break; }
            decision.hand = hand;
            var weapon = ItemInHand(actor, hand) as Weapon;
            string weaponType = decision.weapon = LocalCounterWeapon(weapon);
            if (weaponType == null) return decision.Reject(CounterReason.unsupported_weapon, "no_candidate");
            var profile = PredatorProfiles.Of(frame.danger);
            CombatShot shot;
            int? preparingHand = hand != nativeHand ? (int?)nativeHand : null;
            block = ReadLocalShot(frame, actor, current, target, weapon, hand, profile, driver, out shot, out decision.pressure, preparingHand);
            if (block != CounterReason.none) return decision.Reject(block);
            int direction = shot.direction;
            string itemId = ItemId(weapon);
            if (itemId == null) return decision.Reject(CounterReason.weapon_identity_unavailable);
            frame.tacticalWeaponType = weaponType;

            if (preparingHand.HasValue)
            {
                decision.status = "preparing";
                frame.tactics = driver.EvaluateTactics(frame, "face", decision.pressure.Value, false);
                frame.encounterAimInput = new Command();
                frame.verifyEncounterAim = () =>
                {
                    using (new ViewScope(this, RoleView(actor)))
                        return RecheckLocalShot(frame, actor, current, target, weapon, hand, profile, direction, driver, preparingHand);
                };
                frame.applyEncounterAim = () => actor.SwitchGrasps(nativeHand, hand);
                return true;
            }

            // Keep a validated turn available if the native pose changes between planning
            // and final input consumption. Control prefers the toss only while its check passes.
            frame.encounterAimInput = new Command { x = direction };
            frame.verifyEncounterAim = () =>
            {
                using (new ViewScope(this, RoleView(actor)))
                {
                    var facingBlock = driver.CounterFacingBlock(frame, direction);
                    if (facingBlock != CounterReason.none) return facingBlock;
                    var turnBlock = SafeCounterTurn(frame, actor, current, target, direction, profile);
                    if (turnBlock != CounterReason.none) return turnBlock;
                    var shotBlock = RecheckLocalShot(frame, actor, current, target, weapon, hand, profile, direction, driver);
                    return shotBlock == CounterReason.none ? driver.CounterFacingBlock(frame, direction, consume: true) : shotBlock;
                }
            };
            if (turnOnly || !CounterAimReady(actor, direction))
            {
                block = driver.CounterFacingBlock(frame, direction);
                if (block == CounterReason.none) block = SafeCounterTurn(frame, actor, current, target, direction, profile);
                if (block != CounterReason.none)
                {
                    frame.encounterAimInput = null;
                    frame.verifyEncounterAim = null;
                    return decision.Reject(block);
                }
                decision.status = "facing";
                frame.tactics = driver.EvaluateTactics(frame, "face", decision.pressure.Value, false);
                frame.navigation = "danger_face_threat";
                return true;
            }

            frame.tactics = driver.EvaluateTactics(frame, "counter", decision.pressure.Value, false);
            frame.navigation = "danger_counter";
            frame.counterPlan = new CounterPlan { choice = weaponType == "FlareBomb" ? "flare" :
                weaponType == "Spear" ? "spear" : "rock", hand = hand, itemId = itemId,
                itemType = weapon.abstractPhysicalObject.type.value, targetId = frame.danger.creatureId,
                direction = direction, localStrategy = true,
                verify = () =>
                {
                    using (new ViewScope(this, RoleView(actor)))
                        return CounterAimReady(actor, direction) ?
                            RecheckLocalShot(frame, actor, current, target, weapon, hand, profile, direction, driver) :
                            CounterReason.native_aim_changed;
                } };
            return true;
        }

        private static string LocalCounterWeapon(Weapon weapon)
        {
            if (weapon == null) return null;
            var type = weapon.GetType();
            return type == typeof(Spear) || type == typeof(Rock) || type == typeof(FlareBomb) ? type.Name : null;
        }

        private static bool WitnessedCounterTarget(Observation frame)
        {
            var observed = frame.incidentObservedDanger;
            return observed != null && observed.visible && observed.creatureId == frame.danger.creatureId;
        }

        private static bool NativeCounterAim(Player actor, int direction)
        {
            // Default/narrow poses read input[0].x (or flipDirection when x is zero);
            // wider poses read the two chunks. Neither pose is an alignment guarantee.
            return Math.Abs(direction) == 1 && actor.input != null && actor.input.Length != 0 &&
                actor.flipDirection == direction && actor.ThrowDirection == direction;
        }

        // UpdateAnimation / UpdateBodyMode run between checkInput and GrabUpdate.
        // Default reads keys, but a grounded wide crawl can switch back to reading
        // head/rear order before ThrowObject. Never arm a toss on that transient.
        internal static bool CounterAimReady(Player actor, int direction)
        {
            return NativeCounterAim(actor, direction) && actor.animation != Player.AnimationIndex.CrawlTurn &&
                !(actor.bodyMode == Player.BodyModeIndex.Default && !actor.standing &&
                  (actor.mainBodyChunk.pos.x - actor.bodyChunks[1].pos.x) * direction <= -15f);
        }

        internal static string NativeCounterReleaseBlock(Player actor, Creature target, int direction)
        {
            if (target == null || target.firstChunk == null) return "target_missing";
            if (actor.room == null || target.room != actor.room) return "target_room_changed";
            if (Math.Sign(target.firstChunk.pos.x - actor.mainBodyChunk.pos.x) != direction) return "target_side_changed";
            if (direction != 1 && direction != -1) return "invalid_direction";
            if (actor.input == null || actor.input.Length == 0) return "input_missing";
            if (actor.flipDirection != direction) return "facing_changed";
            if (actor.input[0].x != direction) return "horizontal_input_changed";
            return actor.ThrowDirection == direction ? null : "throw_direction_changed";
        }

        private static bool CounterTurnPose(Observation frame, Player actor, Room current)
        {
            return CounterWeaponPose(actor, current) || frame.animation == "CrawlTurn" &&
                actor.animation == Player.AnimationIndex.CrawlTurn && WeaponReady(actor, current) &&
                (actor.mainBodyChunk.ContactPoint.y < 0 || actor.bodyChunks[1].ContactPoint.y < 0);
        }

        private CounterReason SafeCounterTurn(Observation frame, Player actor, Room current, Creature target, int facing,
            PredatorProfile profile)
        {
            if (!CounterTurnPose(frame, actor, current)) return CounterReason.native_pose_changed;
            if (target.room != current || target.firstChunk == null) return CounterReason.target_unavailable;
            var head = actor.mainBodyChunk;
            var rear = actor.bodyChunks[1];
            var threat = target.firstChunk;
            var delta = threat.pos - head.pos;
            if (delta.x * facing <= 0) return CounterReason.turn_wrong_side;
            var live = PrimitiveExecutor.LiveFrame(actor, frame, frame.physics);
            var support = NativeMovement.AlongSupport(live, current, facing, at => Visible(current, current.MiddleOfTile(at)));
            if (support == null && !CounterCorridorTurnSupport(current, live, facing)) return CounterReason.turn_no_support;
            int horizon = CounterTurnTicks(actor, facing, frame.physics) + 1;
            if (PrimaryThreatCanReach(threat, head, horizon, profile, current.VisualContact) ||
                PrimaryThreatCanReach(threat, rear, horizon, profile, current.VisualContact))
                return CounterReason.turn_primary_threat_too_close;
            return CounterTurnClear(frame.routeThreats, frame.danger.creatureId, head.pos, rear.pos, facing,
                current.VisualContact) ? CounterReason.none : CounterReason.turn_unsafe_threat;
        }

        private static int CounterTurnTicks(Player actor, int facing, PhysicsProfile physics)
        {
            float away = Mathf.Max(0f, Mathf.Max(-actor.mainBodyChunk.vel.x * facing, -actor.bodyChunks[1].vel.x * facing));
            if (away == 0f && CounterAimReady(actor, facing)) return 0;
            float acceleration = physics == null ? 1.2f : physics.horizontalAcceleration;
            // Two native input ticks for the direction change, with up to four
            // more to decelerate. Keep the extrapolation short even on a slope.
            return 2 + Mathf.Min(4, Mathf.CeilToInt(away / Mathf.Max(.75f, acceleration)));
        }

        private static bool PrimaryThreatCanReach(BodyChunk threat, BodyChunk body, int horizon,
            PredatorProfile profile, Func<Vector2, Vector2, bool> openLine)
        {
            float reach = Mathf.Max(profile.PreferredSpacing * .5f, threat.rad + body.rad + 12f);
            for (int tick = 0; tick <= horizon; tick++)
            {
                var projected = threat.pos + threat.vel * tick;
                if ((projected - body.pos).sqrMagnitude < reach * reach &&
                    openLine(threat.pos, projected) && openLine(projected, body.pos)) return true;
            }
            return false;
        }

        private static bool CounterCorridorTurnSupport(Room current, Observation frame, int facing)
        {
            if (!DefensiveCounter.HorizontalCorridorPose(frame.bodyMode, frame.x, frame.y, frame.footX, frame.footY)) return false;
            var head = current.GetTilePosition(new Vector2(frame.x + facing * 12f, frame.y));
            var foot = current.GetTilePosition(new Vector2(frame.footX + facing * 12f, frame.footY));
            return NativeMovement.Open(current, head) && NativeMovement.Open(current, foot) &&
                NativeMovement.Floor(current, head + new RWCustom.IntVector2(0, -1)) &&
                NativeMovement.Floor(current, foot + new RWCustom.IntVector2(0, -1));
        }

        private static bool CounterTurnClear(IList<RouteThreat> threats, string primary,
            Vector2 head, Vector2 foot, int facing, Func<Vector2, Vector2, bool> openLine)
        {
            if (threats == null) return true;
            var advance = Vector2.right * (12f * facing);
            foreach (var threat in threats)
            {
                if (threat.id == primary) continue;
                var next = threat.position + Vector2.ClampMagnitude(threat.velocity * 2f, 12f);
                if ((next - head - advance).sqrMagnitude < 30f * 30f && openLine(threat.position, head) ||
                    (next - foot - advance).sqrMagnitude < 30f * 30f && openLine(threat.position, foot)) return false;
            }
            return true;
        }

        private CounterReason RecheckLocalShot(Observation frame, Player actor, Room current, Creature target, Weapon weapon,
            int hand, PredatorProfile profile, int direction, Control driver, int? preparingHand = null)
        {
            int? pressure;
            CombatShot shot;
            var block = ReadLocalShot(frame, actor, current, target, weapon, hand, profile, driver, out shot, out pressure, preparingHand);
            return block == CounterReason.none && shot.direction != direction ? CounterReason.native_aim_changed : block;
        }

        private static bool PrimaryCounterWindow(Danger observed, float distance, float closing, float horizontal,
            float preferredSpacing, int retreat)
        {
            return observed.blocksRoute || closing > 1.1f ||
                DangerLevels.IsEmergency(observed) && (distance <= preferredSpacing || horizontal * retreat < 0);
        }

        private CounterReason ReadLocalShot(Observation frame, Player actor, Room current, Creature target, Weapon weapon,
            int hand, PredatorProfile profile, Control driver, out CombatShot shot, out int? pressure, int? preparingHand = null)
        {
            shot = null;
            pressure = null;
            if (!CounterTurnPose(frame, actor, current)) return CounterReason.native_pose_changed;
            if (target.dead || !target.Consious || target.room != current || target.inShortcut ||
                target.firstChunk == null || target.slatedForDeletetion) return CounterReason.target_unavailable;
            if (ItemId(target) != frame.danger.creatureId) return CounterReason.target_identity_changed;
            if (!ThreatRelationResolver.IsHostile(target, actor)) return CounterReason.target_not_hostile;
            if (!Visible(current, target.firstChunk.pos)) return CounterReason.target_not_visible;
            if (target.grasps != null && Array.Exists(target.grasps, grasp => grasp != null && grasp.grabbed is Player))
                return CounterReason.target_holding_player;
            if (ItemInHand(actor, hand) != weapon || weapon.room != current || !CanThrowItem(actor, weapon))
                return CounterReason.weapon_changed;
            if (NativeThrowHand(actor) != (preparingHand ?? hand) || preparingHand.HasValue &&
                !(ItemInHand(actor, preparingHand.Value) is Rock)) return CounterReason.throw_hand_changed;

            var delta = target.firstChunk.pos - actor.mainBodyChunk.pos;
            float distance = delta.magnitude;
            float closing = Vector2.Dot(actor.mainBodyChunk.vel - target.firstChunk.vel, delta.normalized);
            if (!PrimaryCounterWindow(frame.incidentObservedDanger, distance, closing, delta.x, profile.PreferredSpacing, frame.navX))
                return CounterReason.no_pressure_window;

            float risk = Math.Max(0, profile.AlertRadius - distance) * .56f + Math.Max(0, closing) * 5f;
            pressure = Mathf.Clamp(Mathf.RoundToInt(risk * profile.DangerWeight), 0, 100);
            var block = driver.CounterPolicyBlock(frame, LocalCounterWeapon(weapon), pressure.Value);
            if (block != CounterReason.none) return block;
            block = CounterReason.no_safe_trajectory;
            Action<CounterReason> rejected = reason => { if (reason > block) block = reason; };
            CombatTrajectory forecast;
            shot = FindWeaponTrajectory(target, weapon, weapon is Spear, false, out forecast, hunter: actor, rejected: rejected);
            return shot == null ? block : CounterReason.none;
        }
    }
}
