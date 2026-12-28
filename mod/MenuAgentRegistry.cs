using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;

namespace Slugchat
{
    [DataContract]
    public sealed class MenuAgentPresence
    {
        [DataMember] public string id, name, source, status;
        [DataMember] public int? slot;
        [DataMember] public long joinGeneration;
        [DataMember(EmitDefaultValue = false)] public string sessionMode;
    }

    [DataContract]
    internal sealed class MenuAgentSeat
    {
        [DataMember] public int slot;
        [DataMember] public bool joined;
        [DataMember] public string agentId;
    }

    [DataContract]
    internal sealed class MenuAgentSnapshot
    {
        [DataMember] public bool live;
        [DataMember] public long revision;
        [DataMember] public MenuAgentPresence[] agents;
        [DataMember] public MenuAgentSeat[] slots;
    }

    public static partial class MenuAgentRegistry
    {
        internal const string StoryMode = "story", SandboxMode = "sandbox", MenuMode = "menu";

        [DataContract]
        private sealed class Agent
        {
            [DataMember] public string id, name, source, keyHash;
            internal string persistedName;
            internal long heartbeat, generation;
            internal bool online;
        }

        [DataContract]
        private sealed class Saved
        {
            [DataMember] public bool managed;
            [DataMember] public string[] slots;
            [DataMember] public Agent[] agents;
        }

        private sealed class SeatRoster
        {
            internal readonly string[] seats = new string[4];
            internal readonly bool[] joined = new bool[4];
            internal readonly Dictionary<string, long> assignmentGenerations = new Dictionary<string, long>(StringComparer.Ordinal);
            internal bool managed;
            internal long revision, activation;

            internal SeatRoster(bool first, bool second)
            {
                joined[0] = first;
                joined[1] = second;
            }

            internal void Reset(bool first, bool second)
            {
                Array.Clear(seats, 0, seats.Length);
                Array.Clear(joined, 0, joined.Length);
                assignmentGenerations.Clear();
                joined[0] = first;
                joined[1] = second;
                managed = false;
                activation = 0;
                revision++;
            }

            internal string AssignedAgent(int slot)
            { return ValidSlot(slot) && joined[slot - 1] ? seats[slot - 1] : null; }

            internal int? SeatOf(string id)
            {
                for (int i = 0; i < seats.Length; i++)
                    if (joined[i] && seats[i] == id) return i + 1;
                return null;
            }

            internal void InvalidateAssignment(string id)
            {
                if (id != null) assignmentGenerations[id] = ++generation;
            }
        }

        private static readonly object gate = new object();
        private static readonly Dictionary<string, Agent> agents = new Dictionary<string, Agent>(StringComparer.Ordinal);
        private static readonly SeatRoster storyRoster = new SeatRoster(true, true), sandboxRoster = new SeatRoster(false, false);
        private static string file;
        private static string activeMode = StoryMode;
        private static long generation, activeModeGeneration;
        private static bool soloMenuOnly;

        internal static void Start(string settingsFile)
        { StartForRoster(settingsFile, false); }

        internal static void StartForRoster(string settingsFile, bool onlySolo)
        {
            lock (gate)
            {
                file = settingsFile;
                soloMenuOnly = onlySolo;
                agents.Clear();
                storyRoster.Reset(true, !onlySolo);
                sandboxRoster.Reset(false, false);
                activeMode = StoryMode;
                storyRoster.activation = activeModeGeneration = ++generation;
                try
                {
                    if (!File.Exists(file)) return;
                    Saved saved;
                    using (var input = File.OpenRead(file))
                        saved = (Saved)new DataContractJsonSerializer(typeof(Saved)).ReadObject(input);
                    if (saved == null || saved.agents == null || saved.slots == null || saved.slots.Length != 4) return;
                    foreach (var agent in saved.agents)
                        if (agent != null && ValidId(agent.id) && CleanName(agent.name) != null &&
                            ValidSource(agent.source) && agent.keyHash != null && agent.keyHash.Length == 44 && !agents.ContainsKey(agent.id))
                        {
                            agent.persistedName = agent.name;
                            agents.Add(agent.id, agent);
                        }
                    var assigned = new HashSet<string>(StringComparer.Ordinal);
                    for (int i = 0; i < storyRoster.seats.Length; i++)
                        if (saved.slots[i] != null && agents.ContainsKey(saved.slots[i]) && assigned.Add(saved.slots[i]))
                            storyRoster.seats[i] = saved.slots[i];
                    storyRoster.managed = saved.managed;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (SerializationException) { }
            }
        }

        public static bool IsManaged { get { return IsManagedForMode(StoryMode); } }
        public static bool IsAssigned(int slot) { return IsAssignedForMode(StoryMode, slot); }
        public static bool IsOnline(int slot) { return IsOnlineForMode(StoryMode, slot); }
        public static bool IsSandboxManaged { get { return IsManagedForMode(SandboxMode); } }
        public static bool IsSandboxAssigned(int slot) { return IsAssignedForMode(SandboxMode, slot); }

        internal static string ActiveMode { get { lock (gate) return activeMode; } }

        internal static void SetActiveMode(string mode)
        {
            if (mode != MenuMode && RosterFor(mode) == null) throw new ArgumentOutOfRangeException("mode");
            lock (gate)
            {
                if (activeMode == mode) return;
                activeMode = mode;
                activeModeGeneration = ++generation;
                var roster = RosterFor(mode);
                if (roster != null)
                {
                    roster.activation = activeModeGeneration;
                    roster.revision++;
                }
            }
        }

        private static SeatRoster RosterFor(string mode)
        {
            if (mode == StoryMode) return storyRoster;
            if (mode == SandboxMode) return sandboxRoster;
            return null;
        }

        internal static bool IsManagedForMode(string mode)
        {
            lock (gate)
            {
                var roster = RosterFor(mode);
                return roster != null && roster.managed;
            }
        }

        internal static bool IsAssignedForMode(string mode, int slot)
        {
            lock (gate)
            {
                var roster = RosterFor(mode);
                return roster != null && roster.AssignedAgent(slot) != null;
            }
        }

        internal static bool IsOnlineForMode(string mode, int slot)
        {
            lock (gate)
            {
                var roster = RosterFor(mode);
                string id = roster != null ? roster.AssignedAgent(slot) : null;
                return id != null && Online(agents[id]);
            }
        }

        private static bool ValidSlot(int slot) { return slot >= 1 && slot <= 4; }

        internal static bool SeatAuthority(int slot, out string id, out long stamp)
        { return SeatAuthority(StoryMode, slot, out id, out stamp); }

        internal static bool SeatAuthority(string mode, int slot, out string id, out long stamp)
        {
            lock (gate)
            {
                stamp = 0;
                var roster = mode == activeMode ? RosterFor(mode) : null;
                id = roster != null ? roster.AssignedAgent(slot) : null;
                if (id == null) return false;
                var agent = agents[id];
                if (Online(agent)) stamp = AuthorityStamp(agent, roster);
                return true;
            }
        }

        internal static string ChatName(int slot)
        {
            lock (gate)
            {
                var roster = RosterFor(activeMode);
                var id = roster == null ? null : roster.AssignedAgent(slot);
                return id == null ? null : agents[id].name;
            }
        }

        internal static string OnlineAssignedName(int slot, string id, long stamp)
        { return OnlineAssignedName(StoryMode, slot, id, stamp); }

        internal static string OnlineAssignedName(string mode, int slot, string id, long stamp)
        {
            lock (gate)
            {
                var roster = mode == activeMode ? RosterFor(mode) : null;
                if (id == null || stamp == 0 || roster == null || roster.AssignedAgent(slot) != id) return null;
                var agent = agents[id];
                return Online(agent) && AuthorityStamp(agent, roster) == stamp ? agent.name : null;
            }
        }

        private static bool Online(Agent agent)
        {
            if (agent.online && Stopwatch.GetTimestamp() - agent.heartbeat >= 12 * Stopwatch.Frequency)
            {
                agent.online = false;
                Invalidate(agent);
            }
            return agent.online;
        }

        private static void Invalidate(Agent agent)
        {
            agent.generation = ++generation;
            UpdatePresence();
        }

        private static void UpdatePresence()
        {
            storyRoster.revision++;
            sandboxRoster.revision++;
        }

        private static long AuthorityStamp(Agent agent, SeatRoster roster)
        {
            if (roster == null) return Math.Max(agent.generation, activeModeGeneration);
            long assignment;
            roster.assignmentGenerations.TryGetValue(agent.id, out assignment);
            return Math.Max(roster.activation, Math.Max(agent.generation, assignment));
        }

        private static MenuAgentPresence Presence(Agent agent, string mode, SeatRoster roster)
        {
            bool online = Online(agent);
            int? slot = roster != null ? roster.SeatOf(agent.id) : null;
            return new MenuAgentPresence { id = agent.id, name = agent.name, source = agent.source,
                status = online ? "online" : "offline", sessionMode = mode, slot = slot,
                joinGeneration = AuthorityStamp(agent, roster) };
        }

        public static string SnapshotJson() { return SerializeSnapshot(Snapshot(null, storyRoster)); }
        public static string SandboxSnapshotJson() { return SerializeSnapshot(SandboxSnapshot()); }
        internal static MenuAgentSnapshot SandboxSnapshot() { return Snapshot(SandboxMode, sandboxRoster); }

        private static MenuAgentSnapshot Snapshot(string mode, SeatRoster roster)
        {
            lock (gate)
            {
                var people = new List<MenuAgentPresence>();
                foreach (var agent in agents.Values) people.Add(Presence(agent, mode, roster));
                people.Sort((a, b) => StringComparer.Ordinal.Compare(a.id, b.id));
                var rows = new MenuAgentSeat[4];
                for (int i = 0; i < rows.Length; i++)
                    rows[i] = new MenuAgentSeat { slot = i + 1, joined = roster.joined[i], agentId = roster.seats[i] };
                return new MenuAgentSnapshot { live = true, revision = roster.revision, agents = people.ToArray(), slots = rows };
            }
        }

        private static string SerializeSnapshot(MenuAgentSnapshot snapshot)
        {
            using (var output = new MemoryStream())
            {
                new DataContractJsonSerializer(typeof(MenuAgentSnapshot)).WriteObject(output, snapshot);
                return Encoding.UTF8.GetString(output.ToArray());
            }
        }

        public static bool Assign(int slot, string agentId) { return Assign(storyRoster, slot, agentId); }
        public static bool AssignSandbox(int slot, string agentId) { return Assign(sandboxRoster, slot, agentId); }

        private static bool Assign(SeatRoster roster, int slot, string agentId)
        {
            lock (gate)
            {
                if (!ValidSlot(slot) || !roster.joined[slot - 1]) return false;
                int index = slot - 1;
                Agent agent = null;
                string old = roster.seats[index];
                if (agentId != null && (!agents.TryGetValue(agentId, out agent) || !Online(agent) ||
                    old != agentId && Array.IndexOf(roster.seats, agentId) >= 0)) return false;
                if (roster.managed && old == agentId) return true;
                bool previousManaged = roster.managed;
                roster.managed = true;
                roster.seats[index] = agentId;
                if (roster == storyRoster)
                {
                    string persistedName = agent != null ? agent.persistedName : null;
                    if (agent != null && persistedName == null) agent.persistedName = agent.name;
                    if (!Persist())
                    {
                        if (agent != null) agent.persistedName = persistedName;
                        roster.managed = previousManaged;
                        roster.seats[index] = old;
                        return false;
                    }
                }
                roster.InvalidateAssignment(old);
                roster.InvalidateAssignment(agentId);
                roster.revision++;
                return true;
            }
        }

        public static bool Rename(string id, string name) { return Rename(id, name, true); }
        public static bool RenameSandbox(string id, string name) { return Rename(id, name, false); }

        private static bool Rename(string id, string name, bool persist)
        {
            lock (gate)
            {
                Agent agent;
                name = CleanName(name);
                if (id == null || name == null || !agents.TryGetValue(id, out agent)) return false;
                if (persist && agent.persistedName != name)
                {
                    string oldName = agent.persistedName;
                    agent.persistedName = name;
                    if (!Persist()) { agent.persistedName = oldName; return false; }
                }
                if (agent.name == name) return true;
                agent.name = name;
                UpdatePresence();
                return true;
            }
        }

        public static void SetJoined(int slot, bool enabled) { SetJoined(storyRoster, slot, enabled); }
        public static void SetSandboxJoined(int slot, bool enabled) { SetJoined(sandboxRoster, slot, enabled); }

        private static void SetJoined(SeatRoster roster, int slot, bool enabled)
        {
            lock (gate)
            {
                if (!ValidSlot(slot) || roster == storyRoster && soloMenuOnly && slot != 1 ||
                    roster.joined[slot - 1] == enabled) return;
                roster.joined[slot - 1] = enabled;
                roster.InvalidateAssignment(roster.seats[slot - 1]);
                roster.revision++;
            }
        }

        internal static Reply Request(Command req)
        {
            lock (gate)
            {
                if (!ValidId(req.agentId) || !ValidKey(req.agentKey))
                    return new Reply { error = "invalid_menu_agent_identity" };
                var hash = Hash(req.agentKey);
                Agent agent;
                bool created = !agents.TryGetValue(req.agentId, out agent);
                if (created)
                {
                    if (req.op != "menu_agent_register") return new Reply { error = "menu_agent_not_found" };
                    string name = CleanName(req.displayName);
                    if (name == null || !ValidSource(req.agentSource)) return new Reply { error = "invalid_menu_agent_profile" };
                    if (agents.Count >= 128) return new Reply { error = "menu_agent_roster_full" };
                    agent = new Agent { id = req.agentId, name = name, source = req.agentSource, keyHash = hash };
                    agents.Add(agent.id, agent);
                }
                else if (!SameHash(hash, agent.keyHash)) return new Reply { error = "menu_agent_identity_in_use" };

                if (activeMode == StoryMode && req.op == "menu_agent_register" && agent.persistedName == null)
                {
                    agent.persistedName = agent.name;
                    if (!Persist())
                    {
                        agent.persistedName = null;
                        if (created) agents.Remove(agent.id);
                        return new Reply { error = "menu_agent_storage_unavailable" };
                    }
                }

                bool online = Online(agent);
                if (req.op == "menu_agent_unregister")
                {
                    agent.online = false;
                    if (online) Invalidate(agent);
                }
                else
                {
                    agent.online = true;
                    agent.heartbeat = Stopwatch.GetTimestamp();
                    if (!online) Invalidate(agent);
                }
                return new Reply { ok = true, menuAgent = Presence(agent, activeMode, RosterFor(activeMode)) };
            }
        }

        internal static bool Authenticate(int slot, Command req)
        { return AuthenticateForMode(StoryMode, slot, req); }

        internal static bool AuthenticateForMode(string mode, int slot, Command req)
        {
            lock (gate)
            {
                var roster = mode == activeMode ? RosterFor(mode) : null;
                string id = roster != null ? roster.AssignedAgent(slot) : null;
                if (id == null || id != req.agentId || !ValidKey(req.agentKey)) return false;
                var agent = agents[id];
                return Online(agent) && req.agentGeneration == AuthorityStamp(agent, roster) &&
                    SameHash(Hash(req.agentKey), agent.keyHash);
            }
        }

        private static bool ValidKey(string key) { return key != null && key.Length >= 32 && key.Length <= 160; }

        private static bool ValidId(string id)
        {
            if (String.IsNullOrEmpty(id) || id.Length > 96) return false;
            foreach (char ch in id)
                if (!(ch >= 'a' && ch <= 'z' || ch >= 'A' && ch <= 'Z' || ch >= '0' && ch <= '9' ||
                    ch == '-' || ch == '_' || ch == '.')) return false;
            return true;
        }

        private static string CleanName(string name)
        {
            name = (name ?? "").Trim();
            if (name.Length < 1 || name.Length > 64) return null;
            foreach (char ch in name) if (Char.IsControl(ch)) return null;
            return name;
        }

        private static bool ValidSource(string source)
        { return source == "codex" || source == "mcp" || source == "api"; }

        private static string Hash(string key)
        {
            using (var hash = SHA256.Create()) return Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(key)));
        }

        private static bool SameHash(string a, string b)
        {
            if (b == null || a.Length != b.Length) return false;
            int mismatch = 0;
            for (int i = 0; i < a.Length; i++) mismatch |= a[i] ^ b[i];
            return mismatch == 0;
        }

        private static bool Persist()
        {
            if (file == null) return false;
            // Preserve the Story profile if a Sandbox rename only changed the live display name.
            var savedAgents = new List<Agent>();
            foreach (var agent in agents.Values)
                if (agent.persistedName != null) savedAgents.Add(new Agent { id = agent.id, name = agent.persistedName,
                    source = agent.source, keyHash = agent.keyHash });
            string temp = file + ".tmp";
            try
            {
                using (var output = File.Create(temp))
                    new DataContractJsonSerializer(typeof(Saved)).WriteObject(output,
                        new Saved { managed = storyRoster.managed, slots = storyRoster.seats, agents = savedAgents.ToArray() });
                if (File.Exists(file)) File.Replace(temp, file, null);
                else File.Move(temp, file);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (SerializationException) { return false; }
        }
    }
}
