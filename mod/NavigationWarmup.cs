using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    // Main-menu only. No game, actor, live room, knowledge or control is attached.
    internal static class NavigationWarmup
    {
        private static Room room;
        private static Observation state;
        private static HashSet<IntVector2> seen;
        private static PrimitivePlanner.Session session;
        private static int phase;
        internal static bool Finished { get { return phase >= 6; } }

        internal static void Stop()
        {
            phase = 6;
            NavigationGeometry.EndWarmup();
            room = null;
            seen = null;
            state = null;
            session = null;
        }

        internal static void Step()
        {
            if (Finished) return;
            try
            {
                switch (phase++)
                {
                    case 0: Prepare(); break;
                    case 1: NavigationGeometry.Observe(state, room, seen, View); break;
                    case 2: session = PrimitivePlanner.BeginBatch(state, room, seen, View); break;
                    case 3: session.grid.Outgoing(session.start); break;
                    case 4:
                        foreach (string support in new[] { "beam", "horizontalBeam", "corridor", "pipe" })
                        {
                            int index = session.grid.nodes.FindIndex(n => n.support == support);
                            if (index >= 0) session.grid.Outgoing(session.grid.nodes[index]);
                        }
                        break;
                    case 5:
                        var target = new NavigationTarget { kind = "point", x = 6, y = 3 };
                        session.Plan(target);
                        PrimitivePlanner.Session active = null;
                        var saved = NavigationBudget.Current;
                        try
                        {
                            NavigationBudget.Current = new NavigationBudget(5, 1);
                            PrimitivePlanner.ActivePlan(ref active, state, room, seen, View, target, false, null);
                            NavigationBudget.Current = new NavigationBudget(5);
                            PrimitivePlanner.ActivePlan(ref active, state, room, seen, View, target, false, null);
                        }
                        finally { NavigationBudget.Current = saved; }
                        Stop();
                        break;
                }
            }
            catch { Stop(); throw; }
        }

        private static Rect View { get { return new Rect(0, 0, 400, 320); } }

        private static void Prepare()
        {
            // A Room normally registers with a live World. Only initialize the
            // tile storage required by the grid and native coordinate helpers.
            room = (Room)FormatterServices.GetUninitializedObject(typeof(Room));
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            typeof(Room).GetField("Width", flags).SetValue(room, 20);
            typeof(Room).GetField("Height", flags).SetValue(room, 16);
            room.Tiles = new Room.Tile[20, 16];
            for (int x = 0; x < 20; x++)
                for (int y = 0; y < 16; y++)
                {
                    var terrain = y < 3 || x >= 14 && y == 5 ? Room.Tile.TerrainType.Solid :
                        x == 17 && y == 3 ? Room.Tile.TerrainType.ShortcutEntrance :
                        x == 10 && y == 6 ? Room.Tile.TerrainType.Floor : Room.Tile.TerrainType.Air;
                    room.Tiles[x,y] = new Room.Tile(x,y,terrain, x == 7 && y >= 3 && y < 10,
                        y == 8 && x >= 8 && x < 11, false, 0, 0);
                }
            state = new Observation { status = "ready", room = "warmup", viewRoom = "warmup",
                grounded = true, groundedBoth = true, standing = true, bodyMode = "Stand", animation = "None",
                x = 90, y = 87, footX = 90, footY = 70, danger = new Danger { visible = true, x = 290, y = 70 },
                physics = new PhysicsProfile { roomGravity = .9f, effectiveGravity = .9f, airFriction = .999f,
                    runSpeed = 4.2f, jumpImpulse = 4, jumpRearImpulse = 3, jumpHoldBoost = 8, jumpBoostDecay = 1.5f,
                    headRadius = 9, rearRadius = 8, bodyLength = 17, pounceImpulse = 10, pounceAirSpeed = 9 } };
            seen = new HashSet<IntVector2>(TileComparer.Instance);
            NavigationGeometry.BeginWarmup(room, seen);
        }
    }
}
