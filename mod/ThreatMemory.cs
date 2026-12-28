using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    public sealed class ThreatMemoryObservation
    {
        public string room;
        public long untilTick;
        public LostThreat[] threats;
        internal long latestEmergence;
        private long emergenceTick;
        private CreatureEmergence[] emergences;

        internal int Cost(IntVector2 tile)
        {
            float risk = 0;
            foreach (var threat in threats)
            foreach (var guess in threat.hypotheses)
            {
                int distance = Math.Abs(guess.tileX - tile.x) + Math.Abs(guess.tileY - tile.y);
                if (distance <= 1) risk = Math.Max(risk, guess.confidence / (1 + distance));
            }
            return Math.Max((int)Math.Floor(6 * risk), EmergenceCost(tile));
        }

        internal int EmergenceCost(IntVector2 tile)
        { return CreatureEmergenceMemory.Cost(emergences, tile, emergenceTick); }

        internal static ThreatMemoryObservation WithEmergences(ThreatMemoryObservation threat, Observation frame)
        {
            if (frame.creatureEmergences == null) return threat;
            long latest = 0, until = 0;
            foreach (var emergence in frame.creatureEmergences)
            {
                if (!emergence.predator) continue;
                latest = Math.Max(latest, emergence.id);
                until = Math.Max(until, emergence.tick + CreatureEmergenceMemory.Lifetime);
            }
            if (latest == 0) return threat;
            if (threat == null) threat = new ThreatMemoryObservation { room = frame.viewRoom, threats = new LostThreat[0] };
            threat.untilTick = Math.Max(threat.untilTick, until);
            threat.latestEmergence = latest;
            threat.emergences = frame.creatureEmergences;
            threat.emergenceTick = frame.tick;
            return threat;
        }

        internal static Func<IntVector2, int> RoutingCost(ThreatMemoryObservation memory)
        { return memory == null ? (Func<IntVector2, int>)null : memory.Cost; }
    }

    public sealed class LostThreat
    {
        public string creatureId, kind;
        public long lastSeenTick;
        public ThreatHypothesis[] hypotheses;
    }

    public sealed class ThreatHypothesis
    {
        public int tileX, tileY;
        public float confidence;
    }

    // Room-local and actor-local. Only samples supplied by the camera scan are
    // observations. The projection never receives a Creature to follow offscreen.
    internal sealed class ThreatMemory
    {
        internal const int Lifetime = 72;
        private const int MaxThreats = 2;
        private const int MaxHypotheses = 3;

        private sealed class Track
        {
            internal string id, kind;
            internal long seen;
            internal IntVector2 tile;
            internal Vector2 position, movement;
            internal List<Guess> guesses;
        }

        private sealed class Guess
        {
            internal IntVector2 tile;
            internal float prior;
        }

        private static readonly IntVector2[] Adjacent = {
            new IntVector2(-1, 0), new IntVector2(1, 0), new IntVector2(0, -1), new IntVector2(0, 1)
        };

        private readonly List<Track> tracked = new List<Track>(MaxThreats);
        private bool removedPrediction;

        internal bool HasTracks { get { return tracked.Count != 0; } }
        internal bool IsTracked(string id) { return tracked.Exists(track => track.id == id); }
        internal void Clear() { tracked.Clear(); removedPrediction = false; }

        internal void Forget(string id)
        {
            Track track = tracked.Find(candidate => candidate.id == id);
            if (track == null) return;
            removedPrediction |= track.guesses != null;
            tracked.Remove(track);
        }

        internal bool Observe(string id, string kind, IntVector2 tile, Vector2 position, long tick, bool acquire)
        {
            if (id == null) return false;
            Track track = tracked.Find(candidate => candidate.id == id);
            if (track == null)
            {
                if (!acquire) return false;
                if (tracked.Count == MaxThreats)
                    Forget((tracked[0].seen <= tracked[1].seen ? tracked[0] : tracked[1]).id);
                track = new Track { id = id, kind = kind };
                tracked.Add(track);
            }
            else if (track.seen == tick) return false;
            else if (tick - track.seen <= 4)
                track.movement = track.movement * .65f + (position - track.position) * .35f;
            else track.movement = Vector2.zero;
            track.tile = tile;
            track.position = position;
            track.seen = tick;
            removedPrediction |= track.guesses != null;
            track.guesses = null;
            return true;
        }

        internal ThreatMemoryObservation Review(string room, long tick, Func<IntVector2, bool> supported,
            Func<IntVector2, bool> inspected, out bool changed)
        {
            changed = removedPrediction;
            removedPrediction = false;
            if (tracked.Count == 0) return null;
            // Visible tracks are retained for their next loss, but never included in the prediction.
            var threats = new List<LostThreat>(tracked.Count);
            long until = 0;
            for (int index = tracked.Count - 1; index >= 0; index--)
            {
                var track = tracked[index];
                long age = tick - track.seen;
                if (age == 0) continue;
                if (age < 0 || age >= Lifetime)
                {
                    changed |= track.guesses != null;
                    tracked.RemoveAt(index);
                    continue;
                }
                if (track.guesses == null)
                {
                    track.guesses = InitialGuesses(track, supported, inspected);
                    changed |= track.guesses.Count != 0;
                }
                else changed |= track.guesses.RemoveAll(candidate => inspected(candidate.tile)) != 0;
                if (track.guesses.Count == 0)
                {
                    tracked.RemoveAt(index);
                    continue;
                }
                float decay = 1 - age / (float)Lifetime;
                var hypotheses = new ThreatHypothesis[track.guesses.Count];
                for (int i = 0; i < hypotheses.Length; i++)
                {
                    var guess = track.guesses[i];
                    hypotheses[i] = new ThreatHypothesis { tileX = guess.tile.x, tileY = guess.tile.y,
                        confidence = guess.prior * decay };
                }
                threats.Add(new LostThreat { creatureId = track.id, kind = track.kind, lastSeenTick = track.seen,
                    hypotheses = hypotheses });
                until = Math.Max(until, track.seen + Lifetime);
            }
            return threats.Count == 0 ? null : new ThreatMemoryObservation { room = room, untilTick = until,
                threats = threats.ToArray() };
        }

        private static List<Guess> InitialGuesses(Track track, Func<IntVector2, bool> supported,
            Func<IntVector2, bool> inspected)
        {
            var frontier = new Queue<IntVector2>();
            frontier.Enqueue(track.tile);
            var visited = new Dictionary<IntVector2, int> { { track.tile, 0 } };
            var candidates = new List<Guess>();
            Vector2 heading = track.movement.sqrMagnitude < .49f ? Vector2.zero : track.movement.normalized;
            while (frontier.Count != 0)
            {
                IntVector2 tile = frontier.Dequeue();
                int distance = visited[tile];
                if (!inspected(tile))
                {
                    var step = new Vector2(tile.x - track.tile.x, tile.y - track.tile.y);
                    float prior = .54f - distance * .055f + Vector2.Dot(step.normalized, heading) * .19f;
                    candidates.Add(new Guess { tile = tile, prior = prior });
                }
                if (distance >= 3) continue;
                foreach (var direction in Adjacent)
                {
                    IntVector2 next = tile + direction;
                    if (visited.ContainsKey(next) || !supported(next)) continue;
                    visited.Add(next, distance + 1);
                    frontier.Enqueue(next);
                }
            }
            candidates.Sort((a, b) => b.prior.CompareTo(a.prior));
            if (candidates.Count > MaxHypotheses)
                candidates.RemoveRange(MaxHypotheses, candidates.Count - MaxHypotheses);
            return candidates;
        }
    }

    public sealed partial class Plugin
    {
        private ThreatMemory memoryOfThreats { get { return CurrentRole.threats; } }
        private Dictionary<IntVector2, bool> threatSupport { get { return CurrentRole.threatSupport; } }

        private void ClearThreatMemory()
        {
            memoryOfThreats.Clear();
            threatSupport.Clear();
        }

        private void RememberVisibleThreat(Creature creature, string id, bool newlySelected)
        {
            Vector2 point = creature.firstChunk.pos;
            var tile = room.GetTilePosition(point);
            if (!memoryOfThreats.Observe(id, creature.Template.type.value, tile, point, tick, newlySelected)) return;
            // Support may be offscreen when the pursuer leaves view. Retain the
            // observed terrain, rather than reading hidden tiles on projection.
            for (int dx = -3; dx <= 3; dx++)
                for (int dy = -3 + Math.Abs(dx); dy <= 3 - Math.Abs(dx); dy++)
                    HasObservedThreatSupport(new IntVector2(tile.x + dx, tile.y + dy));
        }

        private bool HasObservedThreatSupport(IntVector2 tile)
        {
            bool supported;
            if (ReadThreatSupport(tile, out supported)) threatSupport[tile] = supported;
            return threatSupport.TryGetValue(tile, out supported) && supported;
        }

        private bool ReadThreatSupport(IntVector2 tile, out bool supported)
        {
            supported = false;
            if (tile.x <= 0 || tile.x >= room.TileWidth - 1 || tile.y <= 0 || tile.y >= room.TileHeight - 1 ||
                !Visible(room, room.MiddleOfTile(tile))) return false;
            var cell = room.GetTile(tile);
            if (cell.Solid || cell.wormGrass || cell.Terrain == Room.Tile.TerrainType.ShortcutEntrance) return true;
            if (cell.AnyBeam || cell.AnyWater || cell.Terrain == Room.Tile.TerrainType.Slope)
            {
                supported = true;
                return true;
            }
            var below = new IntVector2(tile.x, tile.y - 1);
            if (!Visible(room, room.MiddleOfTile(below))) return false;
            var support = room.GetTile(below);
            supported = support.Solid || support.Terrain == Room.Tile.TerrainType.Floor ||
                support.Terrain == Room.Tile.TerrainType.Slope;
            return true;
        }

        private bool CanReviewThreatHypothesis(IntVector2 tile)
        {
            var center = room.MiddleOfTile(tile);
            // The player camera can rule out a whole cell once it shows its edges.
            return Visible(room, center + new Vector2(-10, -10)) && Visible(room, center + new Vector2(10, 10));
        }
    }

    // Actor-local, witnessed-only short-term memory of rooms where this actor
    // directly saw an active hostile predator. Cleared on session/cycle/slot
    // changes or death so it never leaks across lives or unvisited rooms.
    internal sealed class RecentRoomHazards
    {
        internal const int HazardTtlTicks = 800;
        internal const float MaxPenalty = 180f;

        private struct Entry
        {
            internal long lastSeenTick;
            internal int maxRank;
        }

        private readonly Dictionary<string, Entry> seen = new Dictionary<string, Entry>();
        private long storySession = -1;
        private int cycle = -1, slot = -1;

        internal void SyncScope(Observation state)
        {
            if (state == null) return;
            int nextCycle = state.habitat != null ? state.habitat.cycle : cycle;
            if (state.status == "dead" || state.storySession != storySession || state.slot != slot ||
                state.habitat != null && nextCycle != cycle)
            {
                seen.Clear();
                storySession = state.storySession;
                slot = state.slot;
                cycle = nextCycle;
            }
        }

        internal void Clear()
        {
            seen.Clear();
            storySession = -1;
            cycle = -1;
            slot = -1;
        }

        internal void Record(string room, long tick, int dangerRank)
        {
            if (String.IsNullOrEmpty(room) || dangerRank <= 0) return;
            Entry existing;
            if (seen.TryGetValue(room, out existing) && tick - existing.lastSeenTick < HazardTtlTicks)
                seen[room] = new Entry { lastSeenTick = Math.Max(existing.lastSeenTick, tick),
                    maxRank = Math.Max(existing.maxRank, dangerRank) };
            else
                seen[room] = new Entry { lastSeenTick = tick, maxRank = dangerRank };
        }

        internal bool HasRecent(string room, long tick)
        {
            return Penalty(room, tick) > 0f;
        }

        internal float Penalty(string room, long tick)
        {
            if (String.IsNullOrEmpty(room)) return 0f;
            Entry entry;
            if (!seen.TryGetValue(room, out entry)) return 0f;
            long age = tick - entry.lastSeenTick;
            if (age < 0 || age >= HazardTtlTicks)
            {
                seen.Remove(room);
                return 0f;
            }
            float decay = 1f - age / (float)HazardTtlTicks;
            float severity = entry.maxRank >= 2 ? 1f : .7f;
            return MaxPenalty * severity * decay;
        }
    }
}
