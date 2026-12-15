using System;
using System.Collections.Generic;
using System.Diagnostics;
using BepInEx.Configuration;

namespace Slugchat
{
    public sealed class ActorThought
    {
        public long epoch, danger;
        public int slot;
        public double age;
        public bool dialogue;
    }

    internal enum ActorStatusVisual { Hidden, Disconnected, Connecting, Connected, Thinking }

    internal sealed class ActorStatus
    {
        internal const int SlotCount = 4;
        internal const double ThinkingDelay = .25;
        internal const double Transition = .5;
        internal const double GreenHold = 3;
        private const double Lease = 3;

        private sealed class Presence
        {
            internal int slot;
            internal double lastSeen;
            internal bool assigned;
            internal ActorThought[] thoughts;
        }

        private readonly Dictionary<long, Presence> clients = new Dictionary<long, Presence>();
        private readonly double[] connectedAt = new double[SlotCount + 1];
        private readonly bool[] assignedSlots = new bool[SlotCount + 1];
        internal static double Now { get { return Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency; } }

        internal void Pulse(long client, int slot, ActorThought[] thoughts, bool assigned, double now)
        {
            if (!ValidSlot(slot)) return;
            if (assigned) assignedSlots[slot] = true;
            if ((!assignedSlots[slot] || assigned) && !Connected(slot, now, assignedSlots[slot]))
                connectedAt[slot] = now;
            if (thoughts != null)
                foreach (ActorThought thought in thoughts)
                    if (thought != null) thought.age = now - Math.Max(0, thought.age);
            clients[client] = new Presence { slot = slot, lastSeen = now, assigned = assigned, thoughts = thoughts };
        }

        internal void Disconnect(long client) { clients.Remove(client); }

        internal void Clear()
        {
            clients.Clear();
            Array.Clear(assignedSlots, 0, assignedSlots.Length);
        }

        internal static bool ValidSlot(int slot) { return slot >= 1 && slot <= SlotCount; }

        internal bool IsAssigned(int slot) { return ValidSlot(slot) && assignedSlots[slot]; }

        internal bool Connected(int slot, double now) { return Connected(slot, now, IsAssigned(slot)); }

        private bool Connected(int slot, double now, bool assignedOnly)
        {
            foreach (Presence p in clients.Values)
                if (p.slot == slot && now - p.lastSeen < Lease && (!assignedOnly || p.assigned)) return true;
            return false;
        }

        internal ActorStatusVisual Read(int slot, Observation state, double now, out double phase, out double thinking)
        {
            phase = 0;
            thinking = -1;
            bool assigned = IsAssigned(slot);
            if (!Connected(slot, now, assigned)) return ActorStatusVisual.Disconnected;
            foreach (Presence p in clients.Values)
            {
                if (p.slot != slot || now - p.lastSeen >= Lease || p.thoughts == null || assigned && !p.assigned) continue;
                foreach (ActorThought thought in p.thoughts)
                {
                    if (thought == null || thought.slot != slot || thought.epoch != state.epoch ||
                        !thought.dialogue && thought.danger != state.dangerGeneration) continue;
                    double age = now - thought.age;
                    if (age >= ThinkingDelay) thinking = Math.Max(thinking, age - ThinkingDelay);
                }
            }
            double connectedFor = now - connectedAt[slot];
            if (connectedFor < Transition) { phase = connectedFor; return ActorStatusVisual.Connecting; }
            if (connectedFor < Transition + GreenHold) { phase = connectedFor - Transition; return ActorStatusVisual.Connected; }
            if (thinking >= 0) { phase = thinking; return ActorStatusVisual.Thinking; }
            return ActorStatusVisual.Hidden;
        }
    }

    internal sealed partial class Control
    {
        private readonly ActorStatus actorStatus = new ActorStatus();
        private string executorState;
        private long executorStory, executorEpoch, executorPresenceTick;
        private int executorSlot;
        private double executorSeenAt;
        private ExecutorIntentDisplay executorIntent;

        internal bool IsExecutorWaiting(Observation frame)
        {
            lock (gate) return executorState == "waiting" && frame.slot == executorSlot &&
                frame.storySession == executorStory && frame.epoch == executorEpoch &&
                frame.tick >= executorPresenceTick && ActorStatus.Now - executorSeenAt < 3 &&
                actorStatus.Connected(frame.slot, ActorStatus.Now);
        }

        private bool IsActorRoute(int slot)
        {
            return latest.slot == slot && latest.status != null &&
                (latest.status == "ready" || latest.status == "transition" || latest.status == "paused" ||
                 latest.status == "stunned" || latest.status == "scripted" || latest.status == "dead" ||
                 latest.coopSettlement != null || latest.soloMenuContinuation);
        }

        internal bool HasActorPresence(int slot)
        {
            lock (gate)
            {
                RefreshMenuAuthority();
                return actorStatus.Connected(slot, ActorStatus.Now);
            }
        }

        internal bool HasActorAssignment(int slot)
        {
            lock (gate) return actorStatus.IsAssigned(slot);
        }

        private Reply ActorPresence(long client, Command request)
        {
            int slot = latest.slot;
            if (!ActorStatus.ValidSlot(slot) || !IsActorRoute(slot))
            {
                actorStatus.Disconnect(client);
                return Error("actor_route_unavailable");
            }
            if (request.actorAssigned && request.target != slot)
                return Error("invalid_address");
            actorStatus.Pulse(client, slot, request.actorPending, request.actorAssigned, ActorStatus.Now);
            if (request.target == slot && request.actorExecutorStorySession == latest.storySession &&
                request.actorExecutorEpoch == latest.epoch && request.actorExecutorTick.HasValue &&
                request.actorExecutorTick <= latest.tick && latest.tick - request.actorExecutorTick <= 120 &&
                (request.actorExecutorState == "waiting" || request.actorExecutorState == "active" ||
                 request.actorExecutorState == "paused"))
            {
                executorState = request.actorExecutorState;
                executorSlot = slot; executorStory = latest.storySession; executorEpoch = latest.epoch;
                executorPresenceTick = request.actorExecutorTick.Value; executorSeenAt = ActorStatus.Now;
                executorIntent = ExecutorIntentDisplay.Clean(request.actorExecutorIntent);
            }
            return new Reply { ok = true, id = slot };
        }

        internal ActorStatusVisual ReadActorStatus(int slot, out double phase, out double thinking)
        {
            lock (gate)
            {
                RefreshMenuAuthority();
                if (IsActorRoute(slot)) return actorStatus.Read(slot, latest, ActorStatus.Now, out phase, out thinking);
                phase = 0;
                thinking = -1;
                return ActorStatusVisual.Disconnected;
            }
        }
    }

    public sealed partial class Plugin
    {
        private ConfigEntry<bool> statusP1AI, statusP2AI;
        private bool statusP1Override, statusP2Override;
        private RainWorldGame statusGame;

        private void EnableActorStatus(string[] args)
        {
            statusP1AI = Config.Bind("Actor HUD", "P1 AI", false, "Show the model status above a P1 assigned to AI.");
            statusP2AI = Config.Bind("Actor HUD", "P2 AI", false, "Show the model status above a P2 assigned to AI.");
            statusP1Override = Array.IndexOf(args, "-slugchat-status-p1") >= 0;
            statusP2Override = Array.IndexOf(args, "-slugchat-status-p2") >= 0;
        }

        private ActorStatusVisual ReadActorStatus(int slot, out double phaseSeconds)
        {
            double thinking;
            return ReadActorStatus(slot, out phaseSeconds, out thinking);
        }

        private bool ReadActorThinking(int slot, out double phaseSeconds)
        {
            double phase;
            ReadActorStatus(slot, out phase, out phaseSeconds);
            return phaseSeconds >= 0;
        }

        private bool IsActorAssigned(int slot, Control route)
        {
            if (!ActorStatus.ValidSlot(slot)) return false;
            string mode = MenuAgentRegistry.ActiveMode;
            if (MenuAgentRegistry.IsManagedForMode(mode)) return MenuAgentRegistry.IsAssignedForMode(mode, slot);
            bool manuallyAssigned = slot == 1 && (statusP1Override || statusP1AI != null && statusP1AI.Value) ||
                slot == 2 && (statusP2Override || statusP2AI != null && statusP2AI.Value);
            return manuallyAssigned || route != null && route.HasActorAssignment(slot);
        }

        private ActorStatusVisual ReadActorStatus(int slot, out double phase, out double thinking)
        {
            phase = 0;
            thinking = -1;
            if (!ActorStatus.ValidSlot(slot) || statusP1AI == null || statusP2AI == null)
                return ActorStatusVisual.Hidden;
            bool paired = statusGame != null && statusGame.Players != null && statusGame.Players.Count > 1;
            Control route = RoleControl(slot);
            bool boundSolo = slot == 1 && statusGame != null && !paired && route != null && route.Solo;
            if (!boundSolo && !IsActorAssigned(slot, route)) return ActorStatusVisual.Hidden;
            string mode = MenuAgentRegistry.ActiveMode;
            if (route == null || MenuAgentRegistry.IsManagedForMode(mode) && !MenuAgentRegistry.IsOnlineForMode(mode, slot))
                return ActorStatusVisual.Disconnected;
            return route.ReadActorStatus(slot, out phase, out thinking);
        }
    }
}
