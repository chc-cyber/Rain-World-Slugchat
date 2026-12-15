using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    // One observed geometry owner per actor/room/knowledge scope. A capture checks
    // actual observed cells, never the unobserved room rectangle. Sessions retain
    // this version for their entire single-source query batch.
    internal static class NavigationGeometry
    {
        private sealed class Owner
        {
            internal Room room;
            internal HashSet<IntVector2> source;
            internal int slot;
            internal long story, epoch;
            internal readonly HashSet<IntVector2> known = new HashSet<IntVector2>(TileComparer.Instance);
            internal Room.Tile[, ] tiles;
            internal readonly List<IntVector2> changed = new List<IntVector2>(), removed = new List<IntVector2>();
            internal PrimitiveGrid grid;
            internal bool shortcutsReady;
            internal ShortcutData[] shortcuts;
            internal PhysicsProfile physics;
            internal Observation observation, consumer;
            internal NavigationBudget observationBudget;
            internal Rect view;
            internal long seenVersion, observationTick, lastScanTick = long.MinValue;
        }

        // The menu probe cannot evict or contribute an actor cache entry.
        private static Owner warmup;
        internal static void BeginWarmup(Room room, HashSet<IntVector2> seen)
        {
            warmup = new Owner { room = room, source = seen, tiles = new Room.Tile[room.TileWidth, room.TileHeight] };
        }
        internal static void EndWarmup() { warmup = null; }

        private static readonly List<Owner> owners = new List<Owner>();
        internal static long surveys, activeSurveys, landmarkPlans, polls, edgeHits, edgeMisses;
        internal static long captures, inspectedTiles, topologyUpdates, gridBuilds, reusedObservations;
        internal static void Observe(Observation state, Room room, HashSet<IntVector2> seen, Rect view, Observation consumer = null)
        {
            // This is the production observation owner: knowledge grows only
            // from the actor's current view. ClearRoute/role scope clears it.
            Capture(state, room, seen, view, rememberView: true);
            foreach (var owner in owners)
                if (Matches(owner, state, room, seen))
                {
                    owner.observation = state;
                    owner.consumer = consumer;
                    owner.observationBudget = NavigationBudget.Current;
                    owner.observationTick = state.tick;
                    owner.view = view;
                    break;
                }
        }

        internal static PrimitiveGrid Capture(Observation state, Room room, HashSet<IntVector2> seen, Rect view,
            bool observation = false, bool rememberView = false)
        {
            using (FrameProfile.Measure(FrameProfile.Part.Geometry))
            {
                captures++;
                Owner owner = warmup != null && warmup.room == room ? warmup : null;
                foreach (var candidate in owners)
                    if (Matches(candidate, state, room, seen))
                    {
                        owner = candidate;
                        break;
                    }

                if (owner == null)
                {
                    if (owners.Count >= 20)
                        owners.RemoveAt(0);
                    owner = new Owner
                    {
                        room = room,
                        source = seen,
                        slot = state.slot,
                        story = state.storySession,
                        epoch = state.epoch,
                        tiles = new Room.Tile[room.TileWidth, room.TileHeight]
                    };
                    owners.Add(owner);
                }

                // Only the role observation explicitly paired with the post-physics
                // survey can share its snapshot. Controller LiveFrame is independent.
                bool paired = !rememberView && owner.observationBudget != null &&
                    ReferenceEquals(owner.observationBudget, NavigationBudget.Current) && ReferenceEquals(owner.consumer, state);
                if ((paired || observation && ReferenceEquals(owner.observation, state)) &&
                    owner.observationTick == state.tick && owner.view == view &&
                    owner.shortcutsReady == room.shortCutsReady && ReferenceEquals(owner.shortcuts, room.shortcuts) &&
                    PhysicsProfile.SameCapabilities(owner.physics, state.physics))
                {
                    if (paired) FrameProfile.Count(state.slot, FrameProfile.NavCount.PairedReuse);
                    reusedObservations++;
                    return owner.grid;
                }

                owner.observation = owner.consumer = null;
                owner.observationBudget = null;
                long before = inspectedTiles;
                if (FrameProfile.Enabled)
                {
                    if (owner.lastScanTick == state.tick) FrameProfile.Count(state.slot, FrameProfile.NavCount.RepeatedScans);
                    owner.lastScanTick = state.tick;
                }
                owner.changed.Clear();
                owner.removed.Clear();
                // A full camera covers every possible remembered cell, even if
                // the caller supplied an empty or partially populated seen set.
                if ((owner.grid != null || seen == null || seen.Count == 0) &&
                    view.Contains(room.MiddleOfTile(0, 0)) &&
                    view.Contains(room.MiddleOfTile(room.TileWidth - 1, room.TileHeight - 1)))
                {
                    ForView(room, view, tile =>
                    {
                        if (rememberView && seen != null) seen.Add(tile);
                        Refresh(owner, tile);
                    });
                }
                else
                {
                    // A caller may replace remembered cells without changing Count.
                    // Reconcile membership without copying the entire union.
                    foreach (var tile in owner.known)
                        if ((seen == null || !seen.Contains(tile)) && !view.Contains(room.MiddleOfTile(tile)))
                            owner.removed.Add(tile);
                    foreach (var tile in owner.removed)
                    {
                        owner.known.Remove(tile);
                        owner.tiles[tile.x, tile.y] = null;
                        owner.changed.Add(tile);
                    }
                    if (seen != null)
                        foreach (var tile in seen)
                            if (InBounds(room, tile) && (owner.tiles[tile.x, tile.y] == null ||
                                view.Contains(room.MiddleOfTile(tile))))
                                Refresh(owner, tile);
                    ForView(room, view, tile =>
                    {
                        if (seen != null && (rememberView ? !seen.Add(tile) : seen.Contains(tile))) return;
                        Refresh(owner, tile);
                    });
                }
                FrameProfile.Count(state.slot, FrameProfile.NavCount.InspectedTiles, inspectedTiles - before);
                bool capabilityChanged = !PhysicsProfile.SameCapabilities(owner.physics, state.physics);
                bool topology = owner.grid == null || owner.physics.headRadius != state.physics.headRadius || owner.physics.rearRadius != state.physics.rearRadius || owner.physics.bodyLength != state.physics.bodyLength;
                bool shortcuts = owner.shortcutsReady != room.shortCutsReady || !ReferenceEquals(owner.shortcuts, room.shortcuts);
                owner.shortcutsReady = room.shortCutsReady;
                owner.shortcuts = room.shortcuts;
                if (topology)
                {
                    owner.grid = new PrimitiveGrid(room, state.physics, owner.known, owner.tiles);
                    gridBuilds++;
                }
                else if (owner.changed.Count > 0)
                {
                    owner.grid.RefreshGeometry(owner.changed);
                    topologyUpdates++;
                }
                if (!topology && shortcuts)
                    owner.grid.ClearEdges();

                if (topology || owner.changed.Count > 0 || shortcuts || capabilityChanged)
                    owner.seenVersion++;
                owner.grid.geometryVersion = owner.seenVersion;
                if (!topology && capabilityChanged)
                    owner.grid.physics = owner.physics;
                if (capabilityChanged)
                    owner.physics = state.physics.Snapshot();
                return owner.grid;
            }
        }

        private static void Refresh(Owner owner, IntVector2 tile)
        {
            inspectedTiles++;
            var t = owner.room.GetTile(tile);
            var previous = owner.tiles[tile.x, tile.y];
            if (previous != null && previous.Terrain == t.Terrain &&
                previous.verticalBeam == t.verticalBeam && previous.horizontalBeam == t.horizontalBeam &&
                previous.AnyWater == t.AnyWater && previous.wormGrass == t.wormGrass) return;

            if (previous == null) owner.known.Add(tile);
            owner.changed.Add(tile);
            owner.tiles[tile.x, tile.y] = new Room.Tile(tile.x, tile.y, t.Terrain, t.verticalBeam,
                t.horizontalBeam, t.wallbehind, t.shortCut, t.waterInt) { wormGrass = t.wormGrass, hive = t.hive };
        }
        private static bool InBounds(Room room, IntVector2 tile)
        {
            return tile.x >= 0 && tile.y >= 0 && tile.x < room.TileWidth && tile.y < room.TileHeight;
        }

        private static bool Matches(Owner owner, Observation state, Room room, HashSet<IntVector2> seen)
        {
            return ReferenceEquals(owner.room, room) && ReferenceEquals(owner.source, seen) && owner.slot == state.slot && owner.story == state.storySession && owner.epoch == state.epoch;
        }

        private static void ForView(Room room, Rect view, Action<IntVector2> visit)
        {
            int left = Math.Max(0, Mathf.CeilToInt((view.xMin - 10f) / 20f)), right = Math.Min(room.TileWidth - 1, Mathf.CeilToInt((view.xMax - 10f) / 20f) - 1);
            int bottom = Math.Max(0, Mathf.CeilToInt((view.yMin - 10f) / 20f)), top = Math.Min(room.TileHeight - 1, Mathf.CeilToInt((view.yMax - 10f) / 20f) - 1);
            for (int x = left; x <= right; x++)
                for (int y = bottom; y <= top; y++)
                    visit(new IntVector2(x, y));
        }
    }
}
