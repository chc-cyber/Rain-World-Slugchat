"""Bound, inspect and validate current cooperative model choices and waypoint requests."""

import json
from math import isfinite
from collections import Counter
from itertools import islice, zip_longest
import re

from context.actor_payload import creature_emergences
from ledge_navigation import LocalTerrain
from navigation_repair import REPAIRABLE_PREFLIGHT
from tactical_preferences import TACTICAL_PREFERENCES

MAX_CHOICES = 32
MAX_OBJECTIVE = 480
INSPECTION_VIEWS = ("actor", "local", "failure")
INTENT_KINDS = ("food", "eat_held", "exit", "tunnel", "shelter", "spear_ledge", "gate", "known_route")
MAX_DIRECT_TARGETS = 24
_MISSING = object()
_CHOICE_LENGTHS = {
    "exit": (4, 6), "tunnel": (4, 4), "food": (5, 5), "eat_held": (3, 3), "shelter": (4, 4),
    "room_frontier": (5, 5), "known_route": (4, 4), "gate": (4, 4), "spear_ledge": (2, 2), "forage_room": (3, 3),
    "arrival_exit": (3, 3), "arrival_policy": (2, 2),
}


def _text(value, limit=80):
    if not isinstance(value, str):
        return None
    cleaned = "".join(char if char.isprintable() else " " for char in value[:2 * limit])
    return " ".join(cleaned.split())[:limit] or None


def _atom(value, text_limit=80):
    if value is None or type(value) is bool:
        return value
    if type(value) is int and abs(value) <= 2**53:
        return value
    if result := _text(value, text_limit):
        return result
    return _MISSING


def _fields(mapping, fields):
    if not isinstance(mapping, dict):
        return {}
    result = {}
    for key in fields:
        value = _atom(mapping.get(key))
        if value is not None and value is not _MISSING:
            result[key] = value
    return result


def _row(value, min_length, max_length):
    if not isinstance(value, list) or not min_length <= len(value) <= max_length:
        return None
    compact = [_atom(cell) for cell in value]
    return compact if all(cell is not _MISSING for cell in compact) else None


def actor_inventory(packet):
    """Keep only the observed two hands and native throw selection."""
    result = {}
    hands = packet.get("hands")
    if isinstance(hands, list) and len(hands) <= 2:
        rows = [_row(row, 4, 4) for row in hands]
        if all(row and type(row[0]) is int and row[0] in (0, 1) and isinstance(row[1], str)
               and type(row[2]) is bool and type(row[3]) is bool for row in rows):
            if len({row[0] for row in rows}) == len(rows):
                result["hands"] = sorted(rows)
    hand = packet.get("nextThrowHand")
    if type(hand) is int and hand in (0, 1):
        result["nextThrowHand"] = hand
    return result


def _actor_facts(packet):
    result = actor_inventory(packet)
    pose = _row(packet.get("actorPose"), 5, 5)
    if (pose and type(pose[0]) is int and type(pose[1]) is int and isinstance(pose[2], str)
            and isinstance(pose[3], str) and type(pose[4]) is bool):
        result["actorPose"] = pose
    return result


def choice_options(packet):
    """Return the choice numbers and rows actually sent to the model."""
    choices = packet.get("choices")
    if not isinstance(choices, dict):
        return {}
    groups = {}
    for kind, (minimum, maximum) in _CHOICE_LENGTHS.items():
        rows = choices.get(kind)
        if not isinstance(rows, list):
            continue
        valid = []
        for raw in islice(rows, MAX_CHOICES):
            if not (row := _row(raw, minimum, maximum)) or type(row[0]) is not int or row[0] < 1:
                continue
            if not isinstance(row[1], str) and not (kind == "food" and row[1] is None):
                continue
            if kind == "eat_held" and (type(row[2]) is not int or row[2] not in (0, 1)):
                continue
            if kind == "forage_room" and not isinstance(row[2], str):
                continue
            if kind == "gate" and row[3] != 1:
                continue
            if kind == "arrival_policy" and row[1] not in ("forage", "return", "explore"):
                continue
            valid.append(row)
        if valid:
            groups[kind] = valid

    counts = Counter(row[0] for rows in groups.values() for row in rows)
    # Take a row from each category before using the remaining budget. A long
    # food list should not consume the only available shelter or exit slot.
    options = {}
    for level in zip_longest(*groups.values()):
        for kind, row in zip(groups, level):
            if row is not None and counts[row[0]] == 1:
                options[row[0]] = (kind, row)
                if len(options) == MAX_CHOICES:
                    return options
    return options


def _path_failure(value):
    if not isinstance(value, dict):
        return {}
    result = _fields(value, ("target", "reason"))
    for key, minimum, maximum in (("leg", 1, 2), ("support", 3, 3), ("blockedTransfer", 2, 3),
                                  ("at", 2, 3), ("move", 3, 3), ("cross", 4, 4),
                                  ("tunnel", 4, 4), ("gate", 2, 2)):
        if row := _row(value.get(key), minimum, maximum):
            result[key] = row
    return result


def inspection_views(packet):
    options = packet.get("inspectionOptions")
    return [view for view in INSPECTION_VIEWS if view in options] if isinstance(options, list) else []


def navigation_targets(packet):
    targets = packet.get("navigationTargets")
    if not isinstance(targets, list):
        return []
    return list(dict.fromkeys(target for target in targets[:32] if isinstance(target, str)
                              and re.fullmatch(r"[0-9]{1,7},[0-9]{1,7}", target)))[:12]


def is_food_navigation_target(packet, target):
    return target in (packet.get("foodNavigationTargets") or ()) and any(
        row["kind"] == "food" and row["target"] == target for row in direct_targets(packet))


def support_point(value):
    if isinstance(value, dict) and value.keys() == {"kind", "x", "y"}:
        kind, x, y = (value[key] for key in ("kind", "x", "y"))
        if kind in ("floor", "beam") and all(type(axis) is int and 0 <= axis <= 2048 for axis in (x, y)):
            return kind, x, y
    return None


def waypoint_support(waypoint):
    if not isinstance(waypoint, dict):
        return None
    coordinates = waypoint.get("support")
    if isinstance(coordinates, (list, tuple)) and len(coordinates) == 3:
        return support_point(dict(zip(("kind", "x", "y"), coordinates)))
    return support_point(coordinates)


def observed_support(packet, point):
    local = _inspection(packet.get("inspection"))
    if local.get("view") != "local" or local.get("status") != "observed" or local.get("room") != packet.get("room"):
        return False
    center, tiles = local.get("gridCenter"), local.get("tiles")
    if (not center or not all(type(axis) is int for axis in center) or not tiles):
        return False
    terrain = LocalTerrain({"tileX": center[0], "tileY": center[1], "tiles": tiles,
                            "beamFloors": local.get("beamFloors")})
    kind, x, y = point
    return terrain.tile(x, y) == "|" if kind == "beam" else terrain.supported(x, y)


def approved_waypoint(packet, kind, mouth, point):
    inspected = packet.get("inspection") or {}
    waypoint = inspected.get("waypoint") or {}
    status = waypoint.get("status")
    return (inspected.get("view") == "navigation" and inspected.get("status") == "observed"
            and inspected.get("room") == packet.get("room") and inspected.get("target") == mouth
            and (inspected.get("facts") or {}).get("kind") == kind
            and (status in ("planned", "at_support") or point[0] == "floor" and status in REPAIRABLE_PREFLIGHT)
            and waypoint_support(waypoint) == point)


def direct_targets(packet):
    candidates = packet.get("directTargets")
    if not isinstance(candidates, list):
        return []
    groups = {}
    for candidate in islice(candidates, 96):
        if not isinstance(candidate, dict):
            continue
        kind, target = candidate.get("kind"), candidate.get("target")
        if kind not in INTENT_KINDS or not target or _text(target) != target:
            continue
        row = _fields(candidate, ("kind", "target", "source", "canAttempt", "reachable", "pickupCandidate",
                                  "itemType", "foodCreatureType", "hand", "blockedReason", "tileX", "tileY",
                                  "traversedDestination", "arrivalMouth", "firstExit", "roomsAway", "requirement",
                                  "routeEvidence", "throwStatus", "throwReason", "throwRock", "throwSource"))
        if evidence := _fields(candidate.get("reachability"), ("status", "reason", "source")):
            row["reachability"] = evidence
        groups.setdefault(kind, {}).setdefault(target, row)
    rows = (row for level in zip_longest(*(group.values() for group in groups.values())) for row in level if row)
    return list(islice(rows, MAX_DIRECT_TARGETS))


def movement_context(packet):
    def observed_items(rows):
        return [item for row in (rows or [])[:4]
                if (item := _fields(row, ("itemId", "itemType", "tileX", "tileY"))).get("itemId")]

    result = {}
    routes = []
    for route in (packet.get("conditionalRoutes") or [])[:2]:
        if route.get("status") != "requires_preparation":
            continue
        landing = route.get("landing")
        if not (isinstance(landing, list) and len(landing) == 2 and
                all(type(axis) in (int, float) and isfinite(axis) for axis in landing)):
            continue
        row = _fields(route, ("target", "technique", "status", "evidence", "direction"))
        requirements = []
        for requirement in (route.get("requirements") or [])[:4]:
            if value := _fields(requirement, ("kind",)):
                if types := _row(requirement.get("itemTypes"), 1, 4):
                    value["itemTypes"] = types
                requirements.append(value)
        routes.append({**row, "landing": landing, "requirements": requirements,
                       "observedItems": observed_items(route.get("observedItems"))})
    if routes:
        result["conditionalRoutes"] = routes
    mushroom = (packet.get("movementResources") or {}).get("mushroom") or {}
    if record := _fields(mushroom, ("nativeTicks", "foodPoints", "crossingEvidence")):
        adrenaline = mushroom.get("adrenaline")
        if type(adrenaline) in (int, float) and isfinite(adrenaline):
            record["adrenaline"] = adrenaline
        record["heldIds"] = _row(mushroom.get("heldIds"), 1, 4) or []
        record["observedItems"] = observed_items(mushroom.get("observedItems"))
        result["movementResources"] = {"mushroom": record}
    return result


def _applied_input(value):
    result = _fields(value, ("source", "reason", "action", "tick", "dangerGeneration", "x", "y", "jump", "pickup", "toss"))
    if not result.get("source") or type(result.get("tick")) is not int:
        return {}
    if "action" in value and value["action"] is None:
        result["action"] = None
    return result


def _route_segments(route, result):
    if isinstance(segments := route.get("segments"), list):
        result["segments"] = [[kind, source, target] for edge in segments[:12]
                              if isinstance(edge, list) and len(edge) == 3 and (kind := _text(edge[0]))
                              and (source := _row(edge[1], 3, 3)) and (target := _row(edge[2], 3, 3))]
        if len(segments) != len(result["segments"]):
            result["omittedSegments"] = len(segments) - len(result["segments"])


def _inspection(value):
    if not isinstance(value, dict) or value.get("view") not in (*INSPECTION_VIEWS, "navigation"):
        return {}
    result = _fields(value, ("view", "status", "reason", "room", "source", "tick", "foodMax", "rainSec",
                             "foodPickupCandidate", "itemPickupCandidateKnown", "itemPickupCandidate"))
    result.update(_actor_facts(value))
    if food := _row(value.get("food"), 2, 2):
        result["food"] = food
    if danger := _fields(value.get("danger"), ("creature", "level", "visible", "reason", "blocksRoute")):
        result["danger"] = danger
    if value.get("status") == "observed" and (emergences := creature_emergences({**value, "status": "ready"}, limit=8)):
        result["creatureEmergences"] = emergences
    if reply := _applied_input(value.get("appliedInput")):
        result["appliedInput"] = reply
    if origin := _row(value.get("origin"), 2, 2):
        result["gridCenter"] = origin
    if isinstance(tiles := value.get("tiles"), list) and len(tiles) <= 32 and all(
            isinstance(row, str) and re.fullmatch(r"[.#|OXU=?~\-]{1,40}", row) for row in tiles):
        result["tiles"] = tiles
        if isinstance(beam_floors := value.get("beamFloors"), list):
            result["beamFloors"] = [row for entry in beam_floors[:24] if (row := _row(entry, 2, 2))
                                    and all(type(axis) is int for axis in row)]
    if isinstance(value.get("landmarks"), list):
        result["landmarks"] = [row for item in value["landmarks"][:24] if (row := _fields(item, (
            "kind", "tileX", "tileY", "itemId", "itemType", "foodCreatureType", "reachable", "inwardX", "inwardY")))]
    failure = value.get("failure")
    if isinstance(failure, dict):
        report = _fields(failure, ("category", "phase", "reason", "terminalReason", "tick", "remaining", "supportPlan"))
        raw_evidence = failure.get("evidence")
        evidence = _fields(raw_evidence, ("launchAction", "launchTick", "ledgeContact", "floorContact", "animation",
                                          "appliedAction", "ledgeContactTick", "floorContactTick", "settledTick"))
        if isinstance(raw_evidence, dict):
            for key in ("head", "rear"):
                point = raw_evidence.get(key)
                if isinstance(point, (list, tuple)) and len(point) == 2 and all(type(cell) in (int, float)
                        and abs(cell) <= 2**26 for cell in point):
                    evidence[key] = [round(cell, 1) for cell in point]
        if evidence:
            report["evidence"] = evidence
        for key in ("fromSupport", "toSupport", "head", "rear"):
            if row := _row(failure.get(key), 2, 3):
                report[key] = row
        if report:
            result["failure"] = report
    if legacy := _path_failure(value.get("pathFailure")):
        result["pathFailure"] = legacy
    if value["view"] == "navigation":
        result.update(_fields(value, ("target",)))
        if reach := _fields(value.get("reachability"), ("status", "reason", "source")):
            result["reachability"] = reach
        for key, allow in (("facts", ("kind", "tileX", "tileY", "inwardX", "inwardY")),
                           ("search", ("reason", "required", "searchedSupports", "approachSupportCount",
                                       "nativeReason", "budgetExhausted")),
                           ("nativeHint", ("complete", "entering", "arrival", "reason"))):
            if row := _fields(value.get(key), allow):
                result[key] = row
        route = value.get("route")
        if info := _fields(route, ("status", "evidence")):
            _route_segments(route, info)
            result["route"] = info
        checked = value.get("waypoint")
        if (point := waypoint_support(checked)) and (waypoint := _fields(checked, ("status",))):
            waypoint["support"] = dict(zip(("kind", "x", "y"), point))
            waypoint["evidence"] = "geometry_prediction"
            _route_segments(checked, waypoint)
            result["waypoint"] = waypoint
    return result


def _response_value(text, expected_key, *, limit):
    if not isinstance(text, str) or len(text) > limit:
        raise ValueError("invalid model response")
    try:
        pairs = json.loads(text, object_pairs_hook=list)
    except (ValueError, RecursionError):
        raise ValueError("invalid response JSON") from None
    # Preserve object pairs so repeated keys cannot silently overwrite a choice.
    if (not text.lstrip().startswith("{") or not isinstance(pairs, list) or len(pairs) != 1
            or pairs[0][0] != expected_key):
        raise ValueError("unexpected response fields")
    return pairs[0][1]


def parse_choice(text, packet):
    choice = _response_value(text, "choice", limit=256)
    if choice is None:
        return None
    if type(choice) is not int or choice not in choice_options(packet):
        raise ValueError("choice was not in the current packet")
    return choice


def _decision_object(text):
    def unique_object(pairs):
        result = dict(pairs)
        if len(result) != len(pairs):
            raise ValueError("duplicate response field")
        return result

    if not isinstance(text, str) or len(text) > 512:
        raise ValueError("invalid model response")
    try:
        payload = json.loads(text, object_pairs_hook=unique_object)
    except (ValueError, RecursionError):
        raise ValueError("invalid response JSON") from None
    return payload


def requested_tactical_preference(value, packet):
    if value is None:
        return None
    plan = packet.get("tacticalPlan") or {}
    if (value not in TACTICAL_PREFERENCES or not isinstance(plan, dict) or plan.get("preference") not in TACTICAL_PREFERENCES
            or any(type(plan.get(key)) is not int for key in ("epoch", "dangerGeneration"))):
        raise ValueError("tactical preference is unavailable")
    return value


def parse_decision(text, packet):
    return _movement_decision(_decision_object(text), packet)


def _movement_decision(payload, packet):
    allowed = {"choice", "inspect", "intent"}
    if not isinstance(payload, dict) or (len(payload) != 1 and payload.keys() != allowed) or not payload.keys() <= allowed:
        raise ValueError("unexpected response fields")
    active = [(key, value) for key, value in payload.items() if value is not None]
    if not active and "choice" in payload:
        return "choice", None
    if len(active) != 1:
        raise ValueError("expected one decision")
    kind, value = active[0]
    if kind == "choice" and type(value) is int and value in choice_options(packet):
        return kind, value
    if kind == "inspect" and value in inspection_views(packet):
        return kind, value
    if kind in ("inspect", "intent") and isinstance(value, dict):
        selector = "view" if kind == "inspect" else "kind"
        required = {selector, "target"}
        if required <= value.keys() <= required | {"via_support"}:
            name, target = value[selector], value["target"]
            point = support_point(value.get("via_support"))
            if value.get("via_support") is not None and point is None:
                raise ValueError("invalid support point")
            if kind == "inspect" and name == "navigation" and (target in navigation_targets(packet)
                                                                 or is_food_navigation_target(packet, target)):
                if point is None or observed_support(packet, point):
                    return kind, (name, target, point) if point else (name, target)
            if kind == "intent" and any((name, target) == (row["kind"], row["target"]) for row in direct_targets(packet)):
                if point is None or name in ("exit", "tunnel") and approved_waypoint(packet, name, target, point):
                    return kind, (name, target, point) if point else (name, target)
    raise ValueError("decision was not in the current packet")
