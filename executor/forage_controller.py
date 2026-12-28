"""Food selection, pursuit and failure memory for the resident player."""

from collections import deque
from time import monotonic

from actor_session import actor_goal_profile
from equipment import Equipment, food_hand_budget, scope as equipment_scope
from food_relay import food_route_safe
from support_graph import Support
from forager import Forager, native_food_mark
from regional_forage import can_switch_food, food_candidates
from tool_forage import MAX_WORK_TICKS, ToolForage, trait_for


NEAR_FOOD_SECONDS = 6
ROOM_FOOD_SECONDS = 15
FOOD_COOLDOWN_TICKS = 120
FOOD_SUPPORT_FAILURES = frozenset(("food_edge_blocked", "support_timeout"))
RETRYABLE_FOOD = FOOD_SUPPORT_FAILURES | {
    "time_limit", "no_progress", "target_not_observed", "target_unavailable", "target_no_longer_visible",
    "no_path_in_current_graph", "search_budget_exhausted", "fruit_jump_missed", "no_direct_control",
    "pickup_window_ended", "forage_route_obstructed", "held_food_unavailable",
    "native_food_no_nutrition", "holding_other_food", "nearby_food_left_local_area", "nearby_food_unsafe",
    "food_satisfied", "forage_skipped", "forage_target_reached", "tool_forage_unconfirmed",
}


def food_marks(state):
    return [mark for mark in (state.get("habitat") or {}).get("visible", ()) if mark.get("kind") == "food"
            and mark.get("itemId")]


def full_hands_target(state, marks, hand_status):
    if state.get("heldEdibleIds") or hand_status == "available":
        return None
    if not marks and state.get("toolForageSupported"):
        marks = [mark for mark in (state.get("habitat") or {}).get("visible", ()) if trait_for(mark).acquisition == "pop_open"
                 and mark.get("forageOpen") and mark.get("forageEligible") and mark.get("itemId")]
    if marks:
        pickup = state.get("foodPickupCandidate")
        return next((mark for mark in marks if mark["itemId"] == pickup), marks[0])


def reachable_food(state, marks, planner):
    """Use current pursuit and support evidence without a second entity cooldown."""
    ranked = food_candidates(state, marks, planner.food_support_failures(state), limit=None)
    ranked_ids = {option.item for option in ranked}
    x, y = state["x"], state["y"]
    def distance(mark):
        target_x = mark["x"] if mark.get("x") is not None else mark["tileX"] * 20 + 10
        target_y = mark["y"] if mark.get("y") is not None else mark["tileY"] * 20 + 10
        return (target_x - x) ** 2 + (target_y - y) ** 2, mark["itemId"]

    fallback = sorted(distance(mark) for mark in marks if mark["itemId"] not in ranked_ids
                      and planner.food_approach_evidence(state, mark).can_approach)
    return tuple(option.item for option in ranked) + tuple(item for _, item in fallback)


def visible_food(state, tried, planner, *, pickup_only=False):
    marks = [mark for mark in food_marks(state) if mark["itemId"] not in tried]
    if Forager.can_press_food_pickup(state) and (mark := native_food_mark(state, marks)):
        return mark["itemId"]
    return None if pickup_only or not marks else next(iter(reachable_food(state, marks, planner)), None)


class ForageController:
    def __init__(self):
        self.equipment = Equipment()
        self.tools = ToolForage()
        self.story = None
        self.eaten_scope = None
        self.cooldowns = {}
        self.eaten = set()

    def observe(self, state):
        habitat = state.get("habitat") or {}
        story = tuple(actor_goal_profile(state) or ()), state.get("storySession"), habitat.get("cycle")
        if story != self.story:
            self.story = story
            self.cooldowns.clear()
        scope = story, state["room"], state.get("epoch")
        if scope != self.eaten_scope:
            self.eaten_scope = scope
            self.eaten.clear()
        tick = state["tick"]
        for key, until in tuple(self.cooldowns.items()):
            if until <= tick:
                del self.cooldowns[key]
        receipt = state.get("lastFoodEaten") or {}
        if (receipt.get("room", scope[1]) == scope[1] and receipt.get("epoch", scope[2]) == scope[2]
                and receipt.get("itemId") and receipt.get("attribution") != "native_external_food"):
            self.eaten.add(receipt["itemId"])

    def excluded_food(self, state, strategy=None):
        self.observe(state)
        excluded = self.eaten | {item for room, item in self.cooldowns if room == state["room"]}
        return excluded | strategy.skipped_food if strategy is not None else excluded

    def waiting_for_food(self, state, planner, strategy, *, held=()):
        """A reachable moving target on cooldown can become available again without L2."""
        cooling = {item for room, item in self.cooldowns if room == state["room"]}
        if strategy is not None:
            cooling -= strategy.skipped_food
        if not cooling:
            return False
        if cooling.intersection(held):
            return True
        marks = [mark for mark in food_marks(state) if mark["itemId"] in cooling]
        return bool(marks and (not can_switch_food(state) or reachable_food(state, marks, planner)))

    def candidate(self, state, planner, *, strategy=None, home_target=None, room_scope=True):
        habitat = state["habitat"]
        target = strategy.food_target if strategy is not None else habitat["foodNeeded"]
        if (state["food"] >= target
                or habitat.get("doorClosing")):
            return None
        excluded = self.excluded_food(state, strategy)
        visible = food_marks(state)
        marks = [mark for mark in visible if mark["itemId"] not in excluded]
        hand_status = food_hand_budget(state)[0]
        if (full := full_hands_target(state, visible, hand_status)) and (item := full["itemId"]) not in excluded:
            if hand_status != "place" or item in reachable_food(state, marks, planner):
                method = "tool" if full.get("forageOpen") else "pickup" if item == state.get("foodPickupCandidate") else "approach"
                return {"target": item, "method": method}
        if not food_route_safe(state):
            return None
        if not can_switch_food(state):
            return None
        held = tuple(dict.fromkeys(state.get("heldEdibleIds") or ()))
        food = None
        if held:
            if len(held) <= 2 and not excluded.intersection(held):
                food = {"target": held[0], "method": "held", "held": held}
        elif pickup := planner.nearby_native_food(state, marks):
            food = {"target": pickup, "method": "pickup"}
        else:
            if not room_scope:
                marks = [mark for mark in marks if mark.get("reachable")
                         and not (mark.get("portalRoute") or {}).get("via") and mark.get("x") is not None
                         and mark.get("y") is not None and abs(mark["x"] - state["x"]) <= 65
                         and -24 <= mark["y"] - state["y"] <= 38
                         and (mark["x"] - state["x"]) * (mark.get("moveX") or 0) >= 0]
            item = next(iter(reachable_food(state, marks, planner)), None) if marks else None
            if item:
                food = {"target": item, "method": "approach"}
            if state.get("toolForageSupported") and (not item or next((
                    planner.food_approach_evidence(state, mark).reason == "controlled_food_throw"
                    for mark in visible if mark["itemId"] == item), False)):
                tools = self.tools.candidates(state, excluded, local_only=not room_scope)
                if tools:
                    food = {"target": tools[0].target, "method": "tool"}
        if food is None:
            return None
        budget = planner.return_budget(state, "food", witnessed=True, home_target=home_target,
                                       forage_estimate=self.attempt_seconds(food, room_scope=room_scope) * 40)
        if strategy is not None:
            budget = strategy.reserve(budget)
        return food if not budget.urgent else None

    @staticmethod
    def attempt_seconds(food, *, room_scope=True):
        if food["method"] == "tool":
            return MAX_WORK_TICKS / 40 + NEAR_FOOD_SECONDS
        return ROOM_FOOD_SECONDS if room_scope and food["method"] == "approach" else NEAR_FOOD_SECONDS

    def selection(self, state, parent, food, *, strategy=None, room_scope=True):
        selection = {**parent, "kind": "food", "target": food["target"], "room": state["room"], "epoch": state["epoch"],
                     "acceptedTick": state["tick"], "localPickup": food["method"] == "pickup",
                     "eatHeldFood": food.get("held", ()), "source": "local_survival",
                     "nearbyFoodTicks": food.get("workTicks", self.attempt_seconds(food, room_scope=room_scope) * 40),
                     "witnessedReturn": True, "localRoomFood": True,
                     "roomForage": room_scope and food["method"] in ("approach", "tool"),
                     "attemptedFoodIds": self.excluded_food(state, strategy) - {food["target"]}}
        if not room_scope:
            selection["nearbyFood"] = [state["x"], state["y"]]
        return selection

    def cooldown(self, state, item, *, tick=None):
        self.observe(state)
        self.cooldowns[state["room"], item] = (state["tick"] if tick is None else tick) + FOOD_COOLDOWN_TICKS

    def record(self, state, food, result, *, strategy=None, trace=None, goal_id=None):
        """Attribute an attempt to its last physical target and the frame it ended."""
        details = result["evidence"]
        item, reason = details.get("foodTarget", food["target"]), result["reason"]
        if reason == "native_food_consumed":
            receipt = details["lastFoodEaten"]
            if receipt.get("attribution") == "native_external_food":
                self.tools.attempts.discard(receipt["itemId"])
            else:
                self.eaten.add(receipt["itemId"])
        elif reason == "forage_skipped" and strategy is not None:
            strategy.skipped_food.add(item)
        elif reason in RETRYABLE_FOOD and reason not in ("forage_target_reached", "food_satisfied",
                                                         "holding_other_food", "nearby_food_unsafe"):
            self.cooldown(state, item, tick=details.get("observedTick"))
        row = {"category": "food", "room": state["room"], **food, "target": item, "status": result["status"], "reason": reason,
               "observedTick": details.get("observedTick", state["tick"])}
        row.update({key: details[key] for key in ("foodHandPlacement", "foodToolEffect", "foodToolRecovery") if key in details})
        if trace:
            trace("nearby_food_finished", state, goalId=goal_id, **row, lastFoodEaten=details.get("lastFoodEaten"))
        return row

    async def pursue(self, execute, game, state, selection, planner, deadline, *, trace=None, recover=None,
                     strategy=None, food=None, room_scope=True, opportunity_interrupt=None):
        """Run the same exact pickup, held-food or pursuit worker for every caller."""
        self.observe(state)
        revision = strategy.revision if strategy is not None else 0

        def report(result):
            return result, self.record(state, food, result, strategy=strategy, trace=trace, goal_id=selection.get("goalId"))

        if food is not None:
            selection = self.selection(state, selection, food, strategy=strategy, room_scope=room_scope)
            deadline = min(deadline, monotonic() + self.attempt_seconds(food, room_scope=room_scope))
        else:
            held = selection.get("eatHeldFood", ())
            method = "held" if held else "pickup" if selection.get("localPickup") else "approach"
            food = {"target": selection["target"], "method": method}
            if until := self.cooldowns.get((state["room"], food["target"])):
                return report({"status": "blocked", "reason": "prey_cooldown", "evidence": {"retryAtTick": until}})
        if trace:
            trace("nearby_food_started", state, goalId=selection.get("goalId"), **food)

        def interrupt(observed, budget):
            if opportunity_interrupt and (reason := opportunity_interrupt(observed, budget)):
                return reason
            if strategy is not None:
                if reason := strategy.stop_food(observed, revision):
                    return reason
                if strategy.rain_reserve_ticks and strategy.reserve(budget).urgent:
                    return "forage_rain_reserve"
            return None

        def stop_tool(observed, *, recovering=False):
            budget = planner.return_budget(observed, "food", witnessed=True, home_target=selection.get("returnShelter"))
            reason = interrupt(observed, budget)
            return budget.urgent or bool(reason and (not recovering or reason != "forage_target_reached"))

        option = next((candidate for candidate in self.tools.candidates(state, self.excluded_food(state, strategy),
                                                                        local_only=not room_scope)
                       if candidate.target == food["target"]), None) if food["method"] == "tool" else None
        placement = None
        if food["method"] != "held" and (option is None or option.weapon is None):
            original = equipment_scope(state)
            state, hand_status, placement = await self.equipment.free_for_food(game, state, food["target"], deadline, trace=trace)
            if equipment_scope(state) != original:
                return report({"status": "interrupted", "reason": "scene_changed", "evidence": {"observedTick": state["tick"]}})
            if hand_status != "available":
                result, row = report({"status": "blocked", "reason": "hands_full", "evidence": {
                    "handStatus": hand_status, "foodTarget": food["target"], "observedTick": state["tick"],
                    "heldItemIds": [item.get("itemId") for item in state.get("heldItems") or ()]}})
                result["blocker"] = self.blocker(state, planner, [row], [], category="hands_full", strategy=strategy)
                result["blocker"]["localContext"]["handStatus"] = hand_status
                return result, row
        observed_hit, meal, result = None, None, None
        if food["method"] == "tool":
            if option is not None:
                state, observed_hit, meal = await self.tools.run(game, state, planner, option, deadline, stop_tool)
            if meal:
                result = {"status": "succeeded", "reason": "native_food_consumed", "evidence": {
                    "lastFoodEaten": meal, "observedTick": state["tick"]}}
            elif observed_hit and option.trait.acquisition != "pop_open":
                selection.update(acceptedTick=state["tick"], foodToolTarget=option.target)
            else:
                result = {"status": "blocked", "reason": "tool_forage_unconfirmed", "evidence": {"observedTick": state["tick"]}}
        if result is None:
            result = await execute(game, selection, planner.memory, deadline, agent=planner, trace=trace, recover=recover,
                                   forage_interrupt=interrupt)
        if option and option.weapon:
            current = await game.observe()
            if observed_hit:
                result["evidence"]["foodToolEffect"] = observed_hit
            if (state["room"], state["epoch"], state.get("storySession"), state.get("dangerGeneration")) == (
                    current["room"], current["epoch"], current.get("storySession"), current.get("dangerGeneration")):
                recovered = await self.tools.recover_spear(self.equipment, game, current, planner, option,
                    min(deadline, monotonic() + 2.5), lambda observed: stop_tool(observed, recovering=True))
                if recovered:
                    result["evidence"]["foodToolRecovery"] = recovered
            if trace:
                trace("tool_forage_finished", current, goalId=selection.get("goalId"), target=option.target,
                      acquisition=option.trait.acquisition, impact=observed_hit, recovery=result["evidence"].get("foodToolRecovery"))
        if placement:
            result["evidence"]["foodHandPlacement"] = placement
        if "dangerGeneration" in selection:
            result["evidence"]["forageDangerGeneration"] = selection["dangerGeneration"]
        return report(result)

    def blocker(self, state, planner, attempts, searches, *, category=None, strategy=None, home_target=None):
        marks = food_marks(state)
        habitat = state.get("habitat") or {}
        hands = [item.get("itemType") or item.get("itemId") for item in state.get("heldItems") or ()]
        safe = food_route_safe(state) and can_switch_food(state)
        excluded = self.excluded_food(state, strategy)
        eligible = [mark for mark in marks if mark["itemId"] not in excluded]
        reachable = reachable_food(state, eligible, planner) if eligible and safe else ()
        if category is None:
            if not safe:
                category = "predator_blocking_path" if (state.get("danger") or {}).get("level") in ("caution", "emergency") else "forage_support_unavailable"
            elif Forager.hands_full(state) and not state.get("heldEdibleIds"):
                category = "hands_full"
            else:
                category = "prey_out_of_reach" if marks else "no_observed_food_remaining"
        summary = {
            "predator_blocking_path": "当前危险阻止了安全觅食和观测",
            "forage_support_unavailable": "当前体位没有可用于觅食的实体支撑",
            "forage_support_input_unconfirmed": "多次移动到观测点的输入均未得到原生执行回执",
            "hands_full": "原生手槽已满，无法拾取当前食物",
            "prey_out_of_reach": "从已核验的觅食支撑无法接近剩余可见食物",
            "no_observed_food_remaining": "已检查可达观测点，未发现可拾取的食物",
            "forage_frontier_exhausted": "当前可达的观测点与已观察到的外围出口均已查尽",
            "rain_budget_exhausted": "剩余雨时已触及返棚预算",
            "forage_execution_budget_expired": "在当前执行时限内未能吃到目标食量",
            "no_confirmed_home_route": "当前观测没有通往已确认避难所的下一段",
            "held_food_unavailable": "手中食物的原生进食动作无法确认",
        }[category]
        history = deque(maxlen=12)
        for attempt in attempts:
            history.append({"action": attempt["method"], "target": attempt["target"], "attempts": 1, "result": attempt["reason"]})
        for search in searches:
            history.append({"action": "check_food_viewpoint", "target": search["support"], "attempts": 1, "result": search["reason"]})
        exits = [f"{mark['tileX']},{mark['tileY']}" for mark in habitat.get("visible", ())
                 if mark.get("kind") == "exit" and mark.get("reachable")]
        suggestions = [] if category == "forage_frontier_exhausted" else [f"switch_exit:{mouth}" for mouth in exits]
        if home_target:
            suggestions.insert(0, f"hibernate:{home_target}")
        return {"category": category, "summary": summary, "where": {"room": state.get("room"),
                "tile": [habitat.get("tileX"), habitat.get("tileY")], "posture": state.get("animation"),
                "bodyMode": state.get("bodyMode"), "grounded": state.get("grounded"),
                "target": attempts[-1]["target"] if attempts else state.get("room")},
                "whatTried": list(history), "localContext": {"hands": hands, "visibleFoodCount": len(marks),
                "reachableFoodCount": len(reachable), "coolingFoodCount": sum(mark["itemId"] in excluded for mark in marks),
                "blockingCreature": (state.get("danger") or {}).get("creatureId"), "alternativeExits": exits,
                "rainSec": habitat.get("rainTicks", 0) / 40}, "suggestedNext": suggestions or ["wait"]}
