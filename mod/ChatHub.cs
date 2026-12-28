using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Slugchat
{
    public sealed partial class Speech
    {
        public int speakerSlot, targetSlot;
        public string speakerName, speakerKind;
        public bool speakerDead, addressedToMe, wake;
        public bool? sameRoom, visible;
        internal int rooms, views, wakes;
        internal long receivedAt;

        internal Speech ForSeat(int slot, long consumed)
        {
            var copy = (Speech)MemberwiseClone();
            int bit = 1 << slot;
            copy.sameRoom = speaker == 0 ? (bool?)null : (rooms & bit) != 0;
            copy.visible = speaker == 0 ? (bool?)null : (views & bit) != 0;
            if (copy.sameRoom != true) copy.room = null;
            copy.wake = id > consumed && (wakes & bit) != 0;
            copy.addressedToMe = target == slot;
            // Only the recipient's own physical hearing may authorize a local agreement.
            copy.heardSlots = WasHeardBy(slot) ? new[] { slot } : new int[0];
            copy.heardBy = WasHeardBy(slot) ? slot : 0;
            return copy;
        }
    }

    // Share the conversation lock and IDs with the existing agreement and rendezvous ledger.
    internal sealed partial class Conversation
    {
        private readonly List<Speech> transcript = new List<Speech>();
        private readonly Observation[] chatFrames = new Observation[5];
        private readonly long[] consumed = new long[5], lastTalk = new long[5];
        private int sessionStart, consecutiveAi;
        private long chatRevision;
        private int saveSlot, seed;
        private string campaign;

        internal void EnterSave(int slot, string name, int saveSeed)
        {
            lock (gate)
            {
                if (campaign != null && (saveSlot != slot || campaign != name || seed != saveSeed))
                    Reset();
                saveSlot = slot;
                campaign = name;
                seed = saveSeed;
            }
        }

        internal void ObserveChat(Observation frame)
        {
            if (ValidSlot(frame.slot)) lock (gate) chatFrames[frame.slot] = frame;
        }

        internal void ClearTranscript()
        {
            lock (gate)
            {
                if (transcript.Count == 0) return;
                transcript.Clear();
                sessionStart = 0;
                chatRevision++;
            }
        }

        private void ClearChat(bool keep)
        {
            if (!keep) ClearTranscript();
            sessionStart = transcript.Count;
            Array.Clear(chatFrames, 0, 5);
            Array.Clear(lastTalk, 0, 5);
            consecutiveAi = 0;
        }

        internal Speech[] Transcript(ref long revision)
        {
            bool reset;
            return Transcript(ref revision, 0, null, out reset);
        }

        // Published lines are immutable and only append or clear under gate.
        // The tail reference detects a clear followed by a refill between draws.
        internal Speech[] Transcript(ref long revision, int offset, Speech tail, out bool reset, bool full = false)
        {
            lock (gate)
            {
                reset = false;
                if (revision == chatRevision) return null;
                revision = chatRevision;
                reset = offset > transcript.Count || offset > 0 && !ReferenceEquals(transcript[offset-1], tail);
                if (full || reset || offset == 0) return transcript.ToArray();
                var delta = new Speech[transcript.Count - offset];
                transcript.CopyTo(offset, delta, 0, delta.Length);
                return delta;
            }
        }

        internal static string DisplayName(int slot)
        {
            if (slot == 0) return "[玩家]";
            return MenuAgentRegistry.ChatName(slot) ?? "P" + slot;
        }

        // Resolve a leading mention once. Ambiguous names never become accidental broadcasts.
        internal static int Mention(string text, out string body)
        {
            body = text.Trim();
            if (!body.StartsWith("@", StringComparison.Ordinal)) return 0;
            int found = -1, length = 0;
            for (int i = 1; i <= 4; i++)
            {
                string token = "@P" + i;
                if (Matches(body, token)) { found = i; length = token.Length; break; }
                token = "@" + DisplayName(i);
                if (!Matches(body, token) || token.Length < length) continue;
                found = token.Length == length ? -1 : i;
                length = token.Length;
            }
            if (found > 0) body = body.Substring(length).TrimStart(' ', '：', ':', ',', '，', '　');
            return found;
        }

        private static bool Matches(string line, string token)
        {
            return line.StartsWith(token, StringComparison.OrdinalIgnoreCase) &&
                (line.Length == token.Length || " ：:,，　".IndexOf(line[token.Length]) >= 0);
        }

        private void Freeze(Speech line, Observation state, bool dead)
        {
            line.storySession = state.storySession;
            line.speakerSlot = line.speaker;
            line.targetSlot = line.target;
            line.speakerName = DisplayName(line.speaker);
            line.speakerKind = line.speaker == 0 ? "human_spectator" : line.source == "player" ? "human_player" : "ai";
            line.speakerDead = dead || line.speaker != 0 && state.status == "dead";
            if (line.speaker == 0) line.room = null;
            if (line.kind == null) line.kind = "chat";
            line.receivedAt = Stopwatch.GetTimestamp();
            bool emergency = line.kind == "capture_help" || line.kind == "danger_warning";
            bool human = line.speakerKind != "ai";
            if (human || emergency) consecutiveAi = 0;
            else { consecutiveAi++; lastTalk[line.speaker] = line.receivedAt; }
            string mode = state.sessionMode ?? MenuAgentRegistry.ActiveMode;
            bool managed = MenuAgentRegistry.IsManagedForMode(mode);
            for (int slot = 1; slot <= 4; slot++)
            {
                int bit = 1 << slot;
                var frame = chatFrames[slot];
                bool same = line.room != null && (slot == line.speaker || frame != null &&
                    frame.storySession == state.storySession && frame.room == line.room);
                if (same)
                {
                    line.rooms |= bit;
                    if (frame != null && frame.peers != null)
                        foreach (var peer in frame.peers)
                            if (peer.slot == line.speaker && peer.visible) line.views |= bit;
                }
                // Deliver the final turn to history without launching another automatic exchange.
                if (slot == line.speaker || !human && !emergency && consecutiveAi >= 6) continue;
                // The legacy bridge has no roster. A possible slot is not a delivery:
                // a phantom wake would consume warn_danger before anyone heard it.
                if (managed ? !MenuAgentRegistry.IsOnlineForMode(mode, slot) :
                    frame == null || frame.storySession != state.storySession || frame.room == null) continue;
                if (line.target == 0 || line.target == slot)
                    line.wakes |= bit;
            }
            transcript.Add(line);
            chatRevision++;
            var feed = ObservationFeed.Active;
            if (feed != null) feed.PublishChat(line);
        }

        internal Speech[] SoloLines(long after, long story)
        {
            lock (gate) return transcript.FindAll(m => m.id > after && m.storySession == story &&
                (m.speaker == 0 || m.speaker == 1)).ToArray();
        }

        internal Speech[] PublicChat(int slot, long story, long after)
        {
            lock (gate)
            {
                var rows = new List<Speech>();
                for (int i = Math.Max(sessionStart, transcript.Count - 64); i < transcript.Count; i++)
                {
                    var line = transcript[i];
                    if (line.storySession == story && line.id > after)
                        rows.Add(line.ForSeat(slot, consumed[slot]));
                }
                return rows.ToArray();
            }
        }

        internal bool Ack(int slot, long id)
        {
            lock (gate)
            {
                if (id < 0 || id > lastId) return false;
                consumed[slot] = Math.Max(consumed[slot], id);
                return true;
            }
        }

        // Negative speaker selects the bound AI. Human input passes 0 (observer) or an actual player seat.
        internal Reply Post(Observation frame, int speaker, string text, long replyTo, bool quick, bool dead)
        {
            lock (gate)
            {
                string body;
                int target = Mention(text ?? "", out body);
                if (body.Length == 0 || text.Length > 160 || Array.Exists(text.ToCharArray(), Char.IsControl))
                    return new Reply { error = "invalid_speech" };
                if (target < 0 || target != 0 && target == speaker) return new Reply { error = "invalid_address" };
                bool ai = speaker < 0;
                if (ai)
                {
                    speaker = frame.slot;
                    if (!ValidSlot(speaker) || speaker == target) return new Reply { error = "invalid_address" };
                    if (replyTo != 0)
                    {
                        var original = transcript.FindLast(m => m.id == replyTo && m.storySession == frame.storySession);
                        if (original == null || sessionStart >= transcript.Count || original.id < transcript[sessionStart].id ||
                            original.speaker == speaker || original.target != 0 && original.target != speaker)
                            return new Reply { error = "spectator_message_stale" };
                        var prior = transcript.FindLast(m => m.speaker == speaker && m.replyTo == replyTo);
                        if (prior != null) return prior.text == text.Trim() ?
                            new Reply { ok = true, id = prior.id, speech = prior.ForSeat(speaker, consumed[speaker]) } :
                            new Reply { error = "spectator_message_already_replied" };
                        if (target == 0) target = original.speaker;
                    }
                    long now = Stopwatch.GetTimestamp();
                    if (lastTalk[speaker] != 0 && now - lastTalk[speaker] < 2 * Stopwatch.Frequency)
                        return new Reply { error = "spectator_chat_cooldown" };
                    if (consecutiveAi >= 6 && transcript.Count > 0)
                    {
                        if (now - transcript[transcript.Count-1].receivedAt < 15 * Stopwatch.Frequency)
                            return new Reply { error = "chat_turn_limit" };
                        consecutiveAi = 0;
                    }
                    if (replyTo != 0 && recent.Exists(m => m.replyTo == replyTo && m.text == text.Trim()))
                        return new Reply { error = "duplicate_group_reply" };
                }
                var line = Add(frame, speaker, target, ai ? "agent" : speaker == 0 ? "spectator" : "player",
                    text.Trim(), replyTo, requestedIntent: !ai && speaker > 0 && !dead ? Intent(body) : null,
                    kind: quick ? "quick_command" : "chat", dead: dead);
                return new Reply { ok = true, id = line.id, speech = ai ? line.ForSeat(speaker, consumed[speaker]) : line };
            }
        }
    }

    internal sealed partial class Control
    {
        private Reply UnifiedChat(Command req)
        {
            if (!Conversation.ValidSlot(latest.slot) || req.chatStorySession != latest.storySession)
                return Error("spectator_story_changed");
            if (latest.soloAvailable && (!SoloSpectatorPresent || req.debugSession != soloSpectatorOwner))
                return Error("solo_chat_unavailable");
            if (req.op == "chat_ack") return chat.Ack(latest.slot, req.after) ?
                new Reply { ok = true } : Error("invalid_chat_cursor");
            if (req.op == "chat_read")
            {
                if (req.after < 0) return Error("invalid_chat_cursor");
                return new Reply { ok = true, actorSlot = latest.slot, actorEpoch = latest.epoch,
                    messages = chat.PublicChat(latest.slot, latest.storySession, req.after) };
            }
            if (latest.status == "transition" || req.epoch != latest.epoch) return Error("room_not_ready");
            return chat.Post(latest, -1, req.text, req.replyTo, false, false);
        }
    }
}
