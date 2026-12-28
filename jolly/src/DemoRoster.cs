using System;
using System.Collections.Generic;
using System.Linq;

namespace Slugchat.JollyAi
{
    internal enum AgentKind { LocalCodex, External, Api, Mcp }
    internal enum AgentState { Online, Waiting, Offline, Configured }

    internal sealed class AgentProfile
    {
        internal readonly string Id;
        internal readonly AgentKind Kind;
        internal string Name, Endpoint, Model;
        internal AgentState State;

        internal AgentProfile(string id, AgentKind kind, string name, AgentState state)
        {
            Id = id;
            Kind = kind;
            Name = name;
            State = state;
        }

        internal bool Available { get { return State == AgentState.Online || State == AgentState.Configured; } }
    }

    // Explicit preview mode for showing sample states without the game registry.
    internal sealed class DemoRoster : IAgentRoster
    {
        private readonly List<AgentProfile> profiles = new List<AgentProfile>();
        private readonly string[] selections = new string[4];
        private readonly bool[] joined = { true, false, false, false };
        private int nextId;
        public bool Ready { get { return true; } }
        public int Revision { get; private set; }

        internal DemoRoster(bool empty, bool four)
        {
            if (empty) return;
            var codex = Add(AgentKind.LocalCodex, "Codex · 引路员", AgentState.Online);
            var external = Add(AgentKind.External, "外部 Agent · 峭壁路线与雨周期联络员", AgentState.Online);
            var api = AddApi("API · 侦察员", "https://example.invalid/v1", "demo-model");
            var partner = Add(AgentKind.External, "外部 Agent · 同伴", AgentState.Online);
            Add(AgentKind.External, "外部 Agent · 后援", AgentState.Offline);
            if (!four) return;
            selections[0] = codex.Id;
            selections[1] = external.Id;
            selections[2] = api.Id;
            selections[3] = partner.Id;
        }

        public IList<AgentProfile> Profiles { get { return profiles.AsReadOnly(); } }
        public void Refresh() { }
        public void SetJoined(int slot, bool enabled) { if (joined[slot] != enabled) { joined[slot] = enabled; Revision++; } }
        public bool Joined(int slot) { return joined[slot]; }
        public AgentProfile Selected(int slot) { return profiles.Find(agent => agent.Id == selections[slot]); }

        public int Owner(AgentProfile agent)
        {
            if (agent == null) return -1;
            for (int slot = 0; slot < joined.Length; slot++)
                if (joined[slot] && selections[slot] == agent.Id) return slot;
            return -1;
        }

        internal bool BusyElsewhere(AgentProfile agent, int slot)
        {
            int owner = Owner(agent);
            return owner >= 0 && owner != slot;
        }

        public bool CanCycle(int slot)
        {
            return joined[slot] && (Selected(slot) != null ||
                profiles.Any(agent => agent.Available && !BusyElsewhere(agent, slot)));
        }

        internal void Cycle(int slot)
        {
            if (!CanCycle(slot)) return;
            var candidates = new List<string> { null };
            candidates.AddRange(profiles.Where(agent => agent.Available && !BusyElsewhere(agent, slot)).Select(agent => agent.Id));
            int index = candidates.IndexOf(selections[slot]);
            selections[slot] = candidates[(index + 1) % candidates.Count]; Revision++;
        }

        public bool TryCycle(int slot)
        {
            if (!CanCycle(slot)) return false;
            Cycle(slot);
            return true;
        }

        public bool TryRename(string id, string name)
        {
            var profile = profiles.Find(agent => agent.Id == id);
            if (profile == null || string.IsNullOrWhiteSpace(name)) return false;
            Save(profile, name, profile.Endpoint, profile.Model);
            return true;
        }

        internal AgentProfile StartLocal()
        {
            var profile = profiles.Find(agent => agent.Kind == AgentKind.LocalCodex);
            if (profile == null) return Add(AgentKind.LocalCodex, "Codex", AgentState.Online);
            profile.State = AgentState.Online; Revision++;
            return profile;
        }

        internal AgentProfile AddApi(string name, string endpoint, string model)
        {
            var profile = Add(AgentKind.Api, "API", AgentState.Waiting);
            Save(profile, name, endpoint, model);
            return profile;
        }

        internal void Save(AgentProfile profile, string name, string endpoint, string model)
        {
            if (profile == null) return;
            Revision++;
            string trimmed = (name ?? "").Trim();
            if (trimmed.Length > 0) profile.Name = trimmed;
            if (profile.Kind != AgentKind.Api) return;
            profile.Endpoint = (endpoint ?? "").Trim();
            profile.Model = (model ?? "").Trim();
            if (profile.State != AgentState.Online)
                profile.State = profile.Endpoint.Length > 0 && profile.Model.Length > 0
                    ? AgentState.Configured : AgentState.Waiting;
        }

        private AgentProfile Add(AgentKind kind, string name, AgentState state)
        {
            var profile = new AgentProfile("sample-" + ++nextId, kind, name, state);
            profiles.Add(profile); Revision++;
            return profile;
        }
    }
}
