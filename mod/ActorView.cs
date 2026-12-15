using UnityEngine;

namespace Slugchat
{
    internal struct ActorView
    {
        internal readonly Room Room;
        internal readonly Rect Bounds;
        internal readonly bool IsWholeRoom;

        internal ActorView(Room room, Rect bounds, bool wholeRoom)
        {
            Room = room;
            Bounds = bounds;
            IsWholeRoom = wholeRoom;
        }

        internal static ActorView ForActor(Player actor)
        {
            if (actor == null || actor.room == null || actor.inShortcut) return default(ActorView);
            var room = actor.room;
            return new ActorView(room, RoomBounds(room.TileWidth, room.TileHeight), true);
        }

        internal static Rect RoomBounds(int width, int height)
        { return new Rect(0, 0, width * 20f, height * 20f); }

        internal bool Contains(Room room, Vector2 point)
        { return room != null && room == Room && Bounds.Contains(point); }
    }
}
