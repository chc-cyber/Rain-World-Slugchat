"""Run authorized goals by supervising native navigation and interaction receipts."""
import asyncio
from dataclasses import replace
from math import dist
from time import monotonic
from actor_session import actor_goal_profile
from companion_context import (FRONTIER_DIRECTIONS, frontier_visible_exits, known_shelter_route,
                               record_room_frontier, room_frontier_candidates, solo_goal_profile)
from exploration import Exploration
from food_relay import food_route_safe
from input_receipt import applied_action
from journey_memory import RETRYABLE_INPUT, path_failure, portal_key, story_identity, route_node, shelter_food_shortfall, tunnel_crossing
from model_region_gate import execute_region_gate
from motion_lease import release_motion
from navigation_feedback import execution_diagnostic
from navigation_recovery import LocalNavigationRecovery, RECOVERABLE_NAV_REASONS, recovery_point
from passage_execution import PassageArrival, passage_blocker
from route_planning import crossing
from support_graph import SupportPlan, native_plan, navigation_target
from forager import native_food_mark
from regional_forage import can_switch_food
from food_support_route import SupportRoute, SupportWait
from threat_state import emergency_danger, route_danger, route_hazard, interrupted_by_danger, post_counter_blocked


def same_solo_story(state, goal):
    actor = companion_exit_profile(state) if goal.get("companionExit") else actor_goal_profile(state)
    return state.get("storySession") == goal["storySession"] and actor == goal["actor"]


def carried_evidence(state):
    transfer = state.get("roomTransfer") or {}
    return {"carried": True, **({"roomTransfer": transfer} if transfer.get("mode") == "carried" else {})}


def nearby_food_interruption(state, origin):
    if not food_route_safe(state):
        return "nearby_food_unsafe"
    if abs(state["x"] - origin[0]) > 100 or abs(state["y"] - origin[1]) > 66:
        return "nearby_food_left_local_area"
    return None


def companion_exit_profile(state):
    if state.get("parallelDialogue") is True and not state.get("soloAvailable"):
        return story_identity(state)
    return None


def native_shelter_settlement(state, goal):
    """Match native closure evidence to the authorized actor, shelter and cycle."""
    if not goal or goal.get("companionExit") or not goal.get("closeShelter") or state.get("slot") != 1:
        return None
    if state.get("status") in ("dead", "death_screen", "starve_screen") or state.get("carried"):
        return None
    habitat = state.get("habitat") or {}
    actor, target, story, cycle = (goal.get(k) for k in ("actor", "target", "storySession", "cycle"))
    accepted, tick, current_story = goal.get("acceptedTick"), state.get("tick"), state.get("storySession")
    if any(type(value) is not int for value in (accepted, tick, story, cycle, current_story)) or tick < accepted:
        return None
    live_actor = solo_goal_profile(state)
    if live_actor is None and state.get("status") in ("sleep_screen", "dream_screen", "tip_screen"):
        live_actor = [state.get(k) for k in ("soloCampaign", "soloSaveSlot", "soloSeed")] + [1]
    if not actor or live_actor != actor or current_story not in (story, story + 1):
        return None
    closure = state.get("lastClosure") or {}
    food_needed = closure.get("foodNeeded", goal.get("foodNeeded", habitat.get("foodNeeded")))
    closure_story = closure.get("storySession")
    resume = state.get("cycleLifecycle") or {}
    continued = (resume.get("previousStorySession"), resume.get("previousCycle"), resume.get("cycle")) == (
        story, cycle, cycle + 1) and resume.get("status") == "resumed"
    closure_scope = (closure_story == story if closure_story is not None else
                     current_story == story or state.get("soloPreviousStorySession") == story or continued)
    if (closure.get("winConfirmed") is True and closure_scope and closure.get("room") == target
            and [closure.get(key) for key in ("campaign", "saveSlot", "seed", "slot")] == actor
            and closure.get("cycle") == cycle and type(closure.get("tick")) is int
            and accepted < closure["tick"] <= tick and type(food_needed) is int and food_needed >= 0
            and type(closure.get("food")) is int and closure["food"] >= food_needed):
        return {"lastClosure": closure}
    needed, food = habitat.get("foodNeeded"), state.get("food")
    if (state.get("status") == "ready" and current_story == story and state.get("room") == target
            and story_identity(state) == actor and habitat.get("shelter") and habitat.get("cycle") == cycle
            and habitat.get("doorClosing") is True and type(needed) is int and needed >= 0
            and type(food) is int and food >= needed):
        return {"shelterSettlement": {"room": target, "tick": tick, "storySession": story, "cycle": cycle,
                                      "food": food, "foodNeeded": needed, "doorClosing": True}}
    return None


async def execute_model_goal(game, selection, memory, deadline, *, experience=None, agent=None, trace=None,
                             recover=None, forage_interrupt=None, route_opportunity=None, take_opportunity=None):
    """Keep verified progress across emergency recovery and local route detours."""
    agent = agent or Exploration(memory, experience=experience)
    current, progress = selection, {}
    navigation_recovery = LocalNavigationRecovery()
    while True:
        checkpoint = {} if recover else None
        result = await _execute_model_goal(game, current, memory, deadline, agent=agent, trace=trace,
                                           checkpoint=checkpoint, forage_interrupt=forage_interrupt,
                                           route_opportunity=route_opportunity, nav_recovery=navigation_recovery)
        evidence = result["evidence"]
        for key in ("passages", "roomTunnels"):
            if evidence.get(key):
                progress.setdefault(key, []).extend(evidence[key])
        reason = result["reason"]
        opportunity = reason == "route_opportunity"
        observed = None
        if opportunity:
            scope = {"room": evidence["room"], "epoch": evidence["epoch"], "acceptedTick": evidence["tick"]}
        elif checkpoint and (reason in ("danger", "danger_or_carry", "stale_danger_generation")
                             or reason == "route_hazard_blocked" and current["kind"] != "room_frontier"
                             and checkpoint.get("blockedMouth")):
            observed = checkpoint.pop("emergencyObservation", None)
            # A blocked scouting direction is not a portal. Only a witnessed
            # native takeover may suspend it; never retry a local route hazard.
            if current["kind"] == "room_frontier" and not (observed or {}).get("defenseActive"):
                evidence.update(progress)
                return result
            scope = checkpoint
        else:
            evidence.update(progress)
            if evidence.get("passages") and "alreadyThere" in evidence:
                evidence["alreadyThere"] = False
            return result
        pending = {**current, **scope}
        if pending.get("legs") and pending["kind"] in ("known_route", "shelter") and "legs" not in scope:
            pending["legs"] = current["legs"][len(evidence.get("passages", ())):]
        if opportunity:
            await release_motion(game)
            state = await game.observe()
            terminal = await take_opportunity(state, pending, evidence["opportunity"], progress)
            agent.clear_action_state()
            if terminal is not None:
                terminal["evidence"].update(progress)
                return terminal
            current = pending
            continue
        fresh, reason = await recover(pending, deadline, reason, observed)
        if fresh is None:
            evidence.update(progress)
            if reason != result["reason"]:
                result.pop("diagnostic", None)
            result["reason"] = reason
            if reason == "carried":
                evidence["carried"] = True
            if failure := result.get("pathFailure"):
                failure["reason"] = reason
            return result
        selection["dangerGeneration"] = fresh["dangerGeneration"]
        current = {**pending, "dangerGeneration": fresh["dangerGeneration"], "acceptedTick": fresh["tick"],
                   "epoch": fresh["epoch"], "room": fresh["room"]}
        current.pop("blockedMouth", None)
        if current["kind"] == "room_frontier":
            # Retain the direction and discovery baseline, not the old foothold.
            current.pop("point", None)
            current.pop("support", None)

async def _execute_model_goal(game, selection, memory, deadline, *, agent, trace=None, checkpoint=None,
                              forage_interrupt=None, route_opportunity=None, nav_recovery):
    kind, target = selection["kind"], selection["target"]
    if kind == "gate":
        return await execute_region_gate(game, agent, selection, deadline)
    if kind not in ("exit", "tunnel", "known_route", "shelter", "food", "room_frontier"):
        return {"status": "blocked", "reason": "unsupported_navigation_goal", "evidence": {}}
    legs = list(selection.get("legs") or ()) if kind in ("known_route", "shelter") else []
    leg_index = 0
    leg_room, leg_epoch, leg_tick = selection["room"], selection["epoch"], selection["acceptedTick"]
    leg_key = legs[0]["exit"] if legs else target
    passages, tunnels, issued, controls = [], [], {}, []
    route = None
    support_wait = frontier_wait = None
    stopped_previous = False
    transfer_arrival = initial_trip = None
    next_input = 0
    last_state = None
    goal_food = target
    issued_revision = None

    # UpdateRole can publish ownEntry without a habitat while the body is between rooms.
    def pending_exit(state):
        entry = state.get("ownEntry") or {}
        if (kind not in ("exit", "known_route", "shelter") or not controls
                or state.get("sessionMode") not in (None, "story")
                or state.get("slot") != selection["actor"][3]
                or state.get("storySession") != selection["storySession"]
                or state.get("actionRevision") != issued_revision
                or state.get("epoch") not in (leg_epoch, leg_epoch + 1)
                or state.get("carried") or state.get("ownArrival") or state.get("room") is not None
                or entry.get("kind") != "exit" or entry.get("carried") is not False
                or entry.get("room") != leg_room or not entry.get("id")
                or not entry.get("action") or entry["action"] != controls[-1]["action"]
                or type(entry.get("tick")) is not int
                or not leg_tick <= controls[-1]["tick"] < entry.get("tick", -1) <= state["tick"]
                or f"{entry.get('tileX')},{entry.get('tileY')}" != leg_key):
            return False
        if selection.get("companionExit"):
            return (state.get("parallelDialogue") is True and not state.get("soloAvailable")
                    and state.get("intent") in (None, "manual"))
        return solo_goal_profile(state) == selection["actor"]

    breathing = False
    hazard_retries = 0
    held_observed = None
    initial_checked = False
    initial_evidence = {}
    waypoint = None
    waypoint_deadline = 0
    retry_owner = None
    frontier = previous_frontier = baseline_marks = frontier_camera = None
    if kind == "room_frontier" and "frontierVisible" in selection:
        baseline_marks = {(m["kind"], m.get("tileX"), m.get("tileY")) for m in selection["frontierVisible"]}
    if not hasattr(agent, "visited_frontiers"):
        agent.visited_frontiers = {}

    async def stop_frontier():
        native = (last_state or {}).get("primitiveNavigation") or {}
        if route and route.action in issued and not (native.get("status") == "running" and native.get("id") != route.action):
            await release_motion(game)

    def advances(candidate, previous, toward):
        x, y = candidate["point"]
        ox, oy = previous["point"]
        dx, dy = FRONTIER_DIRECTIONS[previous["target"]]
        if (x - ox) * dx + (y - oy) * dy <= 0:
            return False
        return toward is None or dist((x, y), toward) < dist((ox, oy), toward)

    def detour(state, blocked_target, reason):
        nonlocal selection, target, legs, leg_index, leg_key, route, next_input
        if frontier or kind not in ("known_route", "exit", "tunnel", "shelter"):
            return False
        candidate = {**selection, "legs": legs[leg_index:]}
        replacement = agent.detour_blocked_exit(state, candidate, blocked_target, kind)
        if replacement is None:
            return False
        selection = replacement
        target = replacement["target"]
        legs, leg_index = list(replacement.get("legs") or ()), 0
        leg_key = legs[0]["exit"] if legs else target
        nav_recovery.note(state, "detour", blocked_target, reason, toMouth=leg_key)
        if trace:
            trace("navigation_detour", state, goalId=selection.get("goalId"),
                  fromMouth=blocked_target, toMouth=leg_key)
        route, next_input = None, 0
        return True

    def recover_route(state, mark, blocked_target):
        nonlocal route, waypoint, waypoint_deadline, next_input, retry_owner
        receipt = route.matching_receipt(state)
        reason = route.failure
        if (reason not in RECOVERABLE_NAV_REASONS or not receipt or receipt.get("status") not in ("blocked", "failed")
                or not route.current(state) or not route.native_owner(state)
                or state["room"] != state.get("viewRoom") or state.get("intent") not in (None, "manual") or not mark):
            return False
        scope = (state["room"], state["epoch"], blocked_target)
        if not nav_recovery.record_failure(state, scope, receipt):
            return False
        if deadline - monotonic() < 4 or agent.return_budget(state, kind, blocked_target,
                home_target=target if kind == "shelter" else selection.get("returnShelter")).urgent:
            return False
        retry_owner = receipt["id"]
        if (nav_recovery.resigns < 2 and not nav_recovery.repositioned and nav_recovery.stationary(scope)
                and (point := recovery_point(state)) is not None):
            nav_recovery.repositioned = True
            nav_recovery.note(state, "reposition", blocked_target, reason, point=point)
            waypoint = blocked_target, reason
            route = SupportRoute(replace(route.plan, navigation=point), state)
            waypoint_deadline = min(deadline, monotonic() + 4)
            next_input = 0
            return True
        if nav_recovery.resigns < 2:
            nav_recovery.resigns += 1
            nav_recovery.note(state, "retry", blocked_target, reason)
            route, next_input = None, 0
            return True
        return detour(state, blocked_target, reason)

    async def initial_route(state, mark, **target):
        nonlocal support_wait, stopped_previous
        detail = {}
        plan = native_plan(state, mark, diagnostic=detail)
        if plan is not None:
            support_wait, stopped_previous = None, False
            return SupportRoute(plan, state, **target), None
        reason = detail.get("reason") or "native_plan_unavailable"
        if reason not in ("waiting_for_support", "waiting_for_shelter_door", "waiting_for_planner"):
            return None, reason
        if support_wait is None:
            support_wait = SupportWait()
        target_id = mark.get("itemId") or portal_key(mark)
        if support_wait.expired(state, target_id, monotonic(), reason):
            return None, reason + "_timeout"
        old = state.get("primitiveNavigation") or {}
        if (not stopped_previous and old.get("status") == "running" and type(old.get("id")) is int
                and old["id"] > 0 and old["id"] not in issued
                and all(old.get(key) == state.get(key) for key in ("slot", "room", "epoch", "storySession", "actionRevision"))
                and old.get("generation") == state.get("dangerGeneration")):
            try:
                await game.act(state, frames=1, avoidDanger=True, actionRevision=state.get("actionRevision"))
                stopped_previous = True
            except ValueError as error:
                if str(error) != "stale_observation":
                    return None, str(error)
        await asyncio.sleep(.025)
        return None, None

    def remember_settled(monitor, evidence):
        agent.settled_passage_evidence = (monitor.scope, dict(evidence))

    def outcome(status, reason, evidence=None):
        data = {"room": (last_state or {}).get("room", leg_room), "tick": (last_state or {}).get("tick", leg_tick),
                "arrivalEpoch": (last_state or {}).get("epoch", leg_epoch),
                "passages": passages, "roomTunnels": tunnels, **initial_evidence, **(evidence or {})}
        if passages:
            final = passages[-1]
            data.update({key: final[key] for key in ("entry", "arrival", "settled", "observedAppliedAction") if key in final})
            data["arrivalEpoch"] = (last_state or {}).get("epoch")
            data["alreadyThere"] = False
        if kind == "food":
            data.update(foodTarget=goal_food, recentControl=controls[-32:])
        if checkpoint is not None:
            checkpoint.update(room=leg_room, epoch=leg_epoch, acceptedTick=leg_tick, emergencyObservation=last_state)
            if kind == "food":
                checkpoint["target"] = goal_food
            elif kind in ("known_route", "shelter"):
                checkpoint["legs"] = legs[leg_index:]
            elif kind == "exit":
                checkpoint["target"] = target
        if nav_recovery.edges:
            data.update(nav_recovery.evidence())
            if (status == "blocked" and kind in ("exit", "tunnel", "known_route", "shelter")
                    and last_state and last_state.get("viewRoom") == leg_room == last_state["room"]
                    and last_state["epoch"] == leg_epoch):
                data["alternativeExits"] = agent.alternative_exits(last_state, leg_key)
        result = {"status": status, "reason": reason, "evidence": data}
        if status in ("blocked", "interrupted"):
            receipt = route.matching_receipt(last_state) if route and last_state else None
            result["diagnostic"] = execution_diagnostic(last_state, reason, receipt, status)
            if (kind in ("exit", "tunnel", "known_route", "shelter")
                    and reason not in ("route_hazard_blocked", "route_opportunity", "food_below_hibernation_requirement")):
                result["pathFailure"] = path_failure(last_state, leg_room, leg_key or target,
                    passages=passages, tunnels=tunnels, reason=reason)
            if reason == "support_missing_after_pipe" and last_state:
                arrival = (data.get("arrival") or (last_state.get("ownArrival") or {}))
                attempts = [last_state["primitiveNavigation"]] if last_state.get("primitiveNavigation") else []
                result["blocker"] = passage_blocker(reason, last_state, portal_key(arrival), attempts, memory,
                    "原生过管执行器未能确认双体安全落稳。")
        return result

    while monotonic() < deadline:
        state = await game.observe()
        last_state = state
        if settlement := native_shelter_settlement(state, selection):
            return outcome("succeeded", "native_shelter_closure", settlement)
        actor = companion_exit_profile(state) if selection.get("companionExit") else actor_goal_profile(state)
        if actor is None and state.get("status") == "transition" and state.get("habitat") is None:
            if not pending_exit(state):
                return outcome("interrupted", "scene_changed")
            await asyncio.sleep(.025)
            continue
        if actor != selection["actor"] or state.get("storySession") != selection["storySession"]:
            return outcome("interrupted", "scene_changed")
        if selection.get("companionExit") and (selection.get("closeShelter")
                or state.get("intent") != "manual" or (state.get("rendezvous") or {}).get("status") == "active"):
            return outcome("interrupted", "scope_or_control_changed")
        if state.get("carried"):
            return outcome("interrupted", "carried", carried_evidence(state))
        if post_counter_blocked(state):
            return outcome("interrupted", "counter_unarmed_threat")
        if state.get("status") in ("transition", "stunned", "scripted"):
            await asyncio.sleep(.025)
            continue
        if state.get("status") != "ready":
            return outcome("interrupted", state.get("status") or "body_not_ready")
        if selection.get("companionExit") and state.get("viewRoom") != state.get("room"):
            return outcome("interrupted", "scope_or_control_changed")
        if state.get("actionRevision") != selection.get("actionRevision", state.get("actionRevision")):
            return outcome("interrupted", "stale_action_revision")
        if frontier and (state.get("room"), state.get("epoch")) != (leg_room, leg_epoch):
            return outcome("interrupted", "scene_changed")
        if emergency_danger(state):
            if frontier:
                await stop_frontier()
            return outcome("interrupted", "danger")
        if state.get("breathControl") or state.get("breathSurfacing"):
            if not breathing:
                native = state.get("primitiveNavigation") or {}
                trip = PassageArrival.current(state)
                local_handoff = (state.get("room") == leg_room and state.get("epoch") != leg_epoch
                    and route is not None and route.native_owner(state)
                    and native.get("originRoom") == leg_room and native.get("originEpoch") == leg_epoch)
                active_egress = (state.get("room") != leg_room and native.get("phase") in (
                    "exiting_pipe", "egress", "waiting_for_egress_support"))
                pipe_continues = (trip and (local_handoff or active_egress)
                    and native.get("id") in issued and native.get("entry") == trip[0]
                    and native.get("arrival") == trip[1]
                    and native.get("generation") == state.get("dangerGeneration")
                    and native.get("actionRevision") == state.get("actionRevision")
                    and PassageArrival.begin(state, trip[1]).step(state)[0] == "waiting")
                if not pipe_continues:
                    await release_motion(game)
                breathing = True
            await asyncio.sleep(.025)
            continue
        breathing = False
        if state.get("dangerGeneration") != selection.get("dangerGeneration", state.get("dangerGeneration")):
            return outcome("interrupted", "stale_danger_generation")
        if retry_owner is not None or waypoint:
            native = state.get("primitiveNavigation") or {}
            expected_owner = route.action if waypoint and route.action is not None else retry_owner
            if (state["room"] != leg_room or state["epoch"] != leg_epoch or state.get("viewRoom") != leg_room
                    or state.get("intent") not in (None, "manual")
                    or native.get("status") == "running" and native.get("id") != expected_owner):
                return outcome("interrupted", "navigation_recovery_scope_changed")
            if retry_owner is not None and deadline - monotonic() < 4:
                return outcome("blocked", "navigation_recovery_time_budget")
            recovery_target = goal_food if kind == "food" else leg_key
            if (not selection.get("ignoreRainCritical")
                    and agent.return_budget(state, kind, recovery_target,
                        home_target=target if kind == "shelter" else selection.get("returnShelter")).urgent):
                if waypoint and route.native_owner(state):
                    await release_motion(game)
                return outcome("interrupted", "rain_critical")
        agent.observe(state)
        habitat = state["habitat"]
        if (hazard := route_hazard(state)) and hazard.get("action") in issued:
            agent.route_obstructions.remember(state, leg_key, hazard)
            if checkpoint is not None:
                checkpoint["blockedMouth"] = leg_key
            return outcome("interrupted", "route_hazard_blocked", {"routeHazard": hazard})
        if not initial_checked:
            initial_checked = True
            initial_evidence.update(PassageArrival.evidence(state))
            if saved := getattr(agent, "settled_passage_evidence", None):
                pair = PassageArrival.current(state)
                if pair and saved[0] == PassageArrival.receipt_scope(state, pair[1]):
                    initial_evidence.update(saved[1])
        if state["room"] == leg_room and state["epoch"] != leg_epoch:
            transfer = tunnel_crossing(state)
            if not (transfer and route and route.accept_passage(state, *transfer)):
                return outcome("interrupted", "actor_epoch_changed" if kind == "food" else "scene_changed")
            tunnels.append({"entry": transfer[0], "arrival": transfer[1], "observedAppliedAction": transfer[0]["action"]})
            if trace:
                trace("room_tunnel_arrival", state, goalId=selection.get("goalId"), **tunnels[-1])
            if sum(trip["entry"]["room"] == transfer[0]["room"]
                   and portal_key(trip["entry"]) == portal_key(transfer[0])
                   and portal_key(trip["arrival"]) == portal_key(transfer[1]) for trip in tunnels) >= 3:
                return outcome("blocked", "room_tunnel_cycle")
            leg_epoch = state["epoch"]
            if kind == "tunnel" and portal_key(transfer[0]) == target:
                transfer_arrival = PassageArrival.begin(state, transfer[1])
                initial_trip = {"entry": transfer[0], "arrival": transfer[1]}
        if kind == "tunnel" and transfer_arrival is not None and initial_trip:
            status, settled = transfer_arrival.step(state)
            if status == "settled":
                remember_settled(transfer_arrival, {**initial_trip, "settled": settled})
                return outcome("succeeded", "tunnel_arrival", {**initial_trip, "settled": settled,
                    "arrivalEpoch": state["epoch"], "observedAppliedAction": initial_trip["entry"]["action"]})
            if status == "blocked":
                return outcome("blocked", settled["reason"], initial_trip)
            await asyncio.sleep(.025)
            continue
        if state["room"] != leg_room:
            trip = crossing(state)
            entry = trip["entry"] if trip else None
            arrival = trip["arrival"] if trip else None
            expected = leg_key
            if (not trip or entry.get("room") != leg_room or portal_key(entry) != expected
                    or entry.get("tick", -1) <= leg_tick or entry.get("action") not in issued):
                return outcome("interrupted", "arrival_unconfirmed")
            if transfer_arrival is None:
                if trace:
                    trace("arrival", state, goalId=selection.get("goalId"), ownEntry=entry, ownArrival=arrival)
                transfer_arrival = PassageArrival.begin(state, arrival)
            arrival_status, settled = transfer_arrival.step(state)
            if arrival_status == "blocked":
                return outcome("blocked", settled["reason"], {**trip, "observedAppliedAction": entry["action"]})
            if arrival_status != "settled":
                await asyncio.sleep(.025)  # The same native EnterPipe action owns egress and landing.
                continue
            trip = {**trip, "observedAppliedAction": entry["action"], "settled": settled}
            remember_settled(transfer_arrival, trip)
            if trace:
                trace("passage_settled", state, **trip)
            passages.append(trip)
            if legs and leg_index < len(legs):
                expected_leg = legs[leg_index]
                if state["room"] != expected_leg["to"]:
                    return outcome("interrupted", "route_destination_changed")
                if expected_leg.get("arrivalMouth") and portal_key(arrival) != expected_leg["arrivalMouth"]:
                    return outcome("interrupted", "arrival_mouth_changed")
            if kind in ("exit", "tunnel"):
                return outcome("succeeded", "exit_arrival" if kind == "exit" else "tunnel_arrival", trip)
            leg_index += 1
            leg_room, leg_epoch, leg_tick = state["room"], state["epoch"], state["tick"]
            if legs and leg_index < len(legs):
                leg_key = legs[leg_index]["exit"]
            route = None
            transfer_arrival = None
        if kind == "known_route" and state["room"] == target and leg_index >= len(legs):
            return outcome("succeeded", "known_route_arrival")
        toward = None
        scouting = kind == "room_frontier"
        resume_portal = False
        if kind in ("known_route", "shelter") and not (kind == "shelter" and state["room"] == target):
            if kind == "shelter" and not legs:
                home = known_shelter_route(memory, state["room"], target, start_node=route_node(state))
                if home:
                    leg_key = home[0]
            visible = any(m.get("kind") == "exit" and portal_key(m) == leg_key for m in habitat.get("visible", ()))
            if visible and (frontier or previous_frontier):
                resume_portal = True
            elif (not visible and (frontier or route is None) and hasattr(memory, "route_leg")
                    and memory.data.get("identity") == story_identity(state)):
                leg = memory.route_leg(route_node(state), leg_key)
                if leg and leg.source == "traversed" and (not legs or leg.destination.room == legs[leg_index]["to"]):
                    toward = tuple(map(int, leg_key.split(",")))
                    scouting = True
        if scouting or resume_portal:
            if state.get("viewRoom") != leg_room or state.get("intent") not in (None, "manual"):
                await stop_frontier()
                return outcome("interrupted", "scene_changed")
            if route_danger(state, caution="any", room_wide=True):
                await stop_frontier()
                return outcome("interrupted", "danger")
            if monotonic() >= deadline:
                await stop_frontier()
                return outcome("blocked", "time_limit")
            native = state.get("primitiveNavigation") or {}
            if route and route.action in issued and native.get("status") == "running" and native.get("id") != route.action:
                return outcome("interrupted", "navigation_owner_changed")
            budget = agent.return_budget(state, kind, leg_key, witnessed=selection.get("witnessedReturn", False),
                    home_target=target if kind == "shelter" else selection.get("returnShelter"),
                    planned_legs=legs[leg_index:] or None)
            if not selection.get("ignoreRainCritical") and budget.urgent:
                await stop_frontier()
                return outcome("interrupted", "rain_critical")
            if resume_portal:
                if frontier and route and not waypoint and route.choose(state)[0] == "arrived":
                    record_room_frontier(state, agent.visited_frontiers, frontier)
                await stop_frontier()
                frontier = previous_frontier = waypoint = retry_owner = route = None
                next_input = 0
            marks = {(m["kind"], m["tileX"], m["tileY"]) for m in frontier_visible_exits(state)}
            if baseline_marks is None:
                baseline_marks = marks
            if kind == "room_frontier" and marks - baseline_marks:
                if frontier and route and not waypoint and route.choose(state)[0] == "arrived":
                    record_room_frontier(state, agent.visited_frontiers, frontier)
                await stop_frontier()
                return outcome("succeeded", "frontier_discovered_exit", {"discoveredExits": [
                    {"kind": k, "tileX": x, "tileY": y} for k, x, y in sorted(marks - baseline_marks)]})
        if scouting and not waypoint:
            heading = target if kind == "room_frontier" else None
            camera = tuple(state.get(key) for key in ("viewLeft", "viewBottom", "viewRight", "viewTop"))
            options = room_frontier_candidates(state, agent.visited_frontiers, toward=toward, direction=heading)
            if previous_frontier:
                options = [o for o in options if advances(o, previous_frontier, toward)]
            if frontier is None:
                if not options and habitat.get("plannerPending"):
                    frontier_wait = frontier_wait or SupportWait()
                    if frontier_wait.expired(state, heading or leg_key, monotonic(), "waiting_for_planner"):
                        return outcome("blocked", "waiting_for_planner_timeout")
                    await asyncio.sleep(.025)
                    continue
                frontier_wait = None
                if not options:
                    return outcome("succeeded" if kind == "room_frontier" else "blocked", "frontier_exhausted")
                signed = selection.get("point") if kind == "room_frontier" and previous_frontier is None else None
                frontier = next((o for o in options if o["point"] == signed), options[0])
                frontier_camera = camera
            if route is None:
                point = navigation_target(state, frontier)
                route = SupportRoute(SupportPlan(tuple(frontier["point"]), "complete", (), navigation=point), state)
            status, move = route.choose(state)
            if status in ("blocked", "interrupted"):
                if status == "blocked" and recover_route(state, frontier, leg_key):
                    continue
                return outcome("blocked", route.failure)
            dx, dy = FRONTIER_DIRECTIONS[frontier["target"]]
            # Measure from the start of this point action, even when the camera scrolls every tick.
            forward_pan = max(((a-b)*d for a, b, d in zip(camera, frontier_camera, (dx, dy, dx, dy))
                               if d and isinstance(a, (float, int)) and isinstance(b, (float, int))), default=0)
            px, py = frontier["point"]
            feet = state.get("footX"), state.get("footY")
            near_point = (all(isinstance(v, (int, float)) for v in feet)
                          and dist(feet, (px * 20 + 10, py * 20 + 10)) <= 80)
            active_step = (state.get("primitiveNavigation") or {}).get("kind")
            can_retarget = (forward_pan >= 160 or near_point and forward_pan >= 20) and active_step not in (
                "JumpTo", "PounceTo", "ClimbBeam", "DropFromBeam", "EnterPipe")
            if status == "arrived" or (can_retarget and route.native_owner(state)
                    and any(advances(o, frontier, toward) for o in options)):
                if status == "arrived":
                    record_room_frontier(state, agent.visited_frontiers, frontier)
                else:
                    await stop_frontier()
                previous_frontier, frontier, route, next_input = frontier, None, None, 0
                continue
            plan_name, inputs = move
        elif waypoint:
            blocked_target, original_reason = waypoint
            status, move = route.choose(state)
            if status == "arrived":
                nav_recovery.resigns += 1
                nav_recovery.note(state, "resume", blocked_target, original_reason)
                waypoint, retry_owner, route, next_input = None, route.action, None, 0
                continue
            expired = monotonic() >= waypoint_deadline
            if status in ("interrupted", "blocked") or expired:
                if route.native_owner(state):
                    await release_motion(game)
                waypoint = None
                reason = route.failure or "reposition_time_limit"
                nav_recovery.note(state, "reposition_failed", blocked_target, reason)
                if (status != "interrupted" and (expired or reason in RECOVERABLE_NAV_REASONS)
                        and deadline - monotonic() >= 4 and detour(state, blocked_target, original_reason)):
                    continue
                return outcome("blocked", reason)
            if route.action is not None and not (monotonic() >= next_input and route.native_owner(state)
                                                 and route.receipt.get("status") == "running"):
                await asyncio.sleep(.025)
                continue
            plan_name, inputs = move
        elif kind == "shelter" and state["room"] == target and habitat.get("shelter"):
            arrival = {"shelter": True, "alreadyThere": not passages, "arrivalEpoch": state["epoch"]}
            if not selection.get("closeShelter"):
                return outcome("succeeded", "shelter_arrival", arrival)
            if shortfall := shelter_food_shortfall(state):
                budget = agent.return_budget(state, witnessed=selection.get("witnessedReturn", False), home_target=target)
                if forage_interrupt and (reason := forage_interrupt(state, budget)):
                    return outcome("interrupted", reason)
                if route_opportunity and (opportunity := route_opportunity(state, budget)):
                    return outcome("interrupted", "route_opportunity", {"opportunity": opportunity, "epoch": state["epoch"]})
                return outcome("blocked", "food_below_hibernation_requirement", {**arrival, "shelterFood": shortfall})
            if not passages:
                # Resting in the destination can continue an actually running
                # native egress. A neutral rest command would supersede it.
                # Historical arrivals alone never delay a new navigation goal.
                native = state.get("primitiveNavigation") or {}
                trip = PassageArrival.current(state)
                if (transfer_arrival is None and trip and native.get("status") == "running"
                        and native.get("phase") in ("exiting_pipe", "egress", "waiting_for_egress_support")):
                    monitor = PassageArrival.begin(state, trip[1])
                    if monitor.step(state)[0] == "waiting":
                        transfer_arrival = monitor
                if transfer_arrival is not None:
                    status, settled = transfer_arrival.step(state)
                    if status == "waiting":
                        await asyncio.sleep(.025)
                        continue
                    if status == "blocked":
                        return outcome("blocked", settled["reason"])
                    initial_evidence.update({**PassageArrival.evidence(state), "settled": settled})
                    remember_settled(transfer_arrival, initial_evidence)
                    transfer_arrival = None
            if monotonic() >= next_input:
                plan_name, inputs = agent.brain.choose(state, memory, return_home=True, home_shelter=target)
            else:
                await asyncio.sleep(.025)
                continue
        elif kind == "food":
            if (selection.get("roomForage") and not selection.get("foodToolTarget") and can_switch_food(state)
                    and not state.get("heldEdibleIds") and (candidate := native_food_mark(state))
                    and candidate["itemId"] != goal_food
                    and candidate["itemId"] not in selection.get("attemptedFoodIds", ())):
                if trace:
                    trace("room_forage_retargeted", state, goalId=selection.get("goalId"),
                          previousItem=goal_food, itemId=candidate["itemId"])
                goal_food, route = candidate["itemId"], None
            meal = state.get("lastFoodEaten") or {}
            authorized_food = set(selection.get("eatHeldFood") or (goal_food,))
            if (meal.get("action") in issued
                    and issued[meal["action"]] < meal.get("tick", -1) <= state["tick"]):
                if meal.get("itemId") not in authorized_food:
                    return outcome("interrupted", "unattributed_food_receipt", {"lastFoodEaten": meal})
                if meal.get("foodAfter", 0) <= meal.get("foodBefore", 0):
                    return outcome("blocked", "native_food_no_nutrition", {"lastFoodEaten": meal})
                agent.check_goal(state)
                agent.remember_food(state)
                return outcome("succeeded", "native_food_consumed", {"lastFoodEaten": meal,
                    "observedFood": state["food"], "observedTick": state["tick"],
                    "issuedEatTick": issued[meal["action"]], "heldObservedTick": held_observed})
            if set(state.get("heldEdibleIds") or ()) - authorized_food:
                return outcome("interrupted", "holding_other_food", {"heldEdibleIds": state["heldEdibleIds"], "observedTick": state["tick"]})
            if forage_interrupt:
                budget = agent.return_budget(state, "food", goal_food, witnessed=selection.get("witnessedReturn", False),
                    home_target=selection.get("returnShelter"), forage_estimate=selection.get("nearbyFoodTicks"))
                if reason := forage_interrupt(state, budget):
                    return outcome("blocked", reason, {"observedTick": state["tick"]})
            if selection.get("nearbyFood") and (reason := nearby_food_interruption(state, selection["nearbyFood"])):
                return outcome("blocked", reason)
            # Pickup selection consumes a bounded native-press attempt. Only
            # choose a new interaction when this scheduler can actually issue it.
            if monotonic() < next_input:
                await asyncio.sleep(.025)
                continue
            if state.get("heldEdibleIds") and authorized_food.intersection(state["heldEdibleIds"]):
                if held_observed is None:
                    held_observed = state["tick"]
                plan_name, inputs = agent.brain.held_food_move(state)
            else:
                marks = habitat.get("visible", ())
                mark = next((row for row in marks if row.get("kind") == "food" and row.get("itemId") == goal_food), None)
                if not mark:
                    return outcome("blocked", "target_no_longer_visible")
                if state.get("itemPickupCandidateKnown") and state.get("foodPickupCandidate") == goal_food:
                    plan_name, inputs = agent.brain.food_pickup_move(state, mark) or ("release_pickup", {"frames": 2})
                else:
                    if route is None:
                        route, reason = await initial_route(state, mark, item_id=goal_food)
                        if reason:
                            return outcome("blocked", reason)
                        if route is None:
                            continue
                    status, move = route.choose(state)
                    if status in ("blocked", "interrupted"):
                        if status == "blocked" and recover_route(state, mark, goal_food):
                            continue
                        return outcome("blocked", route.failure)
                    if move is None:
                        route = None
                        await asyncio.sleep(.025)
                        continue
                    plan_name, inputs = move
        else:
            if kind in ("exit", "tunnel", "known_route") and not selection.get("ignoreRainCritical"):
                budget = agent.return_budget(state, kind, leg_key, witnessed=selection.get("witnessedReturn", False),
                    home_target=selection.get("returnShelter"), planned_legs=legs[leg_index:] or None)
                if budget.urgent:
                    return outcome("interrupted", "rain_critical", {"requiredTicks": budget.required})
            if legs and leg_index < len(legs):
                mouth = legs[leg_index]["exit"]
            elif kind == "shelter":
                home = known_shelter_route(memory, state["room"], target, start_node=route_node(state))
                if not home:
                    return outcome("blocked", "no_known_route")
                mouth = home[0]
            else:
                mouth = target
            leg_key = mouth
            mark = next((row for row in habitat.get("visible", ()) if row.get("kind") in ("exit", "tunnel")
                         and portal_key(row) == mouth), None)
            # A fixed portal already observed by this action can leave the
            # current landmark list while native navigation crosses the room.
            if mark is None:
                owned = route.matching_receipt(state) if route and route.current(state) else None
                if not owned or not route.portal or portal_key(route.portal) != mouth:
                    return outcome("blocked", "target_no_longer_visible")
                if owned.get("status") in ("blocked", "failed", "cancelled", "interrupted"):
                    return outcome("blocked", owned.get("reason") or "native_navigation_blocked")
                if owned.get("status") != "running":
                    return outcome("blocked", "arrival_unconfirmed")
            if route is None:
                route, reason = await initial_route(state, mark, portal=mark)
                if reason:
                    return outcome("blocked", reason)
                if route is None:
                    continue
            status, move = route.choose(state)
            if status in ("blocked", "interrupted"):
                if status == "blocked" and recover_route(state, mark, mouth):
                    continue
                return outcome("blocked", route.failure)
            if move is None:
                # A navigation receipt alone cannot prove that the body crossed a pipe.
                await asyncio.sleep(.025)
                continue
            plan_name, inputs = move
        if monotonic() >= next_input:
            if (kind != "food" and (forage_interrupt or route_opportunity)
                    and (kind != "shelter" or state["room"] != target or shelter_food_shortfall(state))):
                budget = agent.return_budget(state, witnessed=selection.get("witnessedReturn", False), home_target=target if kind == "shelter" else None)
                if forage_interrupt and (reason := forage_interrupt(state, budget)):
                    return outcome("interrupted", reason)
                if route_opportunity and (opportunity := route_opportunity(state, budget)):
                    return outcome("interrupted", "route_opportunity", {"opportunity": opportunity, "epoch": state["epoch"]})
            try:
                summary = f"{plan_name} · 目标 {goal_food}" if kind == "food" else plan_name
                if "navigation" in inputs:
                    scope = (state["room"], state["epoch"], goal_food if kind == "food" else leg_key)
                    if edges := nav_recovery.edges.get(scope):
                        inputs = {**inputs, "navigation": {**inputs["navigation"], "avoidEdges": edges.copy()}}
                action = await game.act(state, actionRevision=selection.get("actionRevision"), avoidDanger=True,
                                        text=summary, **inputs)
            except ValueError as error:
                if str(error) == "route_hazard_blocked":
                    hazard = getattr(error, "hazard", None)
                    # Retry the target once from a fresh observation; native navigation
                    # retains all physical route and input authority.
                    if hazard_retries == 0 and not agent.route_obstructions.remember(state, leg_key, hazard):
                        hazard_retries += 1
                        next_input = monotonic() + .3
                        await asyncio.sleep(.025)
                        continue
                    if checkpoint is not None:
                        checkpoint["blockedMouth"] = leg_key
                    return outcome("interrupted", "route_hazard_blocked", {"routeHazard": hazard})
                if reason := interrupted_by_danger(error):
                    return outcome("interrupted", reason)
                if str(error) not in RETRYABLE_INPUT:
                    raise
            else:
                retry_owner = None
                issued[action] = state["tick"]
                issued_revision = state.get("actionRevision")
                controls.append({"action": action, "tick": state["tick"], "plan": plan_name, "inputs": inputs})
                if route:
                    route.note(plan_name, action, state)
                agent.action_issued(plan_name, action, state, inputs)
                if trace:
                    trace("goal_action_issued", state, goalId=selection.get("goalId"), action=action, plan=plan_name, inputs=inputs)
            next_input = monotonic() + (1 if waypoint else .1 if "navigation" in inputs
                                        else agent.brain.feedback_frames(plan_name, inputs) / 40)
        await asyncio.sleep(.025)
    if frontier:
        await stop_frontier()
    elif waypoint and last_state and route.native_owner(last_state):
        await release_motion(game)
    return outcome("blocked", "time_limit")
