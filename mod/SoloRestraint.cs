using System;
using System.Diagnostics;

namespace Slugchat
{
    internal sealed partial class Control
    {
        internal const int AbandonAfterTicks = 60 * 40;
        private int restrainedTicks;
        private long restrainedSince;

        private void ResetRestraint()
        {
            restrainedTicks = 0;
            restrainedSince = 0;
        }

        private bool LiveSoloOwner()
        {
            return fixedActorSlot == 1 && menuRoleRouting && menuSeatMode == "story" && !soloMenuSettling && solo &&
                OwnsMenuSolo(soloSpectatorOwner) && actorStatus.IsAssigned(1) && actorStatus.Connected(1, ActorStatus.Now);
        }

        private bool CanAbandon(Observation frame)
        {
            return frame.soloCanAbandon && frame.status == "stunned" && frame.carried && frame.soloAvailable &&
                frame.slot == 1 && frame.sessionMode == "story" && frame.coopSettlement == null &&
                frame.restraintCycle.HasValue && frame.restraintCycle == frame.soloSettledCycle &&
                restrainedTicks >= AbandonAfterTicks && restrainedSince > 0 &&
                frame.soloRestrainedSince == restrainedSince && LiveSoloOwner();
        }

        private void PublishRestraint(Observation frame)
        {
            // Only the native game thread sets restraintCycle, after checking
            // the live body, the actual roster and HUD restart availability.
            if (!frame.restraintCycle.HasValue || !frame.soloAvailable || !frame.carried ||
                frame.status != "stunned" && frame.status != "paused" || frame.slot != 1 ||
                frame.sessionMode != "story" || frame.coopSettlement != null || !LiveSoloOwner())
            {
                ResetRestraint();
                return;
            }
            if (latest.storySession != frame.storySession || latest.soloCampaign != frame.soloCampaign ||
                latest.soloSaveSlot != frame.soloSaveSlot || latest.soloSeed != frame.soloSeed ||
                latest.restraintCycle != frame.restraintCycle || frame.tick != latest.tick + 1)
                ResetRestraint();
            if (frame.status == "stunned" && (restrainedTicks == 0 || frame.restraintClock != latest.restraintClock))
            {
                if (restrainedTicks == 0) restrainedSince = frame.tick;
                restrainedTicks++;
            }
            frame.soloRestrainedTicks = restrainedTicks;
            frame.soloRestrainedSince = restrainedSince;
            if (frame.status != "stunned" || restrainedTicks < AbandonAfterTicks) return;
            frame.soloCanAbandon = frame.soloMenuContinuation = true;
            frame.soloPreviousStorySession = frame.storySession;
            frame.soloSettledCycle = frame.restraintCycle;
        }

        internal bool StartSoloAbandon(Func<bool> stillEligible, Action restart)
        {
            lock (gate)
            {
                var ticket = soloContinueTicket;
                if (ticket == null || ticket.restrainedSince == 0 || ticket.abandonStarted) return false;
                if (Stopwatch.GetTimestamp() >= ticket.expires || !TicketMatchesSettlement(ticket, latest) ||
                    !stillEligible())
                {
                    SetSoloResumeReceipt(ticket, "rejected", "solo_abandon_unavailable", latest.storySession,
                        latest.restraintCycle, latest.tick);
                    ResetRestraint();
                    return false;
                }
                ticket.abandonStarted = true;
                restart();
                return true;
            }
        }

        internal bool AbandonStarted(long story)
        {
            lock (gate)
            {
                var ticket = soloContinueTicket;
                return ticket != null && ticket.abandonStarted && ticket.story == story &&
                    Stopwatch.GetTimestamp() < ticket.expires && OwnsMenuSoloClient(ticket.client, ticket.menuOwner);
            }
        }
    }
}
