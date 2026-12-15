using System;
using System.Collections.Generic;

namespace Slugchat
{
    public sealed partial class Plugin
    {
        private readonly Dictionary<Player, ExternalForageSource> externalForage = new Dictionary<Player, ExternalForageSource>();

        private sealed class ExternalForageSource
        {
            internal SeedCob cob;
            internal Observation frame;
        }

        private static bool CanEatCob(Player actor, SeedCob cob)
        {
            return !cob.AbstractCob.dead && !cob.AbstractCob.rotted &&
                (!ModManager.MSC || actor.SlugCatClass != MoreSlugcats.MoreSlugcatsEnums.SlugcatStatsName.Spear);
        }

        private static bool CanObserveForagePrey(Player actor, PhysicalObject item)
        {
            var cob = item as SeedCob;
            if (cob != null) return CanEatCob(actor, cob);
            var centipede = item as Centipede;
            return centipede != null && !centipede.Small && centipede.State.meatLeft > 0 &&
                actor.EatMeatOmnivoreGreenList(centipede) &&
                (!ModManager.MSC || actor.SlugCatClass != MoreSlugcats.MoreSlugcatsEnums.SlugcatStatsName.Saint &&
                 actor.SlugCatClass != MoreSlugcats.MoreSlugcatsEnums.SlugcatStatsName.Spear);
        }

        private void ReadForageTraits(Player actor, PhysicalObject item, Landmark mark, bool foragePrey)
        {
            var cob = item as SeedCob;
            if (cob != null)
            {
                mark.forageOpen = cob.AbstractCob.opened;
                mark.forageEligible = foragePrey;
                var contact = RWCustom.Custom.ClosestPointOnLineSegment(cob.bodyChunks[0].pos,
                    cob.bodyChunks[1].pos, actor.mainBodyChunk.pos);
                mark.forageFeedX = contact.x;
                mark.forageFeedY = contact.y;
                return;
            }
            var creature = item as Creature;
            if (creature == null) return;
            var centipede = creature as Centipede;
            var needle = creature as SmallNeedleWorm;
            if (centipede == null && needle == null && !(creature is Fly)) return;
            mark.foodCreatureType = creature.Template.type.value;
            mark.forageAlive = !creature.dead;
            mark.forageStun = creature.stun;
            mark.forageEligible = mark.kind == "food" || foragePrey;
            if (needle != null && needle.SmallAI != null)
            {
                var mother = needle.SmallAI.Mother;
                if (mother == null) mark.forageGuarded = false;
                else
                {
                    var realized = mother.realizedCreature;
                    if (realized != null && SeeItem(actor.room, realized)) mark.forageGuarded = !realized.dead;
                }
            }
        }

        private int SelectForageThrow(Player actor, Observation frame, Command input, ActorInputReceipt final, int hand)
        {
            if (frame == null || final == null || !final.tossBySource || final.source != "command" || !final.action.HasValue ||
                actor.room == null || actor.room.game.GamePaused || !actor.Consious || actor.inShortcut ||
                actor.grabbedBy.Count != 0 || actor.onBack != null || actor.Submersion > .1f ||
                !GroundWeaponPose(actor, actor.room) && (actor.mainBodyChunk.vel.y <= 0 || actor.animation != Player.AnimationIndex.None))
                return -1;
            var view = RoleView(actor);
            var origin = actor.mainBodyChunk.pos;
            foreach (var layer in actor.room.physicalObjects)
            foreach (var target in layer)
            {
                if (target.firstChunk == null || target.slatedForDeletetion || target.room != actor.room ||
                    target.grabbedBy.Count != 0 || ItemId(target) != input.forageThrowTarget) continue;
                var destination = target.firstChunk.pos;
                if (!view.Contains(actor.room, destination) || Math.Sign(destination.x - origin.x) != final.x ||
                    Math.Abs(destination.y - origin.y) > 18f || !actor.room.VisualContact(origin, destination)) return -1;
                int other = hand == 0 ? 1 : 0;
                var weapon = ItemInHand(actor, hand) as Weapon;
                if (ItemId(weapon) == input.forageThrowItem && EncounterWeapon(weapon) && CanThrowItem(actor, weapon)) return hand;
                weapon = ItemInHand(actor, other) as Weapon;
                if (ItemId(weapon) == input.forageThrowItem && EncounterWeapon(weapon) && CanThrowItem(actor, weapon)) return other;
                return -1;
            }
            return -1;
        }

        private static bool ForageEquipmentPickable(Player actor, PhysicalObject item, string recoveredFrom)
        {
            var weapon = item as Weapon;
            if (weapon == null) return false;
            if (weapon.mode == Weapon.Mode.Free) return true;
            var spear = weapon as Spear;
            if (spear == null || recoveredFrom == null || spear.mode != Weapon.Mode.StuckInCreature) return false;
            var target = spear.stuckInObject as Creature;
            return target != null && target.dead && ItemId(target) == recoveredFrom && actor.CanIPickThisUp(spear);
        }

        private void ForageCobHit(On.SeedCob.orig_HitByWeapon orig, SeedCob cob, Weapon weapon)
        {
            var launch = weapon is Spear && !cob.AbstractCob.opened ? WitnessedItemImpact(weapon, cob) : null;
            orig(cob, weapon);
            if (launch == null || !cob.AbstractCob.opened) return;
            var opened = ThrowOutcome("cob_opened", launch, cob, tick + 1);
            opened.targetOpened = true;
            AddItemReceipt(opened);
        }

        private void ObserveCobFeeding(On.SeedCob.orig_Update orig, SeedCob cob, bool eu)
        {
            var actor = cob.room == null || !cob.AbstractCob.opened ? null : FindActorSlot(cob.room.game, 1);
            int before = actor == null ? 0 : actor.eatExternalFoodSourceCounter;
            orig(cob, eu);
            if (actor == null || before > 0 || actor.eatExternalFoodSourceCounter <= 0 ||
                !CanEatCob(actor, cob) || !SeeItem(actor.room, cob)) return;
            Control route;
            var frame = ItemActor(actor, out route);
            if (frame != null) externalForage[actor] = new ExternalForageSource { cob = cob, frame = frame };
        }

        private void ObserveExternalForageMeal(On.Player.orig_Update orig, Player actor, bool eu)
        {
            ExternalForageSource source;
            bool feeding = externalForage.TryGetValue(actor, out source);
            int remaining = actor.eatExternalFoodSourceCounter;
            int before = feeding ? actor.FoodInStomach : 0;
            orig(actor, eu);
            if (!feeding || actor.eatExternalFoodSourceCounter > 0) return;
            externalForage.Remove(actor);
            Control route;
            var frame = ItemActor(actor, out route);
            if (remaining == 1 && frame != null && frame.room == source.frame.room && frame.epoch == source.frame.epoch &&
                frame.storySession == source.frame.storySession && actor.FoodInStomach > before && SeeItem(actor.room, source.cob))
                RecordForageMeal(frame, ItemId(source.cob), null, before, actor.FoodInStomach, "native_external_food", null);
        }

        private void ObserveForageMeat(On.Player.orig_EatMeatUpdate orig, Player actor, int hand)
        {
            var target = ItemInHand(actor, hand) as Centipede;
            int before = target == null ? 0 : actor.FoodInStomach;
            orig(actor, hand);
            if (target == null || actor.FoodInStomach <= before) return;
            Control route;
            var frame = ItemActor(actor, out route);
            var input = route == null ? null : route.FinalItemInput(frame, tick + 1);
            if (frame != null && NativeFoodContinuation.Pickup(input))
                RecordForageMeal(frame, ItemId(target), target.Template.type.value, before, actor.FoodInStomach, "applied_pickup", input);
        }

        private void RecordForageMeal(Observation frame, string itemId, string creatureType, int before, int after,
            string attribution, ActorInputReceipt input)
        {
            observedMeals[frame.slot] = new FoodConsumption { itemId = itemId, creatureType = creatureType,
                action = input == null ? 0 : input.action.Value,
                actionTick = input == null ? (long?)null : input.tick, tick = tick + 1, attribution = attribution,
                room = frame.room, slot = frame.slot, epoch = frame.epoch, storySession = frame.storySession,
                foodBefore = before, foodAfter = after };
        }
    }
}
