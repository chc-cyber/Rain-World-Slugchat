using System;
using System.Reflection;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    public sealed class MobileTargetHint
    {
        public string targetId;
        public long untilTick;
    }

    public sealed class MobileTargetReceipt
    {
        public string targetId, status, reason;
        public long action, startedTick, tick, untilTick;
        public int observedFrames, inputFrames, pickupWindows, pickupAttempts, confirmedGrasps;
    }

    public sealed partial class Plugin
    {
        // The 20-unit argument is the same range used by Player.GrabUpdate.
        private static readonly MethodInfo LivePickupCandidate = typeof(Player).GetMethod("PickupCandidate",
            BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(float) }, null);
        private static readonly FieldInfo DontGrabStuff = typeof(Player).GetField("dontGrabStuff",
            BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo NativeGrabability = typeof(Player).GetMethod("Grabability",
            BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(PhysicalObject) }, null);
        private static readonly object[] NativePickupRange = { 20f };
        private static bool MobilePickupAvailable
        { get { return LivePickupCandidate != null && DontGrabStuff != null && NativeGrabability != null; } }

        private static bool CanTrackPickup(Player actor, PhysicalObject target)
        {
            if (!(MobilePickupAvailable && target != null && actor.FreeHand() >= 0 &&
                actor.grabbedBy.Count == 0 && actor.Consious && !actor.inShortcut &&
                target.room == actor.room && !target.slatedForDeletetion && target.grabbedBy.Count == 0 &&
                (int)DontGrabStuff.GetValue(actor) < 1 && actor.CanIPickThisUp(target) &&
                ReferenceEquals(LivePickupCandidate.Invoke(actor, NativePickupRange), target)))
                return false;
            string grabability = NativeGrabability.Invoke(actor, new object[] { target }).ToString();
            return grabability == "OneHand" || grabability == "BigOneHand" ||
                Array.TrueForAll(actor.grasps, grasp => grasp == null);
        }

        private static bool LooseRetreatWeapon(Player actor, PhysicalObject candidate)
        {
            var weapon = candidate as Weapon;
            var flare = weapon as FlareBomb;
            return LocalCounterWeapon(weapon) != null && weapon.mode == Weapon.Mode.Free &&
                weapon.room == actor.room && !weapon.slatedForDeletetion && weapon.grabbedBy.Count == 0 &&
                (flare == null || flare.burning <= 0f) && CanThrowItem(actor, weapon);
        }

        internal static Weapon FindRetreatPickupCandidate(Player actor, string observedItem)
        {
            if (PickupCandidate == null || actor.switchHandsCounter != 0) return null;
            var item = PickupCandidate.GetValue(actor) as Weapon;
            return ItemId(item) == observedItem && LooseRetreatWeapon(actor, item) && CanTrackPickup(actor, item) ? item : null;
        }

        private static Landmark[] ObserveRetreatWeapons(Player actor, ActorView view)
        {
            if (actor.FreeHand() < 0 || actor.room.physicalObjects == null) return null;
            var result = new System.Collections.Generic.List<Landmark>();
            foreach (var group in actor.room.physicalObjects)
                foreach (var item in group)
                {
                    if (!(item is Weapon) || item.firstChunk == null) continue;
                    var point = item.firstChunk.pos;
                    if (!view.Contains(actor.room, point) || !LooseRetreatWeapon(actor, item) ||
                        !actor.CanIPickThisUp(item)) continue;
                    var id = ItemId(item);
                    if (id == null) continue;
                    var tile = actor.room.GetTilePosition(point);
                    result.Add(new Landmark { kind = "item", itemId = id, itemType = item.GetType().Name, x = point.x, y = point.y,
                        tileX = tile.x, tileY = tile.y });
                }
            return result.ToArray();
        }

        private static PhysicalObject FindNavigationItem(Player actor, string id, ActorView view)
        {
            foreach (var group in actor.room.physicalObjects)
                foreach (var item in group)
                    if (item != actor && item.room == actor.room && !item.slatedForDeletetion && item.firstChunk != null &&
                        item.grabbedBy.Count == 0 && (!(item is Creature) || !((Creature)item).inShortcut) &&
                        view.Contains(actor.room, item.firstChunk.pos) && ItemId(item) == id)
                        return item;
            return null;
        }

    }
}
