using System;
using System.Collections.Generic;

namespace Slugchat
{
    internal sealed class CombatWeaponSpec
    {
        internal readonly string typeName;
        internal readonly string combatRole;
        internal readonly bool canDeter;
        internal readonly bool canHunt;
        internal readonly bool blockedByArmoredHead;
        internal readonly float safeMinRange;
        internal readonly float maxRange;

        internal CombatWeaponSpec(string typeName, string combatRole, bool canDeter, bool canHunt,
            bool blockedByArmoredHead, float safeMinRange, float maxRange)
        {
            this.typeName = typeName;
            this.combatRole = combatRole;
            this.canDeter = canDeter;
            this.canHunt = canHunt;
            this.blockedByArmoredHead = blockedByArmoredHead;
            this.safeMinRange = safeMinRange;
            this.maxRange = maxRange;
        }
    }

    // Single L0 source of truth for objective item physics capabilities.
    // Subjective item values / loadout preferences stay in L1 item_values.py.
    internal static class ItemCatalog
    {
        private static readonly Dictionary<Type, CombatWeaponSpec> CombatWeapons =
            new Dictionary<Type, CombatWeaponSpec>
        {
            { typeof(Rock), new CombatWeaponSpec("Rock", "deter", true, false, false, 21f, 320f) },
            { typeof(Spear), new CombatWeaponSpec("Spear", "hunt", true, true, true, 21f, 460f) }
        };

        internal static CombatWeaponSpec LookupWeapon(PhysicalObject item)
        {
            if (item == null) return null;
            CombatWeaponSpec spec;
            return CombatWeapons.TryGetValue(item.GetType(), out spec) ? spec : null;
        }

        internal static CombatWeaponSpec LookupWeaponByTypeName(string itemType)
        {
            if (String.IsNullOrEmpty(itemType)) return null;
            foreach (var pair in CombatWeapons)
                if (pair.Value.typeName == itemType) return pair.Value;
            return null;
        }

        internal static string CombatRole(PhysicalObject item)
        {
            var spec = LookupWeapon(item);
            return spec == null ? null : spec.combatRole;
        }

        internal static bool CanUseInMode(CombatWeaponSpec spec, string mode)
        {
            if (spec == null) return false;
            return mode == "hunt" ? spec.canHunt : spec.canDeter;
        }

        internal static int? SelectCombatHand(Player actor, string mode,
            Func<Player, PhysicalObject, bool> canThrow, out CombatWeaponSpec selectedSpec)
        {
            return SelectCombatHand(actor, mode, canThrow, false, out selectedSpec);
        }

        internal static int? SelectCombatHand(Player actor, string mode,
            Func<Player, PhysicalObject, bool> canThrow, bool armoredHeadFacing, out CombatWeaponSpec selectedSpec)
        {
            selectedSpec = null;
            if (actor == null || actor.grasps == null) return null;
            bool hasHuntWeapon = false;
            int? armorBreakerHand = null;
            CombatWeaponSpec armorBreakerSpec = null;
            int? bestHand = null;
            int bestPriority = int.MaxValue;
            for (int hand = 0; hand < actor.grasps.Length; hand++)
            {
                var grasp = actor.grasps[hand];
                var item = grasp == null ? null : grasp.grabbed;
                if (item == null || canThrow != null && !canThrow(actor, item)) continue;
                var spec = LookupWeapon(item);
                if (spec != null && spec.canHunt) hasHuntWeapon = true;
                if (spec != null && spec.canDeter && !spec.blockedByArmoredHead && !armorBreakerHand.HasValue)
                {
                    armorBreakerHand = hand;
                    armorBreakerSpec = spec;
                }
                if (!CanUseInMode(spec, mode)) continue;
                // hunt: only canHunt qualifies (prefer lower hand index to avoid swap).
                // deter: prefer non-lethal deterrent (Rock) over lethal (Spear), then lower hand index.
                int priority = mode == "hunt" ? hand : (spec.canHunt ? 10 : 0) + hand;
                if (priority < bestPriority)
                {
                    bestPriority = priority;
                    bestHand = hand;
                    selectedSpec = spec;
                }
            }
            // Dual-wielding Rock + Spear against an armored front: throw Rock first to break guard immediately.
            if (mode == "hunt" && armoredHeadFacing && hasHuntWeapon && armorBreakerHand.HasValue)
            {
                selectedSpec = armorBreakerSpec;
                return armorBreakerHand;
            }
            return bestHand;
        }

        internal static bool HasUsableWeaponInMode(HeldItem[] heldItems, string mode)
        {
            if (heldItems == null) return false;
            for (int i = 0; i < heldItems.Length; i++)
            {
                var item = heldItems[i];
                if (item == null || !item.throwable || String.IsNullOrEmpty(item.combatRole)) continue;
                if (mode == "hunt" ? item.combatRole == "hunt" : (item.combatRole == "deter" || item.combatRole == "hunt"))
                    return true;
            }
            return false;
        }

        internal static string CarryValue(PhysicalObject item, bool edible)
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

        internal static bool OpportunityEquipment(PhysicalObject item)
        {
            switch (CarryValue(item, false))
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

        internal static bool CanPlaceEquipment(Player actor, PhysicalObject item, string carryValue)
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
    }
}
