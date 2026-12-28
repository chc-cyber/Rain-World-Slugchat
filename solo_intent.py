"""Execute a bounded solo survival intent over the existing resident planner."""

import asyncio
from time import monotonic

from actor_session import actor_goal_profile
from companion_context import (actor_goal_scene, route_leg_plan, unseen_threat_cost,
                               witnessed_frontier_exits, witnessed_route_leg)
from goal_execution import carried_evidence, execute_model_goal, same_solo_story
from food_relay import food_route_safe
from support_graph import (
    DRY_SUPPORTS,
    Support,
    SupportSearch,
    current_support,
    navigation_terrain,
    plan_support_options,
)
from food_support_route import SupportRoute, issue_guarded_support_move
from equipment import food_hand_budget
from forage_controller import (FOOD_SUPPORT_FAILURES, NEAR_FOOD_SECONDS, RETRYABLE_FOOD, ForageController,
                               food_marks, full_hands_target, visible_food)
from gameplay_experience import DEFAULT_LEG_TICKS
from input_receipt import applied_action
from journey_memory import (
    RETRYABLE_INPUT,
    RouteNode,
    path_failure,
    portal_key,
    route_node,
    shelter_food_shortfall,
)
from ledge_navigation import TILE
from motion_lease import motion_renewal_time, prepare_motion_lease, release_motion
from passage_execution import PassageArrival
from regional_forage import can_switch_food, food_posture
from threat_state import emergency_danger, interrupted_by_danger, route_hazard


MAX_LOCAL_LEGS = 4
ROOM_SEARCH_SCAN_TICKS = 16
ROOM_SEARCH_TRAVEL_TICKS = 96
ROOM_SEARCH_INPUT_TICKS = 12
ROOM_SEARCH_INPUT_RETRIES = 3


async def execute_authorized_shelter(game, selection, planner, deadline, *, priority, trace, recover=None, strategy=None):
    """Give a hungry arrival one bounded food window before resuming native closure."""
    food_deadline = None
    exhausted = False
    attempts, eaten = [], []

    def candidate(state, _budget):
        nonlocal food_deadline
        if (not exhausted and state["room"] == selection["target"] and state["habitat"].get("shelter")
                and shelter_food_shortfall(state)):
            if food_deadline is None:
                food_deadline = min(deadline, monotonic() + NEAR_FOOD_SECONDS)
            return True

    def interruption(state, resume):
        habitat = state.get("habitat") or {}
        if (not ready_food_scene(state, resume) or state.get("epoch") != resume["epoch"]
                or not habitat.get("shelter") or habitat.get("cycle") != resume["cycle"]):
            reason = "shelter_arrival_changed"
        elif emergency_danger(state):
            reason = "danger"
        elif "dangerGeneration" in resume and state.get("dangerGeneration") != resume["dangerGeneration"]:
            reason = "stale_danger_generation"
        else:
            return None
        return {"status": "interrupted", "reason": reason, "evidence": {}}

    async def take(state, resume, _opportunity, _progress):
        nonlocal exhausted
        if result := interruption(state, resume):
            return result
        if not shelter_food_shortfall(state):
            return
        planner.clear_action_state()
        exhausted = monotonic() >= food_deadline
        if exhausted:
            return
        if food := priority.candidate(state, planner, strategy=strategy, home_target=state["room"]):
            result, row = await priority.pursue(execute_model_goal, game, state, {**resume, "closeShelter": False},
                                                planner, food_deadline, food=food, trace=trace, strategy=strategy)
            attempts.append(row)
            if result["reason"] == "native_food_consumed":
                eaten.append(result["evidence"]["lastFoodEaten"])
            elif result["reason"] == "hands_full" or result["status"] == "interrupted" and result["reason"] not in RETRYABLE_FOOD:
                return result
        else:
            exhausted = True
        await release_motion(game)
        return interruption(await game.observe(), resume)

    result = await execute_model_goal(game, selection, planner.memory, deadline, agent=planner, trace=trace,
                                      recover=recover, route_opportunity=candidate if priority else None,
                                      take_opportunity=take)
    if attempts:
        result["evidence"].update(opportunityAttempts=attempts, foodConsumed=eaten)
    return result


async def execute_committed_target(game, selection, planner, deadline, *, trace, priority=None, recover=None,
                                   strategy=None, food=None, state=None, room_scope=True):
    if priority is not None and selection.get("closeShelter"):
        return await execute_authorized_shelter(game, selection, planner, deadline, priority=priority, trace=trace,
                                                recover=recover, strategy=strategy), None
    if (priority is not None and selection["kind"] == "food"
            and (not selection.get("companionExit") or selection.get("intentKind") == "forage")):
        if state is None:
            state = await game.observe()
        return await priority.pursue(execute_model_goal, game, state, selection, planner, deadline,
                                     food=food, trace=trace, recover=recover, strategy=strategy, room_scope=room_scope)
    return await execute_model_goal(game, selection, planner.memory, deadline, agent=planner, trace=trace,
                                    recover=recover), None


def ready_food_scene(state, selection=None, *, room=None):
    return (state.get("status") == "ready" and state.get("intent") == "manual" and not state.get("carried")
            and state.get("viewRoom") == state.get("room") and actor_goal_scene(state)
            and (selection is None or same_solo_story(state, selection) and state["room"] == (room or selection["room"])))


async def execute_forage_return(game, selection, state, planner, deadline, reason, *, priority, trace, recover=None,
                                 strategy=None):
    """Use only the current witnessed return route for a food policy's shelter request."""
    home = planner.return_budget(state, witnessed=True, home_target=selection.get("returnShelter"))
    marker = {"reason": reason}
    if home.route is None or not home.shelter:
        return {"status": "blocked", "reason": "no_current_home_step" if home.shelter else "no_confirmed_home_route",
                "evidence": {"forageReturn": marker}}
    marker["shelter"] = home.shelter
    shelter = {**selection, "kind": "shelter", "target": home.shelter, "closeShelter": not selection.get("companionExit"),
               "room": state["room"], "epoch": state["epoch"], "acceptedTick": state["tick"], "witnessedReturn": True}
    planner.clear_action_state()
    result, _ = await execute_committed_target(game, shelter, planner, deadline, priority=priority, trace=trace,
                                               recover=recover, strategy=strategy)
    result["evidence"]["forageReturn"] = marker
    return result


async def execute_food_priority_travel(game, selection, planner, deadline, *, priority, trace, recover=None,
                                       stop_when_fed=False, strategy=None, notify_forage=None, room_scope=True):
    """Apply the numbered goal's food policy at a verified route pause."""
    pending, passages, room_tunnels, attempts, eaten = selection, [], [], [], []

    def finish(result):
        evidence = result["evidence"]
        if attempts:
            evidence.update(opportunityAttempts=attempts, foodConsumed=eaten)
        if passages:
            evidence["passages"] = passages + evidence.get("passages", [])
        if room_tunnels:
            evidence["roomTunnels"] = room_tunnels + evidence.get("roomTunnels", [])
        return result

    def return_reason(state, budget=None):
        if strategy is None or state.get("viewRoom") != state["room"]:
            return None
        if strategy.rain_reserve_ticks or strategy.on_target == "shelter" and state["food"] >= strategy.food_target:
            home = budget or planner.return_budget(state, witnessed=True, home_target=selection.get("returnShelter"))
            return strategy.return_reason(state, home)
        return None

    def candidate(state):
        return priority.candidate(state, planner, strategy=strategy, home_target=selection.get("returnShelter"),
                                  room_scope=room_scope)

    def route_candidate(state, _budget):
        if food := candidate(state):
            return food, strategy.revision if strategy else 0

    async def fresh_route_frame(room, *, epoch=None, tunnel_arrival=None):
        await release_motion(game)
        state = await game.observe()
        if (not ready_food_scene(state, selection, room=room)
                or epoch is not None and state.get("epoch") != epoch
                or tunnel_arrival is not None and state.get("ownTunnelArrival") != tunnel_arrival
                or emergency_danger(state)
                or any(key in selection and selection[key] != state.get(key)
                       for key in ("actionRevision", "dangerGeneration"))):
            return None
        return state

    async def return_to_shelter(state, reason):
        return finish(await execute_forage_return(game, selection, state, planner, deadline, reason,
                                                  priority=priority, trace=trace, recover=recover, strategy=strategy))

    async def take(state, resume, option, progress):
        if (state.get("room"), state.get("epoch"), state.get("storySession"), actor_goal_profile(state)) != (
                resume["room"], resume["epoch"], resume["storySession"], resume["actor"]):
            return {"status": "interrupted", "reason": "scene_changed", "evidence": {}}
        if "dangerGeneration" in resume:
            selection["dangerGeneration"] = resume["dangerGeneration"]
            if state.get("dangerGeneration") != resume["dangerGeneration"]:
                return {"status": "interrupted", "reason": "stale_danger_generation", "evidence": {}}
        legs = resume.get("legs", ())
        if resume["kind"] == "known_route" and (not legs or legs[0]["from"] != state["room"]
                or not all(witnessed_leg(planner.memory, leg["from"], leg["exit"]) == leg for leg in legs)):
            return {"status": "interrupted", "reason": "route_authorization_changed", "evidence": {}}

        food, started_revision = option
        planner.clear_action_state()
        stop = strategy.stop_food(state, started_revision) if strategy else None
        option = candidate(state) if not stop else None
        target = food["target"]
        if not option or option["target"] != target:
            reason = stop or "pickup_window_ended"
            attempts.append(priority.record(state, food, {"status": "blocked", "reason": reason, "evidence": {}},
                                            strategy=strategy, trace=trace, goal_id=selection.get("goalId")))
            if notify_forage:
                notify_forage(state, "blocked", reason, target)
            return
        if notify_forage:
            notify_forage(state, "foraging", "nearby_food_opportunity", target)
        result, row = await priority.pursue(execute_model_goal, game, state, selection, planner, deadline,
                                            food=option, trace=trace, recover=recover, strategy=strategy, room_scope=room_scope)
        evidence = result["evidence"]
        if "forageDangerGeneration" in evidence:
            selection["dangerGeneration"] = resume["dangerGeneration"] = evidence["forageDangerGeneration"]
        await release_motion(game)
        attempts.append(row)
        receipt = evidence.get("lastFoodEaten")
        if notify_forage:
            notify_forage(state, result["status"], result["reason"], row["target"], receipt=receipt)
        if tunnels := evidence.get("roomTunnels"):
            progress.setdefault("roomTunnels", []).extend(tunnels)
            if (state := await fresh_route_frame(resume["room"], tunnel_arrival=tunnels[-1]["arrival"])) is None:
                return {"status": "interrupted", "reason": "forage_route_scope_changed", "evidence": {}}
            resume.update(epoch=state["epoch"], acceptedTick=state["tick"])
        if result["reason"] == "native_food_consumed":
            eaten.append(receipt)
            required = strategy.food_target if strategy is not None else state["habitat"]["foodNeeded"]
            if stop_when_fed and (strategy is None or strategy.on_target != "explore") and fills_hibernation(receipt, required):
                return {"status": "succeeded", "reason": "local_food_satisfied", "evidence": {
                    "room": state["room"], "arrivalEpoch": state["epoch"], "tick": evidence["observedTick"]}}
        elif result["reason"] == "hands_full" or result["status"] != "blocked" and result["reason"] not in RETRYABLE_FOOD:
            return result

    while True:
        result = await execute_model_goal(game, pending, planner.memory, deadline, agent=planner, trace=trace,
                                          route_opportunity=route_candidate, take_opportunity=take, recover=recover,
                                          forage_interrupt=return_reason)
        if "dangerGeneration" in pending:
            selection["dangerGeneration"] = pending["dangerGeneration"]
        evidence, reason = result["evidence"], result["reason"]
        if reason in ("forage_target_reached", "forage_rain_reserve"):
            if stop_when_fed:
                result["reason"] = "local_food_satisfied" if reason == "forage_target_reached" else "rain_critical"
                return finish(result)
            return_revision = strategy.revision
            if (state := await fresh_route_frame(evidence["room"], epoch=evidence["arrivalEpoch"])) is None:
                return finish({"status": "interrupted", "reason": "forage_return_scope_changed", "evidence": evidence})
            passages.extend(evidence.get("passages", ()))
            room_tunnels.extend(evidence.get("roomTunnels", ()))
            reason = reason if return_revision == strategy.revision else return_reason(state)
            if reason:
                return await return_to_shelter(state, reason)
            legs = pending.get("legs", [])[len(evidence.get("passages", ())):]
            pending = {**selection, "room": state["room"], "epoch": state["epoch"], "acceptedTick": state["tick"], "legs": legs}
            planner.clear_action_state()
            continue
        if (not stop_when_fed and strategy is not None and (strategy.rain_reserve_ticks or strategy.on_target == "shelter")
                and reason in ("exit_arrival", "known_route_arrival")):
            state = await fresh_route_frame(evidence["arrival"]["room"], epoch=evidence["arrivalEpoch"])
            if state is not None and (reason := return_reason(state)):
                crossing = {key: evidence[key] for key in ("entry", "arrival", "observedAppliedAction")}
                passages.extend(evidence.get("passages", (crossing,)))
                room_tunnels.extend(evidence.get("roomTunnels", ()))
                return await return_to_shelter(state, reason)
        return finish(result)


def witnessed_leg(memory, room, mouth):
    leg = witnessed_route_leg(memory, RouteNode(room), mouth)
    return route_leg_plan(leg) if leg else None


def fills_hibernation(receipt, required):
    return receipt["foodBefore"] < required <= receipt["foodAfter"]


def record_room_forage_failure(state, result, target, failed, trace, goal_id):
    if result["reason"] not in FOOD_SUPPORT_FAILURES or result["status"] not in ("blocked", "interrupted"):
        return False
    evidence = result["evidence"]
    item = evidence.get("foodTarget", target)
    support = evidence.get("foodSupportFailure") or {}
    if edge := support.get("supportEdge"):
        transfer, source, destination = edge
        failed.add((transfer, Support(*source), Support(*destination)))
    trace("room_forage_recovering", state, goalId=goal_id, target=item, reason=result["reason"],
          supportFailure=support or None)
    return True


def room_food_search(state, planner, *, searched=(), unavailable=(), failed=(), home_target=None, budget=None, require_home=True):
    """Choose only an observed native route endpoint; Python never builds support edges."""
    if not food_route_safe(state) or state["habitat"].get("gate") or state["habitat"].get("doorClosing"):
        return None
    budget = budget or planner.food_budget(state, home_target=home_target)
    if require_home and budget.route is None:
        return None
    past = set(tuple(point) for point in (*searched, *unavailable))
    room = state["room"]
    memory = planner.food_vantages.get(room) if planner.food_sightings.get(room, (0, 0))[1] else None
    station = (int(memory[0] // TILE), int(memory[1] // TILE) - 1) if memory else None
    choices = []
    for node, plan in SupportSearch(state).plans:
        # Only routes advertised with intrinsically reversible ordinary transfers nominate viewpoints.
        if ((node.x, node.y) in past or not plan.transfers
                or any(edge.kind not in ("Walk", "ClimbBeam", "CrawlCorridor") for edge in plan.transfers)):
            continue
        if budget.remaining < budget.required + 2 * plan.cost + ROOM_SEARCH_SCAN_TICKS:
            continue
        remembered = station is not None and max(abs(node.x - station[0]), abs(node.y - station[1])) <= 1
        choices.append((remembered, plan, int(2 * plan.cost)))
    return min(choices, key=lambda row: (not row[0], row[2])) if choices else None


async def inspect_food_support(game, start, planner, option, tried, deadline, home_target, trace, goal_id, *,
                               strategy=None, controller=None, require_home=True, ignore_rain=False):
    remembered, plan, work = option
    target = plan.transfers[-1].target
    evidence = {"room": start["room"], "support": [target.kind, target.x, target.y],
                "source": "witnessed_food_position" if remembered else "observed_support"}
    event = "room_forage_search"
    trace(event + "_started", start, goalId=goal_id, **evidence)
    route = SupportRoute(plan, start)
    scope = ("room", "epoch", "slot", "storySession", "intent", "actionRevision")
    profile = actor_goal_profile(start)
    started_revision = strategy.revision if strategy is not None else 0
    state, arrived, next_input, failed = start, None, 0.0, None
    issued, moving = {}, set()
    unapplied_since = None
    limit = min(deadline, monotonic() + 6)

    def finish(status, reason):
        if arrived is not None:
            evidence["arrival"] = arrived
        evidence.update(status=status, reason=reason)
        trace(event + "_finished", state, goalId=goal_id, **{key: value for key, value in evidence.items() if key != "room"})
        return status, reason, evidence, failed

    try:
        while monotonic() < limit:
            state = await game.observe()
            if (state.get("status") == "transition" and route.owns_tunnel_entry(state)
                    and state.get("intent") == start.get("intent") and actor_goal_profile(state) == profile):
                await asyncio.sleep(.025)
                continue
            if (state.get("status") != "ready" or state.get("carried")
                    or any(state.get(key) != start.get(key) for key in scope if key != "epoch")
                    or not route.reconcile_passage(state)
                    or actor_goal_profile(state) != profile
                    or (state.get("habitat") or {}).get("cycle") != start["habitat"]["cycle"]):
                return finish("interrupted", "forage_search_scene_changed")
            hazard = route_hazard(state)
            own_hazard = hazard and hazard.get("action") in issued
            if own_hazard:
                planner.route_obstructions.remember(state, None, hazard)
                evidence["routeHazard"] = hazard
                failed = route.edge.key if route.edge else None
            if emergency_danger(state) or state.get("dangerGeneration") != start.get("dangerGeneration"):
                return finish("interrupted", "danger" if emergency_danger(state) else "stale_danger_generation")
            if own_hazard:
                return finish("blocked", "forage_route_obstructed")
            if (not food_route_safe(state)
                    or state["habitat"].get("doorClosing")):
                return finish("blocked", "forage_search_unsafe")
            if any((entry := state.get(key) or {}).get("tick", -1) > start["tick"]
                   and not (key == "ownTunnelEntry" and route.owns_tunnel_entry(state))
                   for key in ("ownEntry", "ownTunnelEntry")):
                return finish("interrupted", "forage_search_passage_started")
            if strategy is not None and (reason := strategy.stop_food(state, started_revision)):
                return finish("blocked", reason)
            budget = planner.return_budget(state, home_target=home_target, witnessed=True)
            if strategy is not None:
                budget = strategy.reserve(budget)
            elapsed = state["tick"] - start["tick"]
            if require_home and budget.route is None:
                return finish("blocked", "no_confirmed_home_route")
            excluded = controller.excluded_food(state, strategy) if controller is not None else tried
            held = [item for item in (state.get("heldEdibleIds") or ()) if item not in excluded]
            if can_switch_food(state) and (food := (held[0] if held else visible_food(state, excluded, planner))):
                evidence["foodObserved"] = {"item": food, "tick": state["tick"]}
                return finish("succeeded", "forage_search_food_observed")
            if not ignore_rain and budget.remaining < budget.required + max(0, work + ROOM_SEARCH_SCAN_TICKS - elapsed):
                return finish("blocked", "rain_critical")
            if unapplied_since is not None:
                action = applied_action(state, coast=True)
                if action in moving and unapplied_since <= issued[action] < state["tick"]:
                    unapplied_since = None
                elif state["tick"] - unapplied_since >= ROOM_SEARCH_INPUT_TICKS:
                    failed = route.edge.key if route.edge else None
                    return finish("blocked", "forage_support_input_unconfirmed")
            if arrived is not None:
                if state["tick"] - arrived["tick"] >= ROOM_SEARCH_SCAN_TICKS:
                    terrain = navigation_terrain(state)
                    if terrain is None or current_support(state, terrain) != target:
                        return finish("blocked", "forage_support_lost")
                    return finish("succeeded", "forage_support_checked")
            elif elapsed >= 2 * ROOM_SEARCH_TRAVEL_TICKS:
                break
            elif monotonic() >= next_input:
                status, move = route.choose(state)
                if status == "arrived":
                    receipt = route.receipt or {}
                    sent = issued.get(receipt.get("id"))
                    if sent is None or not sent < receipt.get("inputTick", -1) <= receipt.get("tick", -1) <= state["tick"]:
                        return finish("blocked", "forage_support_input_unconfirmed")
                    arrived = {**receipt, "appliedAction": receipt["id"]}
                    await release_motion(game)
                elif status in ("blocked", "interrupted"):
                    failed = route.edge.key if route.edge else None
                    return finish("blocked", route.failure)
                elif move:
                    plan_name, inputs = move
                    if plan_name == "native_floor_wait":
                        await asyncio.sleep(.04)
                        continue
                    inputs = prepare_motion_lease(state, plan_name, inputs)
                    sent_at = monotonic()
                    try:
                        command, action = await issue_guarded_support_move(game, state, planner, route, plan_name,
                                                                         inputs, label=f"本房找食 · {plan_name}")
                        if not command:
                            continue
                    except ValueError as error:
                        reason = str(error)
                        if reason == "support_shortcut_guard":
                            failed = route.edge.key if route.edge else None
                            return finish("blocked", "forage_search_shortcut_guard")
                        if reason == "route_hazard_blocked":
                            if hazard := getattr(error, "hazard", None):
                                planner.route_obstructions.remember(state, None, hazard)
                                evidence["routeHazard"] = hazard
                            failed = route.edge.key
                            return finish("blocked", "forage_route_obstructed")
                        if interrupted := interrupted_by_danger(error):
                            return finish("interrupted", interrupted)
                        if reason in ("slot_busy", "stale_action_revision"):
                            failed = route.edge.key
                            return finish("blocked", reason)
                        if reason not in RETRYABLE_INPUT:
                            raise
                    else:
                        if action:
                            issued.setdefault(action, state["tick"])
                            if "navigation" in inputs:
                                moving.add(action)
                                if unapplied_since is None and len(issued) == 1 and issued[action] == state["tick"]:
                                    unapplied_since = state["tick"]
                        trace("goal_action_issued", state, goalId=goal_id, action=action, plan=plan_name,
                              inputs=inputs, source="local_survival")
                    next_input = motion_renewal_time(planner.brain, plan_name, inputs, sent_at, monotonic())
            await asyncio.sleep(max(.005, min(.04, next_input - monotonic())) if arrived is None and next_input else .04)
        failed = route.edge.key if route.edge else None
        return finish("blocked", "forage_search_time_limit")
    finally:
        if game.has_input and not asyncio.current_task().cancelling():
            await game.request("release")


def local_leg(state, planner, visited, *, strategy=None, home_target=None, require_home=True, rejected=()):
    room = state["room"]
    food_target = strategy.food_target if strategy is not None else state["habitat"]["foodNeeded"]
    hungry = state["food"] < food_target
    food_route = planner.food_route(state, witnessed=True, excluded_rooms=visited) if hungry else None
    node = route_node(state)
    blocked = planner.local_exit_blocks(state)
    available = []
    mouths = {portal_key(mark): mark for mark in state["habitat"]["visible"] if mark["kind"] == "exit"}
    for mouth in witnessed_frontier_exits(state, planner.memory, getattr(planner, "visited_frontiers", {})):
        mouths.setdefault(mouth, None)
    for mouth, mark in mouths.items():
        if (room, mouth) in blocked or (room, mouth) in rejected:
            continue
        leg = witnessed_route_leg(planner.memory, node, mouth)
        if not leg:
            continue
        destination = leg.destination.room
        if (destination in visited or planner.memory.rooms.get(destination, {}).get("shelter")
                or mark and not mark.get("reachable") and leg.transfer not in ("confirmed", "same_ingress")):
            continue
        successor = (mouth, destination)
        budget = (planner.food_budget(state, successor=successor, food_target=food_target, home_target=home_target)
                  if hungry else planner.return_budget(state, "exit", mouth, successor=successor, witnessed=True,
                                                       home_target=home_target))
        if strategy is not None:
            budget = strategy.reserve(budget)
        if not budget.urgent and (not require_home or budget.route is not None):
            checked = planner.food_sources.penalty(state, destination)
            available.append((not food_route or mouth != food_route[0],
                              leg.transfer_weight, unseen_threat_cost(state, mouth),
                              budget.required + round(checked * DEFAULT_LEG_TICKS), mouth, route_leg_plan(leg)))
    return min(available)[-1] if available else None


def missing_next_step(state, memory):
    room = state["room"]
    if any(mark["kind"] == "exit" and witnessed_leg(memory, room, portal_key(mark)) is None
           for mark in state["habitat"]["visible"]):
        return "unknown_junction"
    return "no_confirmed_food_route"


async def execute_solo_intent(game, accepted, planner, deadline, *, trace, phase_changed, priority=None, recover=None,
                              strategy=None, notify_forage=None, autonomous=False):
    goal_id = accepted["goalId"]
    priority = priority or ForageController()
    visited = {accepted["room"]}
    phases, passages, eaten, nearby_attempts = [], [], [], []
    search_results, room_checks = [], {}
    scanned_exits = {}
    rejected_exploration = set()
    local_legs, fed_leg_taken = 0, False
    seed_legs = accepted["legs"]
    room_only = not seed_legs
    support_wait = None
    home_target = accepted.get("returnShelter")
    retreat_requested = False
    last_scope = {key: accepted[key] for key in ("room", "epoch", "acceptedTick")}
    state = None
    initial_passage = None

    def finish(status, reason, details=None, path=None):
        result = {"status": status, "reason": reason, "evidence": {
            **(details or {}), "phases": phases, "passages": passages, "foodConsumed": eaten}}
        if initial_passage:
            result["evidence"]["initialPassage"] = initial_passage
        if nearby_attempts:
            result["evidence"]["opportunityAttempts"] = nearby_attempts
        if search_results:
            result["evidence"]["roomFoodSearch"] = search_results
        if reason == "unknown_junction":
            result["evidence"]["arrivalEpoch"] = last_scope["epoch"]
        if path:
            if passages and "cross" not in path:
                path = {**path, "cross": path_failure(None, accepted["room"], None, passages=passages)["cross"]}
            result["pathFailure"] = path
        return result

    def finish_leg(result):
        status, reason = result["status"], result["reason"]
        if reason == "shelter_arrival" and not accepted.get("companionExit"):
            status, reason = "blocked", "food_below_hibernation_requirement"
        terminal = finish(status, reason, result["evidence"], result.get("pathFailure"))
        if blocker := result.get("blocker"):
            terminal["blocker"] = terminal["evidence"]["blocker"] = blocker
        return terminal

    def food_blocked(reason, category=None):
        result = finish("blocked", reason)
        blocker = priority.blocker(state, planner, nearby_attempts, search_results, category=category, strategy=strategy,
                                   home_target=home_target)
        result["blocker"] = result["evidence"]["blocker"] = blocker
        return result

    async def execute(state, phase, kind, target, *, food=None, **fields):
        phase_changed(state, phase, target)
        progress = {"goalId": goal_id, "phase": phase, "kind": kind, "target": target, "legs": fields.get("legs", [])}
        if held_items := fields.get("eatHeldFood"):
            progress["heldItems"] = held_items
        trace("intent_phase", state, **progress)
        subgoal = {**accepted, "kind": kind, "target": target, "room": state["room"], "epoch": state["epoch"],
                   "acceptedTick": state["tick"], "witnessedReturn": True,
                   "explorationDetour": phase in ("explore", "forage_travel"), **fields}
        planner.clear_action_state()
        if kind == "food" and notify_forage:
            notify_forage(state, "foraging", "local_food_opportunity", target)
        if phase == "travel":
            result = await execute_food_priority_travel(game, subgoal, planner, deadline, priority=priority, trace=trace,
                                                        recover=recover, stop_when_fed=True, strategy=strategy,
                                                        notify_forage=notify_forage)
        else:
            result, attempt = await execute_committed_target(game, subgoal, planner, deadline, priority=priority,
                                                             trace=trace, recover=recover, strategy=strategy,
                                                             food=food, state=state)
            if attempt is not None:
                nearby_attempts.append(attempt)
        await release_motion(game)
        evidence = result["evidence"]
        if kind == "food" and notify_forage:
            notify_forage(state, result["status"], result["reason"], evidence.get("foodTarget", target),
                          receipt=evidence.get("lastFoodEaten"))
        phase_result = {"phase": phase, "room": state["room"], "kind": kind, "target": target,
                        "status": result["status"], "reason": result["reason"]}
        if (food_target := evidence.get("foodTarget")) and food_target != target:
            phase_result["foodTarget"] = food_target
        if food_support := evidence.get("foodSupportFailure"):
            phase_result["foodSupportFailure"] = food_support
        phases.append(phase_result)
        crossings = evidence.get("passages", ())
        passages.extend(crossings)
        visited.update(passage["arrival"]["room"] for passage in crossings)
        if result["status"] == "succeeded" and result["reason"] in ("exit_arrival", "known_route_arrival", "local_food_satisfied"):
            last_scope.update(room=evidence["room"], epoch=evidence["arrivalEpoch"], acceptedTick=evidence["tick"])
        nearby_attempts.extend(evidence.get("opportunityAttempts", ()))
        eaten.extend(evidence.get("foodConsumed", ()))
        if result["reason"] == "native_food_consumed" and result["status"] == "succeeded":
            eaten.append(evidence["lastFoodEaten"])
        return result

    while monotonic() < deadline:
        state = await game.observe()
        if not same_solo_story(state, accepted):
            return finish("interrupted", "scene_changed")
        if support_wait is not None and (state["epoch"] != support_wait[0] or state["tick"] < support_wait[1]):
            return finish("interrupted", "scene_changed")
        if state.get("carried"):
            return finish("interrupted", "carried", carried_evidence(state))
        if state["status"] != "ready":
            return finish("interrupted", state["status"])
        if room_only and (state["room"] != last_scope["room"] or not phases and state["epoch"] != last_scope["epoch"]):
            return finish("interrupted", "scene_changed")
        if (not actor_goal_scene(state) or state.get("intent") != "manual"
                or accepted.get("companionExit") and (state.get("rendezvous") or {}).get("status") == "active"):
            return finish("interrupted", "scope_or_control_changed")
        if "actionRevision" in accepted and state.get("actionRevision") != accepted["actionRevision"]:
            return finish("interrupted", "stale_action_revision")
        emergency = emergency_danger(state)
        stale_danger = "dangerGeneration" in accepted and state.get("dangerGeneration") != accepted["dangerGeneration"]
        if emergency and not seed_legs and state["food"] < (
                strategy.food_target if strategy is not None else state["habitat"]["foodNeeded"]):
            hand_status = food_hand_budget(state)[0]
            if blocked_food := full_hands_target(state, food_marks(state), hand_status):
                result = food_blocked("hands_full", "hands_full")
                result["evidence"].update(handStatus=hand_status, foodTarget=blocked_food["itemId"],
                                          heldItemIds=[item.get("itemId") for item in state.get("heldItems") or ()])
                result["blocker"]["where"]["target"] = blocked_food["itemId"]
                result["blocker"]["localContext"]["handStatus"] = hand_status
                return result
        if emergency or stale_danger:
            reason = "danger" if emergency else "stale_danger_generation"
            if recover is None:
                return finish("interrupted", reason)
            scope = {**accepted, **last_scope, "witnessedReturn": True}
            if seed_legs:
                scope.update(kind="known_route", target=seed_legs[-1]["to"], legs=seed_legs)
            state, reason = await recover(scope, deadline, reason, state)
            if state is None:
                return finish("interrupted", reason)
        if state.get("viewRoom") != state["room"]:
            return finish("blocked", "next_exit_outside_view")

        if initial_passage is None:
            initial_passage = PassageArrival.evidence(state)

        planner.observe(state)
        searched, unavailable, failed_search_edges = room_checks.setdefault(state["room"], (set(), set(), set()))
        excluded = priority.excluded_food(state, strategy)
        habitat = state["habitat"]
        required = strategy.food_target if strategy is not None else habitat["foodNeeded"]
        fed = state["food"] >= required
        explicit_continuation = strategy is not None and strategy.on_target in ("explore", "wait")
        persistent = accepted.get("intentKind") == "forage"
        newly_fed = fed and any(fills_hibernation(receipt, required) for receipt in eaten)
        home = planner.return_budget(state, witnessed=True, home_target=home_target)
        return_for_policy = strategy.return_reason(state, home) if strategy is not None else None
        reserve = (planner.reserve_food(state, tried=excluded)
                   if strategy is None and fed and not newly_fed and not seed_legs else None)
        reached_shelter = habitat["shelter"] and passages and passages[-1]["arrival"] == state.get("ownArrival")
        if persistent and fed and not seed_legs and explicit_continuation:
            continuation = {"then": strategy.on_target, "arrivalEpoch": state["epoch"]}
            if (strategy.on_target == "explore" and local_legs < MAX_LOCAL_LEGS and food_route_safe(state)
                    and (leg := local_leg(state, planner, visited, strategy=strategy, home_target=home_target,
                                          require_home=home.route is not None, rejected=rejected_exploration))):
                local_legs += 1
                result = await execute(state, "explore", "known_route", leg["to"], legs=[leg],
                                       witnessedReturn=home.route is not None)
                if result["status"] == "succeeded":
                    continue
                if result["status"] == "blocked":
                    rejected_exploration.add((state["room"], leg["exit"]))
                    continue
                return finish_leg(result)
            if strategy.on_target == "explore":
                continuation["continuation"] = "exploration_choices"
            return finish("succeeded", "forage_target_reached", continuation)
        ignore_rain = bool(accepted.get("ignoreRainCritical"))
        if (autonomous or persistent and not fed) and not return_for_policy and (retreat_requested or (not ignore_rain and home.urgent)):
            return food_blocked("rain_critical", "rain_budget_exhausted")
        default_return = not autonomous and not explicit_continuation and (newly_fed or room_only and fed or fed and not reserve and (
            fed_leg_taken or local_legs >= MAX_LOCAL_LEGS))
        if (reached_shelter and not (persistent and explicit_continuation)
                or retreat_requested or (not ignore_rain and home.urgent) or return_for_policy or default_return):
            if home.route is None:
                return food_blocked("no_current_home_step" if home.shelter else "no_confirmed_home_route", "no_confirmed_home_route")
            result = await execute(state, "return", "shelter", home.shelter,
                                   closeShelter=not accepted.get("companionExit"))
            return finish_leg(result)
        if not seed_legs and (autonomous or explicit_continuation) and fed:
            return finish("succeeded", "forage_target_reached")

        if seed_legs:
            first, last = seed_legs[0], seed_legs[-1]
            if (first["from"] != state["room"] or state["epoch"] != accepted["epoch"]
                    or not all(witnessed_leg(planner.memory, leg["from"], leg["exit"]) == leg for leg in seed_legs)):
                return finish("interrupted", "route_authorization_changed")
            result = await execute(state, "travel", "known_route", last["to"], legs=seed_legs)
            seed_legs = None
        else:
            held = tuple(dict.fromkeys(state.get("heldEdibleIds") or ()))
            if strategy is not None and strategy.skipped_food.intersection(held):
                return finish("succeeded", "forage_skipped")
            if not fed and len(held) > 2:
                return food_blocked("ambiguous_held_food", "held_food_unavailable")
            food_budget = planner.return_budget(state, "food", witnessed=True, home_target=home_target)
            if strategy is not None:
                food_budget = strategy.reserve(food_budget)
            if not ignore_rain and not fed and food_budget.urgent and home.route is not None:
                retreat_requested = True
                continue
            # Between local actions the native support graph can briefly be empty.
            # Observe only, through the normal ownership and rain checks above.
            if (room_only and not fed and food_posture(state)[0] in ("air", "transition")
                    and food_route_safe(state) and not food_budget.urgent and not state.get("defenseActive")
                    and not state.get("breathControl") and not habitat.get("gate") and not habitat.get("doorClosing")):
                if support_wait is None:
                    support_wait = state["epoch"], state["tick"], monotonic()
                _, tick, started = support_wait
                if state["tick"] - tick < 16 and monotonic() - started < .5:
                    await asyncio.sleep(.025)
                    continue
                result = food_blocked("no_reachable_food_in_room" if persistent else "room_food_exhausted",
                                      "forage_support_unavailable")
                result["evidence"]["supportWaitTicks"] = state["tick"] - tick
                return result
            else:
                support_wait = None
            food = priority.candidate(state, planner, strategy=strategy, home_target=home_target,
                                      room_scope=True) if not fed else None
            if food or reserve:
                target = food["target"] if food else reserve
                result = await execute(state, "forage", "food", target, food=food, localPickup=bool(reserve))
                record_room_forage_failure(state, result, target, failed_search_edges, trace, goal_id)
                if result["reason"] == "holding_other_food":
                    evidence = result["evidence"]
                    caught = evidence.get("heldEdibleIds") or ()
                    if 0 < len(caught) <= 2:
                        trace("intent_food_retargeted", state, goalId=goal_id, intendedItem=evidence.get("foodTarget", target), heldItem=caught[0],
                              heldItems=caught, observedTick=evidence["observedTick"])
                if result["reason"] in RETRYABLE_FOOD:
                    continue
            elif not room_only and local_legs < MAX_LOCAL_LEGS and (leg := local_leg(
                    state, planner, visited, strategy=strategy, home_target=home_target)):
                local_legs += 1
                fed_leg_taken |= fed
                result = await execute(state, "travel", "known_route", leg["to"], legs=[leg])
            elif fed:
                fed_leg_taken = True
                continue
            elif room_only:
                scan_budget = strategy.reserve(home) if strategy is not None else home
                require_home = not (persistent and explicit_continuation)
                if option := room_food_search(state, planner, searched=searched, unavailable=unavailable,
                                              failed=failed_search_edges, home_target=home_target, budget=scan_budget,
                                              require_home=require_home):
                    planner.clear_action_state()
                    phase_changed(state, "search", state["room"])
                    status, reason, evidence, edge = await inspect_food_support(
                        game, state, planner, option, excluded, deadline, home_target, trace, goal_id, strategy=strategy,
                        controller=priority, require_home=require_home, ignore_rain=ignore_rain)
                    search_results.append({"room": state["room"], **evidence})
                    support = tuple(evidence["support"][1:])
                    if reason == "forage_support_checked":
                        searched.add(support)
                    elif status == "blocked" and reason not in ("forage_skipped", "forage_target_reached"):
                        unavailable.add(support)
                    if edge is not None:
                        failed_search_edges.add(edge)
                    if (reason == "forage_support_input_unconfirmed" and
                            sum(check["reason"] == reason and check["room"] == state["room"]
                                for check in search_results) >= ROOM_SEARCH_INPUT_RETRIES):
                        return food_blocked("forage_support_input_unconfirmed" if persistent else "room_food_exhausted",
                                            "forage_support_input_unconfirmed")
                    if reason == "rain_critical":
                        retreat_requested = True
                    elif status == "interrupted" and (recover is None or reason not in ("danger", "stale_danger_generation")):
                        return finish(status, reason)
                    continue
                if food_route_safe(state) and priority.waiting_for_food(state, planner, strategy, held=held):
                    await asyncio.sleep(.04)
                    continue
                if not (persistent and strategy and strategy.on_target == "explore" and food_route_safe(state)):
                    return food_blocked("no_reachable_food_in_room" if persistent else "room_food_exhausted")
                room = state["room"]
                food_route = planner.food_route(state, witnessed=True, excluded_rooms=scanned_exits.keys() | {room})
                unaffordable = set()
                while mark := planner.frontier_exit(state, backtrack=True, scanned_exits=scanned_exits,
                                                    excluded=rejected_exploration | unaffordable,
                                                    preferred=food_route[0] if food_route else None):
                    mouth = portal_key(mark)
                    if ignore_rain:
                        break
                    budget = planner.return_budget(state, "exit", mouth, witnessed=True, home_target=home_target)
                    if not strategy.reserve(budget).urgent:
                        break
                    unaffordable.add((room, mouth))
                if mark is None:
                    if unaffordable:
                        return food_blocked("rain_critical", "rain_budget_exhausted")
                    return food_blocked("forage_frontier_exhausted", "forage_frontier_exhausted")
                leg = witnessed_route_leg(planner.memory, route_node(state), mouth)
                kind, target = ("known_route", leg.destination.room) if leg else ("exit", mouth)
                result = await execute(state, "forage_travel", kind, target,
                                       legs=[route_leg_plan(leg)] if leg else [], witnessedReturn=False)
                if result["status"] == "blocked":
                    rejected_exploration.add((room, mouth))
                    continue
            else:
                return finish("blocked", missing_next_step(state, planner.memory))

        if not ignore_rain and result["reason"] in ("rain_critical", "forage_rain_reserve"):
            # Projected travel can exceed reserve while the current room still has a viable way home.
            retreat_requested = True
            continue
        if fed_leg_taken and result["status"] == "blocked" and result["reason"] in (
                "no_progress", "no_direct_control", "target_unavailable", "target_no_longer_visible",
                "no_current_home_step", "no_confirmed_home_route"):
            # Optional travel is spent. The next live frame must confirm a safe return route.
            retreat_requested = True
            continue
        if result["status"] != "succeeded":
            return finish_leg(result)

    return (food_blocked("forage_execution_budget_expired", "forage_execution_budget_expired") if state is not None
            else finish("blocked", "forage_execution_budget_expired"))
