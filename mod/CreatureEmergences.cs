using System;
using System.Collections.Generic;
using RWCustom;

namespace Slugchat
{
    public sealed class CreatureEmergence
    {
        public long id, tick;
        public string creatureId, creature, room;
        public int slot, tileX, tileY;
        public bool predator;
        internal Dictionary<IntVector2, int> riskTiles;
    }

    internal sealed class CreatureEmergenceMemory
    {
        internal const int Lifetime = 120;
        private const int Limit = 32;
        private object observer;
        private long nextId;
        private readonly Queue<CreatureEmergence> events = new Queue<CreatureEmergence>(Limit);

        internal void Record(object owner, CreatureEmergence emergence)
        {
            if (observer != owner)
            {
                events.Clear();
                observer = owner;
            }
            while (events.Count > 0 && (events.Count == Limit || emergence.tick - events.Peek().tick >= Lifetime))
                events.Dequeue();
            emergence.id = ++nextId;
            events.Enqueue(emergence);
        }

        internal CreatureEmergence[] Read(object owner, string room, long tick)
        {
            if (owner != observer) return null;
            while (events.Count > 0 && tick - events.Peek().tick >= Lifetime) events.Dequeue();
            List<CreatureEmergence> nearby = null;
            foreach (var emergence in events)
            {
                if (emergence.room != room || emergence.tick > tick) continue;
                if (nearby == null) nearby = new List<CreatureEmergence>();
                nearby.Add(emergence);
            }
            return nearby == null ? null : nearby.ToArray();
        }

        internal static int Cost(CreatureEmergence[] events, IntVector2 tile, long tick)
        {
            if (events == null) return 0;
            int result = 0;
            foreach (var emergence in events)
            {
                if (!emergence.predator) continue;
                long age = tick - emergence.tick;
                if (age < 0 || age >= Lifetime) continue;
                int distance;
                if (emergence.riskTiles == null || !emergence.riskTiles.TryGetValue(tile, out distance)) continue;
                int cost = 2 * (4 - distance) * (Lifetime - (int)age) / Lifetime;
                result = Math.Max(result, cost);
            }
            return result;
        }

        private static readonly IntVector2[] Adjacent = { new IntVector2(-1, 0), new IntVector2(1, 0),
            new IntVector2(0, -1), new IntVector2(0, 1) };

        internal static Dictionary<IntVector2, int> RiskTiles(IntVector2 mouth, Func<IntVector2, bool> open)
        {
            var distances = new Dictionary<IntVector2, int> { { mouth, 0 } };
            var frontier = new Queue<IntVector2>();
            frontier.Enqueue(mouth);
            while (frontier.Count > 0)
            {
                var from = frontier.Dequeue();
                int distance = distances[from] + 1;
                if (distance > 3) continue;
                foreach (var direction in Adjacent)
                {
                    var next = from + direction;
                    if (distances.ContainsKey(next) || !open(next)) continue;
                    distances.Add(next, distance);
                    frontier.Enqueue(next);
                }
            }
            return distances;
        }
    }

    public sealed partial class Plugin
    {
        private readonly CreatureEmergenceMemory[] creatureEmergences = new CreatureEmergenceMemory[5];
        private RainWorldGame emergenceGame;

        private void CreatureSpitOut(On.ShortcutHandler.orig_SpitOutCreature orig, ShortcutHandler handler,
            ShortcutHandler.ShortCutVessel vessel)
        {
            var creature = vessel.creature;
            var destination = vessel.room.realizedRoom;
            var tile = vessel.pos;
            bool wasInShortcut = creature.inShortcut;
            orig(handler, vessel);
            if (!wasInShortcut || creature.inShortcut || destination == null || creature.room != destination ||
                destination.game == null || !destination.game.processActive || destination.game.Players == null ||
                tile.x < 0 || tile.y < 0 || tile.x >= destination.TileWidth || tile.y >= destination.TileHeight) return;

            string id = ItemId(creature);
            if (id == null) return;
            var game = destination.game;
            if (emergenceGame != game)
            {
                Array.Clear(creatureEmergences, 0, creatureEmergences.Length);
                emergenceGame = game;
            }
            var mouth = destination.MiddleOfTile(tile);
            foreach (var entity in game.Players)
            {
                var observer = entity == null ? null : entity.realizedCreature as Player;
                int slot = ActorSlot(observer);
                if (slot < 1 || slot > 4 || observer == creature || !observer.Consious || observer.inShortcut ||
                    observer.room != destination) continue;
                var view = RoleView(observer);
                if (!view.Contains(destination, mouth)) continue;
                bool predator = !creature.dead && !(creature is Player) && ThreatRelationResolver.IsHostile(creature, observer);
                if (creatureEmergences[slot] == null) creatureEmergences[slot] = new CreatureEmergenceMemory();
                creatureEmergences[slot].Record(observer, new CreatureEmergence { tick = tick + 1,
                    creatureId = id, creature = creature.Template.type.value, room = destination.abstractRoom.name,
                    slot = slot, tileX = tile.x, tileY = tile.y,
                    predator = predator, riskTiles = predator ? CreatureEmergenceMemory.RiskTiles(tile,
                        next => view.Contains(destination, destination.MiddleOfTile(next)) && !destination.GetTile(next).Solid) : null });
            }
        }

        private void ReadCreatureEmergences(Player observer, Observation state)
        {
            int slot = ActorSlot(observer);
            if (slot < 1 || slot > 4 || observer.room == null || observer.room.game != emergenceGame ||
                creatureEmergences[slot] == null) return;
            state.creatureEmergences = creatureEmergences[slot].Read(observer, observer.room.abstractRoom.name, state.tick);
            state.threatMemory = ThreatMemoryObservation.WithEmergences(null, state);
        }
    }
}
