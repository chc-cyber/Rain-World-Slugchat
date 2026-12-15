"""Run a model-selected gate until the actor physically arrives beyond it."""

import asyncio
from collections import deque
from time import monotonic

from companion_context import solo_goal_profile, visible_gate_goal
from input_receipt import applied_action, scoped_input
from journey_memory import RETRYABLE_INPUT, path_failure, portal_key, story_identity
from route_debug import route_command_args
from threat_state import emergency_danger, interrupted_by_danger


class RegionGatePassage:
    def __init__(self, selection, explorer):
        self.offer = selection
        self.explorer = explorer
        self.direction = selection["direction"]
        self.far_zone = 3 if self.direction == 1 else 0
        self.destination = next(region for region in selection["room"].split("_")[1:]
                                if region != selection["fromRegion"])
        self.last_tick = selection["acceptedTick"]
        self.crossed = None
        self.mouth = None
        self.phases = []
        self.applied_exit = deque(maxlen=96)
        self.control = deque(maxlen=32)
        self.supports = deque(maxlen=24)
        self.last_ready = None

    def outcome(self, status, reason, **evidence):
        result = {"status": status, "reason": reason, "evidence": {
            "fromRegion": self.offer["fromRegion"], "gateRoom": self.offer["room"],
            "requirement": self.offer["requirement"], "karmaIndex": self.offer["karmaIndex"],
            "observedPhases": self.phases, "gateTraversal": self.crossed,
            "gateExit": self.mouth, "recentControl": list(self.control), "supports": list(self.supports), **evidence,
        }}
        if status in ("blocked", "interrupted"):
            target = ",".join(map(str, self.mouth["tile"])) if self.mouth else None
            result["pathFailure"] = path_failure(self.last_ready, self.offer["room"], target)
            if self.phases:
                phase = self.phases[-1]
                result["pathFailure"]["gate"] = [phase["phase"], phase["zone"]]
        return result

    def interruption(self, state):
        status, tick = state["status"], state["tick"]
        if (solo_goal_profile(state) != self.offer["actor"] or state.get("slot") != 1
                or state.get("storySession") != self.offer["storySession"] or tick < self.last_tick):
            return self.outcome("interrupted", "scene_changed")
        self.last_tick = tick
        if emergency_danger(state) or state.get("carried"):
            return self.outcome("interrupted", "danger", tick=tick, danger=state.get("danger"))
        if status == "transition":
            return None
        if status != "ready":
            return self.outcome("interrupted", status)
        self.last_ready = state
        habitat = state.get("habitat") or {}
        if (story_identity(state) != self.offer["actor"] or habitat.get("cycle") != self.offer["cycle"]
                or state.get("intent") != "manual"):
            return self.outcome("interrupted", "scope_or_control_changed")
        if self.explorer.return_budget(state, "gate").urgent:
            return self.outcome("interrupted", "rain_critical")
        if state["room"] == self.offer["room"] and state["epoch"] != self.offer["epoch"]:
            return self.outcome("interrupted", "actor_epoch_changed")
        if state["room"] == self.offer["room"] and any(
                key in self.offer and state.get(key) != self.offer[key] for key in ("dangerGeneration", "actionRevision")):
            return self.outcome("interrupted", "scope_or_control_changed")

    def arrival(self, state):
        habitat = state["habitat"]
        entry, arrival = state.get("ownEntry") or {}, state.get("ownArrival") or {}
        region = habitat["region"]
        entry_tick, arrival_tick = entry.get("tick", -1), arrival.get("tick", -1)
        entry_action, exit_action = entry.get("action"), arrival.get("action")
        if (not self.crossed or not self.mouth or region != self.destination
                or region != self.crossed["toRegion"]
                or habitat.get("gate") or habitat.get("shelter") or not state["room"].startswith(region + "_")
                or entry.get("room") != self.offer["room"] or entry.get("carried") is not False
                or (entry.get("tileX"), entry.get("tileY")) != tuple(self.mouth["tile"])
                or arrival.get("room") != state["room"] or arrival.get("carried") is True
                or entry.get("id") and arrival.get("id") and entry["id"] != arrival["id"]
                or entry_action and exit_action and entry_action != exit_action
                or not self.crossed["tick"] < entry_tick < arrival_tick <= state["tick"]):
            return self.outcome("interrupted", "gate_arrival_unconfirmed", observedRoom=state["room"],
                                observedRegion=region)
        matching = [row for row in self.applied_exit
                    if (not entry_action and not exit_action or row["action"] == (entry_action or exit_action))
                    and row["tick"] - 1 <= entry_tick <= row["tick"] + 24
                    and (row["x"], row["y"]) == (entry.get("inputX"), entry.get("inputY"))]
        # SuckInCreature records the actor's final input and AppliedPassageAction.
        # A short transfer can finish entirely between two observation polls.
        if (not matching and entry_action and entry_action == exit_action and entry.get("kind") == "exit"
                and entry.get("id") and arrival.get("id") == entry["id"]):
            keys = entry.get("inputX"), entry.get("inputY")
            for issued in self.control:
                inputs = issued["inputs"]
                navigation = inputs.get("navigation") or {}
                if (issued["action"] == entry_action and issued["plan"].startswith("gate_exit_")
                        and navigation.get("kind") == "portal" and navigation.get("room") == self.offer["room"]
                        and (navigation.get("x"), navigation.get("y")) == tuple(self.mouth["tile"])
                        and keys != (0, 0) and issued["tick"] <= entry_tick):
                    matching.append({"action": entry_action, "tick": entry_tick, "x": keys[0], "y": keys[1],
                                     "source": "native_shortcut_entry"})
                    break
        if not matching:
            return self.outcome("interrupted", "gate_exit_input_unconfirmed", entry=entry, arrival=arrival)
        self.explorer.observe(state)
        return self.outcome("succeeded", "native_gate_region_arrival", entry=entry, arrival=arrival,
                            observedRoom=state["room"], observedRegion=region, observedTick=state["tick"],
                            appliedExit=max(matching, key=lambda row: row["tick"]))

    def prepare_exit(self, state, gate):
        if not self.mouth:
            center = gate["centerTileX"]
            arrived_from = state.get("ownArrival") or {}
            candidates = [mark for mark in state["habitat"]["visible"]
                          if mark["kind"] == "exit"
                          and (mark["tileX"] >= center + 8 if self.direction == 1 else mark["tileX"] < center - 8)
                          and (mark["tileX"], mark["tileY"]) != (arrived_from.get("tileX"), arrived_from.get("tileY"))]
            if not candidates:
                if state["tick"] - self.crossed["tick"] <= 48:
                    return "gate_wait_exit_view", {"frames": 8}
                return None
            mark = min(candidates, key=lambda m: (not m.get("reachable"),
                       abs(m["tileX"] * 20 + 10 - state["x"]) + abs(m["tileY"] * 20 + 10 - state["y"])))
            self.mouth = {"tile": [mark["tileX"], mark["tileY"]], "observedTick": state["tick"]}
            self.explorer.commit_goal(state, "exit", portal_key(mark))
        return self.explorer.continue_goal(state, return_home=False)

    def gate_state(self, state):
        gate = state.get("gateState") or {}
        phase = gate.get("phase")
        if not phase or not state["habitat"].get("gate"):
            return self.outcome("interrupted", "native_gate_state_lost")
        if gate.get("nativeMeetsRequirement") is False and not self.crossed:
            return self.outcome("blocked", "native_karma_unmet")
        if not self.phases or self.phases[-1]["phase"] != phase:
            self.phases.append({"phase": phase, "zone": gate["zone"], "tick": state["tick"],
                                "region": state["habitat"]["region"]})
        for event in self.explorer.observe(state):
            if event["kind"] == "gate_passed":
                self.crossed = event
        if self.crossed or self.explorer.gate:
            return None
        current = visible_gate_goal(state)
        if not current or any(current[k] != self.offer[k] for k in ("target", "direction", "requirement", "karmaIndex")):
            return self.outcome("interrupted", "gate_offer_changed")
        if not current["canAttempt"]:
            return self.outcome("blocked", "native_karma_unmet")

    def move(self, state):
        gate = state["gateState"]
        if gate["loadingWorld"]:
            return "gate_loading", {"frames": 8}
        if self.crossed:
            return self.prepare_exit(state, gate)
        if self.explorer.gate and gate["zone"] == self.far_zone:
            return "gate_wait", {"frames": 8}
        return self.explorer.gate_input(state)

    def read_applied(self, state):
        if (not self.mouth or state.get("room") != self.offer["room"] or state.get("epoch") != self.offer["epoch"]
                or state.get("slot") != self.offer["actor"][-1] or state.get("storySession") != self.offer["storySession"]):
            return
        applied = applied_action(state)
        if not applied:
            return
        receipt = scoped_input(state)
        x, y = (receipt or {}).get("x"), (receipt or {}).get("y")
        if not (x or y):
            return
        x, y = x or 0, y or 0
        for row in reversed(self.control):
            if row["action"] != applied or not row["plan"].startswith("gate_exit_"):
                continue
            inputs = row["inputs"]
            navigation = state.get("primitiveNavigation") or {}
            matches = (receipt and receipt.get("source") == "primitive_navigation"
                       and navigation.get("id") == applied and navigation.get("inputTick", -1) >= row["tick"])
            duration = max(16, state["tick"] - row["tick"])
            if matches and row["tick"] < state["tick"] <= row["tick"] + duration:
                sample = {"action": applied, "tick": state["tick"], "x": x, "y": y}
                if not self.applied_exit or self.applied_exit[-1] != sample:
                    self.applied_exit.append(sample)
            break


async def execute_region_gate(game, explorer, selection, deadline):
    gate = RegionGatePassage(selection, explorer)
    next_input = 0.0
    try:
        while True:
            state = await game.observe()
            if stop := gate.interruption(state):
                return stop
            if "dangerGeneration" in selection and state.get("dangerGeneration") != selection["dangerGeneration"]:
                return gate.outcome("interrupted", "stale_danger_generation")
            now = monotonic()
            if now >= deadline:
                return gate.outcome("blocked", "gate_exit_timeout" if gate.crossed else "gate_timeout")
            if state["status"] == "transition":
                if state.get("room") == selection["room"] and state["epoch"] == selection["epoch"]:
                    gate.read_applied(state)
                await asyncio.sleep(.025)
                continue
            if state["room"] != selection["room"]:
                return gate.arrival(state)
            gate.read_applied(state)
            if stop := gate.gate_state(state):
                return stop
            if now >= next_input:
                choice = gate.move(state)
                gate.supports.extend(event for event in explorer.drain_goal_events()
                                     if event["kind"].startswith(("navigation_support_", "gate_support_")))
                if not choice:
                    reason = ("gate_exit_unreachable" if gate.mouth else "gate_exit_not_visible") if gate.crossed else "gate_not_opening"
                    return gate.outcome("blocked", reason)
                plan, inputs = choice
                label = ("等待原生世界载入" if plan == "gate_loading" else
                         "等待对侧管口进入当前镜头" if plan == "gate_wait_exit_view" else
                         explorer.decision_summary(state, plan))
                recorded_plan = plan
                if gate.crossed and plan not in ("gate_loading", "gate_wait_exit_view"):
                    if plan in ("search", "turn_in_tunnel", "blocked_route_replan"):
                        return gate.outcome("blocked", "gate_exit_unreachable")
                    recorded_plan = "gate_exit_" + plan
                summary = f"模型目标 {selection['room']} · {label}"
                try:
                    route = route_command_args(state, explorer.brain, plan, inputs, explorer)
                    guard = {"actionRevision": state["actionRevision"]} if "actionRevision" in state else {}
                    action = await game.act(state, avoidDanger=True, text=summary, **route, **inputs, **guard)
                except ValueError as exc:
                    if reason := interrupted_by_danger(exc):
                        return gate.outcome("interrupted", reason)
                    if str(exc) == "slot_busy":
                        return gate.outcome("blocked", "slot_busy")
                    if str(exc) not in RETRYABLE_INPUT:
                        raise
                else:
                    gate.control.append({"action": action, "tick": state["tick"], "plan": recorded_plan, "inputs": inputs})
                    explorer.action_issued(plan, action, state, inputs)
                    next_input = now + inputs["frames"] / (80 if plan == "gate_cross" else 40)
                    if gate.mouth:
                        # A short pipe may consume this pulse and transfer the actor before the next timed poll.
                        continue
            await asyncio.sleep(.025)
    finally:
        if gate.control:
            await game.request("release")
