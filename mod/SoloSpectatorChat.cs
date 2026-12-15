using System;
using System.Diagnostics;

namespace Slugchat
{
    internal sealed partial class Control
    {
        private const int SpectatorInboxLimit = 64;
        private const int SpectatorTextLimit = 160;
        private const int SpectatorProactiveCooldownSeconds = 2;
        private long soloReadFloor;
        private string soloSpectatorOwner;
        private long soloSpectatorPulse, soloSpectatorLastProactiveAt;
        private long? soloSpectatorStory;

        private bool SoloSpectatorPresent
        {
            get { return soloSpectatorOwner != null && Stopwatch.GetTimestamp() - soloSpectatorPulse < 12 * Stopwatch.Frequency; }
        }

        private bool SoloSpectatorActor(Observation state)
        {
            return solo && state.soloAvailable && state.slot == 1 &&
                (state.status == "ready" || state.status == "transition" || state.status == "paused" ||
                 state.status == "stunned" || state.status == "scripted");
        }

        private void PublishSoloSpectatorChat(Observation next)
        {
            next.soloSpectatorChatSupported = SoloSpectatorActor(next) && SoloSpectatorPresent;
            if (!next.soloSpectatorChatSupported || soloSpectatorStory == next.storySession) return;
            soloReadFloor = chat.LastId;
            soloSpectatorStory = next.storySession;
            soloSpectatorLastProactiveAt = 0;
        }

        private void ResetSoloSpectatorChat(bool preserveOwner)
        {
            soloReadFloor = chat.LastId;
            soloSpectatorStory = null;
            soloSpectatorLastProactiveAt = 0;
            if (!preserveOwner)
            {
                soloSpectatorOwner = null;
                soloSpectatorPulse = 0;
                latest.soloSpectatorChatSupported = false;
            }
        }

        private void SetSoloSpectatorBinding(Command request)
        {
            if (!request.enabled)
            {
                ResetSoloSpectatorChat(false);
                return;
            }

            Guid session;
            if (!Guid.TryParseExact(request.debugSession, "N", out session) || session == Guid.Empty) return;
            if (soloSpectatorOwner != request.debugSession)
            {
                if (SoloSpectatorPresent) return;
                ResetSoloSpectatorChat(false);
                soloSpectatorOwner = request.debugSession;
            }
            soloSpectatorPulse = Stopwatch.GetTimestamp();
        }

        internal bool SoloSpectatorChatReady
        {
            get { lock (gate) return SoloSpectatorActor(latest) && SoloSpectatorPresent; }
        }

        internal Reply SendSpectatorMessage(string text)
        {
            lock (gate)
            {
                if (!SoloSpectatorActor(latest) || !SoloSpectatorPresent) return Error("solo_chat_unavailable");
                if (!ValidSoloSpectatorText(text)) return Error("invalid_speech");
                PublishSoloSpectatorChat(latest);
                var speech = AddSoloSpectatorSpeech(text, 0, 1, "spectator", 0);
                return new Reply { ok = true, id = speech.id, speech = speech };
            }
        }

        private Speech[] LegacyTranscript()
        {
            if (!SoloSpectatorActor(latest) || soloSpectatorStory != latest.storySession) return new Speech[0];
            return chat.SoloLines(soloReadFloor, latest.storySession);
        }

        internal Speech[] ReadSpectatorHistory(long after = 0)
        {
            lock (gate)
            {
                var rows = LegacyTranscript();
                int first = Math.Max(0, rows.Length - SpectatorInboxLimit);
                while (first < rows.Length && rows[first].id <= after) first++;
                if (first == 0) return rows;
                var messages = new Speech[rows.Length - first];
                Array.Copy(rows, first, messages, 0, messages.Length);
                return messages;
            }
        }

        internal Speech[] ReadSpectatorTranscript(long previous, out long newest, out long receivedAt)
        {
            lock (gate)
            {
                var rows = LegacyTranscript();
                newest = rows.Length == 0 ? 0 : rows[rows.Length - 1].id;
                receivedAt = rows.Length == 0 ? 0 : rows[rows.Length - 1].receivedAt;
                return newest == previous ? null : rows;
            }
        }

        private static bool ValidSoloSpectatorText(string text)
        {
            if (String.IsNullOrWhiteSpace(text) || text.Length > SpectatorTextLimit) return false;
            foreach (char value in text)
                if (Char.IsControl(value)) return false;
            return true;
        }

        private Speech AddSoloSpectatorSpeech(string text, int speaker, int target, string source, long replyTo)
        {
            return chat.Add(latest, speaker, target, source, text.Trim(), replyTo, kind: "spectator");
        }

        private Reply DispatchSoloSpectatorChat(Command request)
        {
            bool owns = soloSpectatorOwner != null && soloSpectatorOwner == request.debugSession;
            if (owns && (request.op == "debug_presence" || request.op == "actor_presence"))
                soloSpectatorPulse = Stopwatch.GetTimestamp();
            if (owns && request.op == "debug_leave") ResetSoloSpectatorChat(false);
            if (request.op != "solo_chat_read" && request.op != "solo_chat_reply") return null;
            if (!owns || !SoloSpectatorActor(latest)) return Error("solo_chat_unavailable");
            if (request.chatStorySession.HasValue && request.chatStorySession.Value != latest.storySession)
                return Error("spectator_story_changed");
            soloSpectatorPulse = Stopwatch.GetTimestamp();
            PublishSoloSpectatorChat(latest);
            if (request.op == "solo_chat_read")
            {
                if (request.after < 0) return Error("invalid_chat_cursor");
                return new Reply { ok = true, messages = ReadSpectatorHistory(request.after), actorSlot = latest.slot,
                    actorEpoch = latest.epoch, actorDanger = latest.dangerGeneration };
            }

            if (request.chatStorySession.HasValue && latest.status == "transition") return Error("spectator_transition");
            if (request.after == 0 && request.chatStorySession.HasValue) return PostSoloSpectatorSpeech(request.text);

            Speech message = null, reply = null;
            foreach (var item in LegacyTranscript())
            {
                if (item.id == request.after && item.source == "spectator") message = item;
                if (item.source == "agent" && item.replyTo == request.after) reply = item;
            }
            if (message == null || (!request.chatStorySession.HasValue &&
                (request.epoch < message.epoch || request.epoch > latest.epoch)))
                return Error("spectator_message_stale");
            if (!ValidSoloSpectatorText(request.text)) return Error("invalid_speech");
            if (reply == null) reply = AddSoloSpectatorSpeech(request.text, 1, 0, "agent", message.id);
            else if (reply.text != request.text.Trim()) return Error("spectator_message_already_replied");
            return new Reply { ok = true, id = reply.id, speech = reply };
        }

        private Reply PostSoloSpectatorSpeech(string text)
        {
            if (!ValidSoloSpectatorText(text)) return Error("invalid_speech");
            text = text.Trim();
            foreach (Speech item in LegacyTranscript())
                if (item.source == "agent" && item.replyTo == 0 && item.text == text)
                    return new Reply { ok = true, id = item.id, speech = item };
            long now = Stopwatch.GetTimestamp();
            if (soloSpectatorLastProactiveAt != 0 &&
                now - soloSpectatorLastProactiveAt < SpectatorProactiveCooldownSeconds * Stopwatch.Frequency)
                return Error("spectator_chat_cooldown");
            Speech speech = AddSoloSpectatorSpeech(text, 1, 0, "agent", 0);
            soloSpectatorLastProactiveAt = now;
            return new Reply { ok = true, id = speech.id, speech = speech };
        }
    }
}
