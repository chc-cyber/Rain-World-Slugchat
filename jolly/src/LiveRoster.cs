using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace Slugchat.JollyAi
{
    internal interface IAgentRoster
    {
        bool Ready { get; }
        int Revision { get; }
        IList<AgentProfile> Profiles { get; }
        void Refresh();
        void SetJoined(int slot, bool joined);
        bool Joined(int slot);
        AgentProfile Selected(int slot);
        int Owner(AgentProfile agent);
        bool CanCycle(int slot);
        bool TryCycle(int slot);
        bool TryRename(string id, string name);
    }

    internal sealed class RegistryApi
    {
        internal readonly Func<string> Snapshot;
        internal readonly Func<int, string, bool> Assign;
        internal readonly Func<string, string, bool> Rename;
        internal readonly Action<int, bool> SetJoined;

        private RegistryApi(Type registry)
        {
            Snapshot = Bind<Func<string>>(registry, "SnapshotJson", typeof(string));
            Assign = Bind<Func<int, string, bool>>(registry, "Assign", typeof(bool), typeof(int), typeof(string));
            Rename = Bind<Func<string, string, bool>>(registry, "Rename", typeof(bool), typeof(string), typeof(string));
            SetJoined = Bind<Action<int, bool>>(registry, "SetJoined", typeof(void), typeof(int), typeof(bool));
        }

        private static T Bind<T>(Type registry, string name, Type result, params Type[] parameters) where T : class
        {
            var method = registry.GetMethod(name, BindingFlags.Public | BindingFlags.Static, null, parameters, null);
            return method == null || method.ReturnType != result || method.ContainsGenericParameters
                ? null : Delegate.CreateDelegate(typeof(T), method) as T;
        }

        internal static RegistryApi Find()
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.GetName().Name != "Slugchat") continue;
                var registry = assembly.GetType("Slugchat.MenuAgentRegistry", false);
                if (registry == null || !registry.IsVisible) continue;
                var api = new RegistryApi(registry);
                if (api.Snapshot != null && api.Assign != null && api.Rename != null && api.SetJoined != null)
                    return api;
            }
            return null;
        }
    }

    internal sealed class LiveRoster : IAgentRoster
    {
        private const int SlotCount = 4;
        private const long PollMilliseconds = 250;
        private const long RetryMilliseconds = 1000;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly bool?[] lastJoinRequest = new bool?[SlotCount];
        private readonly long[] nextJoinRetry = new long[SlotCount];
        private readonly DataContractJsonSerializer serializer = new DataContractJsonSerializer(typeof(Snapshot));
        private readonly IList<AgentProfile> emptyProfiles = Array.AsReadOnly(new AgentProfile[0]);
        private readonly Dictionary<string, AgentProfile> agents = new Dictionary<string, AgentProfile>(StringComparer.Ordinal);
        private RegistryApi api;
        private Slot[] slots;
        private IList<AgentProfile> profiles;
        private string lastJson;
        private long nextPoll;

        public bool Ready { get { return slots != null; } }
        public int Revision { get; private set; }
        public IList<AgentProfile> Profiles { get { return profiles ?? emptyProfiles; } }

        public void Refresh()
        {
            if (clock.ElapsedMilliseconds >= nextPoll) RefreshNow();
        }

        internal void RefreshNow()
        {
            nextPoll = clock.ElapsedMilliseconds + PollMilliseconds;
            try
            {
                if (api == null) api = RegistryApi.Find();
                var json = api == null ? null : api.Snapshot();
                if (Ready && string.Equals(json, lastJson, StringComparison.Ordinal)) return;
                if (!string.IsNullOrWhiteSpace(json) && ApplySnapshot(json)) return;
            }
            catch (Exception ex)
            {
                if (ex is OutOfMemoryException) throw;
                // The game menu must stay usable while the optional local registry is unavailable.
            }
            ClearSnapshot();
        }

        private bool ApplySnapshot(string json)
        {
            Snapshot snapshot;
            using (var bytes = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                snapshot = (Snapshot)serializer.ReadObject(bytes);
            if (snapshot == null || !snapshot.Live || snapshot.Slots == null ||
                snapshot.Slots.Length != SlotCount || snapshot.Agents == null) return false;

            var bySlot = new Slot[SlotCount];
            foreach (var slot in snapshot.Slots)
            {
                if (slot == null || slot.Number < 1 || slot.Number > SlotCount || bySlot[slot.Number - 1] != null)
                    return false;
                bySlot[slot.Number - 1] = slot;
            }
            var nextAgents = new Dictionary<string, AgentProfile>(StringComparer.Ordinal);
            var display = new List<AgentProfile>();
            foreach (var item in snapshot.Agents)
            {
                if (item == null || string.IsNullOrEmpty(item.Id) || nextAgents.ContainsKey(item.Id)) return false;
                var kind = SourceKind(item.Source);
                var agent = new AgentProfile(item.Id, kind, string.IsNullOrWhiteSpace(item.Name) ? "" : item.Name,
                    string.Equals(item.Status, "online", StringComparison.OrdinalIgnoreCase)
                        ? AgentState.Online : AgentState.Offline);
                nextAgents.Add(agent.Id, agent);
                display.Add(agent);
            }

            // A suspended slot can briefly refer to a profile omitted by the registry.
            // Preserve the ID and render it offline so the player can still clear the slot.
            foreach (var slot in bySlot)
                if (!string.IsNullOrEmpty(slot.AgentId) && !nextAgents.ContainsKey(slot.AgentId))
                    nextAgents.Add(slot.AgentId, new AgentProfile(slot.AgentId, AgentKind.External, "", AgentState.Offline));

            agents.Clear();
            foreach (var entry in nextAgents) agents.Add(entry.Key, entry.Value);
            slots = bySlot;
            profiles = display.AsReadOnly();
            lastJson = json;
            Revision++;
            return true;
        }

        private static AgentKind SourceKind(string source)
        {
            switch ((source ?? "").ToLowerInvariant())
            {
                case "mcp":
                // Older MCP clients registered every host as Codex.
                case "codex":
                case "local_codex":
                case "local-codex":
                    return AgentKind.Mcp;
                case "api":
                    return AgentKind.Api;
                default:
                    return AgentKind.External;
            }
        }

        private void ClearSnapshot()
        {
            if (!Ready) return;
            slots = null;
            lastJson = null;
            profiles = null;
            agents.Clear();
            Revision++;
        }

        public void SetJoined(int slot, bool joined)
        {
            if (!Ready) return;
            if (slots[slot].Joined == joined)
            {
                lastJoinRequest[slot] = null;
                return;
            }
            long now = clock.ElapsedMilliseconds;
            if (lastJoinRequest[slot] == joined && now < nextJoinRetry[slot]) return;
            lastJoinRequest[slot] = joined;
            nextJoinRetry[slot] = now + RetryMilliseconds;
            try { api.SetJoined(slot + 1, joined); }
            catch (Exception ex)
            {
                if (ex is OutOfMemoryException) throw;
                ClearSnapshot();
            }
        }

        public AgentProfile Selected(int slot)
        {
            AgentProfile agent;
            return Ready && !string.IsNullOrEmpty(slots[slot].AgentId) &&
                agents.TryGetValue(slots[slot].AgentId, out agent) ? agent : null;
        }

        public bool Joined(int slot)
        {
            return Ready && slots[slot].Joined;
        }

        public int Owner(AgentProfile agent)
        {
            if (!Ready || agent == null) return -1;
            return Array.FindIndex(slots, slot => slot.AgentId == agent.Id);
        }

        private bool Assignable(AgentProfile agent, int slot)
        {
            int owner = Owner(agent);
            return agent.Available && (owner < 0 || owner == slot);
        }

        public bool CanCycle(int slot)
        {
            if (!Joined(slot)) return false;
            if (Selected(slot) != null) return true;
            foreach (var agent in Profiles)
                if (Assignable(agent, slot)) return true;
            return false;
        }

        public bool TryCycle(int slot)
        {
            var displayed = Selected(slot);
            RefreshNow();
            if (!CanCycle(slot)) return false;
            var current = Selected(slot);
            if ((displayed == null ? null : displayed.Id) != (current == null ? null : current.Id)) return false;
            string next = null;
            bool chooseNext = current == null;
            foreach (var agent in Profiles)
            {
                if (!Assignable(agent, slot)) continue;
                if (chooseNext) { next = agent.Id; break; }
                chooseNext = agent.Id == current.Id;
            }
            try { return api.Assign(slot + 1, next); }
            catch (Exception ex)
            {
                if (ex is OutOfMemoryException) throw;
                ClearSnapshot();
                return false;
            }
            finally { RefreshNow(); }
        }

        public bool TryRename(string id, string name)
        {
            RefreshNow();
            if (!Ready || string.IsNullOrEmpty(id) || !agents.ContainsKey(id) || string.IsNullOrWhiteSpace(name))
                return false;
            try { return api.Rename(id, name.Trim()); }
            catch (Exception ex)
            {
                if (ex is OutOfMemoryException) throw;
                ClearSnapshot();
                return false;
            }
            finally { RefreshNow(); }
        }

        [DataContract]
        private sealed class Snapshot
        {
            [DataMember(Name = "live")] public bool Live { get; set; }
            [DataMember(Name = "agents")] public Entry[] Agents { get; set; }
            [DataMember(Name = "slots")] public Slot[] Slots { get; set; }
        }

        [DataContract]
        private sealed class Entry
        {
            [DataMember(Name = "id", IsRequired = true)] public string Id { get; set; }
            [DataMember(Name = "name")] public string Name { get; set; }
            [DataMember(Name = "source")] public string Source { get; set; }
            [DataMember(Name = "status", IsRequired = true)] public string Status { get; set; }
        }

        [DataContract]
        private sealed class Slot
        {
            [DataMember(Name = "slot", IsRequired = true)] public int Number { get; set; }
            [DataMember(Name = "joined", IsRequired = true)] public bool Joined { get; set; }
            [DataMember(Name = "agentId")] public string AgentId { get; set; }
        }
    }
}
