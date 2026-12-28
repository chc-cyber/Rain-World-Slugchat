using System;
using System.Diagnostics;

namespace Slugchat
{
    internal sealed partial class Control
    {
        private readonly object gate = new object();
        private Observation latest = new Observation();
        private readonly EncounterPolicy encounter = new EncounterPolicy();
        private long owner, nextId, activeId, applied, epoch, publishedAt, deadline;
        private int remaining;
        private Command action;
        private Command defenseInput;
        private DefenseInputReceipt defenseFirstInput, defenseFirstMove;
        private Command consumed;
        private long consumedAction;
        private Maneuver movement, lastMovement;
        private string intent = "manual", behavior = "manual";
        private readonly NativeMotionTracker nativeMotion = new NativeMotionTracker();
        internal bool DefendsAgainstDanger
        { get { lock (gate) return MenuInputAuthorized() && (intent != "manual" || CanDefend()); } }

        internal bool OwnsSelfRescue(int slot, long session, string observedRoom)
        {
            lock (gate)
                return MenuInputAuthorized() && latest.slot == slot && latest.storySession == session && latest.room == observedRoom &&
                    (latest.status == "ready" || latest.status == "stunned") &&
                    (intent != "manual" || CanDefend());
        }

        private readonly DefensiveCounter counter = new DefensiveCounter();
        private readonly ActiveCombatController activeCombat = new ActiveCombatController();

        internal bool ActiveCombatRunning { get { lock (gate) return activeCombat.Running; } }
        internal ActiveCombatSession ActiveCombatSession { get { lock (gate) return activeCombat.Session; } }

        internal string ScopeProblem(Observation frame)
        {
            lock (gate) return activeCombat.ScopeProblem(frame);
        }

        internal bool IsCombatFlightSettling(Room current, long tick)
        {
            lock (gate) return activeCombat.IsFlightSettling(current, tick);
        }

        internal void RecordCombatThrow(long actionId, Weapon weapon, ItemInteraction receipt, long tick)
        {
            lock (gate) activeCombat.RecordThrow(actionId, weapon, receipt, tick);
        }

        internal void RecordCombatHit(ItemInteraction launch, ItemInteraction result)
        {
            lock (gate) activeCombat.RecordHit(launch, result);
        }

        internal void ExitCombat(string status, string reason, long tick)
        {
            lock (gate)
            {
                if (!activeCombat.Running) return;
                bool ownedClient = owner == activeCombat.Client;
                activeCombat.Finish(status, reason, tick, latest.dangerGeneration, actionRevision);
                latest.combatAction = activeCombat.Read(latest);
                latest.combatInput = null;
                latest.combatPhase = null;
                latest.combatActionId = 0;
                if (latest.nativeNavigationSource == "combat")
                {
                    latest.nativeNavigation = null;
                    latest.nativeNavigationPlan = null;
                    latest.nativeNavigationSource = null;
                }
                if (primitiveExecutor.Running && primitiveExecutor.Source == "combat" && !primitiveExecutor.TrustedPipeTransfer)
                    primitiveExecutor.Interrupt(reason, tick);
                if (ownedClient && !primitiveExecutor.TrustedPipeTransfer)
                {
                    owner = 0;
                    action = null;
                    remaining = 0;
                    movement = null;
                }
            }
        }

        internal Reply AcceptCombat(long client, Command req)
        {
            if (ActionScriptRunning) return Error("action_script_running");
            if (chat.ActiveRendezvous(AgreementSlot) != 0) return Error("companion_rendezvous");
            if (intent != "manual") return Error("companion_" + intent);
            if (latest.status != "ready") return Error(latest.status);
            long now = Stopwatch.GetTimestamp();
            if (req.epoch != epoch || req.tick > latest.tick || req.tick < latest.tick - 20 ||
                now - publishedAt > Stopwatch.Frequency / 2) return Error("stale_observation");
            if (req.dangerGeneration.HasValue && req.dangerGeneration.Value != latest.dangerGeneration)
                return Error("stale_danger_generation");
            if (req.actionRevision.HasValue && req.actionRevision.Value != actionRevision)
                return Error("stale_action_revision");
            if (latest.defenseActive || DangerLevels.IsEmergency(latest.danger))
                return Error("danger_active");
            if (CanRecoverBreath(latest)) return Error("breath_recovery_active");
            if (owner != 0 && owner != client && now < deadline) return Error("slot_busy");

            string mode = req.combatMode;
            if (mode != "deter" && mode != "hunt") return Error("invalid_combat_mode");
            int maxThrows = req.combatMaxThrows.HasValue ? req.combatMaxThrows.Value : 2;
            if (maxThrows < 1 || maxThrows > 4) return Error("invalid_max_throws");
            string targetId = req.combatTargetId;
            if (String.IsNullOrEmpty(targetId) || targetId.Length > 64) return Error("invalid_combat_target");

            if (!ItemCatalog.HasUsableWeaponInMode(latest.heldItems, mode))
                return Error("no_usable_weapon");

            string targetCreature = null;
            if (latest.combat != null && latest.combat.partnerId == targetId)
                return Error("target_is_ally");
            if (latest.habitat != null && latest.habitat.entities != null)
            {
                for (int i = 0; i < latest.habitat.entities.Length; i++)
                {
                    var e = latest.habitat.entities[i];
                    if (e == null || e.id != targetId) continue;
                    if (e.creature == "Slugcat" || e.type == "Player") return Error("target_is_ally");
                    if (e.alive == false) return Error("target_already_dead");
                    targetCreature = e.creature;
                    break;
                }
            }

            if (activeCombat.Running) ExitCombat("interrupted", "cancelled", latest.tick);
            if (movement != null) { movement.Interrupt("superseded"); movement = null; }
            if (primitiveExecutor.Running && !primitiveExecutor.TrustedPipeTransfer)
                primitiveExecutor.Interrupt("superseded", latest.tick);
            remaining = 0;
            activeId = ++nextId;
            owner = client;
            action = req;
            deadline = now + 15 * Stopwatch.Frequency;
            var state = ObservedState();
            activeCombat.Start(activeId, client, state, targetId, targetCreature, mode, maxThrows);
            latest.combatAction = activeCombat.Read(state);
            return new Reply { ok = true, id = activeId };
        }

        internal bool CounterAvailable(Observation frame)
        {
            lock (gate) return counter.Available(frame);
        }

        internal string RetreatBias(Observation frame)
        {
            lock (gate) return encounter.RetreatBias(frame);
        }

        private void RefreshTactics(Observation frame)
        {
            frame.courage = encounter.Courage;
            frame.tacticalPreference = encounter.Preference(frame);
            frame.retreatBias = encounter.RetreatBias(frame);
            frame.loadout = encounter.Loadout(frame);
            frame.rescueEnabled = encounter.RescueOverride(frame);
            frame.retreatPickupEnabled = encounter.RetreatPickupEnabled(frame);
        }

        internal bool RetreatPickupEnabled(Observation frame)
        {
            lock (gate) return encounter.RetreatPickupEnabled(frame);
        }

        internal bool ExplicitRescueEnabled(Observation frame)
        {
            lock (gate) return encounter.ExplicitRescueEnabled(frame);
        }

        internal bool CounterUnarmedThreat(Observation frame, long lastEscapeCompletedTick = 0)
        {
            lock (gate)
            {
                var shot = counter.Read(frame);
                var danger = frame.incidentObservedDanger ?? frame.danger;
                if (shot == null || !shot.launchTick.HasValue || shot.launchTick.Value <= lastEscapeCompletedTick ||
                    danger == null || !danger.visible || shot.episode != danger.episode ||
                    shot.targetId != danger.creatureId || frame.encounterThreat == null ||
                    frame.encounterThreat.abstractPhysicalObject == null ||
                    frame.encounterThreat.abstractPhysicalObject.ID.ToString() != shot.targetId ||
                    frame.encounterThreat.dead || !frame.encounterThreat.Consious) return false;
                if (frame.heldItems != null && Array.Exists(frame.heldItems, item => item.throwable &&
                    (item.itemType == "Spear" || item.itemType == "Rock" || item.itemType == "FlareBomb"))) return false;
                return danger.blocksRoute || danger.approach > .5f ||
                    Math.Abs(danger.x - frame.x) < Math.Max(170f, danger.preferredSpacing.GetValueOrDefault() + 40f);
            }
        }

        internal TacticalObservation EvaluateTactics(Observation frame, string candidate, int pressure, bool forcedRetreat)
        {
            lock (gate) return encounter.Evaluate(frame, candidate, pressure, forcedRetreat);
        }

        internal bool CounterThreat(Observation frame)
        {
            lock (gate) return encounter.CounterThreat(frame);
        }

        internal int ConfiguredCourage { get { lock (gate) return encounter.Courage.GetValueOrDefault(); } }

        internal bool PrefersCounterSpear(Observation frame)
        { lock (gate) return encounter.Preference(frame) == EncounterPolicy.SpearCounter; }

        internal CounterReason CounterPolicyBlock(Observation frame, string weapon, int pressure)
        {
            lock (gate) return encounter.CounterPolicyBlock(frame, weapon, pressure);
        }

        internal CounterReason CounterFacingBlock(Observation frame, int direction, bool consume = false)
        {
            lock (gate) return counter.FacingBlock(frame, direction, consume);
        }

        internal bool ContinuingCounterTurn(Observation frame, int direction)
        {
            lock (gate)
            {
                var input = finalInputReceipt;
                return InputAt(input, frame, frame.tick) && input.source == "defense" &&
                    input.reason == "danger_face_threat" && input.x == direction && !input.toss &&
                    latest.tick + 1 == frame.tick && latest.dangerGeneration == input.dangerGeneration &&
                    latest.danger != null && frame.danger != null && latest.danger.episode == frame.danger.episode &&
                    latest.danger.creatureId == frame.danger.creatureId;
            }
        }

        internal void RejectCounterRelease(Observation frame, long attempt, long tick, CounterReason reason,
            string releaseBlock = null)
        {
            lock (gate) counter.RejectRelease(frame, attempt, tick, reason, releaseBlock);
        }

        private bool CanDefend()
        {
            if (owner != 0 && primitiveExecutor.TrustedPipeTransfer) return true;
            if (menuRoleRouting && latest.sessionMode != "sandbox" && MenuInputAuthorized()) return true;
#if SLUGCHAT_QA
            return solo || HuntAllowsDefense() || owner != 0 && (ActionScriptRunning || action != null && action.avoidDanger) &&
#else
            return solo || owner != 0 && (ActionScriptRunning || action != null && action.avoidDanger) &&
#endif
                Stopwatch.GetTimestamp() < deadline;
        }

        private long appliedBreathTick;

        private bool CanRecoverBreath(Observation frame)
        {
            if (frame.status != "ready" || !frame.breathSurfacing || frame.carried ||
                DangerLevels.IsEmergency(frame.danger)) return false;
            if (intent != "manual" || owner != 0 && CanDefend()) return true;
            return solo && frame.soloAvailable && frame.slot == 1 && actorStatus.Connected(1, ActorStatus.Now);
        }

        internal static Command BreathInput(Observation state, int fallbackX)
        {
            return NativeMovement.SwimForAir(state, fallbackX);
        }

        internal Command ThreatTravelCommand(Observation frame)
        {
            lock (gate)
            {
                if (intent != "manual" || owner == 0 || latest.defenseActive ||
                    Stopwatch.GetTimestamp() >= deadline || frame.room != latest.room || frame.slot != latest.slot ||
                    frame.storySession != latest.storySession) return null;
                if (ActionScriptRunning) return actionScript.PlannedInput;
                if (action == null || action.dangerGeneration.HasValue &&
                    action.dangerGeneration.Value != latest.dangerGeneration) return null;
                if (movement != null) return movement.Running && consumedAction == activeId ? consumed : null;
                return remaining > 0 ? action : null;
            }
        }
        internal void EndConversation(bool preserveSoloContinue = false)
        {
            lock (gate)
            {
                ResetSoloSpectatorChat(preserveSoloContinue);
                chat.CancelRendezvousFor(AgreementSlot, "actor_released", forgetFrame: true);
                activeRendezvous = 0;
                if (fixedActorSlot == 0) chat.Reset();
                intent = behavior = "manual";
                chat.ReleaseFollow(AgreementSlot);
                intentMessage = 0;
                agentDialogue = false;
                companionGoal = "陪玩家一起生存";
                solo = false;
#if SLUGCHAT_QA
                StopHunt("actor_released");
#endif
                ClearShelterReturn();
                continueSolo = false;
                ResetSoloContinuation(preserveSoloContinue);
                debugDecision = null;
                foreach (var agent in debugAgents.Values) agent.decision = null;
                pendingMessage = 0;
                pendingText = pendingRoom = null;
                lastAgreement = null;
                // ObservedState() serves the live actionRevision on wire reads; Publish() stamps the next frame.
                actionRevision++;
                appliedActionRevision = agreementAppliedTick = 0;
                agreementMessage = 0;
                agreementText = agreementRoom = null;
                agreementX = agreementY = null;
                warnedEpisode = warningId = 0;
                encounter.Reset();
                counter.Reset();
                defenseInput = null;
                defenseFirstInput = defenseFirstMove = null;
                Clear();
            }
        }

        private Observation ObservedState()
        {
            return latest != null && latest.actionRevision != actionRevision
                ? latest.WithActionRevision(actionRevision) : latest;
        }

        private long BumpActionRevision()
        {
            actionRevision++;
            if (latest != null) latest = latest.WithActionRevision(actionRevision);
            return actionRevision;
        }

        private void Clear(string reason = "released", bool keepScriptObserver = false)
        {
            bool keepPipe = reason == "scene_changed" && primitiveExecutor.TrustedPipeTransfer;
            if (activeCombat.Running && !keepScriptObserver)
                ExitCombat("interrupted", reason == "scene_changed" ? "scope_changed" :
                    reason == "released" ? "cancelled" : reason, latest.tick);
            latest.nativeNavigation = null;
            latest.nativeNavigationPlan = null;
            latest.nativeNavigationSource = null;
            if (!keepPipe)
                primitiveExecutor.Interrupt(reason, latest.tick);
            routeRecovery = null;
            if (!keepScriptObserver) InterruptActionScript(reason, latest);
            if (movement != null) movement.Interrupt(reason);
            movement = null;
            if (debugDecision != null && debugDecision.id == activeId) debugDecision.ended = true;
            if (!keepScriptObserver && !keepPipe) owner = 0;
            remaining = 0;
            if (!keepPipe) action = null;
            consumed = null; consumedAction = 0;
        }

        internal void Disconnect(long client)
        {
            lock (gate)
            {
                if (menuRoleClients.Remove(client) && menuRoleClients.Count == 0)
                    ResetMenuSeatMotion("agent_disconnected");
                actorStatus.Disconnect(client);
                if (owner == client) Clear(ActionScriptRunning ? "connection_closed" : "released");
                else if (activeCombat.Running && activeCombat.Client == client)
                    ExitCombat("interrupted", "cancelled", latest.tick);
#if SLUGCHAT_QA
                if (huntOrder != null && huntOrder.client == client) StopHunt("connection_closed");
#endif
                if (shelterClient == client) ClearShelterReturn();
                DropSoloContinuation(client);
            }
        }

        internal bool NavigationRunning { get { lock (gate) return primitiveExecutor.Running; } }

        internal void PrepareObservationEpoch(Observation frame, bool bodyChanged)
        {
            lock (gate) frame.epoch = SceneChanges(frame, bodyChanged) ? epoch + 1 : epoch;
        }

        private bool SceneChanges(Observation frame, bool bodyChanged)
        {
            return bodyChanged || latest.status != frame.status || latest.room != frame.room ||
                latest.sessionMode != frame.sessionMode || latest.sandboxSessionId != frame.sandboxSessionId;
        }

        internal void Publish(Observation next, bool bodyChanged)
        {
            lock (gate)
            {
                if (menuRoleRouting) RefreshMenuAuthority(next.sessionMode);
                primitiveExecutor.Observe(next);
                next.incidentBodyChanged = bodyChanged;
                ObserveActionScriptEntry(next);
                if (SceneChanges(next, bodyChanged))
                {
                    epoch++;
                    ClearShelterReturn();
                    applied = 0;
                    pendingMessage = 0;
                    pendingText = pendingRoom = null;
                    appliedBreathTick = 0;
                    consumed = null;
                    companionInput = Neutral;
                    Clear("scene_changed", ActionScriptRunning && actionScript.AwaitingArrival);
                    lastMovement = null;
                }
                next.epoch = epoch;
                next.appliedInputFinal = InputAt(finalInputReceipt, next, next.tick);
                next.appliedInput = next.appliedInputFinal ? finalInputReceipt : InputFor(next);
                next.inputLeaseSupported = false;
                next.motionProfilesSupported = false;
                CountSettledFrames(latest, next);
                next.unifiedChat = true;
                chat.ObserveChat(next);
                PublishSoloSpectatorChat(next);
                next.debugRouteEnabled = TraceRoutes;
#if SLUGCHAT_QA
                PublishHunt(next);
#endif
                PublishSoloContinuation(next);
                // EndConversation(true) releases the old body before the solo
                // results arrive. The settlement still belongs to its P1 owner.
                next.parallelDialogue = parallelDialogue && !solo && !next.soloAvailable &&
                    !soloMenuSettling && !next.soloMenuContinuation;
                SyncRendezvous(next);
                next.lastApplied = applied;
                next.intent = intent;
                next.intentMessage = intentMessage;
                next.agentDialogue = agentDialogue;
                next.pendingMessage = pendingMessage;
                next.experience = experience;
                next.storyHints = storyHints;
                next.companionGoal = companionGoal;
                next.agreementMessage = agreementMessage;
                next.actionRevision = actionRevision;
                next.appliedActionRevision = appliedActionRevision;
                next.agreementAppliedTick = agreementAppliedTick;
                next.lastAgreement = lastAgreement;
                next.followTargetSlot = FollowTargetSlot;
                next.agreementText = agreementText;
                next.agreementRoom = agreementRoom;
                next.agreementX = agreementMessage > 0 ? agreementX : null;
                next.agreementY = agreementMessage > 0 ? agreementY : null;
                next.dangerWarned = next.danger != null && next.danger.episode == warnedEpisode;
                PublishCapture(next);
                RefreshTactics(next);
                next.tacticalConfigSupported = true;
                next.equipmentControlSupported = true;
                next.toolForageSupported = true;
                next.combatActionSupported = true;
                chat.Cursors(next.slot, out next.lastMessage, out next.lastHeardMessage);
                var appliedInput = next.appliedInput;
                next.appliedBreath = appliedBreathTick != 0 && next.tick == appliedBreathTick;
                long motionAction = appliedInput == null ? 0 : appliedInput.action.GetValueOrDefault();
                long scriptGroup = ActionScriptRunning && actionScript.HasPendingInput &&
                    actionScript.OwnsInput(motionAction) ? actionScript.Id : 0;
                bool trackPounce = primitiveExecutor.TracksPounce(motionAction);
                nativeMotion.Update(next, trackPounce && !next.appliedInputFinal ? 0 : motionAction, scriptGroup, trackPounce);
                if (movement != null) movement.Observe(next);
                if (intent != "manual") Plan(next);
                next.maneuver = lastMovement == null ? null : lastMovement.Receipt();
                bool emergency = DangerLevels.IsEmergency(next.danger);
                bool previousEmergency = DangerLevels.IsEmergency(latest.danger);
                bool combatOwns = activeCombat.Running && !next.combatYieldToEscape;
                next.defenseActive = !combatOwns && next.status == "ready" && (next.defenseActive || emergency || next.tactics != null &&
                    (next.tactics.selected == "face" || next.tactics.selected == "counter")) && next.navigation != null &&
                    (intent != "manual" || CanDefend());
                next.dangerGeneration = latest.dangerGeneration;
                bool emergencyChanged = (latest.defenseActive || previousEmergency) != (next.defenseActive || emergency) ||
                    (next.defenseActive || emergency) && next.danger != null && latest.danger != null &&
                    (next.danger.episode != latest.danger.episode || next.danger.creatureId != latest.danger.creatureId ||
                    next.epoch != latest.epoch || next.slot != latest.slot || next.storySession != latest.storySession);
                if (!combatOwns && emergencyChanged)
                {
                    next.dangerGeneration++;
                    primitiveExecutor.ReconcileTrustedPipeDanger(next, latest.dangerGeneration);
                    if (next.nativeEscapeRun != null && ReferenceEquals(next.nativeEscapeRun, latest.nativeEscapeRun) &&
                        next.nativeEscapeStartedTick == latest.nativeEscapeStartedTick)
                        primitiveExecutor.ReconcileDefenseDanger(next, latest.dangerGeneration);
                    ClearShelterReturn();
                }
                if (!combatOwns && (emergency && emergencyChanged || next.defenseActive && !latest.defenseActive))
                {
                    ObserveInterruptedRoute(next);
                    StopMotionForDanger(next.tick);
                }
                counter.Observe(next);
                if (next.counterPlan != null)
                {
                    var plan = next.counterPlan;
                    var block = primitiveExecutor.TrustedPipeTransfer ? CounterReason.entering_shortcut :
                        encounter.CommitBlock(next, plan.choice == "rescue" ? "rescue" : "counter");
                    if (block == CounterReason.none) block = counter.Plan(next, plan);
                    if (block == CounterReason.none) next.navToss = true;
                    else if (plan.choice == "rescue" && next.combat != null) next.combat.rescueBlock = block.ToString();
                    if (plan.localStrategy && next.counterDecision != null)
                    {
                        if (block == CounterReason.none) next.counterDecision.status = "planned";
                        else next.counterDecision.Reject(block);
                    }
                }
                next.counter = counter.Read(next);
                defenseInput = next.defenseActive ?
                    new Command { x = next.navX, y = next.navY, jump = next.navJump,
                        toss = next.navToss && next.counterPlan == null } : null;
                next.defenseFirstInput = defenseFirstInput;
                next.defenseFirstMove = defenseFirstMove;
                next.breathControl = CanRecoverBreath(next) ||
                    next.defenseActive && next.navigation == "surface_for_air";
#if SLUGCHAT_QA
                if (next.breathControl && huntOrder != null)
                {
                    StopHunt("breath_recovery", next.tick);
                    next.hunt = huntReceipt;
                    next.huntInput = null;
                }
#endif
                if (intent == "manual") behavior = next.breathControl ? "surface_for_air" :
                    defenseInput == null ? "manual" : next.navigation;
                next.behavior = behavior;
                PublishRendezvous(next);
                PublishActionScript(next);
                PublishRouteHazard(next);
                PublishPrimitiveNavigation(next);
                next.combatAction = activeCombat.Read(next);
                var intended = next.appliedInputFinal ? finalIncidentIntended : intendedIncidentInput;
                incidentTimeline.Record(next, InputAt(intended, next, next.tick) ? intended : null,
                    next.appliedInputFinal ? finalInputReceipt : null);
                latest = next;
                publishedAt = Stopwatch.GetTimestamp();
            }
        }

        private static Reply Error(string reason) { return new Reply { error = reason }; }

        internal Reply Request(long client, Command req)
        {
            lock (gate)
            {
                if (req == null) return Error("invalid_request");
                RecheckSoloRebindOwner();
                var menuReply = CheckMenuRoleRequest(client, req);
                if (menuReply != null) return menuReply;
                if (req.op == "chat_send" || req.op == "chat_read" || req.op == "chat_ack")
                    return UnifiedChat(req);
                var spectatorReply = DispatchSoloSpectatorChat(req);
                if (spectatorReply != null) return spectatorReply;
                if (req.op == "action_script_start") return StartActionScript(client, req);
                if (req.op == "action_script_cancel") return CancelActionScript(client, req);
                if (req.op == "actor_presence") return ActorPresence(client, req);
                if (req.op == "companion_shelter_release") return ReleaseCompanionForShelter(req);
                if (req.op == "support_act") return Error("navigation_required");
                if (req.op == "debug_leave")
                {
                    if (req.debugSession != null) debugAgents.Remove(req.debugSession);
                    return new Reply { ok = true };
                }
                var debugAgent = UpdateDebugAgent(req.debugSession);
                if (req.op == "debug_presence")
                    return debugAgent != null ? new Reply { ok = true } : Error("debug_unavailable");
                if (req.op == "context") return new Reply { ok = true, state = ObservedState(),
                    nativeIncidentEvents = incidentTimeline.ReadEvents(latest, req),
                    messages = latest.slot == 2 || fixedActorSlot != 0 ?
                    Array.FindAll(chat.Read(latest.slot, 0), m => m.id <= latest.lastMessage) : new Speech[0] };
                if (req.op == "observe") System.Threading.Interlocked.Increment(ref NavigationGeometry.polls);
                if (req.op == "observe") return new Reply { ok = true, state = ObservedState(),
                    nativeIncidentEvents = incidentTimeline.ReadEvents(latest, req) };
                if (req.op == "incident_timeline")
                {
                    var window = incidentTimeline.Read(latest, req);
                    return window == null ? Error("incident_scope_changed") : new Reply { ok = true, nativeIncidents = window };
                }
#if SLUGCHAT_QA
                if (req.op == "hunt_start" || req.op == "hunt_cancel")
                    return req.op == "hunt_start" && chat.ActiveRendezvous(AgreementSlot) != 0 ?
                        Error("companion_rendezvous") : RequestHunt(client, req);
                if (req.op == "hunt_training_choice") return RequestHuntTrainingChoice(client, req);
#endif
                if (req.op == "shelter_return_hint") return AcceptShelterReturn(client, req);
                if (req.op == "actor_courage" || req.op == "tactical_preference")
                {
                    if (req.epoch != epoch || latest.status != "ready" || req.target != latest.slot ||
                        Stopwatch.GetTimestamp() - publishedAt > Stopwatch.Frequency / 2)
                        return Error("stale_observation");
                    if (req.op == "actor_courage" && !req.courage.HasValue ||
                        req.courage.HasValue && (req.courage.Value < 0 || req.courage.Value > 100))
                        return Error("invalid_courage");
                    var h = latest.habitat;
                    if (latest.sessionMode == "story" && (h == null || String.IsNullOrEmpty(h.campaign)))
                        return Error("actor_identity_changed");
                    if (latest.sessionMode == "story" && !req.tacticalStorySession.HasValue)
                        return Error("stale_story_session");
                    if (latest.sessionMode == "sandbox" &&
                        (h == null || h.campaign != null || !latest.sandboxSessionId.HasValue ||
                         req.expectedSandboxSessionId != latest.sandboxSessionId ||
                         req.tacticalStorySession != latest.storySession))
                        return Error("sandbox_identity_changed");
                    if (latest.sessionMode != "sandbox" && req.expectedSandboxSessionId.HasValue)
                        return Error("actor_identity_changed");
                    if (h == null || h.campaign != req.expectedCampaign ||
                        h.campaign != null && (h.saveSlot != req.expectedSaveSlot || h.seed != req.expectedSeed))
                        return Error("actor_identity_changed");
                    if (req.tacticalStorySession.HasValue && req.tacticalStorySession.Value != latest.storySession)
                        return Error("stale_story_session");
                    if (req.op == "actor_courage")
                        encounter.SetCourage(req.courage.Value, latest);
                    else
                    {
                        bool changesTactics = req.tacticalPreference != null || req.retreatBias != null ||
                            req.loadout != null || req.courage.HasValue;
                        bool missingTactics = !changesTactics && !req.rescueEnabled.HasValue;
                        if (missingTactics || req.tacticalPreference != null && !EncounterPolicy.ValidPreference(req.tacticalPreference))
                            return Error("invalid_tactical_preference");
                        if (req.retreatBias != null && req.retreatBias != "leave_room" &&
                            req.retreatBias != "high_ground" && req.retreatBias != "stay_near_ally")
                            return Error("invalid_retreat_bias");
                        if (req.loadout != null && !EncounterPolicy.ValidLoadout(req.loadout)) return Error("invalid_loadout");
                        if (req.dangerGeneration != latest.dangerGeneration) return Error("stale_danger_generation");
                        bool enableRescueOnly = req.rescueEnabled == true && !changesTactics;
                        if (!enableRescueOnly && (latest.defenseActive || DangerLevels.IsEmergency(latest.danger)))
                            return Error("danger_active");
                        encounter.SetPreference(latest, req.tacticalPreference, req.retreatBias, req.rescueEnabled, req.loadout);
                        if (req.courage.HasValue) encounter.SetCourage(req.courage.Value, latest);
                    }
                    RefreshTactics(latest);
                    return new Reply { ok = true };
                }
                var soloReply = DispatchSoloRequest(client, req);
                if (soloReply != null) return soloReply;
                var dialogueReply = DispatchDialogueRequest(client, req);
                if (dialogueReply != null) return dialogueReply;
                if (req.op == "release")
                {
                    if (owner == client) Clear();
#if SLUGCHAT_QA
                    if (huntOrder != null && huntOrder.client == client) StopHunt("released");
#endif
                    return new Reply { ok = true };
                }
                if (req.op == "navigate") return AcceptNavigation(client, req);
                if (req.op == "combat") return AcceptCombat(client, req);
                bool advanced = req.op == "maneuver";
                if (req.op != "act" && !advanced) return Error("unknown_operation");
                if (req.flatFloor != null || req.corridor != null || req.beamAscent != null || req.motionProfile != null ||
                    req.mobileTarget != null || req.continuousInput)
                    return Error("navigation_required");
                if (ActionScriptRunning) return Error("action_script_running");
#if SLUGCHAT_QA
                if (huntOrder != null) return Error("hunt_active");
#endif
                if (chat.ActiveRendezvous(AgreementSlot) != 0) return Error("companion_rendezvous");
                if (intent != "manual") return Error("companion_" + intent);
                if (!advanced && (req.x < -1 || req.x > 1 || req.y < -1 || req.y > 1 ||
                    req.frames < 1 || req.frames > 80)) return Error("invalid_input");
                long now = Stopwatch.GetTimestamp();
                if (latest.status != "ready") return Error(latest.status);
                if (req.epoch != epoch || req.tick > latest.tick || req.tick < latest.tick - 20 ||
                    now - publishedAt > Stopwatch.Frequency / 2) return Error("stale_observation");
                if (req.dangerGeneration.HasValue && req.dangerGeneration.Value != latest.dangerGeneration)
                    return Error("stale_danger_generation");
                if (req.actionRevision.HasValue && req.actionRevision.Value != actionRevision)
                    return Error("stale_action_revision");
                if (latest.defenseActive || DangerLevels.IsEmergency(latest.danger) && (CanDefend() || advanced))
                    return Error("danger_active");
                if (CanRecoverBreath(latest)) return Error("breath_recovery_active");
                if (UsesEquipmentInput(req) && !ValidEquipmentInput(req, latest))
                    return Error("equipment_unavailable");
                if ((req.forageThrowItem != null || req.forageThrowTarget != null) && !ValidForageThrow(req, latest))
                    return Error("forage_throw_unavailable");
                if (owner != client && owner != 0 && now < deadline) return Error("slot_busy");
                if (req.routeIntent != null && !RouteHazards.Valid(req.routeIntent, latest)) return Error(RouteHazards.Invalid);
                Maneuver nextMovement = null;
                if (advanced)
                {
                    string reason = Maneuver.CheckStart(latest, req);
                    if (reason != null) return Error(reason);
                    nextMovement = new Maneuver(nextId + 1, latest, req, req.bank, req.height,
                        req.bank.HasValue ? "exploration" : null);
                    req.avoidDanger = true;
                }
                if (GuardManualRoute(req) && CheckRoute(req, req, false) != null) return RefuseOccupiedRoute();
                if ((solo || req.avoidDanger) && BlocksBeamInput(req)) return Error("beam_exit_occupied");
                ClearRouteHazardOnMovement(req);
                if (movement != null) movement.Interrupt("superseded");
                if (activeCombat.Running) ExitCombat("interrupted", "cancelled", latest.tick);
                primitiveExecutor.Interrupt("superseded", latest.tick);
                movement = nextMovement;
                if (advanced) lastMovement = movement;
                owner = client;
                deadline = now + (advanced ? 4 : 2) * Stopwatch.Frequency;
                action = req;
                remaining = req.frames;
                activeId = ++nextId;
                if (TraceDecisions || TraceRoutes)
                {
                    if (debugDecision != null) debugDecision.ended = true;
                    string summary = !String.IsNullOrWhiteSpace(req.text) && req.text.Length <= 220 &&
                        !Array.Exists(req.text.ToCharArray(), Char.IsControl) ? req.text : null;
                    debugDecision = new DebugDecision { id = activeId, epoch = epoch, tick = latest.tick,
                        room = latest.room, summary = summary, input = req,
                        route = TraceRoutes && req.debugRoute != null && req.debugRoute.ValidFor(latest) ? req.debugRoute : null };
                    if (debugAgent != null) debugAgent.decision = debugDecision;
                }
                return new Reply { ok = true, id = activeId };
            }
        }

        internal bool HasOwner
        {
#if SLUGCHAT_QA
            get { lock (gate) { return MenuInputAuthorized() && (huntOrder != null || intent != "manual" &&
#else
            get { lock (gate) { return MenuInputAuthorized() && (intent != "manual" &&
#endif
                    (intent != "rendezvous" || chat.ActiveRendezvous(AgreementSlot) == activeRendezvous) || defenseInput != null && CanDefend() ||
                    activeCombat.Running || CanRecoverBreath(latest) || primitiveExecutor.EnteringPipe ||
                    owner != 0 && Stopwatch.GetTimestamp() < deadline); } }
        }

        internal Observation LastPublished { get { lock (gate) return latest; } }

        internal bool YieldRetreat(Observation frame, EscapeRun run)
        {
            lock (gate)
            {
                if (primitiveExecutor.TrustedPipeTransfer || primitiveExecutor.EnteringPipe) return false;
                if (!primitiveExecutor.Running) return true;
                var r = primitiveExecutor.Read();
                if (r.epoch != frame.epoch || r.room != frame.room || !run.OwnsNavigation(frame, r)) return false;
                primitiveExecutor.Interrupt("stable_support_handoff", frame.tick);
                return true;
            }
        }

        internal bool BeginEscapeHandoff(Observation frame)
        {
            lock (gate)
            {
                // Entry can first be visible on the same frame as the threat.
                primitiveExecutor.Observe(frame);
                StopPrimitiveForDanger(frame.tick);
                return primitiveExecutor.TrustedPipeTransfer;
            }
        }

        private void StopMotionForDanger(long tick)
        {
            if (activeCombat.Running) ExitCombat("interrupted", "defense_takeover", tick);
            remaining = 0;
            if (movement != null) movement.Interrupt("danger");
            if (debugDecision != null && debugDecision.id == activeId) debugDecision.ended = true;
            StopPrimitiveForDanger(tick);
        }

        private void StopPrimitiveForDanger(long tick)
        {
            if (primitiveExecutor.Running && primitiveExecutor.Source != "defense" && !primitiveExecutor.TrustedPipeTransfer)
                primitiveExecutor.Interrupt("danger_preempted", tick);
        }

        private void YieldEscapeToCounter()
        {
            primitiveExecutor.Interrupt("counter_preempted", latest.tick);
            if (latest.nativeEscapeRun != null) latest.nativeEscapeRun.YieldNavigationToCounter(latest.tick);
            latest.nativeNavigation = null;
            latest.nativeNavigationPlan = null;
            latest.nativeNavigationSource = null;
            latest.nativeDefenseRequestedTick = null;
        }

        private void NoteDefenseConsumption(Command input)
        {
            var receipt = new DefenseInputReceipt { tick = latest.tick + 1, epoch = latest.epoch,
                generation = latest.dangerGeneration, episode = latest.danger.episode, slot = latest.slot,
                room = latest.room, x = input.x, y = input.y, jump = input.jump, toss = input.toss };
            if (defenseFirstInput == null || defenseFirstInput.generation != receipt.generation)
                defenseFirstInput = receipt;
            if ((input.x != 0 || input.y != 0 || input.jump) &&
                (defenseFirstMove == null || defenseFirstMove.generation != receipt.generation))
                defenseFirstMove = receipt;
        }

        internal long AppliedPassageAction
        {
            get { lock (gate) return consumed != null && (consumed.x != 0 || consumed.y != 0) ? consumedAction : 0; }
        }

#if SLUGCHAT_QA
        internal long AppliedTossAction
        {
            get { lock (gate) return consumed != null && consumed.toss ? consumedAction : 0; }
        }

#endif
        internal Command ConsumedInput
        {
            get { lock (gate) return consumed; }
        }

        // Only the target player's native input read consumes a frame.
        internal Command ReadInput() { return ReadRouteCheckedInput(null); }

        internal Command ReadRouteCheckedInput(Func<RouteIntent, bool, RouteHazardObservation> liveRouteHazard,
            Func<RouteHazardObservation, Command> recoverRoute = null,
            Func<PrimitiveExecutor, Observation, Command> navigate = null)
        {
            lock (gate)
            {
                consumedAction = 0;
#if SLUGCHAT_QA
                qaRiskSample = null;
#endif
                if (!MenuInputAuthorized())
                {
                    primitiveExecutor.Interrupt("menu_authorization", latest.tick);
                    return RecordInput("input_lock", "menu_authorization", Neutral);
                }
                bool surface = CanRecoverBreath(latest);
#if SLUGCHAT_QA
                if (!surface && !HuntAllowsDefense() && OwnsHuntInput(latest.huntInput)) return ReadHuntInput();
#endif
                if (!activeCombat.Running && (defenseInput != null && (intent != "manual" || CanDefend()) ||
                    DangerLevels.IsEmergency(latest.danger) && CanDefend()))
                {
                    StopMotionForDanger(latest.tick);
                    if (primitiveExecutor.TrustedPipeTransfer)
                    {
                        string pipeSource = primitiveExecutor.Source == "defense" ? "defense" : "primitive_navigation";
                        string pipePhase = primitiveExecutor.ContinuingPipe ? "pipe_egress" : "pipe_transfer";
                        var pipeInput = ReadPrimitiveContinuation(latest, navigate, liveRouteHazard, recoverRoute,
                            retreat: pipeSource == "defense");
                        return RecordInput(pipeSource, pipePhase, pipeInput);
                    }
                    // A new defensive lease can precede the first terrain plan.
                    bool hasDefenseNavigation = latest.nativeNavigation != null && latest.nativeNavigationSource == "defense";
                    var counterInput = counter.Take(latest);
                    if (counterInput == null)
                    {
                        var defenseBlock = defenseInput == null || hasDefenseNavigation || latest.nativeRouteIntent == null ? null :
                            CheckRoute(null, defenseInput, true, live: liveRouteHazard, retreat: true);
                        if (defenseBlock != null) return HoldForRoute(recoverRoute, defenseBlock);
                        bool defensiveMovement = hasDefenseNavigation || defenseInput != null &&
                            (defenseInput.x != 0 || defenseInput.y != 0 || defenseInput.jump);
                        if (!defensiveMovement && (RouteRecoveryActive() ||
                            latest.routeHazard != null && latest.routeHazard.airborne &&
                            !latest.routeHazard.finishAirborneEdge && RouteHazards.Airborne(latest)))
                            return HoldForRoute(recoverRoute, latest.routeHazard);
                        if (defensiveMovement) routeRecovery = null;
                    }
                    var aimInput = counterInput == null ? latest.encounterAimInput : null;
                    if (aimInput != null)
                    {
                        var aimBlock = latest.verifyEncounterAim == null ? CounterReason.invalid_plan : latest.verifyEncounterAim();
                        if (aimBlock != CounterReason.none)
                        {
                            latest.counterDecision = latest.counterDecision.Copy();
                            latest.counterDecision.Reject(aimBlock);
                            incidentTimeline.RecordCounter(latest);
                            aimInput = null;
                        }
                    }
                    if (counterInput != null || aimInput != null)
                    {
                        YieldEscapeToCounter();
                        if (aimInput != null && latest.applyEncounterAim != null)
                        {
                            var prepare = latest.applyEncounterAim;
                            latest.applyEncounterAim = null;
                            prepare();
                        }
                    }
                    var navigationInput = counterInput == null && aimInput == null && hasDefenseNavigation ?
                        ReadPrimitiveInput(latest, latest.nativeNavigation, "defense",
                            latest.nativeNavigationRetreat, latest.nativeNavigationPlan, navigate,
                            live: liveRouteHazard, recover: recoverRoute) : null;
                    // An unfinished search has no route to execute. Keep any
                    // current native defensive response, subject to the same live check.
                    if (navigationInput != null && primitiveExecutor.AwaitingSearch && defenseInput != null &&
                        (defenseInput.x != 0 || defenseInput.y != 0 || defenseInput.jump))
                    {
                        var block = latest.nativeRouteIntent == null ? null :
                            CheckRoute(null, defenseInput, true, live: liveRouteHazard, retreat: true);
                        if (block != null) return HoldForRoute(recoverRoute, block);
                        navigationInput = null;
                    }
                    consumed = counterInput ?? aimInput ?? navigationInput ?? defenseInput ?? Neutral;
                    if (defenseInput != null) NoteDefenseConsumption(consumed);
                    string source = counterInput != null ? "defensive_counter" : "defense";
                    bool counterAbandoned = counterInput == null && latest.navigation == "danger_counter";
                    bool aimAbandoned = aimInput == null && latest.encounterAimInput != null;
                    string reason = aimInput != null && aimInput.x != 0 ? "danger_face_threat" :
                        counterAbandoned || aimAbandoned ? "danger_retreat" : latest.navigation;
                    if (reason == "surface_for_air" && consumed == defenseInput) appliedBreathTick = latest.tick + 1;
                    return RecordInput(source, defenseInput == null ? "danger_pending_plan" : reason, consumed);
                }
                if (surface)
                {
                    if (activeCombat.Running) ExitCombat("interrupted", "defense_takeover", latest.tick);
                    if (!primitiveExecutor.ContinuingPipe) primitiveExecutor.Interrupt("breath_recovery", latest.tick);
                    // Cancel the old pulse so surfacing never counts as its application or replays it afterwards.
                    remaining = 0;
                    routeRecovery = null;
                    if (movement != null && movement.Running) movement.Interrupt("breath_recovery");
                    if (debugDecision != null && debugDecision.id == activeId) debugDecision.ended = true;
                    applied = 0;
                    consumed = BreathInput(latest, 0);
                    appliedBreathTick = latest.tick + 1;
                    return RecordInput("breath", "surface_for_air", consumed);
                }
#if SLUGCHAT_QA
                if (HuntInteraction() && OwnsHuntInput(latest.huntInput))
                {
                    return ReadHuntInput();
                }
#endif
                if (primitiveExecutor.ContinuingPipe)
                {
                    var egress = ReadPrimitiveContinuation(latest, navigate, liveRouteHazard, recoverRoute);
                    return RecordInput("primitive_navigation", "pipe_egress", egress);
                }
                if (activeCombat.Running)
                {
                    if (latest.combatInput != null)
                    {
                        consumed = latest.combatInput;
                        consumedAction = latest.combatActionId;
                        return RecordInput("combat", latest.combatPhase ?? "aiming", consumed);
                    }
                    if (latest.nativeNavigation != null && latest.nativeNavigationSource == "combat")
                    {
                        var combatNav = ReadPrimitiveInput(latest, latest.nativeNavigation, "combat", false, null,
                            navigate, activeCombat.ActiveId, liveRouteHazard, recoverRoute);
                        return RecordInput("primitive_navigation", "combat", combatNav);
                    }
                    return RecordInput("combat", latest.combatPhase ?? "positioning", Neutral);
                }
                if (latest.nativeNavigation != null)
                {
                    if (intent == "rendezvous" && activeRendezvous != chat.ActiveRendezvous(AgreementSlot))
                    {
                        primitiveExecutor.Interrupt("rendezvous_inactive", latest.tick);
                        return RecordInput("idle", "rendezvous_inactive", null);
                    }
                    var nativeInput = ReadPrimitiveInput(latest, latest.nativeNavigation, latest.nativeNavigationSource ?? intent,
                        latest.nativeNavigationRetreat, latest.nativeNavigationPlan, navigate,
                        live: liveRouteHazard, recover: recoverRoute);
                    if (intent == "rendezvous" && activeRendezvous == chat.ActiveRendezvous(AgreementSlot))
                        NoteRendezvousConsumption(latest, nativeInput);
                    else if (intent != "manual") NoteAgreementConsumption(nativeInput);
                    return RecordInput("primitive_navigation", latest.nativeNavigationSource ?? intent, nativeInput);
                }
                if (RouteRecoveryActive()) return HoldForRoute(recoverRoute, null);
#if SLUGCHAT_QA
                if (OwnsHuntInput(latest.huntInput)) return ReadHuntInput();
#endif
                if (intent != "manual")
                {
                    var planned = intent == "rendezvous" ? latest.rendezvousInput : companionInput;
                    var companionBlock = CheckRoute(null, planned, true, null, liveRouteHazard);
                    if (companionBlock != null)
                    {
                        return HoldForRoute(recoverRoute, companionBlock);
                    }
                    if (BlocksBeamInput(planned))
                    {
                        consumed = Neutral;
                        return RecordInput("idle", "beam_exit_occupied", consumed);
                    }
                    if (intent == "rendezvous")
                    {
                        if (activeRendezvous != chat.ActiveRendezvous(AgreementSlot))
                            return RecordInput("idle", "rendezvous_inactive", null);
                        consumed = latest.rendezvousPlan == activeRendezvous ? latest.rendezvousInput ?? Neutral : Neutral;
                        NoteRendezvousConsumption(latest, consumed);
                        return RecordInput("rendezvous", latest.rendezvousReason, consumed);
                    }
                    consumed = companionInput;
                    NoteAgreementConsumption(consumed);
                    return RecordInput(intent, latest.navigation ?? latest.behavior, consumed);
                }
                consumed = null;
                if (owner == 0) return RecordInput("idle", "no_input_lease", null);
                if (ActionScriptRunning)
                {
                    var planned = actionScript.PlannedInput;
                    var scriptBlock = !actionScript.AwaitingArrival && ScriptUsesTravel(planned) ?
                        CheckRoute(null, planned, false, actionScript.Id, liveRouteHazard) : null;
                    if (scriptBlock != null)
                    {
                        InterruptActionScript(RouteHazards.Blocked, latest);
                        action = new Command { avoidDanger = true };
                        remaining = 0;
                        return HoldForRoute(recoverRoute, scriptBlock);
                    }
                    return RecordInput("action_script", null, ReadActionScript());
                }
                if (Stopwatch.GetTimestamp() >= deadline)
                {
                    Clear("time_limit");
                    return RecordInput("idle", "time_limit", null);
                }
                if (action.dangerGeneration.HasValue && action.dangerGeneration.Value != latest.dangerGeneration)
                {
                    Clear("stale_danger_generation");
                    return RecordInput("idle", "stale_danger_generation", null);
                }
                if (UsesEquipmentInput(action) && !ValidEquipmentInput(action, latest))
                {
                    Clear("equipment_unavailable");
                    return RecordInput("idle", "equipment_unavailable", null);
                }
                if (action.navigation != null)
                    return RecordInput("primitive_navigation", "navigation",
                        ReadPrimitiveInput(latest, action.navigation, "navigation", false, null, navigate, activeId,
                            liveRouteHazard, recoverRoute));
                if ((action.forageThrowItem != null || action.forageThrowTarget != null) && !ValidForageThrow(action, latest))
                {
                    Clear("forage_throw_unavailable");
                    return RecordInput("idle", "forage_throw_unavailable", null);
                }
                var manualBlock = GuardManualRoute(action) && (movement != null ? movement.Running :
                    remaining > 0) ?
                    CheckRoute(action, action, false, activeId, liveRouteHazard) : null;
                if (manualBlock != null)
                {
                    InterruptRoute(latest.tick);
                    return HoldForRoute(recoverRoute, manualBlock);
                }
                if ((solo || action.avoidDanger) && BlocksBeamInput(action))
                {
                    remaining = 0;
                    return RecordInput("idle", "beam_exit_occupied", Neutral);
                }
                Command input;
                if (movement != null)
                {
                    input = movement.Next(latest);
                    if (input == null) return RecordInput("idle", "maneuver_ended", Neutral);
                }
                else
                {
                    if (remaining <= 0) return RecordInput("idle", "input_frames_complete", Neutral);
                    remaining--;
                    input = action;
                    if (input == null) return RecordInput("idle", "dry_corridor_unavailable", Neutral);
                }
                applied = activeId;
                consumedAction = activeId;
                if (debugDecision != null && debugDecision.id == applied) debugDecision.applied = true;
                consumed = input;
                return RecordInput(movement == null ? "command" : "maneuver", null, input);
            }
        }

        private static bool UsesEquipmentInput(Command input)
        {
            return input.equipmentPickup != null || input.equipmentDropItem != null ||
                input.equipmentDropKind != null || input.equipmentDropHand.HasValue || input.equipmentRecoverFrom != null;
        }

        private static bool ValidEquipmentInput(Command input, Observation frame)
        {
            var h = frame.habitat;
            bool placing = input.equipmentDropItem != null;
            if (frame.slot != 1 || !frame.soloAvailable || frame.room != frame.viewRoom || frame.carried ||
                frame.defenseActive || frame.danger != null || h == null || h.doorClosing ||
                input.op != "act" || input.frames > 3 || input.x != 0 || input.y != 0 || input.toss || input.jump ||
                input.corridor != null || input.flatFloor != null || (input.equipmentPickup != null) == placing ||
                input.equipmentRecoverFrom != null && input.equipmentPickup == null ||
                placing != (input.equipmentDropKind != null) || placing != input.equipmentDropHand.HasValue)
                return false;
            if (input.equipmentPickup != null)
                return input.pickup && frame.itemPickupCandidateKnown && frame.itemPickupCandidate == input.equipmentPickup &&
                    h.rainTicks > 0 && h.visible != null && Array.Exists(h.visible, mark => mark.kind == "item" &&
                        mark.itemId == input.equipmentPickup &&
                        (input.equipmentRecoverFrom == null ? mark.equipmentPickable == true :
                         mark.itemType == "Spear" && mark.forageEmbeddedIn == input.equipmentRecoverFrom));
            if (input.pickup || !frame.grounded || frame.heldItems == null || frame.submersion > .1f || frame.breathControl ||
                frame.supportNavigation != null || frame.routeHazard != null || h.gate || frame.animation != "None" ||
                Math.Abs(frame.vx) > 2.5f || Math.Abs(frame.vy) > 2.5f ||
                frame.appliedInput != null && frame.appliedInput.HasKeyPress ||
                frame.inputLease != null && frame.inputLease.remaining > 0) return false;
            return Array.Exists(frame.heldItems, item => item.itemId == input.equipmentDropItem &&
                item.hand == input.equipmentDropHand && (frame.equipmentPlacementSupported
                    ? item.placementAllowed && item.carryValue == input.equipmentDropKind
                    : item.itemType == "Rock" && input.equipmentDropKind == "expendable"));
        }
        private static readonly Command Neutral = new Command();

        private static bool ValidForageThrow(Command input, Observation frame)
        {
            return input.forageThrowItem != null && input.forageThrowTarget != null && input.op == "act" &&
                input.frames <= 2 && input.toss && !input.jump && !input.pickup && input.y == 0 && Math.Abs(input.x) == 1 &&
                input.flatFloor == null && input.corridor == null && frame.slot == 1 && frame.soloAvailable &&
                frame.room == frame.viewRoom && !frame.carried && !frame.defenseActive && frame.danger == null &&
                frame.submersion <= .1f && frame.habitat != null && !frame.habitat.doorClosing &&
                frame.heldItems != null && Array.Exists(frame.heldItems, item => item.itemId == input.forageThrowItem &&
                    item.throwable && (item.itemType == "Rock" || item.itemType == "Spear")) &&
                frame.habitat.visible != null && Array.Exists(frame.habitat.visible, mark =>
                    (mark.kind == "food" || mark.forageEligible == true) && mark.itemId == input.forageThrowTarget);
        }
    }
}
