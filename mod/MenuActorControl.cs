using System.Collections.Generic;

namespace Slugchat
{
    internal sealed partial class Control
    {
        private sealed class MenuRoleClient
        {
            internal string session;
        }

        private readonly Dictionary<long, MenuRoleClient> menuRoleClients = new Dictionary<long, MenuRoleClient>();
        private string menuSeatAgent;
        private string menuSeatMode;
        private long menuSeatStamp;
        private bool menuRoleRouting;

        internal void UseMenuRoleRouting() { menuRoleRouting = true; }

        private void RefreshMenuAuthority() { RefreshMenuAuthority(latest.sessionMode); }

        private void RefreshMenuAuthority(string observedMode)
        {
            string mode = MenuAgentRegistry.ActiveMode;
            if (mode != observedMode && !(mode == "story" && soloMenuSettling)) mode = null;
            string agent = null;
            long stamp = 0;
            if (mode == "story" || mode == "sandbox")
                MenuAgentRegistry.SeatAuthority(mode, fixedActorSlot, out agent, out stamp);
            if (menuSeatMode == mode && menuSeatAgent == agent && menuSeatStamp == stamp) return;
            if (menuSeatMode == "sandbox" || mode == "sandbox") ResetSandboxTactics();
            menuSeatMode = mode;
            menuSeatAgent = agent;
            menuSeatStamp = stamp;
            actorStatus.Clear();
            menuRoleClients.Clear();
            ResetMenuSeatMotion("agent_assignment_changed");
        }

        private void ResetSandboxTactics()
        {
            encounter.Reset();
            RefreshTactics(latest);
        }

        internal void ReleaseSandboxSeat()
        {
            lock (gate)
            {
                menuSeatMode = menuSeatAgent = null;
                menuSeatStamp = 0;
                menuRoleClients.Clear();
                actorStatus.Clear();
                ResetMenuSeatMotion("sandbox_session_changed");
                ResetSandboxTactics();
            }
        }

        private void ResetMenuSeatMotion(string reason)
        {
            ResetRestraint();
            Clear(reason);
#if SLUGCHAT_QA
            StopHunt(reason);
#endif
            ClearShelterReturn();
            chat.CancelRendezvousFor(AgreementSlot, reason, forgetFrame: true);
            chat.ReleaseFollow(AgreementSlot);
            activeRendezvous = 0;
            intent = behavior = "manual";
            companionInput = Neutral;
            agentDialogue = false;
            defenseInput = null;
            defenseFirstInput = defenseFirstMove = null;
            counter.Reset();
            latest.encounterAimInput = null;
            latest.verifyEncounterAim = null;
            latest.applyEncounterAim = null;
            debugDecision = null;
            BumpActionRevision();
        }

        private bool MenuInputAuthorized()
        {
            if (!menuRoleRouting) return true;
            RefreshMenuAuthority();
            return menuSeatStamp != 0 && menuRoleClients.Count != 0;
        }

        // A bound manual Sandbox seat has no motion owner while it waits.
        // Keep the quiet controller installed, but distinguish it from a revoked seat.
        internal bool BoundSandboxIdle()
        {
            lock (gate)
                return menuRoleRouting && latest.sessionMode == "sandbox" && latest.sandboxSessionId > 0 &&
                    latest.status == "ready" && MenuInputAuthorized() && intent == "manual" &&
                    !HasOwner && !primitiveExecutor.Running && !latest.defenseActive;
        }

        internal Reply BindMenuRole(long client, Command req)
        {
            lock (gate)
            {
                RefreshMenuAuthority();
                if (!menuRoleRouting || client <= 0 || req.slot != fixedActorSlot ||
                    req.mode != menuSeatMode || menuSeatStamp == 0 || req.agentId != menuSeatAgent ||
                    req.agentGeneration != menuSeatStamp || !MenuAgentRegistry.AuthenticateForMode(req.mode, req.slot, req))
                    return Error("actor_binding_required");
                if ((latest.status == "menu" || latest.status == "no_p" + fixedActorSlot) &&
                    !soloMenuSettling && !latest.soloAvailable) return Error("actor_binding_required");
                MenuRoleClient previous;
                if (menuRoleClients.TryGetValue(client, out previous) && previous.session != req.debugSession)
                    return Error("actor_binding_locked");
                if (HasSoloMenuRoute && (req.debugSession != null || soloMenuSettling))
                {
                    var error = BindSoloMenuClient(client, req);
                    if (error != null) return error;
                }
                menuRoleClients[client] = new MenuRoleClient { session = req.debugSession };
                return new Reply { ok = true, actorSlot = fixedActorSlot };
            }
        }

        private Reply CheckMenuRoleRequest(long client, Command req)
        {
            if (!menuRoleRouting || client == 0) return null;
            RefreshMenuAuthority();
            if (menuSeatStamp == 0 || !menuRoleClients.ContainsKey(client)) return Error("actor_binding_required");
            if (req.op == "menu_agent_register" || req.op == "menu_agent_status" || req.op == "menu_agent_unregister")
                return Error("menu_agent_hub_required");
            if (req.op == "runtime_handshake") return new Reply { ok = true };
            if (soloMenuSettling && (req.op == "observe" || req.op == "context" || req.op == "actor_presence" ||
                req.op == "solo_continue") && !OwnsMenuSoloClient(client, req.debugSession))
                return Error("actor_binding_required");
            if ((req.op == "solo_control" || req.op == "solo_continue") && !HasSoloMenuRoute)
                return Error("managed_coop_role");
            if (req.op == "solo_control")
            {
                if (req.enabled && soloMenuSettling) return Error("solo_unavailable");
                if (SoloMenuName(req.debugSession) == null ||
                    menuRoleClients[client].session != req.debugSession)
                    return Error("actor_binding_required");
            }
            return null;
        }
    }
}
