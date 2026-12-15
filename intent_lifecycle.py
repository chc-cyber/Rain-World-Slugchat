"""Own binding, pause, continuation and release for one solo actor."""

import asyncio
from contextlib import AsyncExitStack, asynccontextmanager, suppress
from time import monotonic
from uuid import uuid4
from companion_context import solo_gate_scene, solo_goal_profile, solo_goal_scene
from forage_controller import ForageController
from journey_memory import story_identity
from planner_wait import decision_read


def ready_solo_body(state):
    return (state.get("slot") == 1 and state["status"] == "ready" and not state.get("carried")
            and (solo_goal_scene(state) or solo_gate_scene(state)))


def attachable_solo_body(state):
    return (state.get("status") == "no_p2" and state.get("slot") == 2 or
            state.get("sessionMode") == "story" and state.get("menuSoloAuthorized") is True and ready_solo_body(state))


async def observe_solo_slot(game, story, *, identity=None, attempts=20):
    for _ in range(attempts):
        state = await game.observe()
        if (state.get("slot") == 1 or state.get("storySession") != story
                or identity is not None and solo_goal_profile(state) != identity):
            break
        await asyncio.sleep(.05)
    return state


def matches_native_resume(state, identity, request, receipt):
    previous = request["previousStorySession"]
    return (receipt.get("status") == "resumed" and receipt.get("id") == request["id"]
            and receipt.get("previousStorySession") == previous and receipt.get("storySession") == previous + 1
            and state.get("storySession") == previous + 1 and state.get("slot") == 1
            and receipt.get("previousCycle") == request["previousCycle"] and receipt.get("cycle") == request["expectedCycle"]
            and solo_goal_profile(state) == identity
            and (state["status"] != "ready" or story_identity(state) == identity
                 and state["habitat"].get("cycle") == receipt["cycle"]))


class IntentLifecycle:
    def solo_pause_scope(self, state, story_session, epoch):
        if state.get("storySession") != story_session or state.get("epoch") != epoch:
            return "stale_solo_observation"
        identity = solo_goal_profile(state)
        if identity is None or self.binding != (identity, story_session) or state.get("slot") != 1:
            return "solo_binding_required"
        if (self.cycle_lifecycle or {}).get("status") == "continuing":
            return "cycle_resume_in_progress"
        return None

    async def pause_solo(self, state, goal_id):
        if self.solo_pause is not None:
            if self.solo_paused and (self.solo_pause["goalId"] == goal_id
                                     or goal_id is None and self.solo_pause.get("localForage")):
                return dict(self.solo_pause)
            return {"status": "rejected", "reason": "solo_goal_changed"}
        goal = self.event or {}
        local = self.local_forage_goal if goal.get("status") != "accepted" else None
        if local and goal_id in (None, local["goalId"]):
            goal, goal_id = local, local["goalId"]
        current = goal.get("goalId") if goal.get("status") == "accepted" else None
        if current != goal_id or (current is not None and (goal["actor"], goal["storySession"]) != self.binding):
            return {"status": "rejected", "reason": "solo_goal_changed"}
        self.solo_pause = {"status": "paused", "pauseId": uuid4().hex, "goalId": goal_id,
                           "storySession": state["storySession"], "epoch": state["epoch"], "tick": state["tick"]}
        if local:
            self.solo_pause["localForage"] = True
            self.remember_terminal({**local, "status": "interrupted", "reason": "player_paused", "evidence": {}}, state)
        # Stop accepting actions before waiting for the old socket owners to exit.
        manual = self.manual_motion
        if manual is not None and not manual.done():
            manual.cancel()
        await self.stop_cycle_worker(state, reason="player_paused", keep_solo_pause=True)
        if manual is not None and not manual.done():
            await asyncio.gather(manual, return_exceptions=True)
        self.trace("solo_goal_paused", state, goalId=goal_id, pauseId=self.solo_pause["pauseId"])
        return dict(self.solo_pause)

    async def stop_motion_worker(self):
        if worker := self.worker:
            worker.cancel()
            drained = asyncio.gather(worker, return_exceptions=True)
            cancelled = False
            while not drained.done():
                try:
                    await asyncio.shield(drained)
                except asyncio.CancelledError:
                    cancelled = True
            self.worker = None
            if cancelled:
                raise asyncio.CancelledError

    @asynccontextmanager
    async def replacement_window(self):
        """Release native input while retaining the old command until validation succeeds."""
        previous = self.resident_command
        accepting_next = self.accepting_next_exit
        self.motion_replacing = True
        try:
            await self.stop_motion_worker()
            yield
        finally:
            self.motion_replacing = False
            if previous is not None and self.resident_command is previous and self.event is previous[0]:
                # The old command keeps its original scope, deadline, goal ID and completion future.
                self.accepting_next_exit = accepting_next
                if self.pending.empty():
                    self.pending.put_nowait(previous)
            self.ensure_worker()

    def forget_motion(self, state, reason, *, pending=None):
        self.retire_goal(state, reason=reason)
        if self.task and not self.task.done():
            self.task.cancel()
        self.task = self.event = None
        self.resident_command = None
        self.goal_recovery = self.goal_continuation = None
        self.pending = pending if pending is not None else asyncio.Queue(maxsize=1)

    async def retire_motion(self, state, reason):
        await self.stop_motion_worker()
        self.forget_motion(state, reason)

    async def stop_cycle_worker(self, state=None, reason="story_session_changed", *, keep_solo_pause=False):
        await self.retire_motion(state, reason)
        if not keep_solo_pause:
            self.solo_pause = None
        self.clear_cycle_actions()

    def clear_cycle_actions(self):
        self.clear_offers()
        self.offer_generations.clear()
        self.reset_cycle_state()
        self.revision += 1
        self.signal_survival_change()

    def reset_cycle_state(self):
        self.follow_commitment = None
        self.local_active = False
        self.survival_status = self.failed_return = None
        self.intent_phase = None
        self.intent_requests = {}
        self.accepting_next_exit = False
        self.queued_exit = None
        self.local_food_scope = None
        self.tried_local_food = set()
        self.forage_controller = ForageController()
        self.forage_strategy = None
        self.idle_forage_policy = None
        self.idle_return_attempt = None
        self.idle_forage_retry_at = 0
        self.local_forage_goal = self.local_forage_status = None
        self.local_forage_terminal = None
        self.visit_only_shelter = None
        self.guard = self.guard_tick = None
        self.planner = self.planner_scope = None
        self.companion_planner = self.companion_planner_scope = None

    async def decision_observe(self, game):
        state = await self.rebind_solo_observation(game, await decision_read(game.observe))
        return await self.actor_profile.restore_actor_profile(game, state, self.binding)

    async def decision_context(self, game):
        packet = await decision_read(lambda: game.request("context"))
        state = await self.rebind_solo_observation(game, packet["state"])
        if await self.actor_profile.restore_actor_profile(game, state, self.binding) is not packet["state"]:
            packet = await decision_read(lambda: game.request("context"))
        return packet

    async def maintain_menu_solo(self, game):
        binding = self.binding
        if not self.follow_menu_p1 or binding is None:
            return
        state = await game.observe()
        if not self.follow_menu_p1 or self.binding != binding:
            return
        identity, previous = binding
        profile, story = solo_goal_profile(state), state.get("storySession")
        game_pid = game.game_pid
        game_changed = game_pid is not None and self.menu_p1_game_pid not in (None, game_pid)
        if game_changed or profile is not None and profile != identity:
            async with self.settlement_lock:
                if self.binding == binding:
                    await self.release_actor_locked()
            return
        if game_pid is not None:
            self.menu_p1_game_pid = game_pid
        if (not state.get("menuSoloAuthorized") or type(story) is not int or type(previous) is not int
                or story <= previous):
            return
        if state.get("soloRebind") or (self.cycle_lifecycle or {}).get("status") == "continuing":
            await self.rebind_solo_observation(game, state)
            return
        unbound = attachable_solo_body(state)
        pending = self.menu_p1_attach_story == story and state.get("slot") == 1
        if profile != identity or not (pending or unbound and monotonic() >= self.menu_p1_retry_at):
            return
        async with self.settlement_lock:
            if not self.follow_menu_p1 or self.binding != binding:
                return
            await self.stop_cycle_worker(state)
            state = await game.observe()
            if (not self.follow_menu_p1 or solo_goal_profile(state) != identity
                    or state.get("storySession") != story or state.get("soloRebind")):
                return
            if attachable_solo_body(state):
                self.menu_p1_retry_at = monotonic() + 1
                self.menu_p1_attach_scope = identity, story
                self.trace("p1_attach_requested", state, previousStorySession=previous)
                try:
                    await game.request("solo_control", epoch=state["epoch"], enabled=True)
                except ValueError:
                    self.menu_p1_attach_scope = None
                    raise
            elif not (self.menu_p1_attach_story == story and state.get("slot") == 1):
                return
            state = await observe_solo_slot(game, story, identity=identity, attempts=10)
            if state.get("slot") != 1 or (solo_goal_profile(state), state.get("storySession")) != (identity, story):
                return
            if self.follow_menu_p1 and ready_solo_body(state):
                receipt = {"status": "resumed", "previousStorySession": previous, "storySession": story,
                           "tick": state["tick"], "cycle": state["habitat"].get("cycle")}
                self.complete_solo_attachment(state, identity, receipt, mode="same_save_attach")
            else:
                await game.request("solo_control", epoch=state["epoch"], enabled=False)
                self.menu_p1_attach_scope = None

    def complete_solo_attachment(self, state, identity, receipt, *, mode=None):
        self.binding = identity, receipt["storySession"]
        self.menu_p1_attach_scope = None
        self.cycle_lifecycle = {**receipt, "room": state["room"], "epoch": state["epoch"],
                                "survivalAuthorized": self.survival_enabled, "goalDriven": self.goal_driven}
        if mode is not None:
            self.cycle_lifecycle["mode"] = mode
        if mode == "same_save_attach":
            receipt = self.cycle_lifecycle
        else:
            self.clear_cycle_actions()
        self.trace("cycle_resumed", state, receipt=receipt)
        if self.survival_enabled:
            self.ensure_worker()

    async def rebind_solo_observation(self, game, state):
        binding = self.binding
        if not binding or type(binding[1]) is not int:
            return state
        menu_solo = getattr(self.backend._menu_agent, "enabled", False) and state.get("menuSoloAuthorized")
        if menu_solo and not self.follow_menu_p1:
            return state
        lifecycle = self.cycle_lifecycle or {}
        if state.get("storySession") == binding[1]:
            if (state.get("status") == "no_p2" and lifecycle.get("mode") == "rebind"
                    and lifecycle.get("status") == "resumed" and state.get("soloRebind")):
                return await game.observe()
            return state
        if lifecycle.get("status") == "continuing" and lifecycle.get("mode") != "rebind":
            return state
        offer = state.get("soloRebind") or {}
        pending = lifecycle.get("status") == "continuing" and lifecycle.get("mode") == "rebind"
        ready_receipt = (state.get("cycleLifecycle") or {}).get("reason") == "settlement_already_advanced"
        if not (offer or pending and ready_receipt):
            if pending:
                self.cycle_lifecycle = {**lifecycle, "status": "interrupted", "reason": "native_rebind_unavailable"}
            return state
        async with self.settlement_lock:
            if self.binding != binding:
                return await game.observe()
            if menu_solo and not self.follow_menu_p1:
                return state
            identity, previous = binding
            lifecycle = self.cycle_lifecycle or {}
            if lifecycle.get("status") == "continuing" and lifecycle.get("mode") != "rebind":
                return state
            if (lifecycle.get("mode") == "rebind" and lifecycle.get("status") == "interrupted"
                    and lifecycle.get("id") == offer.get("id")):
                return state
            if not ready_receipt:
                step = {"death_retry": 0, "shelter_closed": 1}.get(offer.get("reason"))
                if (step is None or type(offer.get("id")) is not int or offer["id"] <= 0
                        or offer.get("previousStorySession") != previous or offer.get("storySession") != previous + 1
                        or state.get("storySession") != previous + 1 or type(offer.get("previousCycle")) is not int
                        or offer.get("cycle") != offer["previousCycle"] + step or not attachable_solo_body(state)
                        or state.get("soloAvailable") and solo_goal_profile(state) != identity
                        or offer.get("status") not in ("waiting", "available")):
                    if lifecycle.get("mode") == "rebind" and lifecycle.get("status") == "continuing":
                        self.cycle_lifecycle = {**lifecycle, "status": "interrupted", "reason": "native_resume_scope_changed"}
                    return state
                lifecycle = {"status": "continuing", "mode": "rebind", "reason": "settlement_already_advanced",
                             "id": offer["id"], "previousStorySession": previous, "storySession": previous + 1,
                             "previousCycle": offer["previousCycle"], "expectedCycle": offer["cycle"]}
                self.cycle_lifecycle = lifecycle
                if offer["status"] == "waiting" or solo_goal_profile(state) != identity:
                    return state
                await self.stop_cycle_worker(state)
                await self.close_resume_bridge()
                try:
                    reply = await game.request("solo_rebind", epoch=state["epoch"], resumeId=offer["id"],
                                               expectedCampaign=identity[0], expectedSaveSlot=identity[1], expectedSeed=identity[2])
                except ValueError as error:
                    reason = str(error)
                    if reason != "solo_rebind_unavailable":
                        self.cycle_lifecycle = {**lifecycle, "status": "interrupted", "reason": reason}
                    return await game.observe()
                if reply.get("id") != offer["id"]:
                    self.cycle_lifecycle = {**lifecycle, "status": "interrupted", "reason": "native_resume_receipt_mismatch"}
                    return state
                state = await observe_solo_slot(game, previous + 1)
            receipt = state.get("cycleLifecycle") or {}
            if state.get("status") != "ready" or state.get("slot") != 1:
                return state
            same_actor = (state.get("storySession") == previous + 1 and solo_goal_profile(state) == identity
                          and story_identity(state) == identity)
            if (lifecycle.get("mode") != "rebind" or receipt.get("reason") != "settlement_already_advanced"
                    or not matches_native_resume(state, identity, lifecycle, receipt)):
                self.cycle_lifecycle = {**lifecycle, "status": "interrupted", "reason": "native_resume_receipt_mismatch"}
                if (same_actor and lifecycle.get("mode") == "rebind" and receipt.get("id") == lifecycle.get("id")
                        and receipt.get("reason") == "settlement_already_advanced"):
                    with suppress(ValueError):
                        await game.request("solo_control", epoch=state["epoch"], enabled=False)
                        return await game.observe()
                return state
            self.complete_solo_attachment(state, identity, receipt, mode="rebind")
            return state

    async def close_resume_bridge(self):
        stack = self.resume_stack
        self.resume_stack = self.resume_game = None
        if stack:
            with suppress(OSError):
                await stack.aclose()

    async def request_cycle_resume(self, state, identity, previous, *, abandon_since=None):
        created = self.resume_game is None
        try:
            if created:
                self.resume_stack = AsyncExitStack()
                self.resume_game = await self.resume_stack.enter_async_context(self.backend.connected())
            reply = await self.resume_game.request(
                "solo_continue", epoch=state["epoch"], text=state["status"], enabled=True,
                expectedCampaign=identity[0], expectedSaveSlot=identity[1], expectedSeed=identity[2],
                **({"abandonCycle": True, "expectedRestrainedSince": abandon_since}
                   if abandon_since is not None else {}))
        except (OSError, TimeoutError):
            await self.close_resume_bridge()
            raise
        except asyncio.CancelledError:
            await self.close_resume_bridge()
            raise
        except ValueError:
            if created:
                await self.close_resume_bridge()
            raise
        if not reply.get("id"):
            await self.close_resume_bridge()
            raise ValueError("solo_resume_scope_unavailable")
        cycle = state["soloSettledCycle"]
        won = bool(state.get("soloSettlementWon") or state["status"] in ("sleep_screen", "dream_screen"))
        request = {"status": "continuing", "id": reply["id"], "previousStorySession": previous,
                   "previousCycle": cycle, "expectedCycle": cycle + int(won)}
        if abandon_since is not None:
            request["abandonCycle"] = True
        self.cycle_lifecycle = request
        # The accepted native ticket is durable across menu changes. Revoke the
        # old worker and its socket before creating a worker for the new body.
        try:
            await self.stop_cycle_worker(state)
        except asyncio.CancelledError:
            self.cycle_lifecycle = None
            await self.close_resume_bridge()
            raise
        self.resume_task = asyncio.create_task(self.watch_cycle_resume(identity, request))
        return request

    async def watch_cycle_resume(self, identity, request):
        reason, state = "native_resume_timeout", None
        try:
            async with asyncio.timeout(120):
                while True:
                    state = await self.resume_game.observe()
                    receipt = state.get("cycleLifecycle") or {}
                    if receipt.get("id") == request["id"]:
                        if receipt.get("status") == "rejected":
                            reason = receipt.get("reason") or "native_resume_rejected"
                            # A rescue may win the race between issuing the ticket
                            # and the game's last check. Keep only the original body.
                            previous = request["previousStorySession"]
                            if (request.get("abandonCycle") and reason in ("solo_restraint_ended", "solo_abandon_unavailable")
                                    and receipt.get("previousStorySession") == receipt.get("storySession") == previous
                                    and state.get("storySession") == previous and self.binding == (identity, previous)
                                    and state.get("menuSoloAuthorized") and solo_goal_profile(state) == identity
                                    and story_identity(state) == identity
                                    and state["habitat"].get("cycle") == request["previousCycle"]):
                                self.cycle_lifecycle = {**request, "status": "interrupted", "reason": reason,
                                                        "sameBody": True}
                                if self.survival_enabled:
                                    self.ensure_worker()
                                return
                            break
                        if not matches_native_resume(state, identity, request, receipt):
                            reason = "native_resume_receipt_mismatch"
                            break
                        if state["status"] == "ready":
                            self.complete_solo_attachment(state, identity, receipt)
                            return
                    await asyncio.sleep(.05)
        except TimeoutError:
            pass
        except (OSError, ValueError):
            reason = "native_resume_bridge_lost"
        self.binding = None
        self.survival_enabled = False
        self.goal_driven = False
        self.cycle_lifecycle = {**request, "status": "interrupted", "reason": reason}
        self.clear_cycle_actions()
        self.trace("cycle_resume_interrupted", state, reason=reason)
        await self.close_resume_bridge()

    async def release_actor(self):
        async with self.settlement_lock:
            return await self.release_actor_locked()

    async def release_actor_locked(self):
        self.follow_menu_p1 = False
        lifecycle_bound = bool(self.resume_stack and self.binding)
        scopes = (*self.menu_p1_release_scopes, self.binding, self.menu_p1_attach_scope)
        self.binding = self.menu_p1_attach_scope = None
        self.menu_p1_release_scopes = tuple(scope for scope in scopes if scope is not None)
        if self.resume_task:
            self.resume_task.cancel()
            with suppress(asyncio.CancelledError):
                await self.resume_task
            self.resume_task = None
        await self.close_resume_bridge()
        await self.stop_cycle_worker(reason="actor_released")
        self.cycle_lifecycle = None
        self.survival_enabled = False
        self.goal_driven = False
        if not self.menu_p1_release_scopes:
            self.menu_p1_game_pid = None
            return {"status": "released" if lifecycle_bound else "not_bound"}
        result = await self.finish_solo_release()
        return {"status": "released"} if lifecycle_bound and result["status"] == "not_bound" else result

    async def finish_solo_release(self):
        try:
            async with self.backend.connected() as game:
                state = await game.observe()
                settled = self.backend.bound_solo_settlement(state)
                if self.journal and settled:
                    self.journal.settlement(state, *settled)
                observed = solo_goal_profile(state), state.get("storySession")
                if observed[0] is None and settled:
                    observed = settled
                game_pid = getattr(game, "game_pid", None)
                same_game = self.menu_p1_game_pid in (None, game_pid) or game_pid is None
                if (same_game and observed[0] is None
                        and any(scope[1] == observed[1] for scope in self.menu_p1_release_scopes)):
                    return {"status": "pending", "reason": "solo_release_unconfirmed"}
                released = same_game and observed in self.menu_p1_release_scopes
                if released:
                    await game.request("solo_control", epoch=state["epoch"], enabled=False)
        except (OSError, ValueError, TimeoutError):
            return {"status": "pending", "reason": "solo_release_unconfirmed"}
        self.menu_p1_release_scopes = ()
        self.menu_p1_game_pid = None
        if released:
            self.clear_offers()
            return {"status": "released", "room": state["room"]}
        return {"status": "not_bound"}

    async def close(self):
        try:
            with suppress(OSError, ValueError, TimeoutError):
                await self.release_actor()
        finally:
            self.actor_profile.discard_ephemeral()
