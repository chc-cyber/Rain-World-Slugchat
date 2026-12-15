using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Slugchat
{
    public sealed class SoloResumeReceipt
    {
        public string status, reason;
        public long id, previousStorySession, storySession, tick;
        public int previousCycle;
        public int? cycle;
    }

    internal sealed partial class Control
    {
        private sealed class SoloContinueTicket
        {
            internal long client, id, story, expires;
            internal int seed, cycle, expectedCycle;
            internal int saveSlot;
            internal string campaign, menuOwner;
            internal bool menuContinued;
            internal long restrainedSince;
            internal bool abandonStarted;
            internal readonly HashSet<string> screens = new HashSet<string>();
        }

        private sealed class SoloRebindTicket
        {
            internal string owner, campaign;
            internal bool managed;
            internal int saveSlot, seed;
            internal long expires;
            internal SoloResumeReceipt offer;
        }

        private SoloContinueTicket soloContinueTicket;
        private SoloRebindTicket soloRebindTicket;
        private long soloContinueSerial, soloResumeOwner;
        private SoloResumeReceipt soloResumeReceipt;
        private string soloReboundMenuOwner;

        private bool solo;
        private bool continueSolo;
        internal bool Solo { get { lock (gate) { RecheckSoloRebindOwner(); return solo; } } }

        private void ResetSoloContinuation(bool preserveTicket)
        {
            ResetRestraint();
            if (!preserveTicket)
            {
                soloContinueTicket = null;
                soloRebindTicket = null;
            }
            soloResumeReceipt = null;
            soloResumeOwner = 0;
            soloReboundMenuOwner = null;
        }

        private void DropSoloContinuation(long client)
        {
            if (restrainedTicks > 0 && !actorStatus.Connected(1, ActorStatus.Now)) ResetRestraint();
            if (soloContinueTicket != null && soloContinueTicket.client == client)
            {
                if (soloContinueTicket.restrainedSince != 0) ResetRestraint();
                soloContinueTicket = null;
            }
            if (soloResumeOwner != 0 && soloResumeOwner == client)
                EndConversation();
        }

        private bool TicketMatchesSettlement(SoloContinueTicket ticket, Observation state)
        {
            if (ticket.restrainedSince != 0 && !ticket.abandonStarted)
                return ticket.story == state.storySession && ticket.restrainedSince == state.soloRestrainedSince &&
                    CanAbandon(state) && OwnsMenuSoloClient(ticket.client, ticket.menuOwner);
            if (ticket.restrainedSince != 0 && state.status != "death_screen" && state.status != "tip_screen")
                return false;
            long? previous = state.status == "dead" ? (long?)state.storySession : state.soloPreviousStorySession;
            bool won = state.status == "sleep_screen" || state.status == "dream_screen" || state.soloSettlementWon;
            return state.slot == 1 && (ticket.menuOwner == null ? state.soloTestAllowed :
                state.soloMenuContinuation && OwnsMenuSoloClient(ticket.client, ticket.menuOwner) &&
                state.sessionMode == "story" && (state.status == "dead" || state.storySession == ticket.story + 1)) &&
                ticket.expectedCycle == ticket.cycle + (won ? 1 : 0) && state.soloCampaign == ticket.campaign &&
                state.soloSaveSlot == ticket.saveSlot && state.soloSeed == ticket.seed && state.soloSettledCycle == ticket.cycle &&
                previous == ticket.story;
        }

        private Reply BeginSoloContinue(long client, Command req)
        {
            bool abandon = latest.status == "stunned";
            if (abandon || req.abandonCycle || req.expectedRestrainedSince != 0)
            {
                if (!abandon || !req.enabled || !req.abandonCycle || req.text != "stunned" ||
                    req.expectedRestrainedSince != latest.soloRestrainedSince || !CanAbandon(latest) ||
                    !OwnsMenuSoloClient(client, req.debugSession) ||
                    Stopwatch.GetTimestamp() - publishedAt > Stopwatch.Frequency / 2)
                    return Error("solo_abandon_unavailable");
            }
            if (soloContinueTicket != null && Stopwatch.GetTimestamp() >= soloContinueTicket.expires)
                soloContinueTicket = null;
            if (soloContinueTicket != null)
            {
                if (!req.enabled || client != soloContinueTicket.client ||
                    soloContinueTicket.menuOwner != null && req.debugSession != soloContinueTicket.menuOwner ||
                    !TicketMatchesSettlement(soloContinueTicket, latest))
                    return Error("solo_continue_busy");
                return new Reply { ok = true, id = soloContinueTicket.id };
            }
            if (!req.enabled)
            {
                if (!latest.soloTestAllowed) return Error("solo_resume_scope_unavailable");
                continueSolo = true;
                return new Reply { ok = true };
            }
            long? previous = latest.status == "dead" ? (long?)latest.storySession : latest.soloPreviousStorySession;
            bool menu = latest.soloMenuContinuation && OwnsMenuSoloClient(client, req.debugSession);
            if (latest.soloMenuContinuation && !menu) return Error("actor_binding_required");
            if (menu && (latest.sessionMode != "story" || (latest.status == "dead" || abandon ? !solo :
                !soloMenuSettling || latest.storySession != previous + 1))) return Error("solo_resume_scope_unavailable");
            if (client <= 0 || !previous.HasValue || !latest.soloSettledCycle.HasValue || latest.slot != 1 ||
                !(latest.soloTestAllowed || menu) || req.text != latest.status ||
                (!abandon && latest.status != "dead" && latest.status != "death_screen" && latest.status != "sleep_screen" &&
                 latest.status != "starve_screen" && latest.status != "dream_screen" && latest.status != "tip_screen"))
                return Error("solo_resume_scope_unavailable");
            int cycle = latest.soloSettledCycle.Value;
            bool won = latest.status == "sleep_screen" || latest.status == "dream_screen" || latest.soloSettlementWon;
            soloContinueTicket = new SoloContinueTicket {
                client = client, id = ++soloContinueSerial, story = previous.Value, seed = req.expectedSeed.Value,
                campaign = req.expectedCampaign, saveSlot = req.expectedSaveSlot.Value, menuOwner = menu ? req.debugSession : null,
                cycle = cycle, expectedCycle = cycle + (won ? 1 : 0),
                restrainedSince = req.expectedRestrainedSince,
                expires = Stopwatch.GetTimestamp() + 120 * Stopwatch.Frequency
            };
            continueSolo = false;
            return new Reply { ok = true, id = soloContinueTicket.id };
        }

        internal bool TakeSoloContinue()
        {
            lock (gate)
            {
                bool legacy = continueSolo;
                continueSolo = false;
                if (!latest.soloCanContinue) return false;
                if (legacy) return true;
                var ticket = soloContinueTicket;
                if (ticket == null) return false;
                if (Stopwatch.GetTimestamp() >= ticket.expires)
                {
                    soloContinueTicket = null;
                    return false;
                }
                if (!TicketMatchesSettlement(ticket, latest) || !ticket.screens.Add(latest.status))
                    return false;
                if (latest.status != "dead") ticket.menuContinued = true;
                return true;
            }
        }

        internal bool TryResumeSolo(long session, bool isolated, int? seed, int? cycle, bool ready, long tick,
            string campaign = "White", int? saveSlot = 2)
        {
            lock (gate)
            {
                var ticket = soloContinueTicket;
                if (ticket == null) return false;
                if (Stopwatch.GetTimestamp() >= ticket.expires)
                {
                    soloContinueTicket = null;
                    return false;
                }
                if (session <= ticket.story) return false;
                bool authorized = ticket.menuOwner == null ? isolated :
                    soloMenuSettling && OwnsMenuSoloClient(ticket.client, ticket.menuOwner);
                if (!authorized || campaign != ticket.campaign || saveSlot != ticket.saveSlot ||
                    seed != ticket.seed || cycle != ticket.expectedCycle || session != ticket.story + 1)
                {
                    SetSoloResumeReceipt(ticket, "rejected", "native_resume_scope_changed", session, cycle, tick);
                    return false;
                }
                if (!ready) return false;
                if (!ticket.menuContinued || solo)
                {
                    SetSoloResumeReceipt(ticket, "rejected", "native_continue_unconfirmed", session, cycle, tick);
                    return false;
                }
                solo = true;
                soloRebindTicket = null;
                soloResumeOwner = ticket.client;
                soloReboundMenuOwner = ticket.menuOwner;
                if (ticket.menuOwner != null) soloSpectatorPulse = Stopwatch.GetTimestamp();
                SetSoloResumeReceipt(ticket, "resumed", null, session, cycle, tick);
                return true;
            }
        }

        internal void RememberSoloRebind(long story, string campaign, int? saveSlot, int? seed, int? cycle, bool managed,
            bool won, bool died)
        {
            lock (gate)
            {
                soloRebindTicket = null;
                if (!solo || !SoloSpectatorPresent || !won && !died || campaign == null || !saveSlot.HasValue ||
                    !seed.HasValue || !cycle.HasValue || (managed ? !OwnsMenuSolo(soloSpectatorOwner) : !latest.soloTestAllowed))
                    return;
                soloRebindTicket = new SoloRebindTicket {
                    owner = soloSpectatorOwner, managed = managed, campaign = campaign, saveSlot = saveSlot.Value,
                    seed = seed.Value, expires = Stopwatch.GetTimestamp() + 120 * Stopwatch.Frequency,
                    offer = new SoloResumeReceipt { id = ++soloContinueSerial, status = "waiting",
                        reason = won ? "shelter_closed" : "death_retry", previousStorySession = story,
                        storySession = story + 1, previousCycle = cycle.Value, cycle = cycle.Value + (won ? 1 : 0) }
                };
            }
        }

        internal void ObserveSoloRebind(long story, bool isolated, string campaign, int? saveSlot, int? seed,
            int? cycle, bool identityKnown, bool ready, long tick)
        {
            lock (gate)
            {
                var ticket = soloRebindTicket;
                if (ticket == null) return;
                if (Stopwatch.GetTimestamp() >= ticket.expires || story > ticket.offer.storySession ||
                    ticket.owner != soloSpectatorOwner || (ticket.managed ? !OwnsMenuSolo(ticket.owner) : identityKnown && !isolated) ||
                    identityKnown && (campaign != ticket.campaign || saveSlot != ticket.saveSlot || seed != ticket.seed ||
                    cycle != ticket.offer.cycle))
                {
                    soloRebindTicket = null;
                    return;
                }
                if (story != ticket.offer.storySession) return;
                var offer = ticket.offer;
                ticket.offer = new SoloResumeReceipt { id = offer.id, status = ready ? "available" : "waiting",
                    reason = offer.reason, previousStorySession = offer.previousStorySession, storySession = offer.storySession,
                    tick = tick, previousCycle = offer.previousCycle, cycle = offer.cycle };
            }
        }

        private Reply AcceptSoloRebind(long client, Command req)
        {
            var ticket = soloRebindTicket;
            if (ticket == null || solo || soloContinueTicket != null || req.epoch != epoch ||
                ticket.offer.status != "available" || ticket.offer.tick != latest.tick ||
                latest.status != (menuRoleRouting ? "ready" : "no_p2") ||
                !latest.soloAvailable || latest.storySession != ticket.offer.storySession || req.resumeId != ticket.offer.id ||
                Stopwatch.GetTimestamp() >= ticket.expires || Stopwatch.GetTimestamp() - publishedAt > Stopwatch.Frequency / 2)
                return Error("solo_rebind_unavailable");
            if (client <= 0 || !SoloSpectatorPresent || req.debugSession != ticket.owner || ticket.owner != soloSpectatorOwner ||
                (ticket.managed ? !OwnsMenuSoloClient(client, req.debugSession) : !latest.soloTestAllowed))
                return Error("actor_binding_required");
            if (req.expectedCampaign != ticket.campaign || req.expectedSaveSlot != ticket.saveSlot || req.expectedSeed != ticket.seed ||
                latest.soloCampaign != ticket.campaign || latest.soloSaveSlot != ticket.saveSlot || latest.soloSeed != ticket.seed)
                return Error("solo_identity_mismatch");
            var offer = ticket.offer;
            EndConversation(true);
            soloRebindTicket = null;
            solo = true;
            req.enabled = true;
            SetSoloSpectatorBinding(req);
            if (ticket.managed) soloReboundMenuOwner = ticket.owner;
            soloResumeReceipt = new SoloResumeReceipt { id = offer.id, status = "resumed", reason = "settlement_already_advanced",
                previousStorySession = offer.previousStorySession, storySession = offer.storySession, tick = latest.tick,
                previousCycle = offer.previousCycle, cycle = offer.cycle };
            return new Reply { ok = true, id = offer.id };
        }

        private void RecheckSoloRebindOwner()
        {
            if (soloReboundMenuOwner == null || OwnsMenuSolo(soloReboundMenuOwner)) return;
            EndConversation();
            latest.cycleLifecycle = null;
        }

        private void SetSoloResumeReceipt(SoloContinueTicket ticket, string status, string reason,
            long session, int? cycle, long tick)
        {
            soloContinueTicket = null;
            soloResumeReceipt = new SoloResumeReceipt { status = status, reason = reason, id = ticket.id,
                previousStorySession = ticket.story, storySession = session, tick = tick,
                previousCycle = ticket.cycle, cycle = cycle };
        }

        private void PublishSoloContinuation(Observation next)
        {
            PublishRestraint(next);
            next.soloResumeSupported = (next.soloTestAllowed || next.soloMenuContinuation) &&
                next.slot == 1 && next.soloSettledCycle.HasValue;
            var ticket = soloContinueTicket;
            if (ticket != null && ticket.restrainedSince != 0 && !ticket.abandonStarted && !next.soloCanAbandon)
            {
                SetSoloResumeReceipt(ticket, "rejected", "solo_restraint_ended", next.storySession,
                    next.restraintCycle, next.tick);
                ticket = null;
            }
            if (ticket != null && ticket.abandonStarted && next.storySession == ticket.story)
                next.soloContinueId = ticket.id;
            else if (ticket != null && (next.soloMenuContinuation || next.soloTestAllowed && next.soloSettledCycle.HasValue))
            {
                if (TicketMatchesSettlement(ticket, next)) next.soloContinueId = ticket.id;
                else SetSoloResumeReceipt(ticket, "rejected", "native_resume_scope_changed",
                    next.storySession, next.soloSettledCycle, next.tick);
            }
            var rebind = soloRebindTicket;
            if (rebind != null && rebind.offer.tick == next.tick && rebind.offer.storySession == next.storySession)
                next.soloRebind = rebind.offer;
            if (soloResumeReceipt != null && next.storySession == soloResumeReceipt.storySession &&
                (soloResumeReceipt.status == "rejected" || solo && next.slot == 1))
                next.cycleLifecycle = soloResumeReceipt;
        }

        private Reply DispatchSoloRequest(long client, Command req)
        {
            if (req.op == "solo_continue")
            {
                if (req.epoch != epoch || !req.enabled && !latest.soloCanContinue ||
                    (req.text != null && req.text != latest.status) ||
                    String.IsNullOrEmpty(req.expectedCampaign) || !req.expectedSaveSlot.HasValue || !req.expectedSeed.HasValue ||
                    latest.soloCampaign != req.expectedCampaign || latest.soloSaveSlot != req.expectedSaveSlot ||
                    latest.soloSeed != req.expectedSeed)
                    return Error("solo_continue_unavailable");
                return BeginSoloContinue(client, req);
            }
            if (req.op == "solo_rebind") return AcceptSoloRebind(client, req);
            if (req.op == "solo_control")
            {
                if (req.epoch != epoch || !latest.soloAvailable && req.enabled) return Error("solo_unavailable");
                if (req.enabled && req.expectedCampaign != null &&
                    (latest.soloCampaign != req.expectedCampaign || latest.soloSaveSlot != req.expectedSaveSlot ||
                     latest.soloSeed != req.expectedSeed ||
                     req.expectedCampaign == "White" && !latest.soloTestAllowed))
                    return Error("solo_identity_mismatch");
                if (solo != req.enabled) { EndConversation(); solo = req.enabled; }
                else if (!req.enabled) ResetSoloContinuation(false);
                SetSoloSpectatorBinding(req);
                return new Reply { ok = true };
            }
            return null;
        }
    }
}
