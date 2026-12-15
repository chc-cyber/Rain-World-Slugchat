"""Small, reversible detours in the execution of an authorized route."""

from dataclasses import dataclass, replace
from math import hypot
from motion_lease import release_motion
from time import monotonic

from companion_context import solo_goal_profile, solo_goal_scene
from equipment import (equipment_ready, equipment_route, food_hand_budget, held_equipment, inventory_receipt,
                       loose_equipment, placement_permitted, reconcile_equipment_attempts, release_equipment_motion,
                       scope as equipment_scope)
from goal_execution import execute_model_goal
from food_relay import food_route_safe
from support_graph import SupportSearch
from forage_controller import food_marks, reachable_food
from item_values import item_value, loadout_wants_item
from journey_memory import story_identity
from forager import Forager
from regional_forage import can_switch_food
from threat_state import danger_level, route_hazard


MAX_SINGLE_SECONDS = 2.5
ROUTE_SHARE = .20
MIN_WORK_TICKS = 16
MIN_SCORE = .20
BUDGET_CAPPED = "distraction_budget_capped"


@dataclass(frozen=True)
class Opportunity:
    item: str
    category: str
    method: str
    score: float
    work: int
    choice: tuple | None = None
    held: tuple = ()


def opportunity_score(state, item, weight, rain_slack):
    dx = state["x"] - (state["x"] if item.get("x") is None else item["x"])
    dy = (state["y"] if item.get("y") is None else item["y"]) - state["y"]
    danger = .65 if danger_level(state) == "watch" else 0
    rain = max(0, 1 - rain_slack / 4000)
    cost = 1 + hypot(dx, dy) / 54 + max(0, dy) / 24 + rain + danger
    return item_value(state, item).base_value * weight / cost


class RouteOpportunities:
    def __init__(self, selection, deadline, priority, strategy):
        self.selection = selection
        self.deadline = deadline
        self.priority = priority
        self.strategy = strategy
        self.total = max(0, deadline - monotonic()) * ROUTE_SHARE
        self.spent = 0
        self.capped = False
        self.tried = set()
        self.observed = None
        self.attempts = []
        self.meals = []

    def available(self):
        return max(0, min(self.total - self.spent, self.deadline - monotonic(), MAX_SINGLE_SECONDS))

    def slack(self, budget):
        stability = self.selection.get("stability", .5)
        reserve = 200 + 400 * stability
        if self.strategy is not None:
            reserve = self.strategy.reserve(budget).required - budget.required + reserve
        return budget.remaining - budget.required - reserve

    def safe(self, state):
        habitat = state.get("habitat") or {}
        return (food_route_safe(state) and not route_hazard(state) and not state.get("breathControl")
                and not (habitat.get("gate") or habitat.get("doorClosing"))
                and type(habitat.get("rainTicks")) is int)

    def choose(self, state, planner, budget, *, only=None):
        reconcile_equipment_attempts(state, self.selection, self.attempts)
        weight = self.selection["opportunityWeight"]
        if weight == 0 or not self.safe(state) or (slack := self.slack(budget)) < MIN_WORK_TICKS:
            return None
        work_limit = min(self.available() * 40, slack)
        if work_limit < MIN_WORK_TICKS:
            self.capped |= self.spent > 0 and (self.total - self.spent) * 40 < MIN_WORK_TICKS
            return None
        if only is None:
            # A landing or newly reachable prey can open a shorter window than
            # the normal eight-tick scan interval, even with unchanged hands.
            food_window = None
            target = self.strategy.food_target if self.strategy is not None else state["habitat"]["foodNeeded"]
            if state["food"] < target and can_switch_food(state):
                food_window = frozenset((mark["itemId"], mark.get("reachable")) for mark in food_marks(state))
            observed = (state["room"], state["epoch"], state["tick"], state.get("foodPickupCandidate"),
                        state.get("itemPickupCandidate"), tuple(state.get("heldEdibleIds") or ()), food_window)
            if self.observed and observed[:2] == self.observed[:2] and observed[3:] == self.observed[3:] and (
                    0 <= observed[2] - self.observed[2] < 8):
                return None
            self.observed = observed
        def remaining(item):
            return (only is None or only.item == item) and (state["room"], item) not in self.tried

        candidates = list(self.food(state, planner, remaining, weight, slack, work_limit))
        if only is None or only.category != "food":
            candidates.extend(self.equipment(state, remaining, weight, slack, work_limit))
        return max(candidates, key=lambda option: (option.score, -option.work, option.item), default=None)

    def food(self, state, planner, remaining, weight, slack, limit):
        habitat = state["habitat"]
        target = self.strategy.food_target if self.strategy is not None else habitat["foodNeeded"]
        if state["food"] >= target or not can_switch_food(state):
            return
        excluded = self.priority.excluded_food(state, self.strategy)
        held = tuple(dict.fromkeys(state.get("heldEdibleIds") or ()))
        if held:
            if len(held) <= 2 and remaining(held[0]) and not excluded.intersection(held) and limit >= 24:
                item = next((item for item in state.get("heldItems") or () if item.get("itemId") == held[0]), {})
                score = opportunity_score(state, {**item, "kind": "food", "itemId": held[0]}, weight, slack)
                if score >= MIN_SCORE:
                    yield Opportunity(held[0], "food", "held", score, 24, held=held)
            return
        if food_hand_budget(state)[0] not in ("available", "place"):
            return
        pickup = state.get("foodPickupCandidate") if state.get("itemPickupCandidateKnown") else None
        for mark in food_marks(state):
            item = mark["itemId"]
            if not remaining(item) or item in excluded:
                continue
            score = opportunity_score(state, mark, weight, slack)
            if score < MIN_SCORE:
                continue
            if item == pickup and Forager.can_press_food_pickup(state):
                if limit >= 32:
                    yield Opportunity(item, "food", "pickup", score, 32)
                continue
            if (mark.get("x") is None or mark.get("y") is None or (mark.get("portalRoute") or {}).get("via")
                    or (mark.get("foodAirSegment") or {}).get("via")):
                continue
            dx, dy = abs(mark["x"] - state["x"]), mark["y"] - state["y"]
            work = 40 + int(dx / 2.4 + max(0, dy) / 1.5)
            if (dx <= 85 and -24 <= dy <= 44 and work <= limit
                    and item in reachable_food(state, [mark], planner)):
                yield Opportunity(item, "food", "approach", score, work)

    def equipment(self, state, remaining, weight, slack, limit):
        if not equipment_ready(state):
            return
        habitat = state["habitat"]
        held = [item for item in state["heldItems"] if item.get("hand") in (0, 1)]
        # A return to the final shelter reserves hands and time for hibernation.
        if habitat.get("shelter") and self.selection["kind"] == "shelter" and state["room"] == self.selection["target"]:
            return
        search = SupportSearch(state)
        for mark in loose_equipment(state):
            if not remaining(mark["itemId"]) or not loadout_wants_item(state, mark) or held_equipment(state, mark):
                continue
            profile = item_value(state, mark)
            score = opportunity_score(state, mark, weight, slack)
            if score < MIN_SCORE:
                continue
            drop = None
            work_to_place = 0
            if len(held) >= 2:
                permitted = [item for item in held if placement_permitted(state, item)]
                if not permitted:
                    continue
                drop = min(permitted, key=lambda item: (item_value(state, item).base_value,
                            item["hand"] == state.get("nextThrowHand"), -item["hand"]))
                if profile.base_value < 1.5 * item_value(state, drop).base_value:
                    continue
                drop = drop["itemId"]
                work_to_place = 16
            if route := equipment_route(state, mark, search):
                support, work = route
                if work + work_to_place <= limit:
                    yield Opportunity(mark["itemId"], profile.category, "pickup_item", score, work + work_to_place,
                                      (mark, support, work + work_to_place, drop))

    async def run(self, game, state, planner, option, *, trace, notify_forage, started, start_tick):
        room = state["room"]
        limit = self.available()
        deadline = min(self.deadline, started + limit)
        self.tried.add((room, option.item))

        def stop(observed, budget=None):
            if observed["tick"] - start_tick >= limit * 40 or monotonic() >= deadline:
                return BUDGET_CAPPED
            if not self.safe(observed) or not self.selection["opportunityWeight"]:
                return "opportunity_scope_changed"
            if budget is None:
                budget = planner.return_budget(observed, witnessed=self.selection.get("witnessedReturn", False),
                                               home_target=self.selection.get("returnShelter"))
            return "opportunity_rain_reserve" if self.slack(budget) < 0 else None

        row = {"room": room, "target": option.item, "category": option.category, "method": option.method,
               "score": round(option.score, 3)}
        if trace:
            trace("route_opportunity_started", state, goalId=self.selection.get("goalId"), **row)
        if option.category == "food":
            if notify_forage:
                notify_forage(state, "foraging", "nearby_food_opportunity", option.item)
            food = {"target": option.item, "method": option.method, "workTicks": option.work,
                    **({"held": option.held} if option.held else {})}
            selection = {**self.selection, "closeShelter": False, "viaSupport": None,
                         **{key: state[key] for key in ("dangerGeneration", "actionRevision") if key in state}}
            result, _ = await self.priority.pursue(execute_model_goal, game, state, selection, planner, deadline,
                                                   food=food, trace=trace, strategy=self.strategy, room_scope=False,
                                                   opportunity_interrupt=stop)
            row.update(status=result["status"], reason=result["reason"])
            if receipt := result["evidence"].get("lastFoodEaten"):
                row["receipt"] = receipt
                if result["reason"] == "native_food_consumed":
                    self.meals.append(receipt)
            if notify_forage:
                notify_forage(state, row["status"], row["reason"], option.item, receipt=row.get("receipt"))
        else:
            outcome = {}
            receipt = await self.priority.equipment.acquire(game, state, planner, deadline, trace=trace,
                strategy=self.strategy, return_shelter=self.selection.get("returnShelter"), choice=option.choice,
                interrupt=stop, outcome=outcome)
            row.update(status="succeeded" if receipt else "blocked",
                       reason="native_equipment_picked_up" if receipt else outcome.get("reason") or "equipment_outcome_receipt_missing")
            if native := outcome.get("nativeNavigation"):
                row["nativeNavigation"] = native
            if "pickupAction" in outcome:
                row.update(pickupAction=outcome["pickupAction"], pickupInput=outcome.get("pickupInput"))
            if receipt:
                row["receipt"] = receipt

        if option.category == "food":
            await release_motion(game)
        else:
            await release_equipment_motion(game, state, equipment_scope(state), outcome.get("action"))
        observed = await game.observe()
        if (option.category != "food" and not row.get("receipt")
                and (observed.get("storySession"), observed.get("slot"), story_identity(observed)) ==
                    (state.get("storySession"), state.get("slot"), story_identity(state))
                and (held := inventory_receipt(observed, option.choice[0], exact=True))):
            row.update(status="succeeded", reason="observed_held", receipt=held)
        worked = max(0, monotonic() - started, (observed["tick"] - start_tick) / 40)
        self.spent += worked
        if row["status"] != "succeeded" and worked >= limit:
            row["reason"] = BUDGET_CAPPED
            self.capped = True
        row.update(usedTicks=round(worked * 40), observedTick=observed["tick"])
        self.attempts.append(row)
        if trace:
            trace("route_opportunity_finished", observed, goalId=self.selection.get("goalId"), **row)
        return observed

    def annotate(self, result):
        evidence = result["evidence"]
        if self.attempts:
            evidence.update(opportunityAttempts=self.attempts, foodConsumed=self.meals,
                            opportunityBudget={"limitTicks": int(self.total * 40), "usedTicks": round(self.spent * 40)})
        if result["status"] == "blocked" and (self.capped or self.attempts and (
                self.total - self.spent) * 40 < MIN_WORK_TICKS):
            note = {"action": "resume_authorized_route", "result": BUDGET_CAPPED}
            target = result.get("blocker") or evidence
            target.setdefault("whatTried", []).append(note)
        return result


async def execute_opportunity_route(game, selection, planner, deadline, *, priority, trace, recover=None,
                                    strategy=None, notify_forage=None):
    """Use the native route worker both before and after each local attempt."""
    if not selection["opportunityWeight"] or selection.get("viaSupport"):
        return await execute_model_goal(game, selection, planner.memory, deadline, agent=planner, trace=trace,
                                        recover=recover)
    detours = RouteOpportunities(selection, deadline, priority, strategy)
    stopped_budget = None

    def candidate(state, budget):
        nonlocal stopped_budget
        if (option := detours.choose(state, planner, budget)) is not None:
            stopped_budget = budget
            return option
        return None

    async def take(state, pending, old, _progress):
        if not same_route_scene(state, pending):
            return
        budget = stopped_budget
        course = state.get("habitat") or {}
        if type(course.get("rainTicks")) is int:
            budget = replace(budget, remaining=course["rainTicks"])
        if old.category != "food" and (held := inventory_receipt(state, old.choice[0], exact=True)):
            detours.tried.add((state["room"], old.item))
            detours.attempts.append({"room": state["room"], "target": old.item, "category": old.category,
                                     "method": old.method, "status": "succeeded", "reason": "already_held",
                                     "receipt": held,
                                     "usedTicks": 0})
            return
        option = detours.choose(state, planner, budget, only=old)
        if option is None:
            detours.tried.add((state["room"], old.item))
        else:
            observed = await detours.run(game, state, planner, option, trace=trace, notify_forage=notify_forage,
                                         started=monotonic(), start_tick=state["tick"])
            if same_route_scene(observed, pending):
                pending["acceptedTick"] = observed["tick"]

    result = await execute_model_goal(game, selection, planner.memory, deadline, agent=planner, trace=trace,
                                      recover=recover, route_opportunity=candidate, take_opportunity=take)
    return detours.annotate(result)


def same_route_scene(state, selection):
    return (state.get("room"), state.get("epoch"), state.get("storySession"), solo_goal_profile(state)) == (
            selection["room"], selection["epoch"], selection["storySession"], selection["actor"]) and (
            state.get("intent") == "manual" and not state.get("carried") and solo_goal_scene(state)
            and not any(state.get(key) != selection[key] for key in ("dangerGeneration", "actionRevision") if key in selection))
