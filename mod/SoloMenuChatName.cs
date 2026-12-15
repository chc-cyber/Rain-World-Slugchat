using System;
using System.IO;
using BepInEx;

namespace Slugchat
{
    public sealed partial class Plugin
    {
        private void StartRoleMenu()
        {
            MenuAgentRegistry.StartForRoster(Path.Combine(Paths.ConfigPath, "slugchat-agents.json"), false);
            MenuAgentRegistry.SetActiveMode("menu");
        }
    }

    internal sealed partial class Control
    {
        private bool soloMenuSettling;
        private string soloMenuSession, soloMenuAgent, soloMenuMode;
        private long soloMenuGeneration;

        private string SoloMenuName(string session)
        {
            return session != null && session == soloMenuSession && soloMenuMode == MenuAgentRegistry.ActiveMode ?
                MenuAgentRegistry.OnlineAssignedName(soloMenuMode, 1, soloMenuAgent, soloMenuGeneration) : null;
        }

        internal bool HasSoloMenuRoute { get { lock (gate) return fixedActorSlot == 1 && (latest.soloAvailable || soloMenuSettling); } }

        private bool OwnsMenuSolo(string session)
        {
            // Settlement can outlast the chat pulse. The registry still checks
            // live heartbeat, seat, mode and the original assignment generation.
            return session != null && session == soloSpectatorOwner && (soloMenuSettling || SoloSpectatorPresent) &&
                SoloMenuName(session) != null;
        }

        private bool OwnsMenuSoloClient(long client, string session)
        {
            MenuRoleClient bound;
            return OwnsMenuSolo(session) && menuRoleClients.TryGetValue(client, out bound) && bound.session == session;
        }

        internal bool MenuSoloController { get { lock (gate) return solo && OwnsMenuSolo(soloSpectatorOwner); } }

        internal void SetSoloMenuSettlement(bool active)
        {
            lock (gate)
            {
                // A newly realized body can still be asleep or in a shortcut.
                // Keep the original owner until TryResumeSolo consumes the ticket.
                if (!active && soloContinueTicket != null && soloContinueTicket.menuOwner != null &&
                    latest.soloAvailable && latest.storySession == soloContinueTicket.story + 1) return;
                soloMenuSettling = active;
            }
        }

        internal void CancelSoloSettlement()
        {
            lock (gate)
            {
                soloMenuSettling = false;
                ResetSoloContinuation(false);
                ResetSoloSpectatorChat(false);
            }
        }

        internal string SoloSpectatorDisplayName
        {
            get { lock (gate) return SoloMenuName(soloSpectatorOwner) ?? "AI"; }
        }

        private Reply BindSoloMenuClient(long client, Command request)
        {
            Guid session;
            if (!(soloMenuSettling ? OwnsMenuSolo(request.debugSession) : latest.soloAvailable) ||
                !Guid.TryParseExact(request.debugSession, "N", out session) || session == Guid.Empty)
                return Error("actor_binding_required");
            if (SoloSpectatorPresent && SoloMenuName(soloSpectatorOwner) != null &&
                soloSpectatorOwner != request.debugSession) return Error("actor_in_use");
            soloMenuSession = request.debugSession;
            soloMenuAgent = request.agentId;
            soloMenuMode = request.mode;
            soloMenuGeneration = request.agentGeneration;
            return null;
        }
    }
}
