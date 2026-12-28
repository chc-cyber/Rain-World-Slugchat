using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization.Json;

namespace Slugchat
{
    public sealed class RouteFact
    {
        public string room, kind, source, to;
        public int x, y, arrivalX, arrivalY;
    }

    // Indexed by the save's identity and the actual player slot. Only the
    // controlled cat's game observations enter this store.
    internal sealed class ActorMemory
    {
        private readonly string directory;
        private readonly Action<string> report;
        private readonly DataContractJsonSerializer format = new DataContractJsonSerializer(typeof(RouteFact[]));
        private readonly Dictionary<string, RouteFact> facts = new Dictionary<string, RouteFact>();
        private string path, cachedRoom;
        private RouteFact[] nearby = new RouteFact[0];
        private bool dirty, readFailed;
        private long nextWrite;

        internal ActorMemory(string directory, Action<string> report)
        { this.directory = directory; this.report = report; }

        private static string Key(RouteFact f)
        { return f.room + "/" + f.kind + "/" + f.x + "/" + f.y; }

        private void Open(string file)
        {
            path = file;
            facts.Clear(); cachedRoom = null; dirty = readFailed = false; nextWrite = 0;
            if (!File.Exists(path)) return;
            try
            {
                using (var input = File.OpenRead(path))
                    foreach (var fact in (RouteFact[])format.ReadObject(input)) facts[Key(fact)] = fact;
            }
            catch (Exception e)
            { readFailed = true; facts.Clear(); report("Route memory read failed: " + e.Message); }
        }

        private void Learn(RouteFact fact)
        {
            RouteFact old;
            if (facts.TryGetValue(Key(fact), out old) && (SourceRank(fact.source) < SourceRank(old.source) ||
                (old.source == fact.source && old.to == fact.to && old.arrivalX == fact.arrivalX &&
                 old.arrivalY == fact.arrivalY))) return;
            facts[Key(fact)] = fact;
            cachedRoom = null; dirty = true;
        }

        private static int SourceRank(string source)
        {
            if (source == "traversed") return 3;
            if (source == "carried") return 2;
            return source == "arrival_inference" ? 1 : 0;
        }

        private RouteFact Home(string room)
        {
            var shelters = new HashSet<string>();
            var edges = new Dictionary<string, List<RouteFact>>();
            foreach (var fact in facts.Values)
            {
                if (fact.kind == "shelter") shelters.Add(fact.room);
                if (fact.kind != "exit" || fact.to == null) continue;
                List<RouteFact> outgoing;
                if (!edges.TryGetValue(fact.room, out outgoing)) edges.Add(fact.room, outgoing = new List<RouteFact>());
                outgoing.Add(fact);
            }
            if (shelters.Count == 0 || shelters.Contains(room)) return null;
            var first = new Dictionary<string, RouteFact>();
            var queue = new Queue<string>();
            first.Add(room, null); queue.Enqueue(room);
            while (queue.Count > 0)
            {
                string next = queue.Dequeue();
                List<RouteFact> outgoing;
                if (!edges.TryGetValue(next, out outgoing)) continue;
                foreach (var edge in outgoing)
                {
                    if (first.ContainsKey(edge.to)) continue;
                    var step = first[next] ?? edge;
                    if (shelters.Contains(edge.to))
                        return new RouteFact { kind = "route_home", source = "planned_from_memory", room = room,
                            x = step.x, y = step.y, to = edge.to };
                    first.Add(edge.to, step); queue.Enqueue(edge.to);
                }
            }
            return null;
        }

        internal string DestinationRoom(string room, int tileX, int tileY)
        {
            if (String.IsNullOrEmpty(room)) return null;
            RouteFact fact;
            return facts.TryGetValue(room + "/exit/" + tileX + "/" + tileY, out fact) ? fact.to : null;
        }

        internal RouteFact[] Observe(Observation state)
        {
            Habitat h = state.habitat;
            if (h == null || h.campaign == null || state.room == null) return null;
            string name = String.Format("actor-{0}-{1}-{2}-{3}.json", Uri.EscapeDataString(h.campaign),
                h.saveSlot, h.seed, state.slot);
            string file = Path.Combine(directory, name);
            if (file != path) Open(file);
            if (h.shelter || h.gate) Learn(new RouteFact { room = state.room, kind = h.shelter ? "shelter" : "gate", source = "seen" });
            foreach (var mark in h.visible)
                if (mark.kind == "exit") Learn(new RouteFact { room = state.room, kind = "exit", source = "seen", x = mark.tileX, y = mark.tileY });
            Passage a = state.ownEntry, b = state.ownArrival;
            if (a != null && b != null && a.kind == "exit" && b.kind == "exit" && a.id == b.id &&
                a.tick < b.tick && b.tick <= state.tick && b.room == state.room && a.room != b.room)
            {
                Learn(new RouteFact { room = a.room, kind = "exit", source = a.carried ? "carried" : "traversed",
                    x = a.tileX, y = a.tileY, to = b.room, arrivalX = b.tileX, arrivalY = b.tileY });
                Learn(new RouteFact { room = b.room, kind = "exit", source = "arrival_inference",
                    x = b.tileX, y = b.tileY, to = a.room, arrivalX = a.tileX, arrivalY = a.tileY });
            }
            if (dirty && !readFailed && state.tick >= nextWrite)
            {
                string tmp = null;
                try
                {
                    Directory.CreateDirectory(directory);
                    tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    using (var output = File.Create(tmp)) format.WriteObject(output, new List<RouteFact>(facts.Values).ToArray());
                    if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
                    dirty = false;
                }
                catch (Exception e) { nextWrite = state.tick + 400; report("Route memory write failed: " + e.Message); }
                finally { if (tmp != null && File.Exists(tmp)) try { File.Delete(tmp); } catch (IOException) { } }
            }
            if (cachedRoom != state.room)
            {
                var local = new List<RouteFact>();
                foreach (var fact in facts.Values) if (fact.room == state.room) local.Add(fact);
                var home = Home(state.room);
                if (home != null) local.Add(home);
                nearby = local.ToArray(); cachedRoom = state.room;
            }
            return nearby;
        }
    }
}
