using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    // Food-approach query facade; geometry and execution come from the same primitive graph.
    internal sealed partial class RoomTravel
    {
        private readonly Room room;
        private readonly IntVector2 start;
        private readonly HashSet<IntVector2> seen;
        private readonly Rect playerView;
        private readonly Observation state;
        private readonly bool stayInRoom;
        private PrimitivePlanner.Session navigation;

        internal RoomTravel(Room room, IntVector2 start, HashSet<IntVector2> seen, Rect playerView,
            bool stayInRoom = false, Observation state = null, PrimitivePlanner.Session navigation = null)
        {
            this.room = room;
            this.start = start;
            this.seen = seen ?? new HashSet<IntVector2>();
            this.playerView = playerView;
            this.stayInRoom = stayInRoom;
            this.state = state;
            this.navigation = navigation;
        }

        private PrimitivePlan Query(IntVector2 goal)
        {
            if(navigation==null)navigation=PrimitivePlanner.BeginBatch(state,room,seen,playerView);
            if(stayInRoom&&navigation.Reserved(goal))return new PrimitivePlan {physics=state==null?null:state.physics,
                status="unresolved",reason="room_exit_reserved",steps=new PrimitiveStep[0]};
            return navigation.Plan(new NavigationTarget { kind = "point", x = goal.x, y = goal.y });
        }

        private bool Known(IntVector2 p)
        {
            return room != null && p.x >= 0 && p.y >= 0 && p.x < room.TileWidth && p.y < room.TileHeight &&
                (seen.Contains(p) || playerView.Contains(room.MiddleOfTile(p)));
        }

        internal static bool AtClosedShaft(Room room, IntVector2 p)
        {
            return InShaft(room, p) && (room.GetTile(p.x, p.y + 1).Solid ||
                room.GetTile(p.x, p.y + 1).Terrain == Room.Tile.TerrainType.ShortcutEntrance);
        }

        internal static bool InShaft(Room room, IntVector2 p)
        {
            return room.GetTile(p.x - 1, p.y).Solid && room.GetTile(p.x + 1, p.y).Solid;
        }
    }
}
