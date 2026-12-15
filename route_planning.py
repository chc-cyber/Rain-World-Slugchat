"""Select room routes and weigh observed travel, danger, and rain costs."""

from dataclasses import replace
from heapq import heappop, heappush
from itertools import count

from bat_pursuit import scope as bat_scope
from companion_context import ROUTE_SEARCH_STATES, planned_route_legs, route_leg_plan, unseen_threat_cost, witnessed_frontier_exits
from exploration_state import ReturnBudget
from food_relay import food_route_safe
from food_support_route import SupportRoute
from gameplay_experience import DEFAULT_LEG_TICKS
from journey_memory import RouteNode, breath_recovery, portal_key, room_crossing, route_node
from input_receipt import input_keys
from motion_profiles import stability_weight
from navigation_feedback import portal_reachability, usable_exit_route
from support_graph import plan_gate_support_route, plan_portal_support_route
from threat_state import danger_level


def crossing(state):
    if passage := room_crossing(state):
        entry, arrival = passage
        if not entry.get("carried") and not arrival.get("carried"):
            return {"entry": entry, "arrival": arrival}


def shelter_door_opening(state):
    habitat = state.get("habitat") or {}
    return (state.get("status") == "ready" and state.get("room") == state.get("viewRoom")
            and habitat.get("shelter") and habitat.get("doorOpening") and not habitat.get("doorClosing"))


class RoutePlanning:
    def alternative_exits(self, state, blocked_target):
        room = state["room"]
        blocked = self.local_exit_blocks(state)
        return [{"kind": mark["kind"], "target": portal_key(mark)}
                for mark in state["habitat"].get("visible", ())
                if mark.get("kind") == "exit" and portal_key(mark) != blocked_target
                and (room, portal_key(mark)) not in blocked
                and portal_reachability(state, mark).status == "complete"]

    def detour_blocked_exit(self, state, candidate, blocked_target, kind):
        if kind not in ("exit", "tunnel", "known_route", "shelter"):
            return None
        self.route_obstructions.remember_exhausted(state, blocked_target)
        explore = candidate.get("explorationDetour") and kind == "exit"
        if not explore and kind not in ("known_route", "shelter"):
            return None
        room = state["room"]
        blocked = self.route_obstructions.blocked_exits(state, all_rooms=True)
        exits = self.memory.rooms.get(room, {}).get("exits", {})
        options = []
        affordable = set()
        for alternative in self.alternative_exits(state, blocked_target):
            mouth = alternative["target"]
            if explore:
                budget = self.return_budget(state, "exit", mouth, witnessed=True,
                                            home_target=candidate.get("returnShelter"))
                if not budget.urgent:
                    affordable.add(mouth)
                continue
            route = self.route(state, candidate["target"], blocked,
                               first_blocked={(room, other) for other in exits if other != mouth})
            if not route or route[0] != mouth:
                continue
            legs = [route_leg_plan(leg) for leg in planned_route_legs(self.memory, route_node(state), route)]
            budget = self.return_budget(state, "known_route", mouth, planned_legs=legs,
                                        witnessed=candidate.get("witnessedReturn", False),
                                        home_target=candidate.get("returnShelter"))
            if budget.outbound and not budget.urgent and (not candidate.get("witnessedReturn") or budget.route is not None):
                options.append((budget.work, mouth, legs))
        if affordable:
            excluded = {(room, portal_key(mark)) for mark in state["habitat"].get("visible", ())
                        if mark.get("kind") == "exit" and portal_key(mark) not in affordable}
            mark = self.frontier_exit(state, backtrack=True, excluded=excluded)
            if mark and portal_key(mark) in affordable:
                return {**candidate, "target": portal_key(mark)}
        if options:
            return {**candidate, "legs": min(options, key=lambda row: row[:2])[2]}

    def travel_ticks(self, state, route, *, start_node=None):
        if self.experience:
            return self.experience.route_ticks(self.memory, state, route, start_node=start_node)
        return DEFAULT_LEG_TICKS * len(route)

    def recent_transfer_retry_cost(self, state, node, mouth):
        if node.ingress is None or node.footing is not None:
            return 0
        leg = self.memory.route_leg(node, mouth)
        if leg and leg.transfer == "same_ingress":
            return 0
        # Future foothold is unknown. Avoid spending another leg on a recently
        # failed ingress when a measured detour is still available.
        recent = any((failed.posture.room, failed.posture.mouth, failed.posture.arrival) ==
                     (node.room, mouth, node.ingress) and 0 <= state["tick"] - failed.tick < self.EXIT_STEP_RETRY_DELAY
                     for failed in self.failed_exit_steps)
        return 2 * DEFAULT_LEG_TICKS if recent else 0

    def route_context_cost(self, state, start_node):
        costs = {}

        def cost(node, mouth, dest, first):
            current = first and start_node is None
            key = node, mouth, dest, current
            if key in costs:
                return costs[key]
            travel = DEFAULT_LEG_TICKS
            if self.experience:
                travel = self.experience.edge_ticks(node.room, mouth, dest.room,
                                                   state if current else None, node=node)
            threat_cost = unseen_threat_cost(state, mouth) if current else 0
            costs[key] = travel + threat_cost + self.recent_transfer_retry_cost(state, node, mouth)
            return costs[key]
        return cost

    def route(self, state, target=None, blocked=(), *, first_blocked=(), start_node=None):
        start = start_node or route_node(state)
        return self.memory.home_route(start.room, target, blocked, start_node=start, first_excluded=first_blocked,
                                      context_cost=self.route_context_cost(state, start_node))

    def return_budget(self, state, kind=None, target=None, *, successor=None, witnessed=False, forage_estimate=None,
                      planned_legs=None, home_target=None, first_excluded=(), recheck_mouth=None):
        """Budget one action and the way home from where it would leave the actor."""
        habitat, room = state["habitat"], state["room"]
        rain = 2**31 - 1 if state.get("sessionMode") == "sandbox" else habitat["rainTicks"]
        # A low-platform failure in this room is evidence about this first
        # step only. It does not change a future or witnessed room edge.
        blocked = {key for key, count in self.exit_failures.items() if count >= 2}
        blocked.update(key for key, until in self.goal_cooldowns.items() if until > state["tick"])
        unavailable_here = self.local_exit_blocks(state)
        if recheck_mouth is not None and (room, recheck_mouth) not in self.route_obstructions.blocked_exits(state):
            unavailable_here.discard((room, recheck_mouth))
        unavailable_here.update((room, mouth) for mouth in first_excluded)
        region = habitat.get("region")
        if region and region != "SU" and not habitat.get("gate"):
            blocked.update((name, key) for name, facts in self.memory.rooms.items()
                           for key, edge in facts.get("exits", {}).items() if not (edge.get("to") or "").startswith(region + "_"))
        if witnessed and region:
            prefix = region + "_"
            blocked.update((name, key) for name, facts in self.memory.rooms.items()
                           for key, edge in facts.get("exits", {}).items()
                           if edge.get("source") != "traversed" or not name.startswith(prefix)
                           or not (edge.get("to") or "").startswith(prefix) or facts.get("gate")
                           or self.memory.rooms.get(edge.get("to"), {}).get("gate"))
            if state.get("room") == state.get("viewRoom") or state.get("viewRoom") is None:
                visible = {portal_key(mark) for mark in habitat["visible"] if mark["kind"] == "exit"}
                visible.update(witnessed_frontier_exits(state, self.memory, getattr(self, "visited_frontiers", {})))
                unavailable_here.update((room, key) for key in self.memory.rooms.get(room, {}).get("exits", {}) if key not in visible)

        origin = room
        start = route_node(state)
        projected = None
        approach = None
        work = 0
        if planned_legs:
            mouths = tuple(leg["exit"] for leg in planned_legs)
            legs = planned_route_legs(self.memory, start, mouths)
            if (not legs or [route_leg_plan(leg) for leg in legs] != list(planned_legs)
                    or (room, mouths[0]) in unavailable_here or any((leg.room, leg.exit) in blocked for leg in legs)):
                return ReturnBudget(rain, None, None, DEFAULT_LEG_TICKS * len(mouths), 0)
            projected = legs[-1].destination
            origin = projected.room
            work = self.travel_ticks(state, mouths)
            approach = mouths
        elif kind == "exit":
            exit_key = successor[0] if successor else target
            leg = self.memory.route_leg(start, exit_key)
            destination = successor[1] if successor else leg.destination.room if leg else None
            if destination and destination in self.memory.rooms:
                origin = destination
                work = self.experience.edge_ticks(room, exit_key, destination, state) if self.experience else DEFAULT_LEG_TICKS
                next_room = leg.destination if leg else None
                projected = next_room if next_room and next_room.room == destination else RouteNode(destination)
            elif not witnessed:
                work = 0  # Explicit frontier choices keep the same emergency floor.
            else:
                work = DEFAULT_LEG_TICKS
        elif kind == "room_frontier":
            work = 30 * 40
        elif kind == "tunnel":
            work = 60
        elif kind in ("food", "forage"):
            origin = target if kind == "forage" and target else room
            learned = forage_estimate
            if learned is None:
                learned = self.experience.forage_ticks(origin) if self.experience else 0
            work = learned or (80 if origin == room and state.get("heldEdibleIds") else 240)
            approach = ()
            if origin != room:
                approach = self.route(state, origin, blocked, first_blocked=unavailable_here)
                if approach is None:
                    return ReturnBudget(rain, None, None, work, 0)
                legs = planned_route_legs(self.memory, start, approach)
                if not legs:
                    return ReturnBudget(rain, None, None, work, 0)
                work += self.travel_ticks(state, approach)
                projected = legs[-1].destination

        # Scale only the discretionary margin. The measured work, travel and native
        # door-closing time remain fully reserved, including for a hurried actor.
        margin = round(ReturnBudget.margin * (.5 + stability_weight(state)))
        if origin == room and habitat["shelter"] and home_target in (None, room):
            return ReturnBudget(rain, room, (), work, 0, margin=margin, outbound=approach)
        local = unavailable_here if projected is None else ()
        known_blocks = self.route_obstructions.blocked_exits(state, all_rooms=True) if witnessed else set()
        home = self.route(state, home_target, blocked=blocked | known_blocks, first_blocked=local, start_node=projected)
        # A blocked step must not erase the time already known
        # to be needed for shelter and make a late departure look affordable.
        estimate = (self.route(state, home_target, blocked=blocked, start_node=projected)
                    if home is None and (local or known_blocks) else home)
        destination = projected or start
        if legs := planned_route_legs(self.memory, destination, estimate or ()):
            destination = legs[-1].destination
        travel = self.travel_ticks(state, estimate, start_node=projected) if estimate else 0
        return ReturnBudget(rain, destination.room if estimate is not None else None, home, work, travel,
                            margin=margin, outbound=approach)

    def food_budget(self, state, *, room=None, successor=None, witnessed=True, home_target=None, food_target=None):
        """Allow time for the outstanding food, travel and native shelter closure."""
        habitat = state["habitat"]
        meals = max(0, (habitat["foodNeeded"] if food_target is None else food_target) - state["food"])
        if not meals:
            return self.return_budget(state, "exit" if successor else None, successor=successor, witnessed=witnessed,
                                      home_target=home_target)
        site = successor[1] if successor else room or state["room"]
        learned = self.experience.forage_ticks(site) if self.experience else 0
        meal_ticks = min(1200, max(240, learned or self.DEFAULT_MEAL_TICKS))
        if successor:
            budget = self.return_budget(state, "exit", successor=successor, witnessed=witnessed, home_target=home_target)
            return replace(budget, work=budget.work + meal_ticks * meals)
        budget = self.return_budget(state, "forage", site, witnessed=witnessed, forage_estimate=learned,
                                    home_target=home_target)
        return replace(budget, work=budget.work + meal_ticks * (meals - 1))

    def gate_input(self, state):
        gate = state.get("gateState") or {}
        if not gate or state["room"] in self.blocked_gates or self.gate and self.gate.get("done"):
            self.clear_gate_support()
            return None
        requirement = gate.get("requirement")
        phase, zone = gate.get("phase"), gate.get("zone", 0)
        if self.gate is None and (phase != "MiddleClosed" or not requirement
                or state["habitat"].get("karma", 0) + 1 < requirement
                or gate.get("nativeMeetsRequirement") is not True):
            self.clear_gate_support()
            return None
        direction = self.gate["direction"] if self.gate else (1 if zone < 2 else -1)
        if self.gate is None:
            self.gate = {"room": state["room"], "region": state["habitat"]["region"], "direction": direction,
                         "requirement": requirement, "karma": state["habitat"].get("karma", 0),
                         "tick": state["tick"], "moving": False, "commands": set()}
        if gate.get("loadingWorld"):
            self.clear_gate_support()
            return "gate_wait", {"frames": 8}
        if phase == "MiddleClosed" and zone == (1 if direction == 1 else 2):
            self.clear_gate_support()
            if self.gate_wait_tick is None:
                self.gate_wait_tick = state["tick"]
            elif state["tick"] - self.gate_wait_tick > 160 and not self.gate["moving"]:
                self.blocked_gates.add(state["room"])
                self.gate = None
                return None
            return "gate_wait", {"frames": 8}
        if phase not in ("MiddleClosed", "MiddleOpen", "ClosingMiddle", "OpeningSide", "Closed"):
            self.clear_gate_support()
            return "gate_wait", {"frames": 8}
        self.gate["moving"] = phase != "MiddleClosed"
        return self.gate_support_move(state, direction)

    def clear_gate_support(self):
        self.gate_support = self.gate_support_check = None
        self.gate_support_failed.clear()

    def gate_support_move(self, state, direction, *, stop_after_edge=False):
        tick = state["tick"]
        signature = bat_scope(state), state.get("dangerGeneration"), state.get("actionRevision"), direction
        if self.gate_support_check and self.gate_support_check[0] != signature:
            self.clear_gate_support()
        if self.gate_support is None:
            if self.gate_support_check and tick - self.gate_support_check[1] < 18:
                return None
            self.gate_support_check = signature, tick
            plan = plan_gate_support_route(state, direction, self.gate_support_failed)
            if plan is None:
                return None
            self.gate_support = SupportRoute(plan, state)
        attempt = self.gate_support
        edge = attempt.edge
        status, move = attempt.choose(state)
        if edge and status in ("next", "arrived", "blocked", "interrupted"):
            self.goal_event(state, "gate_support_" + status, attempt.failure or edge.kind)
            self.goal_events[-1].update(supportReceipt=attempt.receipt, toSupport=edge.target.point)
        if status == "next":
            return None if stop_after_edge else attempt.continuation(state)
        if move:
            return move
        self.gate_support = None
        self.gate_support_check = signature, tick
        if status == "blocked" and edge:
            self.gate_support_failed.add(edge.key)
        return None

    def local_frontiers(self, room, tick):
        exits = self.memory.rooms.get(room, {}).get("exits", {})
        return {key for key, edge in exits.items()
                if not edge.get("to") and self.exit_failures.get((room, key), 0) < 3
                and self.goal_cooldowns.get((room, key), 0) <= tick}

    def expedition_route(self, state):
        """Explore from deeper known junctions once a fed actor can afford the return."""
        room, rain = state["room"], state["habitat"]["rainTicks"]
        blocked = {key for key, until in self.frontier_blocked.items() if until > state["tick"]} | self.goal_cooldowns.keys()
        unavailable = self.local_exit_blocks(state)
        choices = []
        for target in self.memory.rooms:
            frontier = self.local_frontiers(target, state["tick"])
            if target == room:
                frontier -= {mouth for name, mouth in blocked | unavailable if name == room}
            if not frontier:
                continue
            route = self.route(state, target, blocked, first_blocked=unavailable)
            if route is None:
                continue
            node = route_node(state)
            legs = planned_route_legs(self.memory, node, route)
            if legs is None:
                continue
            node = legs[-1].destination if legs else node
            shelter = self.route(state, start_node=node)
            if shelter is None or rain < 3000 + self.travel_ticks(state, route) + self.travel_ticks(state, shelter, start_node=node):
                continue
            food = self.food_sightings.get(target, (0, 0))[1] > 0
            danger = any(place == target for place, _ in self.forage_danger)
            score = len(shelter) + min(2, len(frontier)) * .6 + food * 2.5 - len(route) * .45 - danger * 6
            choices.append((score, target, route))
        self.exploration_room, route = max(choices)[1:] if choices else (None, None)
        return route

    def frontier_exit(self, state, *, backtrack=False, scanned_exits=None, excluded=(), preferred=None):
        """Choose a reachable first step to an unexplored exit in observed memory."""
        room = state["room"]
        tick = state["tick"]
        here = route_node(state)
        blocked = self.local_exit_blocks(state) | set(excluded)
        region = state["habitat"].get("region")
        routes = self.memory.rooms

        def within_search(leg):
            destination = leg.destination.room
            return scanned_exits is None or (leg.source in ("traversed", "arrival_inference")
                                             and not routes.get(destination, {}).get("gate")
                                             and (not region or destination.startswith(region + "_")))
        eligible = [
            mark for mark in state["habitat"]["visible"]
            if mark["kind"] == "exit" and self.frontier_blocked.get((room, portal_key(mark)), 0) <= tick
            and self.exit_failures.get((room, portal_key(mark)), 0) < 3
            and self.goal_cooldowns.get((room, portal_key(mark)), 0) <= tick
            and (room, portal_key(mark)) not in blocked
        ]
        candidates = [mark for mark in eligible if mark.get("reachable") or usable_exit_route(state, mark)]
        if scanned_exits is not None:
            scanned_exits[room] = {portal_key(mark) for mark in candidates}
        if not candidates:
            return None
        if self.experience:
            prior = self.experience.passage_prior()
            def estimated(mark):
                key = portal_key(mark)
                leg = self.memory.route_leg(here, key)
                dest = leg.destination.room if leg else None
                learned = self.experience.estimate(room, key, dest, state)
                ticks = learned["expectedTicks"] if learned and learned["sameStart"] else prior
                return ticks + self.experience.risk_ticks(room, key, node=here)

            candidates.sort(key=estimated)
        if preferred:
            if known := next((mark for mark in candidates if portal_key(mark) == preferred), None):
                return known
        local = self.local_frontiers(room, tick) - {mouth for name, mouth in blocked if name == room}
        if visible := next((mark for mark in candidates if portal_key(mark) in local), None):
            return visible
        origins = {portal_key(mark): mark for mark in candidates}
        order = count()
        todo, seen = [], {here}
        route_cost = self.route_context_cost(state, None)
        for mark in candidates:
            key = portal_key(mark)
            leg = self.memory.route_leg(here, key)
            if leg is None:
                return mark
            if not within_search(leg):
                continue
            if backtrack or here.ingress != key:
                cost = route_cost(here, key, leg.destination, True) * (1 + leg.transfer_weight)
                heappush(todo, (cost, next(order), leg.destination, key))
        for _ in range(ROUTE_SEARCH_STATES):
            if not todo:
                break
            cost, _, node, first = heappop(todo)
            if node in seen:
                continue
            seen.add(node)
            current = node.room
            if scanned_exits is not None and current not in scanned_exits:
                return origins[first]
            for key, edge in routes.get(current, {}).get("exits", {}).items():
                if ((current, key) in blocked or self.exit_failures.get((current, key), 0) >= 3
                        or self.goal_cooldowns.get((current, key), 0) > tick
                        or self.frontier_blocked.get((current, key), 0) > tick
                        or scanned_exits is not None and key not in scanned_exits[current]):
                    continue
                if not edge.get("to"):
                    return origins[first]
                leg = self.memory.route_leg(node, key)
                if leg is None or leg.destination in seen or not within_search(leg):
                    continue
                travel = route_cost(node, key, leg.destination, False) * (1 + leg.transfer_weight)
                heappush(todo, (cost + travel, next(order), leg.destination, first))
        return None

    def defense_move(self, state):
        if danger_level(state) == "emergency":
            self.pause_for_threat(state)
            return "native_defense", {"frames": 8}
        return None

    def breath_move(self, state):
        if not (state.get("breathControl") or state.get("breathSurfacing")):
            return None
        self.brain.previous = None
        if self.goal:
            self.goal.missing_since = None
        self.exit_progress.clear()
        return "surface_for_air", {"frames": 6}

    def local_survival_move(self, state, requested):
        self.check_goal(state)
        if defense := self.defense_move(state):
            return defense
        if breath := self.breath_move(state):
            return breath
        if landing := self.wait_for_food_landing(state):
            return landing
        if requested == "return_home":
            home = self.return_budget(state, witnessed=True)
            return self.choose(state, confirmed_home=home.route) if home.route is not None else ("no_confirmed_home_route", {"frames": 8})
        if self.return_budget(state, "food").urgent:
            self.finish_goal(state, "rain_critical")
            return "rain_critical", {"frames": 4}
        if state.get("heldEdibleIds") and state["food"] < state["habitat"].get("foodMax", state["habitat"]["foodNeeded"]):
            return self.brain.held_food_move(state)
        if self.goal and self.goal.kind == "food":
            if move := self.continue_goal(state, False, opportunistic_food=True):
                return move
        if move := self.start_regional_food(state, state["habitat"].get("visible", ())):
            return move
        return "native_plan_unavailable", {"frames": 8}

    def choose(self, state, *, confirmed_home=None):
        habitat, room = state["habitat"], state["room"]
        self.check_goal(state)
        defense = self.defense_move(state)
        if defense:
            return defense
        if safety := self.breath_move(state):
            return safety
        full = state["food"] >= habitat["foodNeeded"]
        if full and confirmed_home is None and not self.gate and not habitat["gate"]:
            if reserve := self.opportunistic_reserve_move(state):
                return reserve
        if full and self.goal and self.goal.kind == "food":
            self.finish_goal(state, "food_satisfied")
        home = self.route(state, first_blocked=self.local_exit_blocks(state)) if confirmed_home is None else confirmed_home
        # Include travel between known rooms when reserving enough time to return.
        resting_in_new_shelter = full and habitat["shelter"] and room != self.initial_shelter
        building_karma = full and habitat["karma"] < 2 and home is not None
        planned = self.goal if self.goal and not self.goal.returning else None
        budget = self.return_budget(state, planned.kind if planned else None, planned.key if planned else None)
        rain_critical = budget.urgent
        if (not full and not rain_critical and home is not None and confirmed_home is None
                and not self.nearby_native_food(state)):
            # A long detour can become unaffordable before a single meal or
            # the bare return would exhaust the rain budget.
            rain_critical = self.food_budget(state, witnessed=False).urgent
        return_home = confirmed_home is not None or rain_critical or resting_in_new_shelter or building_karma or (
            self.prioritize_survival and full and (home is not None or habitat["shelter"]))
        if not return_home or self.gate:
            gate_move = self.gate_input(state)
            if gate_move:
                self.finish_goal(state, "gate_sequence")
                return gate_move
        if habitat["gate"] and state.get("gateState") and not self.gate:
            state = self.return_from_gate(state)
            return_home = True
        if return_home and self.goal and (not self.goal.returning or confirmed_home is not None and
                                           (not home or self.goal.key != home[0])):
            if self.goal.kind == "exit" and home and self.goal.key == home[0]:
                self.goal.returning = True
            else:
                self.finish_goal(state, "rain_critical" if rain_critical else "return_home")
        active = self.continue_goal(state, return_home, opportunistic_food=not full)
        if active is not None:
            return active
        if not full and not return_home and not state.get("heldEdibleIds") and (
                settle := self.wait_for_food_landing(state)):
            return settle
        self.goal_cooldowns = {key: until for key, until in self.goal_cooldowns.items() if until > state["tick"]}
        local_blocks = self.local_exit_blocks(state)
        backtrack = bool(local_blocks) or any(count >= 3 for count in self.exit_failures.values())
        preferred_exit = None
        local = (self.local_frontiers(room, state["tick"]) - {mouth for _, mouth in local_blocks}) if not return_home else set()
        forage_route = self.food_route(state) if not full and not return_home else None
        expedition = self.expedition_route(state) if full and not return_home else None
        if not return_home:
            if forage_route:
                preferred_exit = forage_route[0]
            elif expedition:
                preferred_exit = expedition[0]
            elif forage_route is None:
                mark = self.frontier_exit(state, backtrack=backtrack)
                if mark:
                    preferred_exit = portal_key(mark)
                elif not full and backtrack and not local:
                    retreat = self.route(state, first_blocked=local_blocks)
                    preferred_exit = retreat[0] if retreat else None
        restrict_exits = None
        if forage_route is not None:
            restrict_exits = {preferred_exit} if preferred_exit else set()
        elif expedition:
            restrict_exits = {preferred_exit}
        elif local and preferred_exit is None:
            restrict_exits = local
        visible = [mark for mark in state["habitat"]["visible"]
                   if (not rain_critical or mark["kind"] != "food")
                   and (restrict_exits is None or mark["kind"] not in ("exit", "tunnel")
                       or portal_key(mark) in restrict_exits)
                   and (mark["kind"] not in ("food", "exit", "tunnel")
                        or (room, mark.get("itemId") or portal_key(mark)) not in self.goal_cooldowns)
                   and (mark["kind"] != "exit" or (room, portal_key(mark)) not in local_blocks
                        or return_home and home and portal_key(mark) == home[0])]
        forager_state = dict(state, habitat=dict(state["habitat"], visible=visible))
        if not full and not return_home and (ranked := self.start_regional_food(state, visible)):
            return ranked
        for key, until in self.goal_cooldowns.items():
            self.brain.failed[key] = max(until, self.brain.failed.get(key, 0))
        plan, inputs = self.brain.choose(forager_state, self.memory, return_home=return_home,
            preferred_exit=preferred_exit, home_exit_override=home[0] if home else None, return_after_rooms=False)
        if food := self.commit_food_move(state, plan, inputs, return_home=return_home):
            return food
        if "navigation" in inputs:
            nav = inputs["navigation"]
            if nav["kind"] == "portal":
                self.commit_goal(state, "exit", nav.get("id") or f"{nav['x']},{nav['y']}", return_home)
        return plan, inputs

    def return_from_gate(self, state):
        """Allow the familiar arrival mouth as the only exit when declining a gate."""
        arrival = state.get("ownArrival")
        if not arrival or arrival["room"] != state["room"]:
            return state
        marks = [mark for mark in state["habitat"]["visible"]
                 if mark["kind"] not in ("exit", "tunnel") or portal_key(mark) == portal_key(arrival)]
        return dict(state, ownArrival=None, habitat=dict(state["habitat"], visible=marks))
