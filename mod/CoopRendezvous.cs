using System;
using System.Collections.Generic;
using System.Diagnostics;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    public sealed class RendezvousReceipt
    {
        public long id, storySession;
        public int tileX, tileY, proposerSlot, partnerSlot, ownTileX, ownTileY;
        public string room, status, ownStatus, reason;
        public long? ownAppliedTick;
    }

    internal sealed partial class Conversation
    {
        private sealed class Meeting
        {
            internal long id, deadline, story;
            internal int proposer, recipient, x, y, left;
            internal string room, status = "proposed", reason;
            internal readonly long[] epochs = new long[5];
            internal readonly string[] phases = new string[5];
            internal readonly string[] reasons = new string[5];
            internal readonly long?[] applied = new long?[5];
            internal long revision, danger;
            internal bool Pending { get { return status == "proposed" || status == "active"; } }

            internal int SlotX(int slot) { return x + (slot == left ? -2 : 2); }
            internal bool Scene(Observation state)
            { return state != null && state.room == room && state.storySession == story; }

            internal RendezvousReceipt Read(int slot)
            {
                string phase = phases[slot];
                if (status == "cancelled") phase = "cancelled";
                if (phase == null) phase = status == "proposed" ? (slot == proposer ? "proposed" : "pending") : "travelling";
                if (status == "active" && phase == "arrived") phase = "waiting";
                return new RendezvousReceipt { id = id, storySession = story, room = room, tileX = x, tileY = y,
                    proposerSlot = proposer, partnerSlot = slot == proposer ? recipient : proposer,
                    ownTileX = SlotX(slot), ownTileY = y, status = status,
                    ownStatus = phase, reason = reason ?? reasons[slot], ownAppliedTick = applied[slot] };
            }
        }

        private readonly Meeting[] meetings = new Meeting[5];
        private readonly Observation[] meetingFrames = new Observation[5];
        private readonly long[] meetingFrameTimes = new long[5];
        // Null is a legacy route. Managed seats publish zero until bound and pulsing.
        private readonly long?[] meetingAuthorities = new long?[5];

        private void ResetRendezvous()
        {
            Array.Clear(meetings, 0, meetings.Length);
            Array.Clear(meetingFrames, 0, meetingFrames.Length);
            Array.Clear(meetingFrameTimes, 0, meetingFrameTimes.Length);
            Array.Clear(meetingAuthorities, 0, meetingAuthorities.Length);
        }

        private static bool ReadyForMeeting(Observation state)
        {
            return state != null && state.status == "ready" && state.room != null && !state.carried &&
                !state.breathSurfacing && state.submersion <= .12f && !DangerLevels.IsEmergency(state.danger) &&
                (state.habitat == null || !state.habitat.doorClosing &&
                    (state.habitat.campaign == null || state.habitat.rainTicks >= 1200));
        }

        private bool FreshMeetingFrame(int slot)
        { return Stopwatch.GetTimestamp() - meetingFrameTimes[slot] <= Stopwatch.Frequency / 2; }

        private bool CanSignMeeting(Observation state, int partner)
        {
            if (!CanHear(state, state.slot, partner)) return false;
            long? stamp = meetingAuthorities[partner];
            if (!stamp.HasValue) return true;
            string agent;
            long current;
            return stamp.Value != 0 && MenuAgentRegistry.SeatAuthority(state.sessionMode, partner, out agent, out current)
                && current == stamp.Value;
        }

        internal Reply ProposeRendezvous(Observation state, int x, int y, int partner = 0)
        {
            lock (gate)
            {
                if (!ReadyForMeeting(state) || !ValidSlot(state.slot))
                    return new Reply { error = "rendezvous_partner_unavailable" };
                if (partner == 0)
                    for (int slot = 1; slot <= 4; ++slot)
                    {
                        if (!CanSignMeeting(state, slot)) continue;
                        if (partner != 0) return new Reply { error = "rendezvous_partner_required" };
                        partner = slot;
                    }
                if (!CanSignMeeting(state, partner))
                    return new Reply { error = "rendezvous_partner_unavailable" };
                var other = meetingFrames[partner];
                if (!FreshMeetingFrame(partner) || !ReadyForMeeting(other) ||
                    other.room != state.room || other.storySession != state.storySession || !CanHear(other, partner, state.slot))
                    return new Reply { error = "rendezvous_partner_unavailable" };
                if (!RendezvousPlatform(state, x, y) || !RendezvousPlatform(other, x, y))
                    return new Reply { error = "rendezvous_platform_unconfirmed" };
                var current = meetings[state.slot];
                if (current != null && current.Pending || meetings[partner] != null && meetings[partner].Pending)
                {
                    if (current != null && current.status == "proposed" && current.proposer == state.slot &&
                        current.recipient == partner && current.Scene(state) && current.x == x && current.y == y)
                        return new Reply { ok = true, id = current.id, rendezvous = current.Read(state.slot) };
                    return new Reply { error = "rendezvous_in_progress" };
                }
                var line = Add(state, state.slot, partner, "agent",
                    String.Format("我们各自走，到这个平台会合（{0},{1}）？", x, y), 0, requestedIntent: "rendezvous");
                var meeting = new Meeting { id = line.id, proposer = state.slot, recipient = partner, x = x, y = y, room = state.room,
                    story = state.storySession, deadline = state.tick + 800, revision = state.actionRevision,
                    danger = state.dangerGeneration, left = state.x <= other.x ? state.slot : partner };
                meeting.epochs[state.slot] = state.epoch;
                meeting.epochs[partner] = other.epoch;
                meetings[state.slot] = meetings[partner] = meeting;
                return new Reply { ok = true, id = meeting.id, speech = line, rendezvous = meeting.Read(state.slot) };
            }
        }

        internal Reply AcceptRendezvous(Observation state, long id)
        {
            lock (gate)
            {
                var meeting = ValidSlot(state.slot) ? meetings[state.slot] : null;
                if (meeting == null || meeting.id != id || meeting.proposer == state.slot || !meeting.Scene(state) ||
                    meeting.epochs[state.slot] != state.epoch)
                    return new Reply { error = "rendezvous_proposal_stale" };
                if (meeting.status == "active" || meeting.status == "arrived")
                    return new Reply { ok = true, id = id, rendezvous = meeting.Read(state.slot) };
                if (meeting.status != "proposed" || state.tick > meeting.deadline || Heard(state.slot, id) == null)
                    return new Reply { error = "rendezvous_proposal_stale" };
                var proposer = meetingFrames[meeting.proposer];
                if (!FreshMeetingFrame(meeting.proposer) || !ReadyForMeeting(proposer) || !meeting.Scene(proposer) ||
                    proposer.epoch != meeting.epochs[meeting.proposer] || proposer.actionRevision != meeting.revision ||
                    proposer.dangerGeneration != meeting.danger || !ReadyForMeeting(state) ||
                    !CanSignMeeting(state, meeting.proposer))
                    return new Reply { error = "rendezvous_proposer_unavailable" };
                if (!RendezvousPlatform(state, meeting.x, meeting.y) || !RendezvousPlatform(proposer, meeting.x, meeting.y))
                    return new Reply { error = "rendezvous_platform_unconfirmed" };
                meeting.status = "active";
                meeting.deadline = state.tick + 1800;
                return new Reply { ok = true, id = id, rendezvous = meeting.Read(state.slot) };
            }
        }

        private static bool RendezvousPlatform(Observation state, int x, int y)
        {
            if (state.viewRoom != state.room || state.habitat == null) return false;
            var h = state.habitat;
            var terrain = h.supportTerrain;
            if (terrain != null && terrain.rows != null)
                return PlatformIn(terrain.rows, x - terrain.minX, terrain.maxY - y);
            return PlatformIn(h.tiles, x - h.tileX + 12, 7 - (y - h.tileY));
        }

        private static bool PlatformIn(string[] tiles, int col, int row)
        {
            if (tiles == null || col < 3 || row < 1 || row + 1 >= tiles.Length) return false;
            string above = tiles[row - 1], at = tiles[row], below = tiles[row + 1];
            if (above == null || at == null || below == null ||
                Math.Min(above.Length, Math.Min(at.Length, below.Length)) <= col + 3) return false;
            for (int tile = col - 3; tile <= col + 3; tile++)
                if (at[tile] != '.' || above[tile] != '.' || "#=".IndexOf(below[tile]) < 0) return false;
            return true;
        }

        internal void CancelRendezvousFor(int slot, string reason, bool forgetFrame = false)
        {
            lock (gate)
            {
                if (!ValidSlot(slot)) return;
                if (forgetFrame)
                {
                    meetingFrames[slot] = null;
                    meetingFrameTimes[slot] = 0;
                    meetingAuthorities[slot] = 0;
                }
                var meeting = meetings[slot];
                if (meeting == null || !meeting.Pending) return;
                meeting.status = "cancelled";
                meeting.reason = reason;
            }
        }

        internal Reply CancelRendezvous(Observation state, long id)
        {
            lock (gate)
            {
                var meeting = ValidSlot(state.slot) ? meetings[state.slot] : null;
                if (meeting == null || meeting.id != id || state.storySession != meeting.story)
                    return new Reply { error = "rendezvous_proposal_stale" };
                CancelRendezvousFor(state.slot, "cancelled_by_role");
                return new Reply { ok = true, id = id, rendezvous = meeting.Read(state.slot) };
            }
        }

        internal long ActiveRendezvous(int slot)
        {
            lock (gate)
            {
                var meeting = ValidSlot(slot) ? meetings[slot] : null;
                return meeting != null && meeting.status == "active" ? meeting.id : 0;
            }
        }

        internal RendezvousReceipt RendezvousPlan(Observation state, long epoch)
        {
            lock (gate)
            {
                var meeting = ValidSlot(state.slot) ? meetings[state.slot] : null;
                if (meeting == null || meeting.status != "active" || !meeting.Scene(state) ||
                    meeting.epochs[state.slot] != epoch) return null;
                return meeting.Read(state.slot);
            }
        }

        internal void SyncRendezvousFrame(Observation state, bool connected)
        {
            lock (gate)
            {
                var meeting = ValidSlot(state.slot) ? meetings[state.slot] : null;
                if (meeting == null || !meeting.Pending) return;
                if (!meeting.Scene(state) || meeting.epochs[state.slot] != state.epoch || state.status != "ready")
                    CancelRendezvousFor(state.slot, "rendezvous_scene_changed");
                else if (state.tick > meeting.deadline) CancelRendezvousFor(state.slot, "rendezvous_timeout");
                else if (!connected) CancelRendezvousFor(state.slot, "rendezvous_role_disconnected");
            }
        }

        internal RendezvousReceipt PublishRendezvous(Observation state, long? appliedTick, long? authority)
        {
            lock (gate)
            {
                int slot = state.slot;
                if (!ValidSlot(slot)) return null;
                meetingFrames[slot] = state;
                meetingFrameTimes[slot] = Stopwatch.GetTimestamp();
                meetingAuthorities[slot] = authority;
                if (authority.HasValue)
                {
                    state.rendezvousSupported = false;
                    if (state.peers != null)
                        foreach (var peer in state.peers)
                        {
                            if (peer == null) continue;
                            bool eligible = authority.Value != 0 && peer.audible &&
                                ValidSlot(peer.slot) && meetingAuthorities[peer.slot].HasValue &&
                                FreshMeetingFrame(peer.slot) && CanSignMeeting(state, peer.slot);
                            peer.rendezvousEligible = eligible;
                            state.rendezvousSupported |= eligible;
                        }
                }
                var meeting = meetings[slot];
                if (meeting == null || meeting.story != state.storySession) return null;
                if (meeting.status == "active")
                {
                    if (appliedTick.HasValue) meeting.applied[slot] = appliedTick;
                    if (!ReadyForMeeting(state))
                    {
                        meeting.phases[slot] = "blocked";
                        meeting.reasons[slot] = "rendezvous_unsafe";
                    }
                    else if (state.rendezvousPlan == meeting.id)
                    {
                        meeting.phases[slot] = state.rendezvousPhase;
                        meeting.reasons[slot] = state.rendezvousReason;
                    }
                    if (meeting.phases[meeting.proposer] == "arrived" && meeting.phases[meeting.recipient] == "arrived")
                        meeting.status = "arrived";
                }
                return meeting.Read(slot);
            }
        }
    }

    internal sealed partial class Control
    {
        private long activeRendezvous;
        private long? rendezvousAppliedTick;

        private Reply RequestRendezvous(Command req)
        {
            if (!latest.parallelDialogue || req.epoch != epoch) return Error("rendezvous_unavailable");
            if (req.op == "rendezvous_cancel") return chat.CancelRendezvous(latest, req.replyTo);
            if (!latest.rendezvousSupported) return Error("rendezvous_unavailable");
            if (!ConversationReady(req) || !actorStatus.Connected(latest.slot, ActorStatus.Now) ||
                req.tick > latest.tick || req.tick < latest.tick - 40) return Error("stale_observation");
            if (req.actionRevision != actionRevision) return Error("stale_action_revision");
            if (req.dangerGeneration != latest.dangerGeneration || DangerLevels.IsEmergency(latest.danger))
                return Error("stale_danger_generation");
#if SLUGCHAT_QA
            if (huntOrder != null) return Error("hunt_active");
#endif
            if (req.op == "rendezvous_accept") return chat.AcceptRendezvous(latest, req.replyTo);
            if (!req.rendezvousX.HasValue || !req.rendezvousY.HasValue ||
                req.rendezvousX.Value < 0 || req.rendezvousX.Value > 999 || req.rendezvousY.Value < 0 || req.rendezvousY.Value > 999)
                return Error("invalid_rendezvous_tile");
            return chat.ProposeRendezvous(latest, req.rendezvousX.Value, req.rendezvousY.Value, req.target);
        }

        private void SyncRendezvous(Observation state)
        {
            state.rendezvousSupported = state.parallelDialogue && Conversation.ValidSlot(state.slot);
            if (!state.rendezvousSupported) return;
            chat.SyncRendezvousFrame(state, actorStatus.Connected(state.slot, ActorStatus.Now));
            long id = chat.ActiveRendezvous(state.slot);
            if (id == activeRendezvous) return;
            activeRendezvous = id;
            rendezvousAppliedTick = null;
            if (id == 0 && intent != "rendezvous") return;
            Clear("agreement_changed");
            chat.ReleaseFollow(AgreementSlot);
            intent = id == 0 ? "manual" : "rendezvous";
            intentMessage = agreementMessage = id;
            agreementText = agreementRoom = null;
            agreementX = agreementY = null;
            lastAgreement = null;
            BumpActionRevision();
        }

        private void PublishRendezvous(Observation state)
        {
            if (!state.parallelDialogue || !Conversation.ValidSlot(state.slot)) return;
            long? authority = menuRoleRouting
                ? (menuRoleClients.Count != 0 && actorStatus.Connected(state.slot, ActorStatus.Now) ? menuSeatStamp : 0)
                : (long?)null;
            state.rendezvous = chat.PublishRendezvous(state, rendezvousAppliedTick, authority);
            if (intent == "rendezvous" && state.rendezvous != null)
                state.behavior = state.rendezvous.ownStatus == "waiting" ? "rendezvous_waiting" :
                    state.rendezvous.ownStatus == "blocked" ? "rendezvous_blocked" : "rendezvous_travel";
        }

        internal RendezvousReceipt RendezvousForPlanning(Observation state)
        { lock (gate) return state.slot == AgreementSlot ? chat.RendezvousPlan(state, epoch) : null; }

        private void NoteRendezvousConsumption(Observation state, Command input)
        {
            if (!rendezvousAppliedTick.HasValue && (input.x != 0 || input.y != 0 || input.jump))
                rendezvousAppliedTick = state.tick + 1;
        }
    }

    public sealed partial class Plugin
    {
        private sealed class MeetingRoute
        {
            internal long id, lastProgress, stableSince = -1;
            internal Vector2 lastPosition;
        }

        private readonly MeetingRoute[] meetingRoutes = { null, new MeetingRoute(), new MeetingRoute(),
            new MeetingRoute(), new MeetingRoute() };

        private bool PlanRendezvous(Observation state, Player actor, Player partner, Room current,
            HashSet<IntVector2> seen, Control input)
        {
            var meeting = input.RendezvousForPlanning(state);
            if (meeting == null) return false;
            partner = FindActorSlot(current.game, meeting.partnerSlot);
            state.rendezvousPlan = meeting.id;
            state.rendezvousPhase = "blocked";
            state.rendezvousReason = "rendezvous_no_supported_route";
            var goal = new IntVector2(meeting.ownTileX, meeting.ownTileY);
            var head = actor.mainBodyChunk.pos;
            var foot = actor.bodyChunks[1].pos;
            var target = current.MiddleOfTile(goal);
            var plan = meetingRoutes[state.slot];
            if (plan.id != meeting.id)
            {
                plan = new MeetingRoute { id = meeting.id, lastProgress = state.tick, lastPosition = foot };
                meetingRoutes[state.slot] = plan;
            }
            if (state.breathSurfacing || state.submersion > .12f || state.carried || DangerLevels.IsEmergency(state.danger))
            {
                plan.stableSince = -1;
                state.rendezvousReason = "rendezvous_unsafe";
                if (state.breathSurfacing && !state.carried)
                {
                    SurfaceForAir(state, 0);
                    state.rendezvousInput = new Command { x = state.navX, y = state.navY };
                }
                return true;
            }
            var tile = current.GetTile(goal);
            var support = current.GetTile(goal.x, goal.y - 1);
            if (!Visible(current, target) || tile.Solid || tile.AnyWater || tile.wormGrass ||
                tile.Terrain == Room.Tile.TerrainType.ShortcutEntrance || !support.Solid && support.Terrain != Room.Tile.TerrainType.Floor)
                return true;

            if (state.grounded && Math.Abs(foot.x - target.x) <= 13 && Math.Abs(head.x - target.x) <= 22 &&
                Math.Abs(foot.y - target.y) <= 8 && Math.Abs(state.vx) <= 1.5f)
            {
                if (plan.stableSince < 0) plan.stableSince = state.tick;
                state.rendezvousPhase = state.tick - plan.stableSince >= 2 ? "arrived" : "travelling";
                state.rendezvousReason = null;
                return true;
            }
            plan.stableSince = -1;
            if ((foot - plan.lastPosition).sqrMagnitude >= 30f)
            { plan.lastPosition = foot; plan.lastProgress = state.tick; }
            if (state.tick - plan.lastProgress > 100)
            { state.rendezvousReason = "rendezvous_no_progress"; return true; }

            int x = Math.Sign(target.x - foot.x);
            if (x != 0 && state.partnerOnScreen && partner != null && partner.room == current)
            {
                var other = partner.mainBodyChunk.pos;
                var rear = partner.bodyChunks[1].pos;
                float near = Math.Min(x * other.x, x * rear.x) - Math.Max(x * head.x, x * foot.x);
                if (Math.Abs(foot.y - rear.y) <= 24 && near >= -8 && near < 30)
                { state.rendezvousReason = "rendezvous_yield_partner"; return true; }
            }
            input.SetNativeNavigation(state, new NavigationTarget { kind = "point", x = goal.x, y = goal.y }, "rendezvous");
            state.rendezvousPhase = "travelling";
            state.rendezvousReason = null;
            return true;
        }

        private void OfferMeetingSupport(Observation state, Player actor, Player partner, Room current,
            IntVector2 goal, long id)
        {
            if (state.partnerOnScreen && partner != null && partner.room == current &&
                Vector2.Distance(actor.mainBodyChunk.pos, partner.mainBodyChunk.pos) < 46f) return;
            OfferSupportNavigation(state, current, goal, "rendezvous", id);
        }
    }
}
