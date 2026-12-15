"""Select historical evidence for the actor's current decision and offered routes."""

from collections import defaultdict
from hashlib import sha256
from itertools import chain, islice
import json
import re


MAX_RECALLED = 3
MAX_ROUTE_RECALLED = 5
MAX_FOOD_ROWS = 24
MAX_HISTORY_ROOMS = 8
MAX_ROUTE_LEGS = 16
MAX_CANDIDATES = 48
RECENT_TICKS = 400
ROOM_NAME = re.compile(r"[A-Za-z0-9_-]{1,48}")
MOUTH = re.compile(r"-?[0-9]{1,4},-?[0-9]{1,4}")


def _room(value):
    return isinstance(value, str) and ROOM_NAME.fullmatch(value) is not None


def _mouth(value):
    return isinstance(value, str) and MOUTH.fullmatch(value) is not None


def _scope(state):
    habitat = state.get("habitat") or {}
    room, food, cycle = state.get("room"), state.get("food"), habitat.get("cycle")
    identity = tuple(habitat.get(key) for key in ("campaign", "saveSlot", "seed")) + (state.get("slot"),)
    if (state.get("status") == "ready" and _room(room) and state.get("viewRoom") == room
            and None not in identity and type(cycle) is int and cycle >= 0 and type(food) is int
            and type(state.get("tick")) is int):
        return identity, room, cycle


def _food_gain(receipt):
    if not isinstance(receipt, dict):
        return None
    before, after = receipt.get("foodBefore"), receipt.get("foodAfter")
    if (type(before) is int and type(after) is int and 0 <= before < after
            and type(receipt.get("action")) is int and receipt["action"] > 0
            and type(receipt.get("tick")) is int and receipt["tick"] >= 0
            and isinstance(receipt.get("itemId"), str) and receipt["itemId"]):
        return after - before
    return None


def _food_facts(rows, identity, room, relevant, cycle):
    by_room = defaultdict(dict)
    for row in islice(rows, MAX_FOOD_ROWS):
        if not isinstance(row, dict):
            continue
        place, when = row.get("room"), row.get("cycle")
        receipt = row.get("receipt") or {}
        scope, kind = row.get("identity"), row.get("kind")
        if (isinstance(scope, (list, tuple)) and tuple(scope) == identity
                and (kind == "food" or kind == "native_food" and row.get("source") == "native_food_consumption")
                and row.get("outcome") == "succeeded" and _room(place) and place in relevant
                and type(when) is int and 0 <= when <= cycle and _food_gain(receipt)
                and receipt["itemId"] == row.get("target")):
            key = when, receipt["tick"], receipt["itemId"]
            by_room[place][key] = when
    facts = [{"kind": "food", "room": place, "source": "native_consumption",
              "lastCycle": max(samples.values()), "samples": len(samples)}
             for place, samples in by_room.items()]
    return sorted(facts, key=lambda fact: (fact["room"] != room, -fact["lastCycle"], fact["room"]))


def _recent_food(state, execution, identity):
    if (not execution or execution.get("status") != "succeeded"
            or execution.get("reason") != "native_food_consumed"
            or tuple(execution.get("actor") or ()) != identity
            or state.get("storySession") is None or execution.get("storySession") != state["storySession"]
            or execution.get("room") != state["room"]):
        return None
    receipt = (execution.get("evidence") or {}).get("lastFoodEaten") or {}
    gain = _food_gain(receipt)
    start = execution.get("acceptedTick")
    if (gain and type(start) is int and start < receipt["tick"]
            and 0 <= state["tick"] - receipt["tick"] <= RECENT_TICKS
            and receipt["foodAfter"] <= state["food"]):
        return receipt
    return None


def _witnessed_destination(rooms, room, mouth):
    if _mouth(mouth):
        edge = rooms.get(room, {}).get("exits", {}).get(mouth, {})
        destination = edge.get("to")
        if edge.get("source") == "traversed" and _room(destination):
            return destination


def _walk_candidate(rooms, start, legs, target):
    if not isinstance(legs, (list, tuple)) or not 0 < len(legs) <= MAX_ROUTE_LEGS:
        return ()
    path = []
    room = start
    for leg in legs:
        if not isinstance(leg, dict) or leg.get("from") != room:
            return ()
        destination = _witnessed_destination(rooms, room, leg.get("exit"))
        if destination is None or destination != leg.get("to"):
            return ()
        path.append(destination)
        room = destination
    return tuple(path) if room == target else ()


def _walk_budget(rooms, start, budget):
    """Use the verified budget corridor only if every crossed edge is witnessed."""
    route = getattr(budget, "route", None)
    outbound = getattr(budget, "outbound", None) or ()
    if (not isinstance(route, (list, tuple)) or not isinstance(outbound, (list, tuple))
            or len(route) + len(outbound) > MAX_ROUTE_LEGS):
        return ()
    path, room = [], start
    for mouth in (*outbound, *route):
        room = _witnessed_destination(rooms, room, mouth)
        if room is None:
            return ()
        path.append(room)
    return tuple(path) if room == budget.shelter else ()


def _current_execution(state, execution, identity):
    if (isinstance(execution, dict) and tuple(execution.get("actor") or ()) == identity
            and execution.get("storySession") == state.get("storySession")):
        return execution
    return {}


def _current_budget(budget, rain):
    return (budget is not None and budget.route is not None and _room(budget.shelter)
            and budget.remaining == rain)


def _focus(state, execution, return_budget, decision_reason):
    habitat = state["habitat"]
    needed = habitat.get("foodNeeded")
    rain = habitat.get("rainTicks")
    if _current_budget(return_budget, rain) and return_budget.remaining <= return_budget.required:
        return "return"
    kind = execution.get("kind")
    if kind in {"shelter", "return", "close_shelter"} and execution.get("status") != "succeeded":
        return "return"
    reason = decision_reason or execution.get("reason") or ""
    reason = reason.lower() if isinstance(reason, str) else ""
    if (kind in {"known_route", "exit", "tunnel", "solo_intent"} or "junction" in reason
            or execution.get("pathFailure")):
        return "route"
    if type(needed) is int and state["food"] < needed:
        return "food"
    return "route"


def _recall_context(state, candidates, memory, execution, return_budget, food_budget, decision_reason):
    identity, room, cycle = _scope(state)
    execution = _current_execution(state, execution, identity)
    focus = _focus(state, execution, return_budget, decision_reason)
    rooms = memory.rooms if memory is not None and tuple(memory.data.get("identity") or ()) == identity else {}
    sources, shelter_facts, exit_facts = [], {}, {}
    for candidate in islice(candidates or (), MAX_CANDIDATES):
        if not isinstance(candidate, dict):
            continue
        kind, target = candidate.get("kind"), candidate.get("target")
        if not isinstance(kind, str):
            continue
        if kind == "exit" and candidate.get("canAttempt", candidate.get("reachable") is not False):
            destination = _witnessed_destination(rooms, room, target)
            if destination and candidate.get("traversedDestination") in (None, destination):
                sources.append(((kind, target), (destination,)))
                if not candidate.get("traversedDestination"):
                    exit_facts[target] = {"kind": "exit", "room": room, "mouth": target, "to": destination,
                                          "source": "native_traversal"}
        elif kind in {"known_route", "shelter"} and _room(target):
            path = _walk_candidate(rooms, room, candidate.get("legs"), target)
            if path:
                sources.append(((kind, target), path))
            place = rooms.get(target, {})
            seen_cycle = place.get("lastSeenCycle")
            if (kind == "shelter" and place.get("shelter") is True and type(seen_cycle) is int
                    and 0 <= seen_cycle <= cycle and (path or not candidate.get("legs"))):
                shelter_facts[target] = {"kind": "shelter", "room": target, "source": "native_visit",
                                         "lastCycle": seen_cycle}
                if not path:
                    sources.append(((kind, target), (target,)))

    rain = state["habitat"].get("rainTicks")
    for budget in (return_budget, food_budget):
        if _current_budget(budget, rain) and (path := _walk_budget(rooms, room, budget)):
            sources.append((None, path))

    priorities, links = {room: (-1,)}, defaultdict(list)
    failure = execution.get("pathFailure")
    failed_leg = failure.get("leg") if isinstance(failure, dict) else ()
    failure_room = failed_leg[0] if isinstance(failed_leg, (list, tuple)) and failed_leg else None
    for link, path in sources:
        kind = link[0] if link else "shelter"
        preference = 0 if (kind == "shelter") == (focus == "return") else 1
        for depth, place in enumerate(path):
            rank = (preference, place != failure_room, depth)
            if place not in priorities or rank < priorities[place]:
                priorities[place] = rank
            if link and link not in links[place]:
                links[place].append(link)
    relevant = tuple(sorted(priorities, key=priorities.get)[:MAX_HISTORY_ROOMS])
    return relevant, links, shelter_facts, exit_facts, focus


def decision_recall_rooms(state, candidates=(), *, memory=None, execution=None,
                          return_budget=None, food_budget=None, decision_reason=None):
    """Rooms whose actor-scoped food outcomes may inform this decision."""
    if not (scope := _scope(state)):
        return ()
    relevant, _, _, _, focus = _recall_context(
        state, candidates, memory, execution, return_budget, food_budget, decision_reason)
    if focus == "return":
        identity, room, _ = scope
        return (room,) if _recent_food(state, execution, identity) else ()
    return relevant


def _fact_id(fact, identity, cycle):
    evidence = json.dumps([identity, cycle, fact], sort_keys=True, separators=(",", ":"))
    return sha256(evidence.encode("ascii")).hexdigest()[:16]


def _food_witnessed_now(state):
    return bool(state.get("itemPickupCandidateKnown") and state.get("foodPickupCandidate")
                or any(isinstance(mark, dict) and mark.get("kind") == "food"
                       for mark in state["habitat"].get("visible") or ()))


def _critical(fact, refs, focus, state, fallback):
    kind, place = fact["kind"], fact["room"]
    if fact.get("lastGain"):
        return True
    if focus == "return":
        return kind == "shelter" and place == fallback
    if kind == "food_checked":
        return bool(refs) or place == state["room"]
    needed = state["habitat"].get("foodNeeded")
    if kind == "food" and type(needed) is int and state["food"] < needed:
        return any(route_kind != "shelter" for route_kind, _ in refs)
    return kind == "exit" and focus == "route"


def decision_feedback(state, candidates=(), *, execution=None, memory=None, food_history=(),
                      return_budget=None, food_budget=None, acknowledged=(), identify=False,
                      checked_rooms=(), decision_reason=None):
    """Summarize a ready actor's current budget and bounded, route-specific history.

    Acknowledgements are caller-scoped historical fact IDs. They remove background
    facts when the client explicitly retains prior context. Evidence needed in this
    decision and current state remain present for both stateless and stateful clients.
    """
    if not (scope := _scope(state)):
        return {}
    identity, room, cycle = scope
    habitat, food = state["habitat"], state["food"]

    result = {}
    needed = habitat.get("foodNeeded")
    if type(needed) is int:
        plan = {"deficit": max(0, needed - food), "reserve": max(0, food - needed)}
        rain = habitat.get("rainTicks")
        if _current_budget(return_budget, rain):
            plan.update(shelter=return_budget.shelter,
                        spareSec=(return_budget.remaining - return_budget.required) // 40)
        if plan["deficit"] and _current_budget(food_budget, rain):
            plan["afterMealsSec"] = (food_budget.remaining - food_budget.required) // 40
        result["foodPlan"] = plan

    relevant, links, shelters, exits, focus = _recall_context(
        state, candidates, memory, execution, return_budget, food_budget, decision_reason)
    recent = _recent_food(state, execution, identity)
    if recent:
        sample = {"identity": identity, "kind": "food", "room": room, "cycle": cycle,
                  "outcome": "succeeded", "target": recent["itemId"], "receipt": recent}
        food_history = chain((sample,), food_history)
    foods = _food_facts(food_history, identity, room, relevant, cycle)
    if recent:
        foods[0]["lastGain"] = _food_gain(recent)
    checked = set()
    if type(needed) is int and food < needed and focus != "return":
        checked = {place for place in islice(checked_rooms or (), MAX_HISTORY_ROOMS * 2) if place in relevant}
        if recent or _food_witnessed_now(state):
            checked.discard(room)
    empty = [{"kind": "food_checked", "room": place, "source": "completed_search", "lastCycle": cycle}
             for place in relevant if place in checked]
    foods = [fact for fact in foods if fact["room"] not in checked]
    if focus == "return":
        foods = [fact for fact in foods if fact.get("lastGain")]

    ranks = {"food": ("food_checked", "food", "shelter", "exit"),
             "route": ("exit", "food_checked", "food", "shelter"),
             "return": ("shelter", "exit", "food")}[focus]
    fallback = result.get("foodPlan", {}).get("shelter")
    facts = sorted([*foods, *empty, *shelters.values(), *exits.values()],
                   key=lambda fact: (not fact.get("lastGain"), ranks.index(fact["kind"]),
                                     focus == "return" and fact["room"] != fallback,
                                     relevant.index(fact["room"]) if fact["room"] in relevant else len(relevant)))

    seen = {identifier for identifier in islice(acknowledged or (), MAX_CANDIDATES) if isinstance(identifier, str)}
    recalled, critical_options = [], set()
    critical_count = 0
    for fact in facts:
        refs = [("exit", fact["mouth"])] if fact["kind"] == "exit" else links[fact["room"]]
        identifier = _fact_id(fact, identity, cycle)
        critical = _critical(fact, refs, focus, state, fallback)
        if identifier in seen and not critical:
            continue
        if critical and refs:
            critical_options.update(refs)
            critical_count += 1
        if identify:
            fact["id"] = identifier
            if refs:
                related = sorted(refs, key=lambda link: (link[0] == "shelter") != (focus == "return"))
                fact["routes"] = [list(link) for link in related[:2]]
        recalled.append(fact)
    if recalled:
        limit = MAX_RECALLED
        if len(critical_options) > 1:
            limit = min(max(limit, critical_count), MAX_ROUTE_RECALLED)
        result["recalled"] = recalled[:limit]
    return result
