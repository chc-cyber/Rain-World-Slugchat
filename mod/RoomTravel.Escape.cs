using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal sealed partial class RoomTravel
    {
        internal static bool ShelterMouthBlocked(Room room, IntVector2 approach, Vector2 threat)
        {
            return (room.MiddleOfTile(approach) - threat).sqrMagnitude < 70f * 70f &&
                room.VisualContact(room.MiddleOfTile(approach), threat);
        }

        internal static bool EscapeScreened(Room room, HashSet<IntVector2> seen, Rect view, Vector2 threat, Vector2 destination)
        {
            if (room.VisualContact(threat, destination)) return false;
            int count = Mathf.CeilToInt(Vector2.Distance(threat, destination) / 12f);
            for (int i = 1; i < count; i++)
            {
                var point = Vector2.Lerp(threat, destination, i / (float)count);
                var tile = room.GetTilePosition(point);
                if ((seen != null && seen.Contains(tile) || view.Contains(point)) && room.GetTile(tile).Solid) return true;
            }
            return false;
        }
    }
}
