using System;
using System.Collections.Generic;

namespace Slugchat
{
    public sealed partial class Speech
    {
        public long id, replyTo, tick, epoch;
        public long? storySession;
        public int speaker, target, heardBy;
        public int[] heardSlots;
        public string source, room, text, decision, requestedIntent, kind;
        internal int epochSlot;

        internal bool WasHeardBy(int slot)
        { return slot > 0 && (heardSlots == null ? heardBy == slot : Array.IndexOf(heardSlots, slot) >= 0); }
    }

    internal sealed partial class Conversation
    {
        private readonly object gate = new object();
        private readonly List<Speech> recent = new List<Speech>(64);
        private long lastId;
        private readonly int[] followTargets = new int[5];

        internal long LastId { get { lock (gate) return lastId; } }

        internal static bool ValidSlot(int slot) { return slot >= 1 && slot <= 4; }

        internal static bool CanHear(Observation state, int speaker, int listener)
        {
            if (state == null || !ValidSlot(speaker) || !ValidSlot(listener) || speaker == listener) return false;
            return state.audibleSlots == null ? state.canHearPartner && speaker <= 2 && listener == 3 - speaker :
                Array.IndexOf(state.audibleSlots, listener) >= 0;
        }
        internal void Cursors(int slot, out long last, out long heard)
        {
            lock (gate)
            {
                Speech visible = recent.FindLast(message => message.speaker == slot || message.WasHeardBy(slot));
                last = visible == null ? 0 : visible.id;
                Speech incoming = recent.FindLast(message => message.WasHeardBy(slot));
                heard = incoming == null ? 0 : incoming.id;
            }
        }

        internal void Reset(bool keepTranscript = false)
        {
            lock (gate)
            {
                recent.Clear();
                ClearChat(keepTranscript);
                ResetRendezvous();
            }
        }

        internal bool TryApplyAgreement(int slot, int target, Action apply)
        {
            lock (gate)
            {
                if (!ValidSlot(slot) || target != 0 && !ValidSlot(target)) return false;
                for (int leader = target; leader != 0; leader = followTargets[leader])
                    if (leader == slot) return false;
                CancelRendezvousFor(slot, "agreement_changed");
                apply();
                followTargets[slot] = target;
                return true;
            }
        }

        internal void ReleaseFollow(int slot)
        {
            lock (gate)
                if (ValidSlot(slot)) followTargets[slot] = 0;
        }

        internal int FollowTarget(int slot)
        { lock (gate) return ValidSlot(slot) ? followTargets[slot] : 0; }

        internal Speech Add(Observation state, int speaker, int target, string source, string text, long replyTo,
            string decision = null, string requestedIntent = null, string kind = null, bool dead = false)
        {
            lock (gate)
            {
                var audience = new List<int>();
                for (int slot = 1; slot <= 4; ++slot)
                    if ((kind == "spectator" && speaker == 0 && slot == target) ||
                        ((target == 0 || target == slot) && CanHear(state, speaker, slot))) audience.Add(slot);
                var line = new Speech { id = ++lastId, tick = state.tick, epoch = state.epoch,
                    room = state.room, speaker = speaker, target = target, source = source,
                    epochSlot = state.slot,
                    heardSlots = audience.ToArray(), heardBy = audience.Count == 0 ? 0 : audience[0],
                    text = text, replyTo = replyTo,
                    decision = decision, requestedIntent = requestedIntent, kind = kind };
                Freeze(line, state, dead);
                // The legacy local inbox never included spectator-only traffic.
                if (kind == "spectator") return line;
                if (recent.Count == 64) recent.RemoveAt(0);
                recent.Add(line);
                return line;
            }
        }

        internal Speech[] Read(int slot, long after)
        {
            lock (gate) return recent.FindAll(m => m.id > after && (m.speaker == slot || m.WasHeardBy(slot))).ToArray();
        }

        internal Speech[] ReadBubbles()
        {
            lock (gate) return recent.ToArray();
        }

        internal Speech Heard(int slot, long id)
        {
            lock (gate) return recent.Find(m => m.id == id && m.WasHeardBy(slot));
        }

        internal Speech LatestHeard(int slot, bool requestOnly = false, int speaker = 0)
        {
            lock (gate) return recent.FindLast(m => m.WasHeardBy(slot) && (speaker == 0 || m.speaker == speaker) &&
                (!requestOnly || m.requestedIntent != null));
        }

        internal Speech FindReply(int slot, long id)
        {
            lock (gate) return recent.FindLast(m => m.speaker == slot && m.replyTo == id);
        }

        internal static string Intent(string text)
        {
            switch (text.TrimEnd('。', '！', '!', '.', ' ').ToLowerInvariant())
            {
                case "在这里等我": case "等我": case "等一下": case "等等": case "wait": return "wait";
                case "走吧": case "跟我来": case "回来": case "跟上": case "follow me": return "follow";
                case "自由活动": case "manual": return "manual";
                default: return null;
            }
        }
    }
}
