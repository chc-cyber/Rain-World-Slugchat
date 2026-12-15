"""Keep the actor's active exploration goal, observations, and action leases."""

from collections import deque
from dataclasses import replace
from uuid import uuid4

from bat_pursuit import scope as bat_scope
from corridor_climb import corridor_scope
from exploration_food import ExplorationFood
from exploration_state import FailedExitStep, Goal
from food_beam import is_bat_mark
from food_relay import food_route_safe
from food_source_memory import FoodSourceMemory
from forage_evidence import ForageEvidence
from forager import Forager
from gameplay_experience import begin_passage, confirmed_passage
from input_receipt import applied_action, input_keys
from journey_memory import native_inward_entry, portal_key, route_node, story_identity, tunnel_crossing
from navigation_feedback import navigation_search_reason, portal_hint_status
from regional_forage import can_switch_food
from room_movement import RoomMovement
from route_intent import DESCENDING_PORTAL_PLANS
from route_planning import RoutePlanning, crossing, shelter_door_opening
from support_graph import plan_portal_support_route
from support_water import water_movement_safe
from threat_state import RouteObstructions, emergency_danger
from throw_forage import THROW_PLANS


class Exploration(ExplorationFood, RoomMovement, RoutePlanning):
    GOAL_VISIBILITY_GRACE = 48

    GOAL_RETRY_DELAY = 240

    EXIT_STEP_RETRY_DELAY = 960

    FOOD_HISTORY_LIMIT = 32

    FOOD_ROUTE_CANDIDATES = 4

    DEFAULT_MEAL_TICKS = 400

    RESERVE_SPARE_TICKS = 480

    RESERVE_ATTEMPT_TICKS = 180

    FOOD_PLANS = {"approach_food", "collect", "release_pickup", "high_fruit_align", "high_fruit_jump",
                  "high_fruit_lift", "high_fruit_track", "food_beam_jump", "land_with_food", "prepare_forage_hand",
                  "free_forage_hand", "finish_forage_placement", "food_wait_free_hand"} | THROW_PLANS

    def __init__(self, memory, survey=(), *, prioritize_survival=False, experience=None, food_sources=None,
                 outcome_memory=None):
        self.memory = memory
        self.visited_frontiers = {}
        self.food_sources = food_sources or FoodSourceMemory(memory.data["identity"])
        self.prioritize_survival = prioritize_survival
        self.experience = experience
        self.outcome_memory = outcome_memory
        self.experience_run = uuid4().hex if experience else None
        self.brain = Forager()
        self.failed_crawl_outlet = None
        self.failed_food_support = {}
        self.route_obstructions = RouteObstructions()
        self.regional_food_candidates = ()
        self.regional_food_check = None
        self.regional_food_settle = None
        self.foraging = ForageEvidence()
        self.life = None
        self.last_tick = None
        self.last_room = None
        self.last_crossing = None
        self.interruption = None
        self.initial_shelter = None
        self.cycle_frame = None
        self.cycle_started = None
        self.pending_hibernation = None
        self.gate = None
        self.gate_wait_tick = None
        self.gate_support = None
        self.gate_support_check = None
        self.gate_support_failed = set()
        self.blocked_gates = set()
        self.exit_progress = {}
        self.frontier_blocked = {}
        self.exit_failures = {}
        self.failed_exit_steps = deque(maxlen=96)
        self.visited = set()
        self.food_sightings = {}
        self.food_vantages = {}
        self.harvested_at = {}
        self.food_history = deque(maxlen=self.FOOD_HISTORY_LIMIT)
        self.forage_danger = set()
        self.spent_food_rooms = set()
        self.food_room = None
        self.exploration_room = None
        self.portal_detour = None
        self.recent_crossings = deque(maxlen=4)
        self.last_exit_observation = None
        self.search_samples = deque(maxlen=14)
        self.passage_intent = None
        self.settled_passage_evidence = None
        self.passage_settlement = None
        self.last_evasive_tick = None
        self.decision_note = None
        self.goal = None
        self.goal_events = []
        self.return_start = None
        self.goal_cooldowns = {}
        self.air_food_cooldowns = {}
        self.food_since = None
        self.food_level = None
        self.reserve_attempt = None
        for state in survey:
            self.remember_food(state, record=False)
        if self.outcome_memory:
            rows = [row for kind in ("food", "native_food")
                    for row in self.outcome_memory.outcomes(kind, limit=self.FOOD_HISTORY_LIMIT)
                    if self.valid_food_outcome(row)]
            for row in sorted(rows, key=lambda sample: (sample["cycle"], sample["receipt"]["tick"])):
                self.cache_food_outcome(row)

    def goal_event(self, state, kind, reason, previous=None):
        self.goal_events.append({"kind": kind, "reason": reason, "tick": state["tick"],
                                 "room": state["room"], "previous": previous.detail() if previous else None,
                                 "goal": self.goal.detail() if self.goal else None})

    def drain_goal_events(self):
        events, self.goal_events = self.goal_events, []
        return events

    def clear_action_state(self):
        """Drop an ended command while keeping this actor's observations and failed routes."""
        self.goal = self.portal_detour = self.passage_intent = self.gate = self.gate_wait_tick = None
        self.clear_gate_support()
        self.return_start = None
        self.brain.previous = self.brain.collect_target = self.brain.fruit_jump = None
        self.brain.fly_pickups.clear()
        self.brain.throw_forage.cancel()
        self.regional_food_candidates, self.regional_food_check = (), None
        self.regional_food_settle = None
        self.goal_events.clear()

    def finish_goal(self, state, reason, receipt=None):
        previous, self.goal = self.goal, None
        if previous is None:
            return
        observed_pose = state.get("grounded") is not None or state.get("animation") is not None
        if previous.regional_food and observed_pose and not can_switch_food(state) and reason in (
                "no_progress", "target_unavailable", "no_path_in_current_graph", "food_edge_blocked", "fruit_jump_missed", "food_consumed"):
            self.regional_food_settle = bat_scope(state)
        if previous.experience_start:
            self.learn_goal_result(state, previous, reason, receipt)
        if previous.kind == "exit" and reason in ("target_unavailable", "no_progress", "wrong_exit"):
            self.remember_exit_failure(state, previous)
        elif reason in ("target_unavailable", "no_path_in_current_graph", "no_progress", "fruit_jump_missed"):
            self.goal_cooldowns[previous.room, previous.key] = state["tick"] + self.GOAL_RETRY_DELAY
        self.brain.fruit_jump = None
        self.brain.previous = self.brain.collect_target = None
        self.exit_progress.pop((previous.room, previous.key), None)
        self.portal_detour = None
        self.goal_event(state, "goal_changed", reason, previous)
        if previous.beam_floor_descent and previous.beam_floor_descent.attempts:
            self.goal_events[-1]["pipeAttempts"] = previous.beam_floor_descent.attempts
        explanations = {"target_unavailable": "原目标持续不可达，重新选目标", "no_progress": "原目标无进展，重新选目标",
                        "no_path_in_current_graph": "已见支点没有完整通路，重新选路线",
                        "fruit_jump_missed": "跳取未成功，重新选目标",
                        "hands_full": "双手已满，停止追捕果蝠",
                        "rain_critical": "雨时临界，转向避难所", "wrong_exit": "误入其他出口，重选路线"}
        if reason in explanations:
            self.decision_note = state["tick"], explanations[reason]

    @staticmethod
    def goal_mark(mark, goal):
        return mark["kind"] == goal.kind and (mark.get("itemId") or portal_key(mark)) == goal.key

    def commit_goal(self, state, kind, key, returning=False, *, regional_food=False):
        self.goal = Goal(kind, state["room"], key, returning, regional_food=regional_food)
        if kind == "food":
            self.goal.fly = any(is_bat_mark(mark) and mark.get("itemId") == key
                                for mark in (state.get("habitat") or {}).get("visible", ()))
        if self.experience:
            self.goal.experience_start = begin_passage(state, key)
            if kind == "exit":
                if returning and self.return_start is None:
                    self.return_start = self.goal.experience_start
        self.goal_event(state, "goal_changed", "selected")

    def save_experience(self, sample):
        if self.experience.record_outcome(sample, self.experience_run):
            self.goal_events.append({"kind": "play_experience", "tick": sample["ended"], "sample": sample})

    def learn_goal_result(self, state, goal, reason, receipt):
        start = goal.experience_start
        habitat = state.get("habitat") or {}
        ended = state["tick"]
        if (story_identity(state) != start["identity"] or state.get("storySession") != start["session"]
                or habitat.get("cycle") != start["cycle"] or ended <= start["tick"]):
            return
        observed_failure = reason in ("no_progress", "wrong_exit", "target_unavailable", "fruit_jump_missed", "disabled")
        if not receipt and not (goal.experienced_motion and observed_failure):
            return
        sample = {**start, "kind": goal.kind, "target": goal.key, "ended": ended, "elapsed": ended - start["tick"],
                  "outcome": "succeeded" if receipt else reason, "retries": goal.retries,
                  "threat": goal.threat, "disabled": goal.disabled, "receipt": receipt,
                  "food": state.get("food"), "rainTicks": habitat.get("rainTicks")}
        self.save_experience(sample)
        if goal.returning and goal.kind == "exit" and receipt and habitat.get("shelter") and self.return_start:
            started = self.return_start
            if (started["session"], started["cycle"]) == (start["session"], start["cycle"]):
                self.save_experience({**sample, **started, "kind": "return", "target": state["room"],
                                      "elapsed": ended - started["tick"]})
            self.return_start = None

    def check_goal(self, state):
        goal = self.goal
        if goal is None:
            return
        if emergency_danger(state):
            goal.threat = True
        action = applied_action(state)
        if state.get("room") == goal.room and action in goal.inputs:
            issued = goal.inputs[action]
            if state["tick"] > issued[1] and any(input_keys(state).get(key) for key in ("x", "y", "jump")):
                goal.experienced_motion = True
                goal.passage_applied = action in goal.passage_inputs
        receipt = state.get("lastFoodEaten") or {}
        if goal.kind == "food" and receipt.get("itemId") == goal.key:
            issued = goal.inputs.get(receipt.get("action"))
            if (issued and issued[0] == "eat" and issued[1] < receipt.get("tick", -1) <= state["tick"]
                    and type(receipt.get("foodBefore")) is int and type(receipt.get("foodAfter")) is int
                    and receipt["foodBefore"] < receipt["foodAfter"] <= state.get("food", 0)):
                self.finish_goal(state, "food_consumed", receipt)
        elif state.get("room") != goal.room:
            trip = crossing(state)
            entry = trip["entry"] if trip else None
            reason = "room_changed"
            if goal.kind in ("exit", "tunnel") and entry and entry.get("room") == goal.room:
                reason = "exit_reached" if portal_key(entry) == goal.key else "wrong_exit"
            sample = None
            if self.experience and reason == "exit_reached" and goal.passage_applied:
                sample = confirmed_passage(goal.experience_start, state)
                if sample and not goal.threat and self.experience.record(sample, self.experience_run):
                    self.goal_events.append({"kind": "passage_learned", "tick": state["tick"], "sample": sample})
            self.finish_goal(state, reason, sample)

    def pause_for_threat(self, state):
        self.brain.previous = self.brain.collect_target = None
        if self.goal and not self.goal.paused:
            self.goal.paused = self.goal.threat = True
            self.goal.support_route = self.goal.food_support_route = None
            self.goal.missing_since = None
            self.goal_event(state, "goal_paused", "threat")

    def resume_goal(self, state, goal):
        if goal.paused:
            goal.paused = False
            self.goal_event(state, "goal_resumed", "threat_cleared")
            self.decision_note = state["tick"], "避险结束，恢复原目标"

    def continue_goal(self, state, return_home, *, opportunistic_food=False):
        food = self.goal and self.goal.kind == "food" and not return_home
        if food and opportunistic_food and self.goal.regional_food:
            self.refresh_regional_food(state)
        choice = self._continue_goal(state, return_home, opportunistic_food=opportunistic_food)
        return self.guard_food_shortcut(state, choice) if food else choice

    def _continue_goal(self, state, return_home, *, opportunistic_food=False):
        goal = self.goal
        if goal is None:
            return None
        if emergency_danger(state) or state.get("carried"):
            return "hold_goal", {"frames": 8}
        if goal.paused:
            self.resume_goal(state, goal)
        marks = (state.get("habitat") or {}).get("visible", ())
        mark = next((row for row in marks if self.goal_mark(row, goal)), None)
        self.brain.target = goal.key
        if (goal.kind == "exit" and mark and shelter_door_opening(state) and
                (mark.get("primitivePlan") or {}).get("status") == "waiting" and
                (mark.get("primitivePlan") or {}).get("reason") == "waiting_for_shelter_door"):
            goal.missing_since = None
            self.exit_progress.pop((goal.room, goal.key), None)
            self.brain.previous = None
            return self.wait_for_native_plan(state, goal, mark["primitivePlan"])
        if goal.kind == "food":
            if goal.key in (state.get("heldEdibleIds") or ()):
                return self.brain.held_food_move(state)
            if state.get("foodPickupCandidate") == goal.key and state.get("itemPickupCandidateKnown"):
                if goal.food_support_route and not can_switch_food(state):
                    return self.food_support_move(state, goal, mark)
                return self.brain.food_pickup_move(state, mark) if mark else None
            if not mark:
                self.finish_goal(state, "target_not_observed")
                return None
            return self.food_support_move(state, goal, mark)
        if goal.kind in ("exit", "tunnel"):
            if not mark:
                self.finish_goal(state, "target_not_observed")
                return None
            return self.portal_support_move(state, goal, mark)
        return None

    def observe(self, state):
        """Keep durable observations. Rebuild transient intent after native discontinuities."""
        status = state["status"]
        if self.experience and self.goal and (status in ("stunned", "dead") or state.get("carried")):
            self.goal.disabled = True
            self.goal.threat = self.goal.threat or bool(state.get("danger") or state.get("carried"))
            if status == "dead":
                self.finish_goal(state, "disabled")
        if status in ("dead", "death_screen", "menu"):
            self.interruption = self.interruption or ("dead" if status == "death_screen" else status)
        if status == "dead" and story_identity(state) == self.memory.data["identity"]:
            self.remember_food(state)
        if status != "ready":
            if self.goal and self.goal.portal_progress:
                self.goal.portal_progress.interrupt()
            if status in ("dead", "death_screen", "menu", "stunned", "unconscious", "carried"):
                self.memory.interrupt_transfer()
            return []
        habitat = state["habitat"]
        room, tick = state["room"], state["tick"]
        life = state.get("storySession"), habitat["cycle"], habitat["karma"]
        events = []
        reason = self.interruption
        if self.life is not None and not reason:
            if life[0] != self.life[0] or tick < self.last_tick:
                reason = "story_reloaded"
            elif life[1] != self.life[1]:
                reason = "cycle_changed"
            elif life[2] != self.life[2]:
                reason = "karma_changed"
        if reason:
            self.memory.interrupt_transfer()
            self.finish_goal(state, reason)
            self.air_food_cooldowns.clear()
            self.return_start = None
            self.brain = Forager()
            self.foraging.reset()
            self.gate = None
            self.portal_detour = None
            self.recent_crossings.clear()
            self.last_exit_observation = None
            self.search_samples.clear()
            self.passage_intent = None
            self.last_evasive_tick = None
            self.decision_note = None
            self.exit_progress.clear()
            self.exit_failures.clear()
            self.failed_exit_steps.clear()
            self.gate_wait_tick = None
            self.blocked_gates.clear()
            self.frontier_blocked.clear()
            self.visited.clear()
            self.spent_food_rooms.clear()
            self.goal_cooldowns.clear()
            self.food_since = self.food_level = None
            self.reserve_attempt = None
            self.last_room = None
            self.interruption = None
            events.append({"kind": "replanned", "reason": reason, "room": room, "tick": tick,
                           "cycle": habitat["cycle"], "karma": habitat["karma"], "food": state["food"],
                           "region": habitat["region"]})
        self.life, self.last_tick = life, tick
        if self.cycle_frame is None:
            closure = state.get("lastClosure") or {}
            self.initial_shelter = room if habitat["shelter"] else closure.get("room")
        prior_room = self.memory.rooms.get(room, {})
        if habitat["shelter"] and room != self.initial_shelter and not prior_room.get("shelter"):
            events.append({"kind": "new_shelter", "room": room, "tick": tick, "cycle": habitat["cycle"],
                           "source": "seen"})
        previous_visit = prior_room.get("lastSeenCycle", habitat["cycle"])
        if previous_visit < habitat["cycle"] and len(prior_room.get("exits", {})) >= 2:
            home = self.memory.home_exit(room, start_node=route_node(state))
            if home and prior_room["exits"][home].get("source") == "traversed":
                events.append({"kind": "revisited_home_junction", "room": room, "exit": home,
                               "source": "traversed", "previousCycle": previous_visit,
                               "cycle": habitat["cycle"], "tick": tick})
        self.memory.observe(state)
        self.remember_food(state)
        self.food_sources.observe(state, can_search=lambda: self.has_food_search_budget(state))
        receipt = crossing(state)
        receipt_id = (life[0], receipt["arrival"]["tick"]) if receipt else None
        if receipt_id and receipt_id != self.last_crossing:
            self.last_crossing = receipt_id
            events.append({"kind": "traversed", **receipt})
            entry, arrival = receipt["entry"], receipt["arrival"]
            origin, exit_key = entry["room"], portal_key(entry)
            pair = frozenset((origin, arrival["room"]))
            evasive = self.last_evasive_tick is not None and 0 <= entry["tick"] - self.last_evasive_tick < 45
            self.recent_crossings.append((entry["tick"], pair, evasive))
            intent = self.passage_intent
            wrong = (intent and intent[0] == origin and intent[1] != exit_key
                     and 0 <= entry["tick"] - intent[2] <= 36)
            back_and_forth = (len(self.recent_crossings) == 4 and tick - self.recent_crossings[0][0] < 480
                              and all(recent == pair and not evasion for _, recent, evasion in self.recent_crossings))
            if not evasive and not state.get("defenseActive") and (wrong or back_and_forth):
                if back_and_forth or not (self.goal and self.goal.confirmed_exit_step):
                    observed = self.last_exit_observation
                    if observed and observed[0].room == origin and 0 <= entry["tick"] - observed[1] <= 80:
                        self.failed_exit_steps.append(FailedExitStep(replace(observed[0], mouth=exit_key),
                                                                     ("repeated_passage",), tick))
                    else:
                        self.frontier_blocked[(origin, exit_key)] = tick + 480
                intended = intent[1] if wrong else None
                label = f"识别误入 {exit_key}，原目标 {intended}" if wrong else f"识别重复穿管 {exit_key}，暂时避开"
                self.decision_note = tick, label
                events.append({"kind": "passage_replan", "room": origin, "exit": exit_key,
                               "intended": intended, "destination": arrival["room"], "tick": tick})
            self.passage_intent = None
        if footing := self.exit_posture(state, ""):
            self.last_exit_observation = footing, tick
        elif self.last_exit_observation and self.last_exit_observation[0].room != room:
            self.last_exit_observation = None
        if room != self.last_room:
            self.visited.add(room)
            self.last_room = room
            self.exit_progress.clear()
            self.search_samples.clear()
            self.gate_wait_tick = None
        self.check_goal(state)
        if room == self.food_room:
            if self.food_since is None or state["food"] != self.food_level:
                self.food_since, self.food_level = tick, state["food"]
            elif tick - self.food_since > 900:
                self.spent_food_rooms.add(room)
        closure = state.get("lastClosure")
        if closure and closure.get("winConfirmed") and self.cycle_frame is not None:
            previous_cycle = self.cycle_frame["habitat"]["cycle"]
            if (habitat["cycle"] == previous_cycle + 1 and closure["cycle"] == previous_cycle
                    and closure["room"] == room and habitat["shelter"]
                    and [closure[k] for k in ("campaign", "saveSlot", "seed", "slot")] == self.memory.data["identity"]
                    and closure["food"] >= self.cycle_frame["habitat"]["foodNeeded"]
                    and self.cycle_started <= closure["tick"] <= tick):
                self.pending_hibernation = closure
        pending = self.pending_hibernation
        if pending and habitat["cycle"] == pending["cycle"] + 1 and habitat["shelter"] and room == pending["room"]:
            # The live room can publish the new cycle number while the old
            # shelter is still closing. Wait for the next playable shelter.
            if not habitat.get("doorClosing"):
                events.append({"kind": "hibernated", "closure": pending, "nextTick": tick,
                               "nextCycle": habitat["cycle"], "nextKarma": habitat["karma"]})
                if self.experience:
                    self.save_experience({"identity": self.memory.data["identity"], "kind": "hibernate", "room": room,
                                          "target": room, "cycle": pending["cycle"], "tick": pending["tick"],
                                          "ended": tick, "elapsed": tick - pending["tick"], "outcome": "succeeded",
                                          "receipt": pending})
                self.pending_hibernation = None
        if self.cycle_frame is None or self.cycle_frame["habitat"]["cycle"] != habitat["cycle"]:
            self.cycle_started = tick
        self.cycle_frame = state
        if self.gate and self.gate["room"] == room and not self.gate.get("done"):
            gate = state.get("gateState") or {}
            if gate.get("phase") in ("ClosingAirLock", "OpeningMiddle", "MiddleOpen", "ClosingMiddle", "OpeningSide"):
                self.gate["moving"] = True
            if (applied_action(state) in self.gate["commands"]
                    and input_keys(state).get("x") == self.gate["direction"]):
                self.gate["applied"] = applied_action(state)
            opposite_zone = 3 if self.gate["direction"] == 1 else 0
            if (self.gate["moving"] and self.gate.get("applied") and self.gate["region"] != habitat["region"]
                    and gate.get("zone") == opposite_zone):
                events.append({"kind": "gate_passed", "room": room, "fromRegion": self.gate["region"],
                               "toRegion": habitat["region"], "requirement": self.gate["requirement"],
                               "karmaIndex": self.gate["karma"], "enteredTick": self.gate["tick"],
                               "appliedAction": self.gate["applied"], "tick": tick})
                self.gate["done"] = True
        elif self.gate and self.gate["room"] != room:
            self.gate = None
        return events

    def action_issued(self, plan, action, state=None, inputs=None):
        if not state:
            return
        self.brain.note_shelter_input(state, plan, action, inputs or {})
        if self.gate_support and plan == "primitive_navigation":
            self.gate_support.note(plan, action, state)
            if self.gate and self.gate["room"] == state.get("room"):
                self.gate["commands"].add(action)
        goal = self.goal
        if goal and plan not in ("surface_for_air", "native_defense", "hold_goal", "wait_for_shelter_door"):
            for route in (goal.support_route, goal.food_support_route, goal.food_position):
                if route:
                    route.note(plan, action, state)
            goal.inputs[action] = plan, state["tick"], None
            if plan == "primitive_navigation" and goal.kind in ("exit", "tunnel"):
                goal.passage_inputs.add(action)
                self.passage_intent = state["room"], goal.key, state["tick"]
        if self.gate and plan == "primitive_navigation":
            self.gate["commands"].add(action)

    def reconsider_search(self, state, plan, inputs):
        return plan, inputs

    def decision_summary(self, state, plan):
        return {"primitive_navigation": "沿原生规划的地形原语通行", "native_plan_unavailable": "当前没有完整原生路线",
                "eat": "按同角色原生持物回执进食", "native_defense": "由游戏避险控制接管"}.get(plan, plan)
