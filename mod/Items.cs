using System;
using System.Collections.Generic;
using System.Reflection;
using RWCustom;

namespace Slugchat
{
    public sealed partial class Plugin
    {
        private const int ItemHistoryLimit = 12;
        private static readonly MethodInfo IsObjectThrowable = typeof(Player).GetMethod("IsObjectThrowable",
            BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo NativeReleaseObject = typeof(Player).GetMethod("ReleaseObject",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(int), typeof(bool) }, null);
        private static readonly ItemInteraction[] NoItemInteractions = new ItemInteraction[0];
        private readonly Queue<ItemInteraction>[] roleItems = new Queue<ItemInteraction>[5];
        private readonly Dictionary<Weapon, ItemInteraction> inFlight = new Dictionary<Weapon, ItemInteraction>();
        private readonly Dictionary<Weapon, Player> itemThrowers = new Dictionary<Weapon, Player>();
        private readonly Dictionary<Weapon, ActionScriptFlight> actionScriptFlights = new Dictionary<Weapon, ActionScriptFlight>();
        private readonly Dictionary<DangleFruit, ItemInteraction> struckFruit = new Dictionary<DangleFruit, ItemInteraction>();
        private long itemEventId;

        partial void ResetQaItems(List<Weapon> expired);
        partial void ReadQaLaunchDetails(PhysicalObject item, ItemInteraction receipt);
        partial void UseQaPrimingRoute(Player actor, PhysicalObject item, ref Observation frame, ref Control route);
        partial void ReadQaPrimingInput(Player actor, Observation frame, Command input, Control route, ActorInputReceipt final,
            ref bool attributable, ref long action, ref long counterAttempt);
        partial void AnnotateQaThrow(Observation frame, Control route, Command input, ItemInteraction receipt);
        partial void ReadQaImpact(Weapon weapon, Creature target, SharedPhysics.CollisionResult collision, ItemInteraction launch,
            ref float? health, ref string region);
        partial void RecordQaImpact(Weapon weapon, Creature target, ItemInteraction launch, ItemInteraction impact,
            bool hit, int stunBefore, float? health, string region);
        partial void CopyQaThrowOutcome(ItemInteraction launch, ItemInteraction receipt);
        partial void ReadQaFlightReadiness(ItemInteraction launch, ref bool requireReady);

        private sealed class ActionScriptFlight
        {
            internal readonly Control control;
            internal readonly ItemInteraction launch;

            internal ActionScriptFlight(Control control, ItemInteraction launch)
            { this.control = control; this.launch = launch; }
        }

        private void ResetItems()
        {
            var expired = new List<Weapon>();
            ResetQaItems(expired);
            foreach (var pair in inFlight)
                if (statusGame == null || pair.Key.slatedForDeletetion) expired.Add(pair.Key);
            foreach (var weapon in expired) ForgetItemFlight(weapon);
            if (statusGame == null)
            {
                System.Array.Clear(roleItems, 0, roleItems.Length);
                ClearFoodEvidence();
                struckFruit.Clear();
                externalForage.Clear();
            }
        }

        private static PhysicalObject ItemInHand(Player actor, int hand)
        {
            if (hand < 0 || hand >= actor.grasps.Length) return null;
            var grasp = actor.grasps[hand];
            return grasp == null ? null : grasp.grabbed;
        }

        private static bool CanThrowItem(Player actor, PhysicalObject item)
        {
            return IsObjectThrowable == null ? item is Weapon :
                (bool)IsObjectThrowable.Invoke(actor, new object[] { item });
        }

        private Observation ItemActor(Player actor, out Control route, bool requireReady = true)
        {
            route = null;
            int slot = ActorSlot(actor);
            if (slot < 1 || slot > 4 || actor.room == null || actor.room.abstractRoom == null) return null;
            var role = RoleFor(actor);
            var frame = role == null ? null : role.snapshot;
            if (frame == null || requireReady && frame.status != "ready" || frame.room != actor.room.abstractRoom.name ||
                frame.slot != slot || frame.storySession != storySession) return null;
            route = role.control;
            return route == null ? null : frame;
        }

        private ItemInteraction[] ItemsFor(int slot, long epoch, string at)
        {
            if (slot < 1 || slot > 4 || roleItems[slot] == null) return NoItemInteractions;
            var current = new List<ItemInteraction>();
            foreach (var receipt in roleItems[slot])
                if (receipt.epoch == epoch && receipt.room == at && receipt.storySession == storySession) current.Add(receipt);
            return current.Count == 0 ? NoItemInteractions : current.ToArray();
        }

        private void ReadRoleItemEvidence(Player actor, Observation next, bool changed)
        {
            Control route;
            var previous = changed ? null : ItemActor(actor, out route, requireReady: false);
            next.itemInteractions = previous == null || previous.status != next.status
                ? NoItemInteractions : ItemsFor(previous.slot, previous.epoch, previous.room);
            next.lastFoodEaten = ReadRoleFoodEvidence(actor, previous, next);
        }

        private ItemInteraction RecordItem(string kind, PhysicalObject item, int hand, long action,
            Observation actor = null, SelfRescueObservation rescue = null, long counterAttempt = 0)
        {
            var receipt = CreateItemReceipt(kind, item, hand, action, actor, rescue, counterAttempt);
            if (receipt != null) AddItemReceipt(receipt);
            return receipt;
        }

        private ItemInteraction CreateItemReceipt(string kind, PhysicalObject item, int hand, long action,
            Observation actor, SelfRescueObservation rescue = null, long counterAttempt = 0)
        {
            string id = ItemId(item);
            if (id == null || item.firstChunk == null) return null;
            if (actor == null) actor = snapshot;
            if (actor == null) return null;
            long receiptId = ++itemEventId;
            var receipt = new ItemInteraction { id = receiptId, action = action, tick = tick + 1,
                kind = kind, itemId = id, itemType = item.abstractPhysicalObject.type.value, hand = hand,
                room = actor.room, slot = actor.slot, epoch = actor.epoch, storySession = actor.storySession,
                throwId = kind == "thrown" ? receiptId : 0,
                x = item.firstChunk.pos.x, y = item.firstChunk.pos.y };
            var plan = actor.counterPlan;
            if (kind == "thrown" && action == 0 && counterAttempt != 0 && plan != null &&
                plan.itemId == id && plan.hand == hand)
            {
                receipt.counterAttemptId = counterAttempt;
                receipt.combatChoice = plan.choice;
                receipt.combatTargetId = plan.targetId;
            }
            if (rescue != null)
            {
                receipt.combatChoice = "self_rescue";
                receipt.combatTargetId = rescue.captorId;
            }
            ReadQaLaunchDetails(item, receipt);
            return receipt;
        }

        private void AddItemReceipt(ItemInteraction receipt)
        {
            if (receipt.slot < 1 || receipt.slot > 4) return;
#if SLUGCHAT_QA
            if (QueueQaPrimingReceipt(receipt)) return;
#endif
            var history = roleItems[receipt.slot] ??
                (roleItems[receipt.slot] = new Queue<ItemInteraction>(ItemHistoryLimit));
            if (history.Count == ItemHistoryLimit) history.Dequeue();
            history.Enqueue(receipt);
        }

        private void PickUpItem(On.Player.orig_SlugcatGrab orig, Player actor, PhysicalObject item, int hand)
        {
            Control route;
            var frame = ItemActor(actor, out route);
            var input = route == null ? null : route.ConsumedInput;
            var final = route == null ? null : route.FinalItemInput(frame, tick + 1);
            var before = ItemInHand(actor, hand);
            if (input != null && input.nativeRetreatPickupItem != null && final != null && final.source == "defense" &&
                (!final.pickupBySource || input.nativeRetreatPickupItem != ItemId(item) || before != null ||
                 !LooseRetreatWeapon(actor, item) || !SeeItem(actor.room, item) || !actor.CanIPickThisUp(item)))
                return;
            if (input != null && input.nativeNavigationItem != null && final != null && final.source == "primitive_navigation" &&
                (!final.pickupBySource || input.nativeNavigationItem != ItemId(item) || before != null ||
                 !actor.CanIPickThisUp(item) || item.grabbedBy.Count != 0))
                return;
            if (input != null && input.equipmentPickup != null &&
                (final == null || !final.pickupBySource || !final.action.HasValue ||
                 ItemId(item) != input.equipmentPickup || !SeeItem(actor.room, item) || !actor.CanIPickThisUp(item) ||
                 !(input.equipmentRecoverFrom == null ? OpportunityEquipment(item) :
                   ForageEquipmentPickable(actor, item, input.equipmentRecoverFrom)) ||
                 item.grabbedBy.Count != 0 || before != null || !actor.Consious || actor.inShortcut || actor.grabbedBy.Count != 0))
                return;
#if SLUGCHAT_QA
            if (TryHuntPickup(orig, actor, item, hand, frame, route, input, final, before)) return;
#endif
            orig(actor, item, hand);
            if (final != null && final.pickupBySource && final.action.HasValue && before != item &&
                ItemInHand(actor, hand) == item)
            {
                RecordItem("picked_up", item, hand, final.action.Value, frame);
                if (final.source == "primitive_navigation" || final.source == "defense" && input != null &&
                    input.nativeRetreatPickupItem != null) route.ObserveNavigationGrasp(final, ItemId(item), tick + 1);
            }
        }

        private static string EquipmentCarryValue(PhysicalObject item, bool edible)
        {
            if (edible) return "food";
            var consumable = item as IPlayerEdible;
            if (consumable != null && consumable.Edible) return "consumable";
            if (item.GetType() == typeof(Rock)) return "expendable";
            if (item is Spear || item.GetType() == typeof(FlareBomb)) return "defense";
            if (item.GetType() == typeof(Lantern)) return "utility";
            if (item.GetType() == typeof(DataPearl)) return "treasure";
            return "protected";
        }

        private static bool OpportunityEquipment(PhysicalObject item)
        {
            switch (EquipmentCarryValue(item, false))
            {
                case "expendable":
                    return item is Weapon && ((Weapon)item).mode == Weapon.Mode.Free;
                case "defense":
                    return item is Weapon && ((Weapon)item).mode == Weapon.Mode.Free &&
                        (!(item is FlareBomb) || ((FlareBomb)item).burning <= 0f);
                case "utility":
                    return item is Lantern && ((Lantern)item).stick == null;
                case "treasure":
                    return true;
                default:
                    return false;
            }
        }

        private static bool CanPlaceEquipment(Player actor, PhysicalObject item, string carryValue)
        {
            if (actor.room == null || item.room != actor.room || item.slatedForDeletetion || item.grabbedBy.Count != 1)
                return false;
            if (carryValue == "expendable" || carryValue == "treasure") return true;
            if (carryValue == "defense")
            {
                bool plainWeapon = item.GetType() == typeof(Spear) ||
                    item.GetType() == typeof(FlareBomb) && ((FlareBomb)item).burning <= 0f;
                var grasp = item.grabbedBy[0];
                return plainWeapon && ((Weapon)item).mode == Weapon.Mode.Carried &&
                    grasp != null && grasp.grabber == actor && NativeCapture.Holds(grasp, item);
            }
            var lantern = item as Lantern;
            return carryValue == "utility" && lantern != null && lantern.stick == null &&
                actor.room.Darkness(actor.mainBodyChunk.pos) <= .2f;
        }

        private void PlaceEquipmentItem(Player actor, bool eu, Observation frame, Control route, ActorInputReceipt final)
        {
            var input = route == null ? null : route.ConsumedInput;
            if (final == null || final.source != "command" || !final.action.HasValue || final.pickup || final.toss ||
                final.x != 0 || final.y != 0 || final.jump ||
                input == null || input.equipmentDropItem == null || !input.equipmentDropHand.HasValue ||
                !GroundWeaponPose(actor, actor.room) ||
                Math.Abs(actor.mainBodyChunk.vel.x) > 2.5f || Math.Abs(actor.mainBodyChunk.vel.y) > 2.5f ||
                Math.Abs(actor.bodyChunks[1].vel.x) > 2.5f || Math.Abs(actor.bodyChunks[1].vel.y) > 2.5f) return;
            int hand = input.equipmentDropHand.Value;
            if (hand < 0 || hand >= actor.grasps.Length) return;
            var item = ItemInHand(actor, hand);
            if (item == null || ItemId(item) != input.equipmentDropItem) return;
            string carryValue = EquipmentCarryValue(item, IsForageFood(actor, item));
            if (carryValue != input.equipmentDropKind || !CanPlaceEquipment(actor, item, carryValue)) return;
            if (NativeReleaseObject != null)
                NativeReleaseObject.Invoke(actor, new object[] { hand, eu });
            else if (item.GetType() == typeof(Rock))
            {
                ((Rock)item).Forbid();
                actor.ReleaseGrasp(hand);
            }
            else return;
            if (ItemInHand(actor, hand) != item && !item.slatedForDeletetion && item.room == actor.room &&
                item.grabbedBy.Count == 0)
                RecordItem("placed", item, hand, final.action.Value, frame);
        }

        private void ReleaseItem(On.Player.orig_ReleaseObject orig, Player actor, int hand, bool eu)
        {
            Control route;
            var frame = ItemActor(actor, out route);
            var final = route == null ? null : route.FinalItemInput(frame, tick + 1);
            var item = final != null && final.pickupBySource && final.action.HasValue && final.downBySource && !final.toss
                ? ItemInHand(actor, hand) : null;
            orig(actor, hand, eu);
            if (item != null && !item.slatedForDeletetion && item.room == actor.room && item.grabbedBy.Count == 0 &&
                ItemInHand(actor, hand) != item)
                RecordItem("placed", item, hand, final.action.Value, frame);
        }

        private void ThrowItem(On.Player.orig_ThrowObject orig, Player actor, int hand, bool eu)
        {
            var item = ItemInHand(actor, hand);
            Control route;
            var frame = ItemActor(actor, out route);
            UseQaPrimingRoute(actor, item, ref frame, ref route);
            var input = route == null ? null : route.ConsumedInput;
            var final = route == null ? null : route.FinalItemInput(frame, tick + 1);
            if (input != null && input.forageThrowItem != null)
            {
                var weaponHand = SelectForageThrow(actor, frame, input, final, hand);
                if (weaponHand < 0) return;
                if (weaponHand != hand) actor.SwitchGrasps(hand, weaponHand);
                item = ItemInHand(actor, hand);
            }
#if SLUGCHAT_QA
            if (!HuntAllowsThrow(actor, item, hand, route, input)) return;
#endif
            long attempt = input != null && input.nativeCounterTick == tick + 1 ? input.nativeCounterId : 0;
            long action = final == null ? 0 : final.action.GetValueOrDefault();
            bool attributable = final != null && final.tossBySource && (action != 0 || attempt != 0);
            ReadQaPrimingInput(actor, frame, input, route, final, ref attributable, ref action, ref attempt);
            if (attempt != 0)
            {
                var plan = frame == null ? null : frame.counterPlan;
                var block = CounterReason.none;
                string releaseBlock = null;
                if (plan == null) block = CounterReason.encounter_changed;
                else if (plan.hand != hand) block = CounterReason.throw_hand_changed;
                else if (plan.itemId != ItemId(item)) block = CounterReason.weapon_changed;
                else if ((releaseBlock = NativeCounterReleaseBlock(actor, frame.encounterThreat, plan.direction)) != null)
                    block = CounterReason.native_direction_changed;
                else block = plan.verify == null ? CounterReason.invalid_plan : plan.verify();
                if (block != CounterReason.none)
                {
                    if (attributable && frame != null) route.RejectCounterRelease(frame, attempt, tick + 1, block, releaseBlock);
                    return;
                }
            }
            var weapon = item as Weapon;
            var actorRoom = actor.room;
            orig(actor, hand, eu);
            bool nativeFlight = weapon != null && weapon.mode == Weapon.Mode.Thrown && weapon.thrownBy == actor &&
                actorRoom != null && weapon.room == actorRoom && weapon.grabbedBy.Count == 0;
#if SLUGCHAT_QA
            ItemInteraction qaCombatAttribution = null;
#endif
            if (nativeFlight)
            {
                if (attempt != 0 && frame.counterPlan.choice == "rescue")
                {
                    var role = RoleFor(actor);
                    if (role != null && role.snapshot == frame) role.attemptedRescue = frame.encounterThreat;
                }
                ForgetItemFlight(weapon);
                actionScriptFlights.Remove(weapon);
            }
            if (attributable && item != null && item.room == actorRoom &&
                item.grabbedBy.Count == 0 && ItemInHand(actor, hand) != item &&
                (weapon == null || nativeFlight))
            {
                var receipt = CreateItemReceipt("thrown", item, hand, action, frame, counterAttempt: attempt);
                if (receipt == null)
                {
#if SLUGCHAT_QA
                    RecordQaCombatLaunch(actor, item, hand, actorRoom, nativeFlight, frame, final, null);
#endif
                    return;
                }
                AnnotateQaThrow(frame, route, input, receipt);
#if SLUGCHAT_QA
                qaCombatAttribution = receipt;
#endif
                AddItemReceipt(receipt);
                if (weapon != null)
                {
                    inFlight[weapon] = receipt;
                    itemThrowers[weapon] = actor;
                    if (final != null && final.source == "action_script" &&
#if SLUGCHAT_QA
                        !receipt.qaPrime &&
#endif
                        route.RecordActionScriptThrow(receipt))
                        actionScriptFlights[weapon] = new ActionScriptFlight(route, receipt);
                }
            }
#if SLUGCHAT_QA
            RecordQaCombatLaunch(actor, item, hand, actorRoom, nativeFlight, frame, final, qaCombatAttribution);
#endif
        }

        private void RecoverActionScriptFlights()
        {
            if (actionScriptFlights.Count == 0) return;
            var ended = new List<Weapon>();
            foreach (var pair in actionScriptFlights)
                if (pair.Key.mode != Weapon.Mode.Thrown || pair.Key.slatedForDeletetion ||
                    !pair.Value.control.ActionScriptFlightCurrent(pair.Value.launch)) ended.Add(pair.Key);
            foreach (var weapon in ended) actionScriptFlights.Remove(weapon);
        }

        private bool RockHit(On.Rock.orig_HitSomething orig, Rock rock, SharedPhysics.CollisionResult result, bool eu)
        {
            var target = result.obj as Creature;
            int before = target == null ? 0 : target.stun;
            var victim = WitnessedThrowVictim(rock, target);
            var launch = WitnessedItemImpact(rock, target);
            float? health = null;
            string region = null;
            ReadQaImpact(rock, target, result, launch, ref health, ref region);
#if SLUGCHAT_QA
            var qaCollision = QaCombatCollisionBefore(rock, result);
#endif
            bool hit = orig(rock, result, eu);
#if SLUGCHAT_QA
            QaCombatCollisionAfter(qaCollision, rock, target, hit);
#endif
            var impact = hit ? RecordCreatureHit(rock, launch, target, before, victim) : null;
            RecordQaImpact(rock, target, launch, impact, hit, before, health, region);
            return hit;
        }

        private bool FlareHit(On.FlareBomb.orig_HitSomething orig, FlareBomb flare, SharedPhysics.CollisionResult result, bool eu)
        {
            var target = result.obj as Creature;
            int before = target == null ? 0 : target.stun;
            var launch = WitnessedItemImpact(flare, target);
#if SLUGCHAT_QA
            var qaCollision = QaCombatCollisionBefore(flare, result);
#endif
            bool hit = orig(flare, result, eu);
#if SLUGCHAT_QA
            QaCombatCollisionAfter(qaCollision, flare, target, hit);
#endif
            if (hit && target != null && launch != null && launch.counterAttemptId.HasValue)
            {
                var impact = RecordCreatureHit(flare, launch, target, before, null);
                RecordQaImpact(flare, target, launch, impact, hit, before, null, null);
            }
            return hit;
        }

        private bool SpearHit(On.Spear.orig_HitSomething orig, Spear spear, SharedPhysics.CollisionResult result, bool eu)
        {
            var target = result.obj as Creature;
            int before = target == null ? 0 : target.stun;
            var victim = WitnessedThrowVictim(spear, target);
            var launch = WitnessedItemImpact(spear, target);
            var selfAttempt = MatchingSelfRescue(spear, target);
            bool selfHeldBefore = selfAttempt != null && NativeCapture.Holds(selfAttempt.grasp, selfAttempt.actor);
            float? health = null;
            string region = null;
            ReadQaImpact(spear, target, result, launch, ref health, ref region);
#if SLUGCHAT_QA
            var qaCollision = QaCombatCollisionBefore(spear, result);
#endif
            bool hit = orig(spear, result, eu);
#if SLUGCHAT_QA
            QaCombatCollisionAfter(qaCollision, spear, target, hit);
#endif
            var impact = hit ? RecordCreatureHit(spear, launch, target, before, victim, selfAttempt, selfHeldBefore) : null;
            RecordQaImpact(spear, target, launch, impact, hit, before, health, region);
            return hit;
        }

        private bool SeeItem(PhysicalObject item)
        {
            return SeeItem(room, item);
        }

        private bool SeeItem(Room current, PhysicalObject item)
        {
            return item != null && item.room == current && item.firstChunk != null && Visible(current, item.firstChunk.pos);
        }

        private bool SeeItemDuringFlight(Weapon weapon, ItemInteraction launch, PhysicalObject item)
        {
            Player shooter;
            if (!itemThrowers.TryGetValue(weapon, out shooter)) shooter = weapon.thrownBy as Player;
            if (weapon.thrownBy != null && weapon.thrownBy != shooter) return false;
            return SeeItemFromLaunch(launch, shooter, item);
        }

        private bool SeeItemFromLaunch(ItemInteraction launch, Player shooter, PhysicalObject item)
        {
#if SLUGCHAT_QA
            if (launch.qaPrime) return SeeItem(item);
#endif
            Control route;
            bool requireReady = false;
            ReadQaFlightReadiness(launch, ref requireReady);
            var frame = ItemActor(shooter, out route, requireReady);
            if (!ReceiptMatchesActor(launch, frame)) return false;
#if SLUGCHAT_QA
            if (launch.huntId != 0 && !CurrentHuntOwnsFlight(route, launch)) return false;
#endif
            return item != null && item.room == shooter.room && item.firstChunk != null &&
                RoleView(shooter).Contains(shooter.room, item.firstChunk.pos);
        }

        private static bool ReceiptMatchesActor(ItemInteraction receipt, Observation frame)
        {
            return frame != null && receipt.slot == frame.slot && receipt.epoch == frame.epoch &&
                receipt.storySession == frame.storySession && receipt.room == frame.room;
        }

        private void ForgetItemFlight(Weapon weapon)
        {
            inFlight.Remove(weapon);
            itemThrowers.Remove(weapon);
        }

        private Player WitnessedThrowVictim(Weapon weapon, Creature target)
        {
            ItemInteraction launch;
            return target is Lizard && inFlight.TryGetValue(weapon, out launch) && launch.combatChoice == "rescue" &&
                launch.combatTargetId == ItemId(target) && SeeItem(target) && SeeCombatPartner() &&
                !leader.dead && NativeCapture.Grips(target, leader) ? leader : null;
        }

        private ItemInteraction WitnessedItemImpact(Weapon weapon, PhysicalObject target)
        {
            ItemInteraction launch;
            return weapon.thrownBy is Player && inFlight.TryGetValue(weapon, out launch) &&
                SeeItemDuringFlight(weapon, launch, target) ? launch : null;
        }

        private ItemInteraction RecordCreatureHit(Weapon weapon, ItemInteraction launch, Creature target, int before, Player victim,
            SelfRescueAttempt selfAttempt = null, bool selfHeldBefore = false)
        {
            ItemInteraction current;
            if (launch == null || target.firstChunk == null ||
                !inFlight.TryGetValue(weapon, out current) || !ReferenceEquals(current, launch)) return null;
            var result = ThrowOutcome("hit", launch, target, tick + 1);
            result.targetType = target.Template.type.value;
            result.stunBefore = before;
            result.stunAfter = target.stun;
            result.targetDead = target.dead;
            if (victim != null && victim == leader && SeeCombatPartner())
            {
                result.victimId = ItemId(victim);
                result.victimHeldBefore = true;
                result.victimHeldAfter = NativeCapture.Grips(target, victim);
                result.victimAliveAfter = !victim.dead;
            }
            if (selfAttempt != null && launch.combatChoice == "self_rescue" && launch.throwId == selfAttempt.receipt.throwId &&
                selfAttempt.actor == body && SeeItem(body))
            {
                result.victimId = ItemId(body);
                result.victimHeldBefore = selfHeldBefore;
                result.victimHeldAfter = NativeCapture.Holds(selfAttempt.grasp, body);
                result.victimAliveAfter = !body.dead;
                if (!selfAttempt.receipt.hitTick.HasValue) selfAttempt.receipt.hitTick = result.tick;
            }
            AddItemReceipt(result);
            ActionScriptFlight script;
            if (actionScriptFlights.TryGetValue(weapon, out script) && ReferenceEquals(script.launch, launch))
                script.control.RecordActionScriptHit(launch, result);
            return result;
        }

        private static bool FruitAttached(DangleFruit fruit)
        {
            return fruit.stalk != null && fruit.stalk.fruit == fruit;
        }

        private void FruitHit(On.DangleFruit.orig_HitByWeapon orig, DangleFruit fruit, Weapon weapon)
        {
            var launch = WitnessedItemImpact(weapon, fruit);
            bool firstHit = launch != null && FruitAttached(fruit) && fruit.stalk.releaseCounter == 0;
            orig(fruit, weapon);
            if (!firstHit || !FruitAttached(fruit) || fruit.stalk.releaseCounter <= 0) return;
            var hit = ThrowOutcome("fruit_hit", launch, fruit, tick + 1);
            hit.targetAttached = true;
            AddItemReceipt(hit);
            struckFruit[fruit] = launch;
        }

        private ItemInteraction ThrowOutcome(string kind, ItemInteraction launch, PhysicalObject at, long observedTick)
        {
            var receipt = new ItemInteraction { id = ++itemEventId, tick = observedTick, action = launch.action, throwId = launch.id,
                itemId = launch.itemId, itemType = launch.itemType, hand = launch.hand, room = launch.room,
                epoch = launch.epoch, slot = launch.slot, storySession = launch.storySession,
                kind = kind, targetId = ItemId(at), counterAttemptId = launch.counterAttemptId,
                targetType = at.abstractPhysicalObject == null ? null : at.abstractPhysicalObject.type.value,
                x = at.firstChunk.pos.x, y = at.firstChunk.pos.y };
            CopyQaThrowOutcome(launch, receipt);
            return receipt;
        }

        private void RecoverItemOutcomes()
        {
            if (inFlight.Count > 0)
            {
                var ended = new List<Weapon>();
                foreach (var pair in inFlight)
                {
                    var item = pair.Key;
                    bool scoped = HasLaunchScope(item, pair.Value);
                    if (scoped && !item.slatedForDeletetion && item.mode == Weapon.Mode.Thrown) continue;
                    ended.Add(item);
                    if (scoped && !item.slatedForDeletetion && SeeItemDuringFlight(item, pair.Value, item))
                        AddItemReceipt(ThrowOutcome(item.mode == Weapon.Mode.StuckInWall ? "wall_stuck" : "flight_ended",
                            pair.Value, item, tick));
                }
                foreach (var item in ended) ForgetItemFlight(item);
            }
            if (struckFruit.Count > 0)
            {
                var resolved = new List<DangleFruit>();
                foreach (var pair in struckFruit)
                {
                    var fruit = pair.Key;
                    var shooter = FindActorSlot(statusGame, pair.Value.slot);
                    if (!fruit.slatedForDeletetion && FruitAttached(fruit) && tick - pair.Value.tick < 150) continue;
                    resolved.Add(fruit);
                    if (!fruit.slatedForDeletetion && SeeItemFromLaunch(pair.Value, shooter, fruit) &&
                        !FruitAttached(fruit) && fruit.grabbedBy.Count == 0)
                    {
                        var result = ThrowOutcome("fruit_detached", pair.Value, fruit, tick);
                        result.targetAttached = false;
                        AddItemReceipt(result);
                    }
                }
                foreach (var fruit in resolved) struckFruit.Remove(fruit);
            }
        }

        private bool HasLaunchScope(Weapon weapon, ItemInteraction launch)
        {
#if SLUGCHAT_QA
            if (launch.qaPrime) return room != null && weapon.room == room;
#endif
            Player shooter;
            if (!itemThrowers.TryGetValue(weapon, out shooter)) shooter = weapon.thrownBy as Player;
            Control route;
            bool requireReady = false;
            ReadQaFlightReadiness(launch, ref requireReady);
            var frame = ItemActor(shooter, out route, requireReady);
            return ReceiptMatchesActor(launch, frame) && weapon.room == shooter.room;
        }

        private int[][] VisibleSpearBeams(Spear spear)
        {
            if (!spear.stuckInWall.HasValue || spear.abstractSpear.stuckInWallCycles < 0 ||
                !spear.hasHorizontalBeamState || spear.wasHorizontalBeam == null) return null;
            IntVector2 anchor = room.GetTilePosition(spear.stuckInWall.Value);
            var cells = new List<int[]>();
            for (int i = 0; i < spear.wasHorizontalBeam.Length && i < 3; i++)
            {
                var p = new IntVector2(anchor.x + i - 1, anchor.y);
                if (!spear.wasHorizontalBeam[i] && room.GetTile(p).horizontalBeam && Visible(room, room.MiddleOfTile(p)))
                    cells.Add(new[] { p.x, p.y });
            }
            return cells.ToArray();
        }
    }
}
