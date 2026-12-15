"""Describe native primitive plans for diagnostics; navigate owns motion authorization."""
from math import isfinite, hypot

PORTAL_PLANS = frozenset(("primitive_navigation",))
DESCENDING_PORTAL_PLANS = frozenset()


def tile_center(cell):
    if isinstance(cell, (list, tuple)) and len(cell) == 2 and all(type(n) in (int, float) and isfinite(n) for n in cell):
        return cell[0] * 20 + 10, cell[1] * 20 + 10
    return None


def world_point(point):
    return tuple(point) if isinstance(point, (list, tuple)) and len(point) == 2 else None


def goal_mark(state, target):
    return next((mark for mark in (state.get("habitat") or {}).get("visible", ()) if mark.get("itemId") == target
                 or mark.get("kind") in ("exit", "tunnel") and f"{mark.get('tileX')},{mark.get('tileY')}" == target), None)


def planned_support_route(plan, goal, planner):
    if not goal:
        return getattr(planner, "gate_support", None)
    return goal.food_support_route or goal.support_route or goal.food_position


def route_intent_packet(state, points):
    if (state.get("status") != "ready" or not state.get("room") or state.get("viewRoom") != state["room"]
            or not world_point((state.get("x"), state.get("y")))):
        return {}
    head, foot = (state["x"], state["y"]), (state.get("footX"), state.get("footY"))
    segments = []
    start = foot if world_point(foot) and points and points[0][0] in ("ground", "landing") else head
    for kind, end in points:
        if not world_point(end) or hypot(end[0] - start[0], end[1] - start[1]) > 260:
            break
        if start != end:
            segments.append({"kind": kind, "x0": start[0], "y0": start[1], "x1": end[0], "y1": end[1]})
        start = end
        if len(segments) == 2:
            break
    return {"routeIntent": {"segments": segments}} if segments else {}

def route_intent_args(state, brain, plan, inputs, planner=None, *, support_attempt=None):
    return {}  # The native planner and executor validate their own selected primitive route.
