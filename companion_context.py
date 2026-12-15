"""Build a bounded, provenance-labelled handoff context for a companion model."""

from __future__ import annotations

import json
import re
import hashlib
import sqlite3
from contextlib import closing
from math import dist, isfinite
from pathlib import Path

from actor_session import ActorSessionIdentity, actor_goal_profile
from memory import player_data_directory
from context.actor_payload import brief_goal_execution, capture_evidence, creature_emergences, moon_sighting, observed_facts
from context.dialogue_audience import heard_by
from typing import Any, Iterable

from support_graph import SupportSearch
from journey_memory import (
    MapMemory,
    passage_mode,
    portal_key,
    room_crossing,
    route_node,
    route_search,
    shelter_food_shortfall,
    story_identity,
)
from navigation_feedback import food_reachability, portal_reachability
from input_receipt import scoped_input
from threat_state import danger_level, emergency_danger, escape_decision_key, escape_summary


EXPERIENCE = {
    "novice": {
        "label": "新手",
        "known": ["食物能补充饱食度", "雨来前应返回避难所", "冬眠会开始下一周期"],
        "route_guidance": "没有预先路线记录。返程路线未知且玩家能听到时，先询问玩家是否知道回避难所的管口。也可根据眼前线索探索或等候。",
    },
    "veteran": {
        "label": "老手",
        "known": ["食物能补充饱食度", "雨来前应返回避难所", "冬眠会开始下一周期",
                  "应综合雨势、饱食度与已知返程距离决定是否继续觅食"],
        "route_guidance": "可以使用开发预设的少量熟悉路线；说明建议时必须标出依据，不能冒充亲历。",
    },
}

STORY_HINTS = {
    "ask": "默认不主动剧透；玩家提问时，只根据角色已发现的线索回答。",
    "silent": "不提供剧情提示，即使熟悉地形也陪玩家自行发现。",
    "gentle": "可在相关情境给轻度提示，但不得透露角色尚未发现的线索。",
}

DEVELOPMENT_ROUTES = [{
    "campaign": "Yellow", "region": "SL", "from": "SL_S10", "exit": "30,26",
    "to": "SL_A16", "arrival": "4,26", "source": "开发预设（尚非亲历）",
}, {
    "campaign": "Yellow", "region": "SL", "from": "SL_A16", "exit": "4,26",
    "to": "SL_S10", "arrival": "30,26", "destinationLandmark": "shelter",
    "source": "开发预设（尚非亲历）",
}, {
    "campaign": "White", "region": "SU", "from": "SU_A41", "exit": "48,23",
    "to": "SU_A43", "arrival": "6,23", "returnVia": ["SU_A22"],
    "returnShelter": "SU_S01", "source": "开发预设（尚非亲历）",
}, {
    "campaign": "White", "region": "SU", "from": "SU_A43", "exit": "34,12",
    "to": "SU_A22", "arrival": "23,27", "returnShelter": "SU_S01",
    "source": "开发预设（尚非亲历）",
}, {
    "campaign": "White", "region": "SU", "from": "SU_A22", "exit": "12,16",
    "to": "SU_S01", "arrival": "31,18", "destinationLandmark": "shelter",
    "source": "开发预设（尚非亲历）",
}]

# Match the lifetime of the witnessed cue published by mod/Perception.cs.
ENTRY_CUE_TICKS = 800


def visible_messages(messages: Iterable[dict[str, Any]], slot: int) -> list[dict[str, Any]]:
    """Defence in depth: never admit speech outside this character's private hearing."""
    return [m for m in messages if m.get("speaker") == slot or heard_by(m, slot)]


def witnessed_entry(state):
    entry = state.get("seenEntry")
    tick = state.get("tick")
    if (isinstance(entry, dict) and state.get("room") and entry.get("room") == state["room"]
            and isinstance(tick, int) and isinstance(entry.get("tick"), int)
            and 0 <= tick - entry["tick"] <= ENTRY_CUE_TICKS
            and all(isinstance(entry.get(key), int) for key in ("tileX", "tileY"))):
        return entry
    return None


def _completed_crossing(state):
    if (transfer := state.get("roomTransfer")) and transfer.get("evidence") != "native_passage":
        return {"source": transfer["mode"], "roomTransfer": transfer}
    if passage := room_crossing(state):
        entry, arrival = passage
        mode = passage_mode(entry, arrival)
        return {"source": "traversed" if mode == "active" else mode, "entry": entry, "arrival": arrival}


def decision_cursor(state, goal_candidates=None, goal_execution=None, goal_revision=None, *, session=None):
    """Identify movement decisions without invalidating them when speech arrives."""
    habitat = state.get("habitat") or {}
    marks = habitat.get("visible") or []
    exits = sorted((m["tileX"], m["tileY"]) for m in marks if m["kind"] == "exit")
    evading = emergency_danger(state)
    applied_x = (scoped_input(state) or {}).get("x") or 0
    key = [state.get("slot"), state.get("epoch"), state.get("room"), state.get("status"),
           (state.get("danger") or {}).get("episode") if evading else None,
           state.get("dangerGeneration"),
           escape_decision_key(state),
           state.get("actionRevision"), state.get("agreementMessage"), state.get("intent"), state.get("experience"), state.get("storyHints"),
           state.get("companionGoal"), state.get("viewRoom"), state.get("partnerOnScreen"),
           state.get("behavior") in ("out_of_sight", "search_last_seen"),
           (witnessed_entry(state) or {}).get("tick"), exits if not evading and len(exits) > 1 else [],
           state.get("food"), state.get("storySession"), state.get("sessionMode"), state.get("sandboxSessionId"),
           habitat.get("cycle"), habitat.get("karma"), bool(moon_sighting(state)),
           habitat.get("gateMode"), (state.get("gateState") or {}).get("requirement"),
           bool(habitat.get("campaign")) and habitat.get("rainTicks", 99999) < 2200,
           bool(not evading and applied_x and abs(state.get("vx") or 0) < .1 and
                (state.get("solidRight") if applied_x > 0 else state.get("solidLeft")))]
    if goal_candidates is not None and not evading:
        key.append([(candidate["kind"], candidate["target"], candidate.get("pickupCandidate"),
                     candidate.get("supportItemId"), candidate.get("placementId"),
                     candidate.get("fromRegion"), candidate.get("direction"), candidate.get("requirement"),
                     candidate.get("canAttempt"), candidate.get("point"), candidate.get("legs"),
                     candidate.get("heldFoodIds"), candidate.get("hand")) for candidate in goal_candidates])
    if goal_execution:
        key.append([goal_execution["goalId"], goal_execution["status"]])
    capture = capture_evidence(state)
    if capture:
        key.append([(capture.get(which) or {}).get("captorId") for which in ("self", "partner")])
    if goal_revision is not None:
        key.append(goal_revision)
    if session is not None:
        key.append(session)
    return hashlib.sha256(json.dumps(key, ensure_ascii=True).encode()).hexdigest()[:24]


def inbox_cursor(state, messages):
    slot = state["slot"]
    newest = max((item["id"] for item in messages if item.get("speaker") != slot and heard_by(item, slot)),
                 default=0)
    newest = max(newest, state.get("lastHeardMessage") or 0)
    can_hear = state.get("canHearPartner")
    warning = ((state.get("danger") or {}).get("episode")
               if can_hear and not state.get("dangerWarned") else None)
    pending = state.get("pendingMessage")
    key = [slot, state.get("storySession"), newest, pending, bool(pending and can_hear), warning]
    return hashlib.sha256(json.dumps(key, ensure_ascii=True).encode()).hexdigest()[:24]


def solo_goal_profile(state):
    if state.get("sessionMode") not in (None, "story") or not state.get("soloAvailable"):
        return None
    identity = ActorSessionIdentity.from_actor(
        (state.get("soloCampaign"), state.get("soloSaveSlot"), state.get("soloSeed"), 1))
    if identity and (state.get("menuSoloAuthorized") is True
                     or state.get("soloTestAllowed") and identity.parts[:2] == ("White", 2)):
        return identity.actor


def actor_goal_scene(state):
    identity = ActorSessionIdentity.from_observation(state)
    room, habitat = state.get("room"), state.get("habitat") or {}
    if identity is None or not room or habitat.get("gate"):
        return False
    if not identity.persistent:
        return True
    region = habitat.get("region")
    return bool(region and room.startswith(region + "_"))


def solo_goal_scene(state):
    habitat = state.get("habitat") or {}
    profile = solo_goal_profile(state)
    region = habitat.get("region")
    return bool(profile and story_identity(state) == profile and region
                and (state.get("room") or "").startswith(region + "_") and not habitat.get("gate"))


def solo_gate_scene(state):
    habitat = state.get("habitat") or {}
    profile = solo_goal_profile(state)
    marker, *regions = (state.get("room") or "").split("_")
    return bool(profile and story_identity(state) == profile and habitat.get("gate")
                and marker == "GATE" and len(regions) == 2 and all(regions) and regions[0] != regions[1]
                and habitat.get("region") in regions)


def gate_offer_scope(state):
    habitat, gate = state.get("habitat") or {}, state.get("gateState") or {}
    room = state.get("room") or ""
    zone = gate.get("zone")
    if not (solo_gate_scene(state) and state.get("viewRoom") == room
            and type(zone) is int and 0 <= zone <= 3):
        return None
    return (habitat.get("region"), habitat.get("cycle"), habitat.get("karma"), 1 if zone < 2 else -1,
            gate.get("phase"), gate.get("requirement"), gate.get("nativeMeetsRequirement") is False,
            bool(gate.get("loadingWorld")))


def visible_gate_goal(state):
    scope = gate_offer_scope(state)
    if scope is None:
        return None
    region, _, karma, direction, phase, requirement, denied, loading = scope
    if (phase != "MiddleClosed" or loading or type(requirement) is not int or requirement < 1
            or type(karma) is not int):
        return None
    return {"kind": "gate", "target": state["room"], "source": "visible_native_gate_glyph",
            "fromRegion": region, "direction": direction, "requirement": requirement, "karmaIndex": karma,
            "canAttempt": not denied and karma + 1 >= requirement}


def load_goal_map(state, journeys_dir=None):
    identity = actor_goal_profile(state)
    if not identity:
        raise ValueError("actor_identity_unavailable")
    if state.get("sessionMode") == "sandbox":
        return MapMemory(None, identity)
    directory = journeys_dir or player_data_directory()
    identity_key = hashlib.sha256(json.dumps(identity).encode()).hexdigest()
    alternate = directory / f"map-identity-{identity_key}.json"
    try:
        try:
            path = directory / ("map-" + "-".join(_safe_component(part) for part in identity) + ".json")
        except ValueError:
            path = alternate
        if alternate.is_file():
            return MapMemory(alternate, identity)
        legacy = directory / f"map-White-2-{identity[2]}-1.json"
        # Old solo builds used White/2 in the filename even for other saves.
        # Only the authorized solo actor may recover it. MapMemory checks all four stored identity fields.
        if (identity == solo_goal_profile(state) and identity[-1] == 1
                and path != legacy and not path.exists() and legacy.is_file()):
            try:
                memory = MapMemory(legacy, identity)
            except (OSError, ValueError, AttributeError, TypeError):
                pass
            else:
                memory.path = path
                return memory
        try:
            return MapMemory(path, identity)
        except ValueError:
            # A pre-migration file may occupy this slot's name with another actor's identity.
            return MapMemory(alternate, identity)
    except (OSError, ValueError, AttributeError, TypeError):
        return MapMemory(None, identity)


def known_shelter_route(memory, room, shelter, *, edge_cost=None, start_node=None,
                        first_excluded=(), context_cost=None):
    prefix = room.split("_", 1)[0] + "_"
    if not shelter.startswith(prefix) or not memory.rooms.get(shelter, {}).get("shelter"):
        return None
    excluded = {(name, key) for name, facts in memory.rooms.items() for key, edge in facts.get("exits", {}).items()
                if not (edge.get("to") or "").startswith(prefix) or memory.rooms.get(edge["to"], {}).get("gate")}
    return memory.home_route(room, shelter, excluded, edge_cost=edge_cost, start_node=start_node,
                             first_excluded=first_excluded, context_cost=context_cost)


ROUTE_DEPTH = 12
ROUTE_SEARCH_STATES = 512
ROUTE_OFFERS = 6


def witnessed_route_leg(memory, node, mouth):
    """Use the same visible-region and native passage constraints for travel and preview."""
    leg = memory.route_leg(node, mouth)
    if not leg or leg.source != "traversed" or not leg.destination.room.startswith(node.room.split("_", 1)[0] + "_"):
        return None
    target = memory.rooms.get(leg.destination.room)
    return leg if target is not None and not target.get("gate") else None


def route_leg_plan(leg):
    """Serialize the authorized passage independently of its ranked evidence."""
    result = {"from": leg.room, "exit": leg.exit, "to": leg.destination.room}
    if leg.destination.ingress is not None:
        result["arrivalMouth"] = leg.destination.ingress
    return result


def route_gap(legs):
    """Identify the least certain transfer between rooms along the selected route."""
    if not legs:
        return None
    edge = max(legs, key=lambda leg: leg.transfer_weight)
    if edge.transfer not in ("confirmed", "same_ingress"):
        return [edge.room, edge.exit, edge.transfer]


def summarize_route(legs):
    if gap := route_gap(legs):
        return {"gap": gap}
    return {}


def planned_route_legs(memory, start, mouths):
    """Resolve a planner path without guessing an arrival mouth or a missing edge."""
    legs = []
    for mouth in mouths:
        leg = memory.route_leg(start, mouth)
        if leg is None:
            return None
        legs.append(leg)
        start = leg.destination
    return legs


def unseen_threat_cost(state, mouth):
    memory = state.get("threatMemory")
    if not memory or memory["room"] != state["room"] or state["tick"] >= memory["untilTick"]:
        return 0
    x, y = map(int, mouth.split(","))
    risk = 0.0
    for item in memory["threats"]:
        if item["lastSeenTick"] >= state["tick"]:
            continue
        for guess in item["hypotheses"]:
            distance = abs(guess["tileX"] - x) + abs(guess["tileY"] - y)
            if distance <= 1:
                risk = max(risk, guess["confidence"] / (1 + distance))
    return round(120 * risk)


def known_route_candidates(memory, start, visible_exits, *, frontier_exits=(), step_cost=None, context_cost=None):
    """Rank witnessed routes by ingress evidence and reserve space for distant junctions."""
    def moves(node, legs):
        if len(legs) >= ROUTE_DEPTH:
            return
        facts = memory.rooms.get(node.room, {})
        previous = {(start.room, start.ingress), *((leg.destination.room, leg.destination.ingress) for leg in legs)}
        for mouth in sorted(facts.get("exits", {})):
            if not legs and mouth not in visible_exits and mouth not in frontier_exits:
                continue
            leg = witnessed_route_leg(memory, node, mouth)
            if leg is None:
                continue
            successor = leg.destination
            if (successor.room, successor.ingress) in previous:
                continue
            travel = (context_cost(node, mouth, successor, not legs) if context_cost else
                      1 + (step_cost(node, mouth, not legs) if step_cost else 0))
            yield leg, travel

    routes = {}
    paths = route_search(start, moves, lambda node, legs: (node, len(legs), legs[0].exit if legs else None),
                         budget=ROUTE_SEARCH_STATES)
    for cost, order, node, legs in paths:
        if node.room != start.room and not memory.rooms.get(node.room, {}).get("shelter"):
            routes.setdefault(node.room, {}).setdefault(legs[0].exit, (cost, order, legs))

    ranked = []
    for target, paths in routes.items():
        (cost, visit_order, legs), *alternatives = sorted(paths.values())
        # A cheaper direct exit already appears in the table.
        if any(len(path) == 1 and path[0].exit in visible_exits for _, _, path in paths.values()):
            continue
        offer = {"kind": "known_route", "target": target, "source": "actor_memory",
                 "firstExit": legs[0].exit, "roomsAway": len(legs), "legs": [route_leg_plan(leg) for leg in legs]}
        cue = summarize_route(legs[1:])
        if alternatives and len(legs) >= 3:
            alternate = alternatives[0][2]
            cue["advisory"] = {"firstExit": alternate[0].exit, "roomsAway": len(alternate),
                               **summarize_route(alternate[1:])}
        if cue:
            offer["routeCue"] = cue
        ranked.append((cost, visit_order, offer))
    ranked.sort()
    nearby = ranked[:ROUTE_OFFERS - 2]
    farther = sorted(ranked[ROUTE_OFFERS - 2:], key=lambda item: (-item[2]["roomsAway"], item[0], item[1]))
    return [offer for _, _, offer in (*nearby, *farther[:2])]


def preview_exit_arrival(memory, node, mouth):
    """Recall onward exits in order of evidence for the expected entry mouth."""
    first = witnessed_route_leg(memory, node, mouth)
    if first is None:
        return None
    arrival = first.destination
    exits = []
    for key in sorted(memory.rooms[arrival.room].get("exits", {})):
        if onward := witnessed_route_leg(memory, arrival, key):
            offer = {"target": key, "to": onward.destination.room}
            if onward.transfer != "unknown":
                offer["transfer"] = onward.transfer
            exits.append((onward.transfer_weight, offer))
    exits.sort(key=lambda item: item[0])
    preview = {"room": arrival.room, "source": "actor_memory", "exits": [offer for _, offer in exits]}
    if arrival.ingress is not None:
        preview["arrivalMouth"] = arrival.ingress
    return preview


FRONTIER_DIRECTIONS = {"right": (1, 0), "left": (-1, 0), "up": (0, 1), "down": (0, -1)}


def frontier_visible_exits(state):
    if not state.get("room") or state.get("room") != state.get("viewRoom"):
        return []
    exits = [{key: mark.get(key) for key in ("kind", "tileX", "tileY")}
             for mark in (state.get("habitat") or {}).get("visible", ()) if mark.get("kind") in ("exit", "gate")]
    if not any(mark["kind"] == "gate" for mark in exits) and visible_gate_goal(state):
        exits.append({"kind": "gate", "tileX": None, "tileY": None})
    return exits


def record_room_frontier(state, visited_frontiers, candidate):
    visited_frontiers.setdefault((state["room"], state["epoch"]), set()).add(tuple(candidate["point"]))


def room_frontier_candidates(state, visited_frontiers, *, toward=None, direction=None):
    if (state.get("status") != "ready" or not state.get("room") or state.get("room") != state.get("viewRoom")
            or state.get("carried") or emergency_danger(state)):
        return []
    foot = state.get("footX"), state.get("footY")
    if not all(type(value) in (int, float) and isfinite(value) for value in foot):
        return []
    current = tuple(int(value // 20) for value in foot)
    habitat = state.get("habitat") or {}
    visited = (visited_frontiers or {}).get((state["room"], state.get("epoch")), ())
    result = []
    for frontier in habitat.get("frontiers") or ():
        if not isinstance(frontier, dict):
            continue
        plan = frontier.get("primitivePlan")
        heading = frontier.get("direction")
        point = frontier.get("tileX"), frontier.get("tileY")
        if (heading not in FRONTIER_DIRECTIONS or direction and direction != heading
                or not all(type(v) is int for v in point)
                or not isinstance(plan, dict) or plan.get("status") != "complete"
                or any(dist(point, prior) <= 2 for prior in visited)):
            continue
        dx, dy = FRONTIER_DIRECTIONS[heading]
        if (point[0] - current[0]) * dx + (point[1] - current[1]) * dy <= 0:
            continue
        if toward is not None:
            if ((toward[0] - current[0]) * dx + (toward[1] - current[1]) * dy <= 0 or
                    dist(point, toward) >= dist(current, toward)):
                continue
        result.append({"kind": "room_frontier", "source": "room_frontier", "target": heading,
                       "point": list(point), "tileX": point[0], "tileY": point[1], "support": frontier.get("support"),
                       "description": "前往当前镜头边缘的已知支点，继续探索房间。",
                       "canAttempt": True, "reachable": True})
    if toward is not None:
        result.sort(key=lambda row: dist(row["point"], toward))
    return result


def witnessed_frontier_exits(state, memory, visited_frontiers):
    """Unseen local mouths the actor traversed and can currently approach through a camera frontier."""
    if (not (state.get("habitat") or {}).get("frontiers")
            or memory.data.get("identity") != story_identity(state)):
        return set()
    start = route_node(state)
    observed = {portal_key(mark) for mark in state["habitat"].get("visible", ()) if mark.get("kind") == "exit"}
    result = set()
    for mouth in memory.rooms.get(start.room, {}).get("exits", {}):
        if mouth in observed or not witnessed_route_leg(memory, start, mouth):
            continue
        if not re.fullmatch(r"-?[0-9]+,-?[0-9]+", mouth):
            continue
        tile = tuple(map(int, mouth.split(",")))
        if room_frontier_candidates(state, visited_frontiers, toward=tile):
            result.add(mouth)
    return result


def solo_goal_candidates(state, memory, *, blocked_first=(), context_cost=None, retry_cost=None,
                         food_failures=(), refine_food=None, visited_frontiers=None, shelter_paths=None):
    habitat = state["habitat"]
    start = route_node(state)
    candidates = []
    search = SupportSearch(state)
    fruit_search = SupportSearch(state, food_failures) if food_failures else search
    forage_search = SupportSearch(state, food_failures, for_food=True)
    held = set(state.get("heldEdibleIds") or ())
    held_food = [item for item in solo_hands(state) if item.get("itemId") in held]
    if held_food and not state.get("carried") and state["food"] < habitat.get("foodMax", habitat["foodNeeded"]):
        first = held_food[0]
        candidates.append({"kind": "eat_held", "target": first["itemId"], "source": "held",
                           "heldFoodIds": tuple(item["itemId"] for item in held_food),
                           "itemType": first.get("creatureType") or first.get("itemType") or "Food",
                           "hand": first["hand"], "canAttempt": True})
    for mark in habitat["visible"]:
        if mark["kind"] == "food" and mark.get("itemId") and state["food"] < habitat.get("foodMax", habitat["foodNeeded"]):
            kind, target = "food", mark["itemId"]
            if target in held:
                continue
        elif mark["kind"] in ("exit", "tunnel"):
            kind, target = mark["kind"], portal_key(mark)
        else:
            continue
        candidate = {"kind": kind, "target": target, "source": "visible",
                     "tileX": mark["tileX"], "tileY": mark["tileY"]}
        if kind == "food":
            evidence = food_reachability(state, mark, food_failures, search=fruit_search, forage_search=forage_search)
            if refine_food is not None:
                evidence = refine_food(state, mark, evidence)
            x = mark["x"] if mark.get("x") is not None else mark["tileX"] * 20 + 10
            y = mark["y"] if mark.get("y") is not None else mark["tileY"] * 20 + 10
            pickup = evidence.reason == "native_pickup_candidate"
            candidate.update(x=x, y=y, distance=round(((x - state["x"]) ** 2 + (y - state["y"]) ** 2) ** .5, 1),
                             itemType=mark.get("itemType"), pickupCandidate=pickup,
                             groundReachable=bool(mark.get("reachable")))
            if species := mark.get("foodCreatureType"):
                candidate["foodCreatureType"] = species
        else:
            evidence = portal_reachability(state, mark, search=search)
            fact = memory.rooms.get(state["room"], {})
            if kind == "tunnel":
                edge = fact.get("tunnels", {}).get(target, {})
                candidate["arrivalMouth"] = edge.get("arrivedAt")
            else:
                leg = memory.route_leg(start, target)
                if leg and leg.source == "traversed":
                    candidate["traversedDestination"] = leg.destination.room
            if route_evidence := (mark.get("nativeSegment") or {}).get("status"):
                candidate["routeEvidence"] = route_evidence
            if caution_ticks := unseen_threat_cost(state, target):
                candidate["unseenThreatCostTicks"] = caution_ticks
        candidate.update(reachable=evidence.status == "complete", canAttempt=evidence.can_approach,
                         reachability=evidence.packet())
        if (evidence.source in ("portal_route", "native_query") and evidence.can_approach
                and (stable := mark.get("routeAssessment")) and stable != evidence.status):
            candidate["reachable"] = stable == "complete"
            candidate["reachability"] = {"status": stable, "reason": "awaiting_route_confirmation",
                                         "source": evidence.source, "observed": evidence.status}
        candidates.append(candidate)
    frontier_exits = witnessed_frontier_exits(state, memory, visited_frontiers)
    visible_mouths = {portal_key(mark) for mark in habitat["visible"] if mark["kind"] == "exit"}
    blocked_home = set(blocked_first)
    blocked_home.update((start.room, mouth) for mouth in memory.rooms.get(start.room, {}).get("exits", {})
                        if mouth not in visible_mouths and mouth not in frontier_exits)
    has_story_shelters = state.get("sessionMode") != "sandbox"
    shelter_rooms = memory.rooms if shelter_paths is None else shelter_paths
    for room in shelter_rooms if has_story_shelters else ():
        route = (shelter_paths[room] if shelter_paths is not None else
                 known_shelter_route(memory, state["room"], room, start_node=start, first_excluded=blocked_home,
                                     context_cost=context_cost))
        if route is None or (legs := planned_route_legs(memory, start, route)) is None:
            continue
        source = "actor_memory"
        if room == state["room"] and habitat["shelter"]:
            source = "visible"
        elif legs and all(leg.source == "traversed" for leg in legs):
            source = "witnessed_route"
        candidate = {"kind": "shelter", "target": room, "source": source,
                     "firstExit": route[0] if route else None, "roomsAway": len(route)}
        if legs:
            candidate["legs"] = [route_leg_plan(leg) for leg in legs]
            if cue := summarize_route(legs[1:]):
                candidate["routeCue"] = cue
        candidates.append(candidate)
    if (shelter_paths is None and has_story_shelters and habitat["shelter"]
            and not memory.rooms.get(state["room"], {}).get("shelter")):
        candidates.append({"kind": "shelter", "target": state["room"], "source": "visible",
                           "firstExit": None, "roomsAway": 0})
    visible_exits = {candidate["target"] for candidate in candidates if candidate["kind"] == "exit"
                     and (start.room, candidate["target"]) not in blocked_first}
    def route_cost(node, mouth, first):
        caution = unseen_threat_cost(state, mouth) / 120 if first else 0
        return caution + (retry_cost(node, mouth) if retry_cost else 0)

    frontier_exits = {mouth for mouth in frontier_exits if (start.room, mouth) not in blocked_first}
    candidates.extend(known_route_candidates(memory, start, visible_exits, frontier_exits=frontier_exits, step_cost=route_cost,
                                             context_cost=context_cost))
    candidates.extend(room_frontier_candidates(state, visited_frontiers))
    return sorted(candidates, key=lambda item: (item["kind"], item["target"]))


def solo_hands(state):
    return sorted((item for item in state.get("heldItems") or ()
                   if isinstance(item, dict) and type(item.get("hand")) is int and item["hand"] in (0, 1)),
                  key=lambda item: item["hand"])


def solo_actor_facts(state):
    """Summarize current native inventory and rear footing for a model turn."""
    facts = {}
    held = set(state.get("heldEdibleIds") or ())
    if isinstance(state.get("heldItems"), list):
        facts["hands"] = [[item["hand"], item.get("creatureType") or item.get("itemType") or "Item",
                           item.get("itemId") in held, item.get("throwable") is True]
                          for item in solo_hands(state)]
    if type(state.get("nextThrowHand")) is int and state["nextThrowHand"] in (0, 1):
        facts["nextThrowHand"] = state["nextThrowHand"]
    x, y = (state.get(axis) for axis in ("footX", "footY"))
    if all(type(axis) in (int, float) and isfinite(axis) for axis in (x, y)):
        facts["actorPose"] = [int(x // 20), int(y // 20), state.get("bodyMode"), state.get("animation"),
                              state.get("grounded")]
    return facts


def compact_goal_context(context):
    """Keep the same goal offers and cursor in a smaller solo decision packet."""
    full = context["observation"]["value"]
    habitat = full.get("habitat") or {}
    value = {key: full.get(key) for key in ("room", "epoch", "tick", "status", "intent", "food",
                                           "heldEdibleIds", "danger", "defenseActive", "carried", "roomTransfer", "ownArrival", "escape")}
    value.update(solo_actor_facts(full))
    value["habitat"] = {key: habitat[key] for key in ("rainTicks", "foodNeeded", "foodMax", "region", "cycle", "karma", "shelter")
                        if key in habitat}
    if full.get("storySighting"):
        value["storySighting"] = full["storySighting"]
    if emergences := creature_emergences(full, predators=True, limit=3):
        value["creatureEmergences"] = emergences
    brief = {key: context[key] for key in ("cursor", "availableActions", "decisionTriggers", "goalCandidates")
             if key in context}
    brief["observation"] = {"source": context["observation"]["source"], "value": value}
    brief["objective"] = context["role"]["objective"]
    if execution := context.get("goalExecution"):
        brief["goalExecution"] = brief_goal_execution(execution, compact=True)
    return brief


def choice_packet(state, candidates=(), *, offer=None, execution=None, decision_reason=None):
    """Group solo choices by kind. The tool schema explains each row once."""
    habitat = state.get("habitat") or {}
    packet = {"decisionReason": decision_reason} if offer is not None and decision_reason else {}
    packet.update(room=state.get("room"), status=state["status"])
    if state["status"] == "ready":
        packet.update(solo_actor_facts(state))
    if sighting := moon_sighting(state):
        packet["storySighting"] = sighting
    if emergences := creature_emergences(state, predators=True, limit=3):
        packet["slot"], packet["tick"] = state.get("slot"), state["tick"]
        packet["creatureEmergences"] = emergences
    if state.get("carried"):
        packet["carried"] = True
    if transfer := state.get("roomTransfer"):
        packet["roomTransfer"] = transfer
    if shortfall := shelter_food_shortfall(state):
        packet["shelterFood"] = shortfall
    if "foodNeeded" in habitat:
        packet["food"] = [state["food"], habitat["foodNeeded"]]
        packet["foodMax"] = habitat.get("foodMax", habitat["foodNeeded"])
    if "rainTicks" in habitat:
        packet["rainSec"] = habitat["rainTicks"] // 40
    if type(habitat.get("cycle")) is int:
        packet["cycle"] = habitat["cycle"]
    if type(state.get("actionRevision")) is int:
        packet["actionRevision"] = state["actionRevision"]
    if level := danger_level(state):
        threat = state.get("danger") or {}
        packet["danger"] = threat.get("creature") or True
        packet["dangerLevel"] = level
        if threat.get("visible") and all(key in threat for key in ("x", "y")):
            packet["dangerOffset"] = [round((threat[axis] - state[axis]) / 20) for axis in ("x", "y")]
            if threat.get("blocksRoute"):
                packet["dangerBlocksRoute"] = True
    if escape := escape_summary(state):
        packet["escape"] = escape
    if habitat.get("gate") and "karma" in habitat:
        packet["karmaLevel"] = habitat["karma"] + 1
    if execution:
        packet["goal"] = [execution["status"], execution.get("reason")]
        if execution["status"] == "accepted":
            packet["goalId"] = execution["goalId"]
        if continuation := execution.get("continuation"):
            packet["next"] = [continuation["status"], continuation["reason"]]
        if failure := execution.get("pathFailure") or (continuation or {}).get("pathFailure"):
            packet["pathFailure"] = failure
        evidence = execution.get("evidence") or {}
        if deficit := evidence.get("shelterFood"):
            packet.setdefault("shelterFood", deficit)
        if attempts := [row for row in evidence.get("opportunityAttempts", ()) if row["category"] == "food"]:
            last = attempts[-1]
            packet["nearbyFood"] = [last["room"], last["method"], last["reason"]]
    if offer is None:
        return packet
    packet["offer"] = offer
    scope = ("epoch", "storySession", "slot", "dangerGeneration")
    if all(type(state.get(key)) is int for key in scope):
        packet["scene"] = {key: state[key] for key in scope}
    choices = packet["choices"] = {}
    hints = {}
    reachability = {}
    for number, candidate in enumerate(candidates, 1):
        kind, target = candidate["kind"], candidate["target"]
        row = [number, target]
        if kind == "exit":
            row.extend((candidate.get("traversedDestination"), int(candidate["reachable"])))
            estimate = (candidate.get("passageExperience") or {}).get("expectedTicks",
                                                                           candidate.get("actorTypicalPassageTicks"))
            risk = candidate.get("pastRouteRiskTicks")
            if estimate is not None or risk:
                row.append(None if estimate is None else round(estimate / 40))
            if risk:
                row.append(round(risk / 40))
        elif kind == "room_frontier":
            row.extend(candidate["point"])
            row.append(candidate["description"])
        elif kind == "food":
            readiness = 2 if candidate["pickupCandidate"] else int(candidate["canAttempt"])
            row = [number, candidate.get("foodCreatureType") or candidate.get("itemType"), round(candidate["distance"] / 20),
                   round((candidate["y"] - state["y"]) / 20), readiness]
        elif kind == "eat_held":
            row = [number, candidate["itemType"], candidate["hand"]]
        elif kind == "forage_room":
            row.append(candidate["returnShelter"])
        elif kind == "tunnel":
            row.extend((candidate.get("arrivalMouth"), int(candidate["reachable"])))
        elif kind in ("shelter", "known_route"):
            row.extend((candidate["roomsAway"], candidate["firstExit"]))
            if cue := candidate.get("routeCue"):
                hints[str(number)] = cue
        elif kind == "gate":
            row.extend((candidate["requirement"], int(candidate["canAttempt"])))
        if evidence := candidate.get("reachability"):
            reachability[str(number)] = evidence
        choices.setdefault(kind, []).append(row)
    if (food := choices.get("food")) and "foodNeeded" in habitat and state["food"] < habitat["foodNeeded"]:
        packet["choices"] = {"food": food, **choices}
    if eat := choices.get("eat_held"):
        packet["choices"] = {"eat_held": eat, **packet["choices"]}
    if hints:
        packet["routeHints"] = hints
    if reachability:
        packet["reachability"] = reachability
    return packet


def _actor_id(state):
    identity = story_identity(state)
    return json.dumps(identity, separators=(",", ":")) if identity else None


def remember_heard_report(state, messages, message_id, about_room=None, directory=None):
    """Keep the teammate's exact words. A reported route does not establish an edge."""
    actor = _actor_id(state)
    slot = state.get("slot")
    if not actor or slot not in (1, 2, 3, 4):
        raise ValueError("A story companion is required to keep a report")
    msg = next((m for m in messages if m.get("id") == message_id and m.get("speaker") in (1, 2, 3, 4)
                and m["speaker"] != slot and heard_by(m, slot)), None)
    if msg is None:
        raise ValueError("The companion has no received message with this ID")
    topic = about_room or msg["room"]
    if topic != msg["room"] and topic not in msg["text"]:
        raise ValueError("Use the delivery room or a room named in the original message")
    folder = directory or player_data_directory()
    folder.mkdir(parents=True, exist_ok=True)
    with closing(sqlite3.connect(folder / "teammate-reports.sqlite3")) as db, db:
        db.execute("""CREATE TABLE IF NOT EXISTS reports (
            actor TEXT, topic TEXT, heard_in TEXT, message_id INTEGER, tick INTEGER, original TEXT, speaker_slot INTEGER,
            UNIQUE(actor, topic, heard_in, message_id, tick, original))""")
        db.execute("BEGIN IMMEDIATE")
        if not any(row[1] == "speaker_slot" for row in db.execute("PRAGMA table_info(reports)")):
            db.execute("ALTER TABLE reports ADD COLUMN speaker_slot INTEGER")
        db.execute("""INSERT OR IGNORE INTO reports
            (actor,topic,heard_in,message_id,tick,original,speaker_slot) VALUES (?,?,?,?,?,?,?)""",
                   (actor, topic, msg["room"], msg["id"], msg["tick"], msg["text"], msg["speaker"]))
    return {"source": "队友告知", "aboutRoom": topic, "heardIn": msg["room"], "messageId": msg["id"],
            "text": msg["text"], "speakerSlot": msg["speaker"]}


def recalled_reports(state, directory=None):
    actor = _actor_id(state)
    if not actor or not state.get("room"):
        return []
    path = (directory or player_data_directory()) / "teammate-reports.sqlite3"
    if not path.is_file():
        return []
    with closing(sqlite3.connect(path.resolve().as_uri() + "?mode=ro", uri=True)) as db:
        versioned = any(row[1] == "speaker_slot" for row in db.execute("PRAGMA table_info(reports)"))
        speaker = "COALESCE(speaker_slot,1)" if versioned else "1"
        rows = db.execute(f"SELECT heard_in, message_id, original, {speaker} FROM reports WHERE actor=? AND topic=? ORDER BY rowid DESC LIMIT 8",
                          (actor, state["room"])).fetchall()
    return [{"source": "队友告知", "heardIn": room, "messageId": mid, "text": text,
             "speakerSlot": speaker_slot} for room, mid, text, speaker_slot in rows]


def _safe_component(value: Any) -> str:
    text = str(value)
    if not re.fullmatch(r"[A-Za-z0-9_-]+", text):
        raise ValueError("unsafe journey identity")
    return text


def load_journey_connections(observation: dict[str, Any], slot: int,
                             journeys_dir: Path | None = None) -> dict[str, Any]:
    """Load only this actor's exact map file; malformed or absent memory is non-fatal."""
    identity = story_identity(observation)
    if not identity or identity[-1] != slot:
        return {"source": "亲身经历", "connections": [], "status": "identity_unavailable"}
    solo = slot == 1 and solo_goal_profile(observation) is not None
    confirmed_sources = ("traversed", "carried")
    native = observation.get("roomMemory")
    if isinstance(native, list):
        room = observation.get("room")
        facts = [item for item in native if isinstance(item, dict) and item.get("room") == room]
        return {"source": "角色路线记录", "status": "loaded",
                "landmarks": [item["kind"] for item in facts if item.get("kind") in ("gate", "shelter")],
                "homePlan": next((item for item in facts if item.get("kind") == "route_home"), None),
                "connections": [{"from": room, "exit": f"{item['x']},{item['y']}", "to": item["to"],
                                 "arrival": f"{item['arrivalX']},{item['arrivalY']}", "source": item["source"]}
                                for item in facts if item.get("kind") == "exit" and item.get("to")
                                and (not solo or item.get("source") in confirmed_sources)]}
    try:
        parts = [_safe_component(v) for v in identity]
    except ValueError:
        return {"source": "亲身经历", "connections": [], "status": "unsafe_identity"}
    base = (journeys_dir or player_data_directory()).resolve()
    path = (base / ("map-" + "-".join(parts) + ".json")).resolve()
    if path.parent != base:
        return {"source": "亲身经历", "connections": [], "status": "unsafe_path"}
    try:
        expected = identity
        if solo and solo_goal_profile(observation) == expected:
            memory = load_goal_map(observation, base)
            if not memory.rooms and not (memory.path and memory.path.is_file()):
                return {"source": "亲身经历", "connections": [], "status": "unavailable"}
            data = memory.data
        else:
            data = json.loads(path.read_text(encoding="utf-8"))
        if data.get("identity") != expected:
            return {"source": "亲身经历", "connections": [], "status": "identity_mismatch"}
        room = observation.get("room")
        connections = []
        for portal, edge in (data.get("rooms", {}).get(room, {}).get("exits", {}) or {}).items():
            if edge.get("to") and (not solo or edge.get("source") in confirmed_sources):
                connections.append({"from": room, "exit": portal, "to": edge["to"],
                                    "arrival": edge.get("arrivedAt"),
                                    "source": edge.get("source", "unknown")})
        return {"source": "亲身经历", "connections": connections, "status": "loaded"}
    except (OSError, ValueError, TypeError, AttributeError):
        return {"source": "亲身经历", "connections": [], "status": "unavailable"}


def build_companion_context(observation: dict[str, Any], messages: Iterable[dict[str, Any]],
                            slot: int = 2, journeys_dir: Path | None = None, *,
                            goal_candidates=None, goal_execution=None, goal_revision=None,
                            decision_session=None) -> dict[str, Any]:
    if observation.get("slot") != slot:
        raise ValueError("observation belongs to another slot")
    experience = observation.get("experience") or "novice"
    story_hints = observation.get("storyHints") or "ask"
    if experience not in EXPERIENCE or story_hints not in STORY_HINTS:
        raise ValueError("invalid companion preferences in observation")

    heard = visible_messages(messages, slot)
    intent_message = observation.get("intentMessage", 0)
    agreement = next((m for m in reversed(heard) if m.get("id") == intent_message and
                      observation.get("intent") in ("wait", "follow")), None)
    fixed_agreement = None
    if observation.get("agreementMessage"):
        fixed_agreement = {"source": "队友告知", "messageId": observation["agreementMessage"],
                           "room": observation.get("agreementRoom"),
                           "text": observation.get("agreementText"),
                           "intent": observation.get("intent")}
        if observation.get("intent") == "wait" and observation.get("agreementX") is not None:
            fixed_agreement["position"] = [observation["agreementX"], observation["agreementY"]]
    current = {key: observation.get(key) for key in (
        "slot", "epoch", "tick", "room", "x", "y", "food", "foodPickupCandidate", "itemPickupCandidateKnown", "partnerDx", "partnerDy",
        "footX", "footY", "grounded", "animation", "submersion", "waterSurface", "air", "carried",
        "breathReserve", "airRouteX", "breathSurfacing",
        "viewRoom", "viewSource", "partnerOnScreen", "viewLeft", "viewBottom", "viewRight", "viewTop",
        "status", "canHearPartner", "audibleSlots", "followTargetSlot", "intent", "behavior", "pendingMessage", "habitat",
        "danger", "dangerWarned", "defenseActive",
        "parallelDialogue", "actionRevision", "lastAgreement", "lastHeardMessage", "appliedActionRevision", "agreementAppliedTick",
        "dangerGeneration",
        "ownEntry", "ownArrival", "roomTransfer", "ownTunnelEntry", "ownTunnelArrival", "lastClosure", "lastApplied", "storySession", "gateState",
        "bodyMode", "standing", "groundedBoth", "facing", "jumpCharge", "runTicks", "turnTicks", "maneuver",
        "jumpStun", "nativeMotion", "threatMemory",
        "heldEdibleIds", "lastFoodEaten", "heldItems", "nextThrowHand", "itemPickupCandidate", "selfRescue",
        "itemPickupCandidateKnown", "itemInteractions",
    )}
    applied = scoped_input(observation)
    if applied:
        current["appliedInput"] = applied
    seen_entry = witnessed_entry(observation)
    current.update(observed_facts(observation, local=True))
    capture = current.get("capture", {})
    meeting = observation.get("rendezvous") or {}
    if observation.get("rendezvousSupported"):
        current["rendezvousSupported"] = True
        if meeting:
            current["rendezvous"] = meeting
    current["seenEntry"] = seen_entry
    ready = observation.get("status") == "ready"
    partner_can_hear = bool(observation.get("canHearPartner"))
    parallel_dialogue = bool(observation.get("parallelDialogue"))
    can_speak = (ready or bool(capture.get("self"))) and (slot == 2 or parallel_dialogue)
    actions = ["companion_context", "wait_for_decision", "observe"]
    triggers = []
    speech_triggers = []
    if capture.get("self"):
        triggers.append("held_by_predator")
    if capture.get("partner"):
        triggers.append("teammate_held_by_predator")
    if slot == 2 and observation.get("status") == "no_p2" and solo_goal_profile(observation):
        actions.append("bind_solo_actor")
    if (goal_candidates and not emergency_danger(observation)
            and (not goal_execution or goal_execution["status"] != "accepted")):
        actions.append("select_goal")
    if goal_execution and goal_execution["status"] != "accepted":
        triggers.append("goal_result")
    danger_present = ready and bool(observation.get("danger"))
    if danger_present:
        triggers.append("danger")
    if any(event["predator"] for event in current.get("creatureEmergences", ())):
        triggers.append("predator_emerged")
    if ready and observation.get("intent") == "manual" and not observation.get("carried"):
        actions.append("step")
        if observation.get("bodyMode") and observation.get("grounded") and not danger_present:
            actions.append("maneuver")
        if (observation.get("habitat") or {}).get("campaign"):
            actions.append("survival_action")
    if ready and (slot == 2 or parallel_dialogue):
        actions.extend(["speak", "agent_dialogue"])
        if danger_present and partner_can_hear and not observation.get("dangerWarned"):
            actions.append("warn_danger")
            speech_triggers.append("danger_can_be_reported")
        if (observation.get("habitat") or {}).get("campaign") and any(
                m.get("speaker") != slot and heard_by(m, slot) for m in heard):
            actions.append("remember_report")
        if observation.get("agentDialogue") and observation.get("pendingMessage") and observation.get("canHearPartner"):
            actions.append("respond_to")
            speech_triggers.append("received_message")
        if observation.get("partnerOnScreen") and observation.get("viewRoom") != observation.get("room"):
            triggers.append("partner_on_other_screen")
        elif not observation.get("partnerOnScreen") and observation.get("behavior") in ("out_of_sight", "search_last_seen"):
            triggers.append("lost_partner")
    if can_speak and "speak" not in actions:
        actions.append("speak")
    if can_speak and parallel_dialogue:
        actions.extend(["wait_for_dialogue", "reply_message"])
        if ready and not capture.get("self"):
            actions.append("accept_agreement")
        if observation.get("lastHeardMessage"):
            speech_triggers.append("inbox_available")
    if ready and observation.get("rendezvousSupported"):
        phase = meeting.get("status")
        if phase in ("proposed", "active"):
            actions.append("cancel_rendezvous")
        if partner_can_hear and not observation.get("carried") and not emergency_danger(observation):
            if phase == "proposed" and meeting.get("proposerSlot") != slot:
                actions.append("accept_rendezvous")
            elif phase not in ("proposed", "active") and observation.get("viewRoom") == observation.get("room"):
                actions.append("propose_rendezvous")
    if ready and sum(m.get("kind") == "exit" for m in (observation.get("habitat") or {}).get("visible", [])) >= 2:
        triggers.append("visible_junction")
    habitat = observation.get("habitat") or {}
    if ready and habitat.get("campaign") and habitat.get("rainTicks", 99999) < 2200:
        triggers.append("rain_near")
    if ready and habitat.get("gate"):
        triggers.append("region_gate")
    applied_x = (applied or {}).get("x") or 0
    if (ready and applied_x and abs(observation.get("vx") or 0) < .1
            and observation.get("solidRight" if applied_x > 0 else "solidLeft")):
        triggers.append("blocked")
    if observation.get("status") == "dead":
        triggers.append("death")
    try:
        reports, report_status = recalled_reports(observation, journeys_dir), "ready"
    except (sqlite3.Error, OSError):
        reports, report_status = [], "unavailable"
    return {
        "role": {"slot": slot, "objective": observation.get("companionGoal") or "陪玩家一起生存",
                 "rules": ["只依据自己的观测、记忆和听到的消息行动",
                           "viewSource 为 actor_room 时，观测取自角色自己的已载入房间。队友位置和听觉分别看 partnerOnScreen 与 audibleSlots。地形会挡路",
                           "根据当前情境和对方原话决定是否开口，自己组织措辞，可以安静地行动",
                           "本地避险会暂时打断等待或跟随，约定继续有效。危险时在可听范围用 warn_danger 自行措辞提醒队友，同一次遭遇只提醒一次",
                           "连续移动交给本地控制器；新的协作约定、未知岔路或受阻可触发行动决策",
                           "用后续游戏观测或动作回执确认结果，计划不算亲身经历",
                           "traversed 是亲自走过，carried 是被带过，arrival_inference 是从抵达管口推测的回程",
                           "只有 passageEvidence.partnerEntry 为 witnessed 时才有队友入管的目击记录",
                           "预设和路线记忆只能说明管口可能通向哪里。把队友原话作为转述，自己的通行用 lastOwnCrossing 说明"]},
        "preferences": {"experience": experience, "storyHints": story_hints,
                        "storyPolicy": STORY_HINTS[story_hints]},
        "knowledge": {"source": "开发预设（尚非亲历）", **EXPERIENCE[experience]},
        "observation": {"source": "当前观察", "value": current},
        "speech": {
            "maxUtf16Units": 160, "partnerCanHear": partner_can_hear,
            "audibleSlots": observation.get("audibleSlots"),
            "availableMode": ("direct_or_nearby" if partner_can_hear else "local_only") if can_speak else "unavailable",
            "guidance": (("用 wait_for_dialogue 取新消息。已决定的协作约定通过 accept_agreement 提交，"
                          "文字用 reply_message 关联原消息。" if parallel_dialogue else
                          "答复待处理消息用 respond_to，新话用 speak。") +
                         "speak 默认同房广播，也可以用 target_slot 指定一位队友。"
                         "heardSlots 列出实际听众，队友不在场时仍可在本地发言。"),
        },
        "passageEvidence": {
            "partnerEntry": {"status": "witnessed" if seen_entry else "unknown",
                             "entry": seen_entry},
            "lastOwnCrossing": _completed_crossing(observation),
        },
        "agreement": fixed_agreement or (None if agreement is None else {
            "source": "队友告知" if agreement.get("speaker") != slot else "自己说过",
            "messageId": agreement.get("id"), "room": agreement.get("room"),
            "text": agreement.get("text"), "intent": observation.get("intent"),
        }),
        "routeMemory": load_journey_connections(observation, slot, journeys_dir),
        "teammateReports": reports, "teammateReportStatus": report_status,
        "developmentRoutes": [route for route in DEVELOPMENT_ROUTES
                              if experience == "veteran" and not (slot == 1 and solo_goal_profile(observation))
                              and route["campaign"] == (observation.get("habitat") or {}).get("campaign")
                              and route["region"] == (observation.get("habitat") or {}).get("region")
                              and route["from"] == observation.get("room")],
        "recentSpeech": heard[-12:],
        "decisionTriggers": triggers,
        "dialogueTriggers": speech_triggers,
        "dialogueCursor": inbox_cursor(observation, heard),
        "cursor": decision_cursor(observation, goal_candidates, goal_execution, goal_revision, session=decision_session),
        **({"goalCandidates": goal_candidates} if goal_candidates is not None else {}),
        **({"goalExecution": goal_execution} if goal_execution else {}),
        "availableActions": actions,
    }
