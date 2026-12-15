"""Project native primitive plans and native execution diagnostics without Python reachability guesses."""
from dataclasses import dataclass, field
from journey_memory import portal_key
from support_graph import SupportPlan, Support, CameraTerrain, current_support, native_plan, observed_marks
from ledge_navigation import TILE, FLOOR_HEIGHT, LEDGE_ANIMATIONS
from math import isfinite
from threat_state import route_danger

SCOPE = ("room", "slot", "epoch", "storySession", "dangerGeneration", "actionRevision")


@dataclass(frozen=True)
class Reachability:
    status: str
    reason: str
    source: str
    plan: SupportPlan | None = None
    search: dict = field(default_factory=dict)

    @property
    def can_approach(self):
        return self.status in ("complete", "frontier") or self.status == "waiting" and self.reason == "waiting_for_shelter_door"

    def packet(self):
        return {"status": self.status, "reason": self.reason, "source": self.source}

    def search_packet(self):
        return {**self.search, "reason": self.reason}


def navigation_search_reason(search, native_reason=None):
    return search.get("reason") or native_reason or "native_plan_unavailable"


def _reachability(state, mark):
    detail = {}
    plan = native_plan(state, mark, diagnostic=detail)
    return Reachability(plan.status if plan else "unresolved", detail.get("reason", "native_plan_unavailable"),
                        "native_primitive_plan", plan, detail)


def portal_reachability(state, mark, failed=(), *, search=None):
    if not mark or not any(row.get("kind") == mark.get("kind") and portal_key(row) == portal_key(mark)
                           for row in observed_marks(state)):
        return Reachability("unresolved", "target_not_observed", "observation")
    result = _reachability(state, mark)
    if (result.reason == "waiting_for_shelter_door" and mark.get("kind") == "exit"
            and (mark.get("primitivePlan") or {}).get("status") == "waiting"):
        return Reachability("waiting", result.reason, result.source, search=result.search)
    return result


def food_reachability(state, mark, failed=(), *, search=None, forage_search=None):
    if (mark and state.get("itemPickupCandidateKnown") and state.get("foodPickupCandidate") == mark.get("itemId")):
        from forager import Forager
        if not Forager.can_press_food_pickup(state):
            return Reachability("unresolved", "hands_full", "native_inventory")
        return Reachability("complete", "native_pickup_candidate", "native_pickup")
    return _reachability(state, mark)


def portal_hint_status(mark):
    plan = mark.get("primitivePlan") or {}
    return "complete" if plan.get("status") == "complete" else None


def usable_exit_route(state, mark):
    return portal_reachability(state, mark).can_approach


def route_segments(plan):
    return [[edge.kind, [edge.source.kind, edge.source.x, edge.source.y],
             [edge.target.kind, edge.target.x, edge.target.y]] for edge in plan.transfers]


def _details(state, mark, target, kind, evidence):
    result = {"status": "observed", "target": target, "targetKind": kind,
              **{key: state[key] for key in (*SCOPE, "tick") if key in state},
              "facts": {key: mark[key] for key in ("kind", "tileX", "tileY", "inwardX", "inwardY", "itemType") if key in mark},
              "search": evidence.search_packet(), "reachability": evidence.packet()}
    if evidence.plan:
        result["route"] = {"status": evidence.plan.status, "evidence": "native_primitive_plan",
                           "segments": route_segments(evidence.plan), "physics": evidence.plan.physics}
    return result


def portal_details(state, target, via_support=None):
    mark = next((row for row in observed_marks(state) if row.get("kind") in ("exit", "tunnel") and portal_key(row) == target), None)
    if not mark:
        return {"status": "unavailable", "reason": "target_not_observed"}
    return _details(state, mark, target, "portal", portal_reachability(state, mark))


def food_details(state, target, *, failed=(), refine=None):
    mark = next((row for row in observed_marks(state) if row.get("kind") == "food" and row.get("itemId") == target), None)
    if not mark:
        return {"status": "unavailable", "reason": "target_not_observed"}
    evidence = food_reachability(state, mark)
    if refine:
        evidence = refine(state, mark, evidence)
    return _details(state, mark, target, "food", evidence)






def execution_diagnostic(state, reason, receipt=None, status=None):
    state = state or {}
    receipt = receipt or {}
    native_failure = (receipt.get("reason") == reason
                      and receipt.get("status") in ("blocked", "failed", "cancelled", "interrupted"))
    tick = state.get("tick")
    if native_failure and type(tick) is int and type(receipt.get("completedTick")) is int and 0 < receipt["completedTick"] <= tick:
        tick = receipt["completedTick"]
    category = "route_unresolved"
    if native_failure:
        category = "execution_failed"
    elif status == "interrupted":
        category = "goal_interrupted"
    elif reason == "time_limit":
        category = "execution_budget_exhausted"
    return {"category": category, "reason": reason,
            "phase": receipt.get("phase"), "tick": tick, "remaining": "unverified", "evidence": receipt}

def _finite(value):
    return type(value) in (int, float) and isfinite(value)


def _point_tile(point):
    if isinstance(point, (list, tuple)) and len(point) == 2 and all(_finite(axis) for axis in point):
        return tuple(int(axis // TILE) for axis in point)
    return None


def _observed_support(terrain, support):
    x, y = support.x, support.y
    if support.kind != "floor":
        return {"kind": support.kind, "tileX": x, "tileY": y, "x": support.point[0], "y": support.point[1],
                "evidence": "observed_terrain"}
    span = [x, x]
    for index, direction in enumerate((-1, 1)):
        for distance in range(1, 4):
            column = x + direction * distance
            if not terrain.supported(column, y):
                break
            span[index] = column
    clearance = sum(terrain.clear(x, y, y + offset) for offset in range(4))
    # The confirmation position is between the two chunks of a standing cat.
    return {"kind": "floor", "tileX": x, "tileY": y, "x": support.point[0],
            "y": y * TILE + FLOOR_HEIGHT + 8, "tolerance": 16, "span": span,
            "clearance": clearance, "evidence": "observed_terrain"}


def breakpoint_departure(state, terrain):
    if support := current_support(state, terrain):
        return support
    if (not state.get("grounded") or state.get("bodyMode") not in ("Stand", "Crawl")
            or state.get("animation") in LEDGE_ANIMATIONS or not all(_finite(state.get(key)) for key in _BODY_FIELDS[:6])
            or abs(state["vx"]) > 2 or abs(state["vy"]) > 2.5):
        return None
    x, y = int(state["footX"] // TILE), int(state["footY"] // TILE)
    if terrain.tile(x, y) not in "#?" and any(terrain.tile(col, row) in "#=/\\"
            for col in range(x - 1, x + 2) for row in range(y - 2, y)):
        return Support("ground_contact", x, y)
    return None


def _observed_gap(terrain, source, target):
    left, right = sorted((source.x, target.x))
    bottom = min(source.y, target.y) - 1
    top = max(source.y, target.y) + 2
    return all(terrain.tile(x, y) != "?" for x in range(left, right + 1) for y in range(bottom, top + 1))


def inspect_breakpoint(state, target, details, *, failure=None, waypoint=None):
    """Describe a dry, observed movement gap without claiming a physical route."""
    def unavailable(reason):
        return {"status": "unavailable", "reason": reason, "target": target}

    if (not isinstance(state, dict) or state.get("status") != "ready" or not state.get("room")
            or state.get("room") != state.get("viewRoom")):
        return unavailable("mapping_not_ready")
    if (state.get("carried") or state.get("breathControl") or state.get("breathSurfacing") or state.get("jumpStun")
            or route_danger(state, caution="any", room_wide=True)
            or (state.get("submersion") or 0) > .1):
        return unavailable("unsafe_to_experiment")
    if (not isinstance(details, dict) or details.get("status") != "observed" or details.get("target") != target
            or details.get("room") != state["room"]):
        return unavailable("target_not_observed")
    if (any(key in details and details[key] != state.get(key) for key in _BREAKPOINT_SCOPE)
            or type(state.get("tick")) is not int or type(details.get("tick")) is not int
            or abs(state["tick"] - details["tick"]) > 48):
        return unavailable("navigation_snapshot_changed")
    if failure is not None:
        if not isinstance(failure, dict) or (any(key in failure and failure[key] != state.get(key) for key in _BREAKPOINT_SCOPE)
                                             or failure.get("target", target) != target):
            return unavailable("failure_scope_changed")
        failure = failure.get("diagnostic") or failure
        if not isinstance(failure, dict) or failure.get("category", failure.get("reason")) not in _BREAKPOINT_REASONS:
            return unavailable("not_a_navigation_breakpoint")
    elif (details.get("route") or {}).get("status") == "complete":
        return unavailable("no_route_failure")

    habitat = state.get("habitat") or {}
    mark = next((mark for mark in habitat.get("visible") or () if (
        mark.get("kind") == "food" and details.get("targetKind") == "food" and mark.get("itemId") == target
        or mark.get("kind") in ("exit", "tunnel") and details.get("targetKind") != "food" and portal_key(mark) == target)), None)
    if mark is None or habitat.get("doorClosing"):
        return unavailable("target_not_observed")
    if not habitat.get("tiles") or any(type(habitat.get(key)) is not int for key in ("tileX", "tileY")):
        return unavailable("mapping_not_ready")
    if not all(_finite(state.get(key)) for key in _BODY_FIELDS[:6]):
        return unavailable("native_pose_unavailable")
    terrain = CameraTerrain(state)
    source = breakpoint_departure(state, terrain)
    if source is None or state.get("animation") in LEDGE_ANIMATIONS:
        return unavailable("no_stable_departure_support")
    aim = mark["tileX"] - (mark.get("inwardX") or 0), mark["tileY"] - (mark.get("inwardY") or 0)
    departure = source.x, source.y
    failed_landing = _point_tile((failure or {}).get("toSupport"))
    if waypoint is not None:
        if (len(waypoint) != 3 or waypoint[0] != "floor" or
                any(type(axis) is not int for axis in waypoint[1:])):
            return unavailable("invalid_navigation_landing")
        failed_landing = tuple(waypoint[1:])
    if failed_landing and (abs(failed_landing[0] - source.x) > 7 or not -3 <= failed_landing[1] - source.y <= 4):
        if waypoint is not None:
            return unavailable("landing_outside_local_repair")
        failed_landing = None
    focus = failed_landing or aim
    candidates = []
    for y in range(max(0, source.y - 3), source.y + 5):
        for x in range(max(0, source.x - 7), source.x + 8):
            if waypoint is not None and (x, y) != failed_landing:
                continue
            if (x, y) == departure or not terrain.supported(x, y):
                continue
            if source.kind == "floor" and y == source.y and all(terrain.supported(column, y)
                                                                for column in range(min(x, source.x), max(x, source.x) + 1)):
                continue
            landing = Support("floor", x, y)
            if not _observed_gap(terrain, source, landing):
                continue
            spot = _observed_support(terrain, landing)
            low, high = spot["span"]
            horizontal = abs(x - focus[0]) if failed_landing else max(low - focus[0], focus[0] - high, 0)
            distance = horizontal + abs(y - focus[1])
            if not failed_landing and distance >= abs(source.x - focus[0]) + abs(source.y - focus[1]):
                continue
            candidates.append((distance, abs(x - source.x) + abs(y - source.y), spot))
    candidates.sort(key=lambda item: item[:2])
    landings = []
    for _, _, spot in candidates:
        low, high = spot["span"]
        if any(other["tileY"] == spot["tileY"] and low <= other["span"][1] and high >= other["span"][0] for other in landings):
            continue
        landings.append(spot)
        if len(landings) == 4:
            break
    if not landings:
        return unavailable("no_observed_landing_support")

    min_x, max_x = max(0, source.x - 8), source.x + 8
    low_y, max_y = max(0, source.y - 4), source.y + 6
    cells = [(x, y) for y in range(max_y, low_y - 1, -1) for x in range(min_x, max_x + 1)
             if terrain.tile(x, y) != "?"]
    features = {
        "horizontalBeams": [(x, y) for x, y in cells if terrain.horizontal_beam(x, y)],
        "verticalBeams": [(x, y) for x, y in cells if terrain.vertical_beam(x, y)],
        "slopes": [(x, y, terrain.slopes[x, y]) for x, y in cells if (x, y) in terrain.slopes],
        "waterSurface": [(x, y) for x, y in cells if terrain.water_surface(x, y)],
    }
    departure_detail = ({"kind": source.kind, "tileX": source.x, "tileY": source.y,
                         "x": state["footX"], "y": state["footY"], "evidence": "native_ground_contact"}
                        if source.kind == "ground_contact" else _observed_support(terrain, source))
    result = {"status": "observed", "target": target, **{key: state[key] for key in (*_BREAKPOINT_SCOPE, "tick") if key in state},
              "pose": {key: state[key] for key in _BODY_FIELDS if key in state},
              "facts": {key: mark[key] for key in ("kind", "tileX", "tileY", "inwardX", "inwardY") if key in mark},
              "fromSupport": departure_detail,
              "landingSupports": landings,
              "terrain": {"minX": min_x, "maxY": max_y,
                          "rows": ["".join(terrain.tile(x, y) for x in range(min_x, max_x + 1))
                                   for y in range(max_y, low_y - 1, -1)],
                          **{key: values for key, values in features.items() if values}}}
    detail = failure or details.get("search") or {}
    result["breakpoint"] = {key: detail[key] for key in ("category", "phase", "reason", "fromSupport", "toSupport") if key in detail}
    result.update({key: details[key] for key in ("conditionalRoutes", "movementResources", "foodApproachSupports", "nativeHint")
                   if key in details})
    return result

_BREAKPOINT_SCOPE = ("room", "slot", "epoch", "storySession", "dangerGeneration")
_BODY_FIELDS = ("x", "y", "footX", "footY", "vx", "vy", "bodyMode", "animation", "grounded", "groundedBoth", "standing", "facing", "jumpStun", "jumpCharge", "submersion")
_BREAKPOINT_REASONS = ("route_unresolved", "execution_failed", "precondition_failed", "execution_budget_exhausted", "no_path_in_current_graph", "search_budget_exhausted", "target_unavailable", "no_progress", "time_limit")
