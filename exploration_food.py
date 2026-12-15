"""Select native food routes and preserve same-actor consumption evidence."""
from food_support_route import SupportRoute
from support_graph import plan_food_support_route
from navigation_feedback import food_reachability
from regional_forage import food_candidates, can_switch_food, food_posture, RECHECK_TICKS, SWITCH_ADVANTAGE_TICKS
from bat_pursuit import scope as bat_scope
from forager import Forager, native_food_mark
from food_relay import food_route_safe
from input_receipt import input_keys
from journey_memory import story_identity
from gameplay_experience import DEFAULT_LEG_TICKS


class ExplorationFood:
    def regional_food_ready(self, state):
        return (can_switch_food(state) and food_route_safe(state) and not state.get("heldEdibleIds")
                and not self.brain.hands_full(state) and not self.brain.fruit_jump and not self.brain.throw_forage.attempt)

    def regional_food_preemptible(self, state, goal):
        return bool(goal and goal.kind == "food" and goal.regional_food and not goal.paused
                    and self.regional_food_ready(state))

    def rank_regional_food(self, state, marks, *, retain=None):
        tick, room = state["tick"], state["room"]
        pickup = state.get("foodPickupCandidate") if state.get("itemPickupCandidateKnown") else None
        marks = [mark for mark in marks if mark.get("itemId") == pickup or
                 max(self.goal_cooldowns.get((room, mark.get("itemId")), 0),
                     self.brain.failed.get((room, mark.get("itemId")), 0)) <= tick]
        self.regional_food_candidates = food_candidates(state, marks, retain=retain)
        self.regional_food_check = bat_scope(state), tick, pickup
        return self.regional_food_candidates

    def select_regional_food(self, state, candidate):
        self.commit_goal(state, "food", candidate.item, regional_food=True)
        self.brain.target = candidate.item
        if candidate.route:
            self.goal.food_support_route = SupportRoute(candidate.route, state, item_id=candidate.item)

    def refresh_regional_food(self, state, *, excluded=()):
        goal = self.goal
        if not self.regional_food_preemptible(state, goal) or goal.room != state.get("room"):
            return
        scope, tick = bat_scope(state), state["tick"]
        pickup = state.get("foodPickupCandidate") if state.get("itemPickupCandidateKnown") else None
        marks = [mark for mark in state["habitat"]["visible"] if mark.get("itemId") not in excluded]
        current_visible = any(mark.get("itemId") == goal.key for mark in marks)
        if (current_visible and self.regional_food_check and self.regional_food_check[0] == scope
                and self.regional_food_check[2] == pickup and tick - self.regional_food_check[1] < RECHECK_TICKS):
            return
        candidates = self.rank_regional_food(state, marks, retain=goal.key)
        if not candidates or candidates[0].item == goal.key:
            return
        better = candidates[0]
        primary = next((item for item in candidates if item.item == goal.key), None)
        if (better.evidence == "native_pickup" or primary is None or
                primary.estimate - better.estimate >= SWITCH_ADVANTAGE_TICKS):
            self.finish_goal(state, "food_approach_changed" if primary is None else "food_faster_candidate")
            self.select_regional_food(state, better)
        elif primary:
            self.regional_food_candidates = (primary, *(item for item in candidates if item.item != primary.item))

    def start_regional_food(self, state, marks):
        if self.goal or not self.regional_food_ready(state):
            return None
        ranked = self.rank_regional_food(state, marks)
        if ranked:
            self.select_regional_food(state, ranked[0])
            return self.continue_goal(state, False, opportunistic_food=True)
        return None

    def start_unranked_food(self, state, marks, *, inspect_relays=False):
        return self.start_regional_food(state, marks)

    def wait_for_food_landing(self, state):
        if self.regional_food_settle == bat_scope(state) and not can_switch_food(state):
            return "hold_goal", {"frames": 2}
        self.regional_food_settle = None
        return None

    def guard_food_shortcut(self, state, choice):
        return choice  # Native EnterPipe validates the selected target.

    def food_support_move(self, state, goal, mark):
        if goal.food_support_route is None:
            detail = {}
            plan = plan_food_support_route(state, goal.key, diagnostic=detail)
            if plan is None:
                return self.wait_for_native_plan(state, goal, detail)
            goal.support_wait = None
            goal.food_support_route = SupportRoute(plan, state, item_id=goal.key)
        route = goal.food_support_route
        _, status, move = self.step_support(state, route, "food_support")
        if status in ("arrived", "blocked"):
            goal.food_support_route = None
            if status == "blocked":
                self.finish_goal(state, route.failure)
        return move

    def food_approach_evidence(self, state, mark, evidence=None, *, shot=None):
        return evidence or food_reachability(state, mark)

    def commit_food_move(self, state, plan, inputs, *, return_home=False):
        if self.brain.target and (plan in ("collect", "eat") or "navigation" in inputs and inputs["navigation"]["kind"] == "food"):
            if not self.goal or self.goal.key != self.brain.target:
                self.commit_goal(state, "food", self.brain.target, return_home, regional_food=not return_home)
            return plan, inputs
        return None

    def reserve_food(self, state, *, tried=()):
        """Allow a nearby extra bite while leaving a buffer for the verified return route."""
        habitat = state["habitat"]
        if not habitat["foodNeeded"] <= state["food"] < habitat.get("foodMax", habitat["foodNeeded"]):
            return None
        item = self.nearby_native_food(state)
        if not item or item in tried or self.goal_cooldowns.get((state["room"], item), 0) > state["tick"]:
            return None
        budget = self.return_budget(state, "food", witnessed=True)
        return item if budget.route is not None and budget.remaining >= budget.required + self.RESERVE_SPARE_TICKS else None

    def opportunistic_reserve_move(self, state):
        item = self.reserve_food(state)
        if not item:
            return None
        room, epoch, tick = state["room"], state["epoch"], state["tick"]
        if not self.reserve_attempt or self.reserve_attempt[:3] != (room, epoch, item):
            self.reserve_attempt = room, epoch, item, tick
        elif tick - self.reserve_attempt[3] >= self.RESERVE_ATTEMPT_TICKS:
            if self.goal and self.goal.kind == "food" and self.goal.key == item:
                self.finish_goal(state, "no_progress")
            else:
                self.goal_cooldowns[room, item] = tick + self.GOAL_RETRY_DELAY
            return None
        if not self.goal or self.goal.kind != "food" or self.goal.key != item:
            if self.goal:
                self.finish_goal(state, "nearby_reserve_food")
            self.commit_goal(state, "food", item)
        self.brain.target = item
        if item in (state.get("heldEdibleIds") or ()):
            return self.brain.eat_move(state)
        if fly := self.brain.native_fly_candidate(state):
            return self.brain.fly_pickup_move(state, fly)
        if input_keys(state).get("pickup"):
            return "release_pickup", {"frames": 3}
        self.brain.collect_target = next(mark for mark in state["habitat"]["visible"]
                                         if mark["kind"] == "food" and mark.get("itemId") == item)
        return "collect", {"frames": 6, "pickup": True}

    def food_support_failures(self, state):
        scope, tick = bat_scope(state), state["tick"]
        self.failed_food_support = {key: until for key, until in self.failed_food_support.items()
                                    if key[0] == scope and tick < until}
        posture = food_posture(state)
        return {edge for _, pose, edge in self.failed_food_support if pose == posture}

    @staticmethod
    def nearby_native_food(state, marks=None):
        if not food_route_safe(state) or not state.get("grounded") or state["habitat"].get("doorClosing"):
            return None
        held = tuple(dict.fromkeys(state.get("heldEdibleIds") or ()))
        if held:
            return held[0] if len(held) <= 2 else None
        if not Forager.can_press_food_pickup(state):
            return None
        if mark := native_food_mark(state, marks):
            return mark["itemId"]

    @staticmethod
    def food_receipt_key(receipt):
        return receipt.get("itemId"), receipt.get("action"), receipt.get("tick")

    def valid_food_outcome(self, row):
        if not isinstance(row, dict) or not isinstance(row.get("receipt"), dict):
            return False
        receipt = row.get("receipt") or {}
        item, action, tick = self.food_receipt_key(receipt)
        before, after = receipt.get("foodBefore"), receipt.get("foodAfter")
        return (row.get("identity") == self.memory.data["identity"] and row.get("outcome") == "succeeded"
                and isinstance(row.get("room"), str) and bool(row["room"])
                and type(row.get("cycle")) is int and row["cycle"] >= 0
                and isinstance(item, str) and item and row.get("target") == item
                and type(action) is int and action > 0 and type(tick) is int and tick >= 0
                and type(before) is int and type(after) is int and 0 <= before < after)

    def cache_food_outcome(self, sample):
        room, cycle = sample["room"], sample["cycle"]
        key = self.food_receipt_key(sample["receipt"])
        if any(previous["room"] == room and previous["cycle"] == cycle
               and previous.get("session") == sample.get("session")
               and self.food_receipt_key(previous["receipt"]) == key for previous in self.food_history):
            return False
        self.food_history.append(sample)
        self.harvested_at[room] = max(cycle, self.harvested_at.get(room, -1))
        return True

    def food_outcomes(self, room=None, *, limit=8):
        if limit <= 0:
            return []
        return [row for row in reversed(self.food_history) if room is None or row["room"] == room][:limit]

    def remember_food(self, state, *, record=True):
        habitat = state["habitat"]
        room, cycle = state["room"], habitat["cycle"]
        if state["status"] == "dead":
            if state.get("carried"):
                self.forage_danger.add((room, cycle))
            return
        receipt = state.get("lastFoodEaten")
        if isinstance(receipt, dict) and receipt:
            sample = {"identity": story_identity(state), "kind": "native_food", "outcome": "succeeded",
                      "source": "native_food_consumption", "room": room, "cycle": cycle,
                      "session": state.get("storySession"), "target": receipt.get("itemId"), "tick": receipt.get("tick"),
                      "ended": receipt.get("tick"), "receipt": receipt}
            arrival = state.get("ownArrival") or {}
            latest_arrival = arrival.get("tick", -1) if arrival.get("room") == room else -1
            if (state["status"] == "ready" and self.valid_food_outcome(sample)
                    and 0 <= state["tick"] - receipt["tick"] <= 120 and receipt["foodAfter"] <= state["food"]
                    and latest_arrival < receipt["tick"]
                    and self.cache_food_outcome(sample) and record and self.outcome_memory):
                # Include the native action so two identical ticks from different lives
                # can remain distinct, while reconnecting to the same body is idempotent.
                self.outcome_memory.record_outcome({**sample, "context": str(receipt["action"])},
                                                   f"native-food:{cycle}:{sample['session']}")
        marks = {mark["itemId"]: mark for mark in habitat["visible"]
                 if mark["kind"] == "food" and mark.get("itemId") and mark.get("reachable")}
        edible = len(marks)
        previous_cycle, count = self.food_sightings.get(room, (-1, 0))
        if cycle > previous_cycle or cycle == previous_cycle and edible > count:
            self.food_sightings[room] = cycle, edible
            self.food_vantages[room] = (state["x"], state["y"])

    def has_food_search_budget(self, state):
        budget = self.return_budget(state, "food", witnessed=True)
        return budget.route is not None and not budget.urgent

    def food_route(self, state, *, witnessed=False, excluded_rooms=()):
        habitat, room = state["habitat"], state["room"]
        cycle = habitat["cycle"]
        # Another life may restore the same fruit. Long-term proof of a past
        # meal nominates a site, and a new sighting or empty sweep updates it.
        sites = []
        excluded = self.spent_food_rooms.union(excluded_rooms)
        for target in self.food_sightings.keys() | self.harvested_at.keys():
            seen_cycle, count = self.food_sightings.get(target, (-1, 0))
            harvested = self.harvested_at.get(target, -1)
            if (target in excluded or target not in self.memory.rooms or max(harvested, seen_cycle) > cycle
                    or not count and harvested < 0 or target == room and not count):
                continue
            checked = self.food_sources.penalty(state, target)
            age = cycle - max(harvested, seen_cycle)
            confidence = min(4, count) + (3 if harvested >= 0 else 0) - min(2, age * .5) - checked * 4
            if any(place == target for place, _ in self.forage_danger):
                confidence -= 2.5
            sites.append((confidence, max(harvested, seen_cycle), target))
        choices = []
        for confidence, recent, target in sorted(sites, reverse=True)[:self.FOOD_ROUTE_CANDIDATES]:
            budget = self.food_budget(state, room=target, witnessed=witnessed)
            if budget.outbound is None or budget.urgent or witnessed and budget.route is None:
                continue
            risk = self.experience.risk_ticks(target) / 200 if self.experience else 0
            cost = .45 * (budget.travel + budget.work) / DEFAULT_LEG_TICKS
            choices.append((confidence - cost - risk, recent, target, budget.outbound))
        target, route = max(choices)[2:] if choices else (None, None)
        if target != self.food_room:
            self.food_room = target
            self.food_since = None
        return route
