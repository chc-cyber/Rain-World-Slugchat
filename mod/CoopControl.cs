using System;
using System.Diagnostics;
using UnityEngine;

namespace Slugchat
{
    public sealed class AgreementReceipt
    {
        public long revision, messageId, tick, epoch, dangerGeneration;
        public int teammateSlot;
        public string intent;
    }

    public sealed class CaptureObservation
    {
        public CaptureGrip self, partner;
        public CaptureGrip[] teammates;
        public long? helpMessage;
    }

    public sealed class CaptureGrip
    {
        public string victimId, captorId, creature;
        public int slot;
        public float x, y;
    }

    internal sealed partial class Control
    {
        private const int AgreementWindow = 800;
        private const int DialogueWindow = 1800;
        private readonly int fixedActorSlot;
        private bool parallelDialogue;
        private long actionRevision, appliedActionRevision, agreementAppliedTick;
        private long pendingActionRevision, pendingDangerGeneration;
        private AgreementReceipt lastAgreement;
        private string captureCaptor;
        private long? captureHelpMessage;

        private readonly Conversation chat;
        private Command companionInput = new Command();
        private long intentMessage;
        private bool agentDialogue;
        private string experience = "novice", storyHints = "ask", companionGoal = "陪玩家一起生存";
        private long agreementMessage;
        private string agreementText, agreementRoom;
        private float? agreementX, agreementY;
        private long warnedEpisode, warningId;
        private long pendingMessage;
        private string pendingText, pendingRoom;
        internal string Experience { get { lock (gate) return experience; } }
        internal string StoryHints { get { lock (gate) return storyHints; } }
        internal void SelectPreferences(string level, string hints)
        {
            lock (gate) { experience = level; storyHints = hints; }
        }

        internal Control() : this(null, 0) { }

        internal Control(Conversation messages, int actorSlot)
        {
            chat = messages ?? new Conversation();
            fixedActorSlot = actorSlot;
            parallelDialogue = actorSlot != 0;
        }

        internal Conversation SharedMessages { get { return chat; } }
        internal long ChatRevision { get { return chat.LastId; } }
        internal Speech[] ReadChatBubbles() { return chat.ReadBubbles(); }
        internal void EnableParallelDialogue() { lock (gate) parallelDialogue = true; }
        private int AgreementSlot { get { return fixedActorSlot == 0 ? 2 : fixedActorSlot; } }
        internal int? FollowTargetSlot { get { int slot = chat.FollowTarget(AgreementSlot); return slot == 0 ? (int?)null : slot; } }

        private static bool CanAgree(string decision)
        {
            return decision == "wait" || decision == "follow" || decision == "manual";
        }

        private bool ConversationReady(Command req)
        {
            return req.epoch == epoch && latest.status == "ready" && !latest.soloAvailable &&
                Stopwatch.GetTimestamp() - publishedAt <= Stopwatch.Frequency / 2;
        }

        private static bool CapturedVoice(Observation frame)
        {
            return frame != null && (frame.status == "ready" || frame.status == "stunned") &&
                frame.room != null && !frame.soloAvailable && frame.capture != null && frame.capture.self != null;
        }

        private void PublishCapture(Observation frame)
        {
            if (frame.storySession != latest.storySession || frame.slot != latest.slot ||
                frame.status == "dead" || frame.status == "menu" || frame.status == "no_p1" || frame.status == "no_p2")
            { captureCaptor = null; captureHelpMessage = null; }
            if (frame.soloAvailable || frame.status != "ready" && frame.status != "stunned") return;
            string captor = CapturedVoice(frame) ? frame.capture.self.captorId : null;
            if (captor != captureCaptor)
            { captureCaptor = captor; captureHelpMessage = null; }
            if (captor == null) return;
            if (!captureHelpMessage.HasValue && frame.captureAutoVoice &&
                (frame.canHearPartner || frame.peers != null && frame.peers.Length > 0) &&
                actorStatus.Connected(frame.slot, ActorStatus.Now))
            {
                Speech message = chat.Add(frame, frame.slot, 0, "local_reflex",
                    "我被叼住了，快来帮我！", 0, kind: "capture_help");
                captureHelpMessage = message.id;
            }
            frame.capture.helpMessage = captureHelpMessage;
        }

        private bool FreshMessage(Speech message, int window)
        {
            return message != null && message.room == latest.room && latest.tick >= message.tick &&
                latest.tick - message.tick <= window;
        }

        private AgreementReceipt ApplyAgreement(Speech message, string decision)
        {
            bool accepted = chat.TryApplyAgreement(AgreementSlot, decision == "follow" ? message.speaker : 0, () =>
            {
                Clear("agreement_changed");
                intent = decision;
                intentMessage = message.id;
                if (decision == "wait" || decision == "follow")
                    SetAgreement(message);
                else
                {
                    agreementMessage = 0;
                    agreementText = agreementRoom = null;
                    agreementX = agreementY = null;
                }
                long revision = BumpActionRevision();
                lastAgreement = new AgreementReceipt { revision = revision, messageId = message.id,
                    tick = latest.tick, epoch = epoch, intent = decision, dangerGeneration = latest.dangerGeneration,
                    teammateSlot = message.speaker };
            });
            if (!accepted) return null;
            Plan(latest);
            return lastAgreement;
        }

        private Reply AcceptAgreement(Command req)
        {
            if (!ConversationReady(req) || CapturedVoice(latest)) return Error("room_not_ready");
            if (!CanAgree(req.decision)) return Error("invalid_decision");
            if (req.replyTo <= 0) return Error("agreement_message_expired");
            if (lastAgreement != null && lastAgreement.messageId == req.replyTo)
                return lastAgreement.intent == req.decision ?
                    new Reply { ok = true, id = lastAgreement.revision, agreement = lastAgreement } :
                    Error("agreement_already_authorized");
            if (!req.actionRevision.HasValue || req.actionRevision.Value != actionRevision)
                return Error("stale_action_revision");
            if (!req.dangerGeneration.HasValue || req.dangerGeneration.Value != latest.dangerGeneration)
                return Error("stale_danger_generation");
            if (DangerLevels.IsEmergency(latest.danger)) return Error("danger_active");
            Speech heard = chat.Heard(latest.slot, req.replyTo);
            if (!FreshMessage(heard, AgreementWindow) || heard.speaker == 0 || heard.speakerDead) return Error("agreement_message_expired");
            if ((req.decision == "follow" || req.decision == "wait") && !Conversation.CanHear(latest, latest.slot, heard.speaker))
                return Error("agreement_teammate_unavailable");
            Speech newer = chat.LatestHeard(latest.slot, requestOnly: true, speaker: heard.speaker);
            if (newer != null && newer.room == heard.room && newer.id > heard.id)
                return Error("agreement_superseded");
            if (heard.requestedIntent != null && heard.requestedIntent != req.decision)
                return Error("agreement_intent_mismatch");
            AgreementReceipt receipt = ApplyAgreement(heard, req.decision);
            if (receipt == null) return Error("mutual_follow");
            return new Reply { ok = true, id = receipt.revision, agreement = receipt };
        }

        private Reply SelectRoleIntent(long client, Command req)
        {
            if (!menuRoleRouting || !menuRoleClients.ContainsKey(client) || req.slot != latest.slot || req.slot != AgreementSlot)
                return Error("actor_binding_required");
            if (req.mode != latest.sessionMode || req.chatStorySession != latest.storySession ||
                req.mode == "sandbox" && req.expectedSandboxSessionId != latest.sandboxSessionId)
                return Error("role_intent_scope_changed");
            if (!CanAgree(req.decision) || req.decision == "manual" && req.target != 0) return Error("invalid_decision");
            if (!ConversationReady(req) || latest.carried) return Error("room_not_ready");
            if (req.actionRevision != actionRevision) return Error("stale_action_revision");
            if (req.dangerGeneration != latest.dangerGeneration) return Error("stale_danger_generation");
            if (latest.defenseActive || DangerLevels.IsEmergency(latest.danger) || latest.breathSurfacing) return Error("danger_active");
            if (ActionScriptRunning || primitiveExecutor.TrustedPipeTransfer) return Error("input_in_use");
            if (req.decision != "manual" && !Conversation.CanHear(latest, latest.slot, req.target))
                return Error("agreement_teammate_unavailable");
            return CommitRoleIntent(req.decision, req.target);
        }

        private Reply CommitRoleIntent(string decision, int target)
        {
            bool accepted = chat.TryApplyAgreement(AgreementSlot, decision == "follow" ? target : 0, () =>
            {
                Clear("role_intent_changed");
                activeRendezvous = 0;
                rendezvousAppliedTick = null;
                intent = latest.intent = decision;
                intentMessage = latest.intentMessage = agreementMessage = latest.agreementMessage = 0;
                agreementText = latest.agreementText = agreementRoom = latest.agreementRoom = null;
                agreementX = latest.agreementX = agreementY = latest.agreementY = null;
                long revision = ++actionRevision;
                latest.actionRevision = revision;
                lastAgreement = latest.lastAgreement = new AgreementReceipt {
                    revision = revision, tick = latest.tick, epoch = epoch, intent = intent,
                    dangerGeneration = latest.dangerGeneration, teammateSlot = target };
            });
            if (!accepted) return Error("mutual_follow");
            latest.followTargetSlot = FollowTargetSlot;
            PublishRendezvous(latest);
            Plan(latest);
            return new Reply { ok = true, id = lastAgreement.revision, agreement = lastAgreement };
        }

        private Reply ReplySpeech(Command req)
        {
            bool capturedVoice = CapturedVoice(latest);
            if (!ConversationReady(req) && (!capturedVoice || req.epoch != epoch ||
                Stopwatch.GetTimestamp() - publishedAt > Stopwatch.Frequency / 2)) return Error("room_not_ready");
            if (capturedVoice && req.actionRevision.HasValue) return Error("room_not_ready");
            string line = (req.text ?? "").Trim();
            if (line.Length == 0 || line.Length > 160 || Array.Exists(line.ToCharArray(), Char.IsControl))
                return Error("invalid_text");
            Speech existing = chat.FindReply(latest.slot, req.replyTo);
            if (existing != null && (existing.WasHeardBy(existing.target) || existing.epoch == epoch &&
                !Conversation.CanHear(latest, latest.slot, existing.target)))
                return existing.text == line ? new Reply { ok = true, id = existing.id, speech = existing } :
                    Error("already_answered");
            Speech original = chat.Heard(latest.slot, req.replyTo);
            if (original == null || latest.tick < original.tick || latest.tick - original.tick > DialogueWindow ||
                req.actionRevision.HasValue && original.room != latest.room) return Error("dialogue_message_expired");
            if (req.actionRevision.HasValue && (lastAgreement == null || lastAgreement.messageId != req.replyTo ||
                req.actionRevision.Value != actionRevision))
                return Error("stale_action_revision");
            if (req.dangerGeneration.HasValue && req.dangerGeneration.Value != latest.dangerGeneration)
                return Error("stale_danger_generation");
            if (req.actionRevision.HasValue && DangerLevels.IsEmergency(latest.danger)) return Error("danger_active");
            Speech reply = chat.Add(latest, latest.slot, original.speaker, "agent", line, req.replyTo,
                kind: capturedVoice ? "capture_speech" : null);
            if (reply.WasHeardBy(original.speaker) && pendingMessage == req.replyTo)
            {
                pendingMessage = 0;
                pendingText = pendingRoom = null;
            }
            return new Reply { ok = true, id = reply.id, speech = reply };
        }

        private Reply RespondParallel(Command req)
        {
            if (req.decision == "keep") return ReplySpeech(req);
            if (req.decision != "wait" && req.decision != "follow") return Error("invalid_decision");
            Speech original = chat.Heard(latest.slot, req.replyTo);
            if (original == null || !Conversation.CanHear(latest, latest.slot, original.speaker)) return ReplySpeech(req);
            if (lastAgreement != null && lastAgreement.messageId == req.replyTo)
            {
                if (lastAgreement.intent != req.decision) return Error("agreement_intent_mismatch");
                req.actionRevision = lastAgreement.revision;
                return ReplySpeech(req);
            }
            if (req.replyTo != pendingMessage) return Error("message_not_pending");
            req.actionRevision = pendingActionRevision;
            req.dangerGeneration = pendingDangerGeneration;
            Reply accepted = AcceptAgreement(req);
            if (!accepted.ok) return accepted;
            req.actionRevision = accepted.agreement.revision;
            return ReplySpeech(req);
        }

        private void NoteAgreementConsumption(Command input)
        {
            if (lastAgreement == null || appliedActionRevision == actionRevision || DangerLevels.IsEmergency(latest.danger))
                return;
            if (intent == "wait" && (!(latest.grounded || NativeMotionTracker.Support(latest) == "beam") ||
                input.x != 0 || input.y != 0 || input.jump))
                return;
            appliedActionRevision = actionRevision;
            agreementAppliedTick = latest.tick + 1;
        }

        private Reply DispatchDialogueRequest(long client, Command req)
        {
            if (req.op == "role_intent") return SelectRoleIntent(client, req);
            if (req.op == "accept_agreement") return AcceptAgreement(req);
            if (req.op == "rendezvous_propose" || req.op == "rendezvous_accept" || req.op == "rendezvous_cancel")
                return RequestRendezvous(req);
            if (req.op == "reply_message") return ReplySpeech(req);
            if (req.op == "role_speak")
            {
                if (!ConversationReady(req) && !CapturedVoice(latest)) return Error("room_not_ready");
                req.speaker = latest.slot;
                return Say(req, "agent");
            }
            if (req.op == "role_inbox")
            {
                var messages = chat.Read(latest.slot, req.after);
                messages = req.enabled ? Array.FindAll(messages, message => message.WasHeardBy(latest.slot)) : messages;
                return new Reply
                {
                    ok = true, messages = messages, actorSlot = latest.slot,
                    actorEpoch = latest.epoch, actorDanger = latest.dangerGeneration
                };
            }
            if (latest.slot == 1 && fixedActorSlot == 0 &&
                (req.op == "say" || req.op == "respond" || req.op == "agent_dialogue"))
                return Error("solo_has_no_partner");
            if (req.op == "say")
            {
                if (parallelDialogue && req.speaker != latest.slot) return Error("invalid_address");
                return Say(req, "ai");
            }
            if (req.op == "warn_danger")
            {
                if (latest.slot != 2 && fixedActorSlot == 0 || req.epoch != epoch || latest.status != "ready" ||
                    latest.danger == null || req.episode != latest.danger.episode) return Error("danger_ended");
                if (warnedEpisode == req.episode) return new Reply { ok = true, id = warningId };
                var sent = Say(new Command { epoch = epoch, speaker = latest.slot, target = 0, text = req.text, op = "warn_danger" }, "agent");
                if (sent.ok && sent.speech != null && (sent.speech.heardBy != 0 || sent.speech.wakes != 0))
                { warnedEpisode = req.episode; warningId = sent.id; }
                return sent;
            }
            if (req.op == "agent_dialogue" || req.op == "respond")
            {
                if (req.epoch != epoch || latest.status != "ready" ||
                    Stopwatch.GetTimestamp() - publishedAt > Stopwatch.Frequency / 2)
                    return Error("room_not_ready");
                if (req.op == "agent_dialogue")
                {
                    if (agentDialogue && !req.enabled)
                    {
                        pendingMessage = 0;
                        pendingText = pendingRoom = null;
                    }
                    agentDialogue = req.enabled;
                    return new Reply { ok = true };
                }
                return parallelDialogue ? RespondParallel(req) : Respond(req);
            }
            if (req.op == "inbox")
            {
                if (!Conversation.ValidSlot(req.speaker) ||
                    parallelDialogue && client != 0 && req.speaker != latest.slot)
                    return Error("invalid_address");
                return new Reply { ok = true, messages = chat.Read(req.speaker, req.after) };
            }
            if (req.op == "companion_preferences")
            {
                if (req.epoch != epoch || latest.status != "ready") return Error("room_not_ready");
                if (req.experience != null && req.experience != "novice" && req.experience != "veteran")
                    return Error("invalid_experience");
                if (req.storyHints != null && req.storyHints != "ask" && req.storyHints != "silent" && req.storyHints != "gentle")
                    return Error("invalid_story_hints");
                if (req.goal != null && (req.goal.Trim().Length == 0 || req.goal.Length > 160 ||
                    Array.Exists(req.goal.ToCharArray(), Char.IsControl))) return Error("invalid_goal");
                if (req.experience != null) experience = req.experience;
                if (req.storyHints != null) storyHints = req.storyHints;
                if (req.goal != null) companionGoal = req.goal.Trim();
                latest.experience = experience;
                latest.storyHints = storyHints;
                latest.companionGoal = companionGoal;
                return new Reply { ok = true, state = latest };
            }
            return null;
        }

        // Called on the game thread for human speech and under the same lock by the bridge for AI speech.
        internal Reply Say(Command req, string source)
        {
            return SaySpeech(req, source, null, false);
        }

        internal Reply SaySpeech(Command req, string source, Observation humanFrame, bool requireAgreement)
        {
            lock (gate)
            {
                bool capturedVoice = source == "agent" && CapturedVoice(latest);
                if (humanFrame == null && (latest.status != "ready" && !capturedVoice || req.epoch != epoch ||
                    Stopwatch.GetTimestamp() - publishedAt > Stopwatch.Frequency / 2))
                    return Error("room_not_ready");
                if (!Conversation.ValidSlot(req.speaker) || req.target < 0 || req.target > 4 ||
                    req.target == req.speaker) return Error("invalid_address");
                string line = (req.text ?? "").Trim();
                if (line.Length == 0 || line.Length > 160 || Array.Exists(line.ToCharArray(), Char.IsControl))
                    return Error("invalid_text");
                string direct = source == "player" ? Conversation.Intent(line) : null;
                if (req.requestedIntent != null && (capturedVoice || !CanAgree(req.requestedIntent)))
                    return Error("invalid_decision");
                Speech message = chat.Add(humanFrame ?? latest, req.speaker, req.target, source, line, 0,
                    requestedIntent: direct ?? req.requestedIntent, kind: req.op == "warn_danger" ? "danger_warning" : capturedVoice ? "capture_speech" : null);
                if (capturedVoice || message.heardBy == 0)
                    return new Reply { ok = true, id = message.id, speech = message };
                AgreementReceipt authorization = null;
                if (req.speaker == 1 && AgreementSlot == 2 && message.WasHeardBy(2))
                {
                    bool modelAgreement = requireAgreement || actorStatus.IsAssigned(2);
                    pendingMessage = message.id;
                    pendingText = message.text;
                    pendingRoom = message.room;
                    pendingActionRevision = actionRevision;
                    pendingDangerGeneration = latest.dangerGeneration;
                    if (parallelDialogue)
                    {
                        if (direct != null && !modelAgreement) authorization = ApplyAgreement(message, direct);
                        return new Reply { ok = true, id = message.id, speech = message, agreement = authorization };
                    }
                    if (agentDialogue || modelAgreement) return new Reply { ok = true, id = message.id, speech = message };
                }
                string next = req.speaker == 1 && AgreementSlot == 2 && message.WasHeardBy(2) ? Conversation.Intent(line) : null;
                if (next != null) authorization = ApplyAgreement(message, next);
                return new Reply { ok = true, id = message.id, speech = message, agreement = authorization };
            }
        }

        private void Plan(Observation state)
        {
            behavior = state.status == "ready" && state.navigation != null ? state.navigation : intent;
            // Navigation intent is consumed by the one native primitive executor.
            // Breathing is an independent safety controller, never a terrain fallback.
            companionInput = state.navigation == "surface_for_air" ? new Command { x = state.navX, y = state.navY } : Neutral;
        }

        private Reply Respond(Command req)
        {
            if (!agentDialogue) return Error("agent_dialogue_disabled");
            string line = (req.text ?? "").Trim();
            if (line.Length == 0 || line.Length > 160 || Array.Exists(line.ToCharArray(), Char.IsControl))
                return Error("invalid_text");
            if (req.decision != "wait" && req.decision != "follow" && req.decision != "keep")
                return Error("invalid_decision");
            Speech previous = chat.FindReply(2, req.replyTo);
            if (previous != null && previous.epoch == epoch && (previous.heardBy != 0 || !latest.canHearPartner))
                return previous.decision == req.decision && previous.text == line ?
                    new Reply { ok = true, id = previous.id, speech = previous } : Error("already_answered");
            if (req.replyTo <= 0 || req.replyTo != pendingMessage) return Error("message_not_pending");
            if (Conversation.CanHear(latest, 2, 1) && req.decision != "keep")
                ApplyAgreement(new Speech { id = req.replyTo, speaker = 1, text = pendingText, room = pendingRoom }, req.decision);
            var reply = chat.Add(latest, 2, 1, "agent", line, req.replyTo, req.decision);
            if (reply.heardBy != 0)
            {
                pendingMessage = 0;
                pendingText = pendingRoom = null;
            }
            return new Reply { ok = true, id = reply.id, speech = reply };
        }

        private void SetAgreement(Speech message)
        {
            if (message == null) return;
            SetAgreement(message.id, message.text, message.room);
        }

        private void SetAgreement(long message, string text, string room)
        {
            agreementMessage = message;
            agreementText = text;
            agreementRoom = room;
            agreementX = latest.x; agreementY = latest.y;
        }
    }

    public sealed partial class Plugin
    {
        private static bool CanHearPartner(Player actor, Player partner)
        {
            return actor != null && partner != null && actor.room != null && actor.room == partner.room &&
                !actor.dead && !partner.dead && !actor.inShortcut && !partner.inShortcut &&
                !actor.slatedForDeletetion && !partner.slatedForDeletetion;
        }

        private static void ReadRoomAudience(Observation frame, Player actor)
        {
            var slots = new System.Collections.Generic.List<int>();
            if (actor != null && actor.room != null)
                for (int slot = 1; slot <= 4; ++slot)
                {
                    var peer = FindActorSlot(actor.room.game, slot);
                    if (peer != actor && CanHearPartner(actor, peer)) slots.Add(slot);
                }
            frame.audibleSlots = slots.ToArray();
            frame.canHearPartner = slots.Count != 0;
        }

        private static Creature GrippingPredator(Player victim)
        {
            if (victim == null || victim.dead || victim.inShortcut || victim.room == null || victim.grabbedBy == null) return null;
            foreach (var grasp in victim.grabbedBy)
            {
                var captor = grasp == null ? null : grasp.grabber;
                if (captor != null && captor.room == victim.room && !captor.dead && !captor.inShortcut &&
                    !captor.slatedForDeletetion && !(captor is Player) && NativeCapture.Holds(grasp, victim) &&
                    ThreatRelationResolver.IsHostile(captor, victim))
                    return captor;
            }
            return null;
        }

        private static void ReadSelfCapture(Observation frame, Player actor)
        {
            if (frame.status != "ready" && frame.status != "stunned" && frame.status != "scripted") return;
            if (actor == null || actor.dead || actor.inShortcut || actor.room == null) return;
            frame.captureSelfObserved = true;
            Creature ownCaptor = frame.carried ? GrippingPredator(actor) : null;
            if (ownCaptor != null)
                frame.capture = new CaptureObservation { self = ReadGrip(ownCaptor, actor, frame.slot) };
        }

        private void ReadCaptureDialogue(Observation frame, Player actor, Player partner, bool assigned)
        {
            ReadSelfCapture(frame, actor);
            if (frame.status != "ready" && frame.status != "stunned") return;
            if (frame.capture != null && frame.capture.self != null)
                frame.captureAutoVoice = assigned;
            if (actor == null || actor.room == null) return;
            System.Collections.Generic.List<CaptureGrip> captured = null;
            CaptureGrip selected = null;
            for (int slot = 1; slot <= 4; ++slot)
            {
                if (slot == frame.slot) continue;
                var peer = FindActorSlot(actor.room.game, slot);
                if (!CanHearPartner(actor, peer) || peer.bodyChunks.Length != 2 ||
                    !Visible(actor.room, peer.mainBodyChunk.pos) || !Visible(actor.room, peer.bodyChunks[1].pos)) continue;
                var otherCaptor = GrippingPredator(peer);
                if (otherCaptor == null || otherCaptor.firstChunk == null || !Visible(actor.room, otherCaptor.firstChunk.pos)) continue;
                var grip = ReadGrip(otherCaptor, peer, slot);
                if (captured == null) captured = new System.Collections.Generic.List<CaptureGrip>();
                captured.Add(grip);
                if (peer == partner) selected = grip;
            }
            if (captured == null) return;
            if (frame.capture == null) frame.capture = new CaptureObservation();
            frame.capture.teammates = captured.ToArray();
            frame.capture.partner = selected ?? captured[0];
        }

        private static CaptureGrip ReadGrip(Creature captor, Player victim, int slot)
        {
            var position = victim.mainBodyChunk.pos;
            return new CaptureGrip { victimId = ItemId(victim), captorId = ItemId(captor),
                creature = captor.Template.type.value, slot = slot, x = position.x, y = position.y };
        }
    }
}
