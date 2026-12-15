using System;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    public sealed partial class Plugin
    {
        private static bool EncounterWeapon(PhysicalObject item)
        {
            return item != null && (item.GetType() == typeof(Rock) || item.GetType() == typeof(Spear));
        }

        private static bool GroundWeaponPose(Player actor, Room current)
        {
            return WeaponReady(actor, current) && GroundWeaponContact(actor);
        }

        private static bool GroundWeaponContact(Player actor)
        {
            return actor.animation == Player.AnimationIndex.None &&
                (actor.mainBodyChunk.ContactPoint.y < 0 || actor.bodyChunks[1].ContactPoint.y < 0);
        }

        private static int? NativeThrowHand(Player actor)
        {
            for (int hand = 0; hand < actor.grasps.Length; hand++)
            {
                var item = ItemInHand(actor, hand);
                if (item != null && CanThrowItem(actor, item)) return hand;
            }
            return null;
        }

        private static bool WeaponReady(Player actor, Room current)
        {
            return actor != null && current != null && actor.room == current && actor.Consious && !actor.inShortcut &&
                !actor.dead && !current.game.GamePaused && actor.onBack == null &&
                actor.grabbedBy.Count == 0 && actor.Submersion < .05f;
        }

        private static bool CounterWeaponPose(Player actor, Room current)
        {
            if (!WeaponReady(actor, current)) return false;
            var head = actor.mainBodyChunk.pos;
            var foot = actor.bodyChunks[1].pos;
            if (DefensiveCounter.HorizontalCorridorPose(actor.bodyMode.value, head.x, head.y, foot.x, foot.y)) return true;
            if (actor.animation == Player.AnimationIndex.None)
                return GroundWeaponContact(actor);

            if (!DefensiveCounter.HorizontalCounterPose(actor.animation.value) ||
                !DefensiveCounter.StableBeamMotion(actor.mainBodyChunk.vel.y, actor.bodyChunks[1].vel.y)) return false;
            return HorizontalBeamContact(current, actor.animation.value, actor.mainBodyChunk.pos, actor.bodyChunks[1].pos);
        }

        private static bool HorizontalBeamContact(Room current, string animation, Vector2 head, Vector2 foot)
        {
            if (!DefensiveCounter.HorizontalCounterPose(animation)) return false;
            if (current.GetTile(head).horizontalBeam || current.GetTile(foot).horizontalBeam) return true;
            if (animation == "ClimbOnBeam") return false;
            bool hanging = animation == "HangFromBeam";
            Vector2 end = hanging ? head : foot;
            var next = current.GetTilePosition(end) + new IntVector2(0, hanging ? 1 : -1);
            return current.GetTile(next).horizontalBeam && Math.Abs(current.MiddleOfTile(next).y - end.y) <= 14f;
        }
    }
}
