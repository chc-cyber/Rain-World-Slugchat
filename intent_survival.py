"""Run authorized local survival work between sustained intent commands."""

import asyncio
import traceback
from motion_lease import release_motion
from time import monotonic
from uuid import uuid4
from companion_context import solo_goal_scene
from context.incident_timeline import TERMINAL_STATUSES
from equipment import food_hand_budget
from forage_controller import NEAR_FOOD_SECONDS, ROOM_FOOD_SECONDS
from forage_strategy import ForageStrategy
from goal_execution import companion_exit_profile
from journey_memory import portal_key, shelter_food_shortfall
from solo_intent import (
    execute_committed_target,
    execute_solo_intent,
    ready_food_scene,
    witnessed_leg,
)
from threat_state import emergency_danger


class IntentSurvival:
    def current_forage_strategy(self, state):
        if self.solo_pause is not None or not self.owns_actor(state):
            return None
        active = self.local_forage_goal or self.event
        if active and active["status"] == "accepted":
            if not self.owns_solo_story(state) and not (active.get("companionExit")
                    and companion_exit_profile(state) == active["actor"]):
                return None
            if self.forage_strategy and self.forage_strategy.goal_id == active["goalId"]:
                return self.forage_strategy
            return None
        if (self.owns_solo_story(state) and self.idle_forage_policy
                and self.idle_forage_policy[0] == self.scene_key(state) and not self.busy):
            return self.idle_forage_policy[1]
        return None

    def set_forage_strategy(self, state, goal_id, *, food_target, on_target, rain_reserve_ticks, skip_current):
        if self.solo_pause is not None:
            return {"status": "rejected", "reason": "solo_paused"}
        strategy = self.current_forage_strategy(state)
        if strategy is None or strategy.goal_id != goal_id:
            return {"status": "rejected", "reason": "forage_goal_changed"}
        goal = self.event if self.event and self.event["goalId"] == goal_id else self.local_forage_goal
        habitat = state.get("habitat") or {}
        if (not ready_food_scene(state)
                or goal and (goal.get("cycle") != habitat.get("cycle") or
                             "actionRevision" in goal and goal["actionRevision"] != state.get("actionRevision"))):
            return {"status": "rejected", "reason": "forage_scope_changed"}
        if emergency_danger(state):
            return {"status": "rejected", "reason": "danger_active"}
        if food_target is not None and not strategy.food_minimum <= food_target <= strategy.food_maximum:
            return {"status": "rejected", "reason": "food_target_out_of_range", "forageStrategy": strategy.snapshot()}
        changed = strategy.update(food_target=food_target, on_target=on_target, rain_reserve_ticks=rain_reserve_ticks,
                                  skip_current=skip_current)
        snapshot = strategy.snapshot()
        if changed:
            self.revision += 1
            self.signal_survival_change()
            if goal is not None and goal is self.event:
                goal["forageStrategy"] = snapshot
                self.lifecycle_event(goal, "forage_strategy", "updated", state,
                                     "forage_skip_requested" if skip_current else None, forage_strategy=snapshot)
            self.trace("forage_strategy_updated", state, goalId=goal_id, forageStrategy=snapshot, skipCurrent=skip_current)
        return {"status": "accepted", "changed": changed, "forageStrategy": snapshot, "skipCurrent": skip_current}

    def publish_survival(self, state, status, reason=None, target=None, *, failed_path=None):
        event = {"status": status, "room": state["room"]}
        if reason:
            event["reason"] = reason
        if target:
            event["target"] = target
        if failed_path:
            event["pathFailure"] = failed_path
        if reason == "food_below_hibernation_requirement" and (shortfall := shelter_food_shortfall(state)):
            event["shelterFood"] = shortfall
        if event != self.survival_status:
            self.survival_status = event
            self.signal_survival_change()
            self.clear_offers()
            self.revision += 1
            self.trace("survival_changed", state, **{key: value for key, value in event.items() if key != "room"})

    def signal_survival_change(self):
        self.survival_revision += 1
        self.survival_changed.set()
        self.survival_changed = asyncio.Event()

    def cancel_idle_forage(self):
        task = self.idle_forage_task
        if task is not None and not task.done():
            task.cancel()
            self.local_forage_goal = None
            return task
        return None

    @staticmethod
    def travel_forage_allowed(goal, planner):
        if not goal.get("survivalAuthorized") or goal.get("viaSupport") or goal.get("closeShelter"):
            return False
        kind = goal["kind"]
        if kind == "solo_intent":
            return True
        if kind not in ("exit", "known_route"):
            return False
        destinations = [leg["to"] for leg in goal.get("legs", ())]
        if kind == "exit" and (destination := (goal.get("travelPreview") or {}).get("room")):
            destinations.append(destination)
        return not any(room.startswith("GATE_") or planner.memory.rooms.get(room, {}).get("shelter")
                       for room in destinations)

    def idle_survival_ready(self, state, goal_driven):
        if self.busy or not self.pending.empty() or not self.owns_solo_story(state):
            return False
        if not goal_driven:
            return state["status"] == "ready" and state.get("intent") == "manual" and solo_goal_scene(state)
        terminal = self.event or {}
        waiting_after_forage = (terminal.get("intentKind") == "forage" and terminal.get("status") == "succeeded"
                                and (terminal.get("evidence") or {}).get("then") == "wait"
                                and terminal.get("storySession") == state.get("storySession"))
        return (self.solo_pause is None and not waiting_after_forage
                and ready_food_scene(state) and not state.get("supportNavigation") and not emergency_danger(state))

    def notify_local_forage(self, goal, state, status, reason, target=None, receipt=None):
        if (self.solo_pause is not None or self.binding != (goal["actor"], goal["storySession"])
                or self.goal_frame(goal, state) is not state):
            return
        event = {"goalId": goal["goalId"], "room": state["room"], "epoch": state["epoch"], "status": status, "reason": reason}
        if target:
            event["target"] = target
        if receipt:
            event["lastFoodEaten"] = receipt
        if event != {key: value for key, value in (self.local_forage_status or {}).items() if key != "revision"}:
            self.revision += 1
            self.local_forage_status = {**event, "revision": self.revision}
            self.signal_survival_change()
            self.backend._p1_events.changed.set()
            self.trace("local_room_forage", state, **{key: value for key, value in event.items() if key != "room"})

    async def serve_idle_survival(self, game):
        goal_driven = self.goal_driven
        if self.busy or not self.binding:
            return
        if (goal_driven and (self.solo_pause is not None or monotonic() < self.idle_forage_retry_at)
                or not goal_driven and not self.survival_enabled):
            return
        state = await game.observe()
        if not self.idle_survival_ready(state, goal_driven):
            return
        if goal_driven:
            state = await self.actor_profile.restore_actor_profile(game, state, self.binding)
            if not self.idle_survival_ready(state, goal_driven):
                return
        elif emergency_danger(state):
            if state.get("defenseActive") and state.get("shelterReturnSupported") is True:
                await self.offer_shelter_return(game, state)
            return
        planner = self.planner_for(state)
        planner.observe(state)
        if goal_driven:
            await self.forage_when_idle(game, state, planner)
        else:
            await self.survive_between_goals(game, state, planner)

    async def forage_when_idle(self, game, state, planner):
        terminal = self.local_forage_terminal or {}
        if (terminal.get("recovery") and terminal["status"] in ("blocked", "interrupted")
                and terminal.get("intentKind") == "forage"
                and self.backend._p1_events.local_terminal_id != terminal["goalId"]):
            return
        scope = self.scene_key(state)
        if self.idle_forage_policy and self.idle_forage_policy[0] != scope:
            self.idle_forage_policy = None
        strategy = self.idle_forage_policy[1] if self.idle_forage_policy else None
        requested_return = None
        if strategy is not None and (strategy.rain_reserve_ticks or strategy.on_target == "shelter"):
            if reason := strategy.return_reason(state, planner.return_budget(state, witnessed=True)):
                requested_return = scope, strategy.revision, reason
        if requested_return is None or requested_return == self.idle_return_attempt:
            if (self.local_forage_terminal or {}).get("reason") == "hands_full":
                terminal = self.local_forage_terminal
                hand_status = (terminal.get("evidence") or {}).get("handStatus")
                same_hands = (terminal.get("evidence") or {}).get("heldItemIds") == [
                    item.get("itemId") for item in state.get("heldItems") or ()]
                if (terminal.get("_terminalScope") == self.blocker_scope(state) and same_hands
                        and hand_status in (food_hand_budget(state)[0], "native_placement_unconfirmed")):
                    return
            if not self.forage_controller.candidate(state, planner, strategy=strategy):
                if (requested_return is None
                        and (self.event or {}).get("status") != "blocked"
                        and (self.local_forage_terminal or {}).get("status") != "blocked"):
                    self.idle_equipment_active = True
                    try:
                        await self.serve_idle_work(self.forage_controller.equipment.acquire(
                            game, state, planner, monotonic() + 6, trace=self.trace, strategy=strategy,
                            interrupt=lambda _: not self.pending.empty()))
                    finally:
                        self.idle_equipment_active = False
                return
        if requested_return is not None:
            self.idle_return_attempt = requested_return
        habitat = state["habitat"]
        if strategy is None:
            strategy = ForageStrategy(uuid4().hex, habitat["foodNeeded"], habitat["foodNeeded"],
                                      habitat.get("foodMax", habitat["foodNeeded"]))
        elif self.incidents.terminal(self.binding[0], strategy.goal_id):
            strategy.goal_id = uuid4().hex
        if self.idle_forage_policy is None:
            self.idle_forage_policy = scope, strategy
        goal = {**self.goal_scope(state, self.binding[0]), "goalId": strategy.goal_id, "status": "accepted",
                "kind": "solo_intent", "target": state["room"], "legs": [], "cycle": habitat["cycle"], "source": "local_survival",
                **({"actionRevision": state["actionRevision"]} if "actionRevision" in state else {})}
        self.local_forage_goal = goal
        self.forage_strategy = strategy
        self.record_goal_accepted(state, goal, source="local_survival")
        await self.serve_idle_work(self.run_idle_forage(goal, state, planner, strategy), strategy)

    async def serve_idle_work(self, work, strategy=None):
        self.idle_forage_task = asyncio.create_task(work)
        try:
            await asyncio.gather(self.idle_forage_task, return_exceptions=True)
        finally:
            self.idle_forage_task = None
            if strategy is not None:
                self.local_forage_goal = None
                if self.forage_strategy is strategy:
                    self.forage_strategy = None

    async def run_idle_forage(self, goal, start, planner, strategy):
        current, last_target, last_receipt = start, None, None

        def record_terminal(result):
            reportable = result["status"] == "blocked" or (
                goal.get("intentKind") == "forage" and result["status"] in TERMINAL_STATUSES)
            native_closure = (result.get("reason") == "native_shelter_closure" and
                              self.backend.bound_solo_settlement(current) == (goal["actor"], goal["storySession"]))
            if (not reportable or self.goal_frame(goal, current) is not current and not native_closure
                    or self.binding != (goal["actor"], goal["storySession"])):
                return
            terminal = {**goal, **result, "_terminalScope": self.blocker_scope(current)}
            self.local_forage_terminal = terminal
            self.remember_terminal(terminal, current)
            self.backend._p1_events.changed.set()

        def notify(state, status, reason, target, receipt=None):
            nonlocal current, last_target, last_receipt
            current, last_target = state, target
            if receipt is not None:
                last_receipt = receipt
            self.notify_local_forage(goal, state, status, reason, target, receipt)

        def phase_changed(state, phase, target):
            if phase != "forage":
                notify(state, phase, "local_room_forage", target)

        try:
            home = planner.return_budget(start, witnessed=True)
            if home.shelter:
                goal["returnShelter"] = home.shelter
            budget = planner.food_budget(start, home_target=home.shelter, food_target=strategy.food_maximum)
            possible_meals = max(0, strategy.food_maximum - start["food"])
            deadline = monotonic() + max(budget.execution_seconds(limit=1200),
                                         home.execution_seconds(limit=1200) + possible_meals * ROOM_FOOD_SECONDS)
            # Cancelling a request on this dedicated socket revokes the idle input lease.
            async with self.backend.connected() as game:
                game.local_forage_goal = goal
                recover = self.recovery_for(game, planner, (goal["actor"], goal["storySession"]), update=goal)
                result = await execute_solo_intent(game, goal, planner, deadline, trace=self.trace,
                                                   phase_changed=phase_changed, priority=self.forage_controller, recover=recover,
                                                   strategy=strategy, notify_forage=notify, autonomous=True)
                await release_motion(game)
                current = await game.observe()
            phase = "finished" if result["status"] == "succeeded" else result["status"]
            self.notify_local_forage(goal, current, phase, result["reason"], last_target, last_receipt)
            record_terminal(result)
            if self.journal:
                self.journal.result(current, goal, result, source="local_survival", start=start)
        except asyncio.CancelledError:
            self.notify_local_forage(goal, current, "interrupted", "forage_preempted", last_target, last_receipt)
            raise
        except (OSError, ValueError, TimeoutError):
            self.idle_forage_retry_at = monotonic() + 1
            self.notify_local_forage(goal, current, "blocked", "bridge_or_control_error", last_target, last_receipt)
            record_terminal({"status": "blocked", "reason": "bridge_or_control_error"})
        except Exception:
            traceback.print_exc()
            self.idle_forage_retry_at = monotonic() + 3
            self.notify_local_forage(goal, current, "interrupted", "driver_error", last_target, last_receipt)
        finally:
            planner.clear_action_state()

    async def survive_between_goals(self, game, state, planner):
        budget = planner.return_budget(state, witnessed=True)
        habitat = state["habitat"]
        hungry = state["food"] < habitat["foodNeeded"]
        if self.visit_only_shelter and self.visit_only_shelter != self.scene_key(state):
            self.visit_only_shelter = None
        if not budget.urgent:
            if self.survival_status and self.survival_status.get("reason") in ("no_confirmed_home_route", "no_current_home_step"):
                self.publish_survival(state, "ready")
            nearby = self.forage_controller.candidate(state, planner, room_scope=False) if hungry else None
            if nearby:
                reason = {"held": "edible_in_hand", "pickup": "in_pickup_range", "approach": "short_food_approach"}[nearby["method"]]
                await self.execute_survival_intent(game, planner, state, "food", nearby["target"], NEAR_FOOD_SECONDS,
                                                   reason, nearby=nearby)
                return
            scope = self.scene_key(state), state.get("dangerGeneration")
            if scope != self.local_food_scope:
                self.local_food_scope = scope
                self.tried_local_food.clear()
            if not hungry and (food := planner.reserve_food(state, tried=self.tried_local_food)):
                self.tried_local_food.add(food)
                await self.execute_survival_intent(game, planner, state, "food", food, 8, "reserve_in_pickup_range")
                return
            if not hungry or not budget.route or not planner.food_budget(state).urgent:
                return
        if budget.route is None:
            reason = "no_current_home_step" if budget.shelter else "no_confirmed_home_route"
            self.publish_survival(state, "blocked", reason, budget.shelter)
            return
        if self.visit_only_shelter:
            return
        if not budget.route and hungry:
            self.publish_survival(state, "waiting", "food_below_hibernation_requirement", budget.shelter)
            return
        reason = "rain_critical" if budget.urgent else "food_search_window_closed"
        attempt = (state["storySession"], habitat["cycle"], state["room"], budget.route[:1],
                   state.get("dangerGeneration"), reason)
        if self.failed_return == attempt:
            return
        seconds = budget.execution_seconds()
        result = await self.execute_survival_intent(game, planner, state, "shelter", budget.shelter, seconds, reason)
        if result["reason"] not in ("danger", "stale_danger_generation"):
            self.failed_return = attempt

    async def offer_shelter_return(self, game, state):
        scope = self.scene_key(state), state["dangerGeneration"]
        previous = self.shelter_hint_sent
        if previous is not None and previous[0] == scope and 0 <= state["tick"] - previous[1] < 12:
            return
        self.shelter_hint_sent = scope, state["tick"]
        if state.get("viewRoom") != state["room"]:
            return
        planner = self.planner_for(state)
        budget = planner.return_budget(state, witnessed=True)
        if not budget.urgent or not budget.route or not budget.shelter:
            return
        leg = witnessed_leg(planner.memory, state["room"], budget.route[0])
        if leg is None:
            return
        mouth = next((mark for mark in state["habitat"]["visible"] if mark["kind"] == "exit" and
                      portal_key(mark) == leg["exit"]), None)
        if mouth is None:
            return
        habitat = state["habitat"]
        hint = {"room": state["room"], "destination": leg["to"], "shelter": budget.shelter,
                "mouthX": mouth["tileX"], "mouthY": mouth["tileY"], "cycle": habitat["cycle"],
                "storySession": state["storySession"], "requiredTicks": budget.required}
        try:
            await game.request("shelter_return_hint", epoch=state["epoch"], tick=state["tick"],
                               dangerGeneration=state["dangerGeneration"], episode=state["danger"]["episode"],
                               expectedCampaign=habitat["campaign"], expectedSaveSlot=habitat["saveSlot"],
                               expectedSeed=habitat["seed"], shelterReturn=hint)
        except ValueError as error:
            if str(error) not in {"unknown_operation", "stale_observation", "stale_danger_generation",
                                 "shelter_return_unavailable", "shelter_return_scope_changed", "shelter_mouth_unconfirmed"}:
                raise

    async def execute_survival_intent(self, game, planner, state, kind, target, seconds, reason, *, nearby=None):
        self.local_active = True
        self.publish_survival(state, "returning" if kind == "shelter" else "foraging", reason, target)
        selection = {**self.goal_scope(state, self.binding[0]), "kind": kind, "target": target,
                     "cycle": state["habitat"]["cycle"], "closeShelter": kind == "shelter", "localPickup": kind == "food"}
        planner.clear_action_state()
        try:
            deadline = monotonic() + seconds
            recover = None
            if kind == "shelter":
                selection["actionRevision"] = state.get("actionRevision")
                recover = self.recovery_for(game, planner, self.binding)
            result, _ = await execute_committed_target(game, selection, planner, deadline, priority=self.forage_controller,
                                                       food=nearby, state=state, trace=self.trace, room_scope=False,
                                                       recover=recover)
            await release_motion(game)
            current = await game.observe()
            status = "finished" if result["status"] == "succeeded" else "blocked"
            self.publish_survival(current, status, result["reason"], target, failed_path=result.get("pathFailure"))
            if self.journal:
                self.journal.result(current, selection, result, source="local_survival", start=state)
            return result
        except (OSError, ValueError, TimeoutError):
            self.publish_survival(state, "blocked", "bridge_or_control_error", target)
            raise
        finally:
            try:
                await release_motion(game)
            finally:
                self.local_active = False
                planner.clear_action_state()
