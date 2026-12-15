"""Display only the route supplied by the native primitive planner."""
from route_intent import tile_center, planned_support_route


def mouth_center(key):
    try:
        return tile_center(tuple(map(int, key.split(","))))
    except (ValueError, AttributeError):
        return None


def route_command_args(state, brain, plan, inputs, planner=None, *, support_attempt=None):
    return debug_route_args(state, brain, plan, inputs, planner, support_attempt=support_attempt)


def debug_route_args(state, brain, plan, inputs, planner=None, *, support_attempt=None):
    if (not state.get("debugRouteEnabled") or "navigation" not in inputs or state.get("status") != "ready"
            or not state.get("room") or state.get("viewRoom") != state["room"]):
        return {}
    bounds = tuple(state.get(key) for key in ("viewLeft", "viewBottom", "viewRight", "viewTop"))
    if any(type(value) not in (int, float) for value in bounds):
        return {}
    route = support_attempt or planned_support_route(plan, getattr(planner, "goal", None), planner)
    if route is None:
        return {}
    left, bottom, right, top = bounds
    segments = []
    for edge in route.plan.transfers:
        points = (tile_center((edge.source.x, edge.source.y)), tile_center((edge.target.x, edge.target.y)))
        if all(left <= x < right and bottom <= y < top for x, y in points) and points[0] != points[1]:
            segments.append({"kind": "planned", "points": [{"x": x, "y": y} for x, y in points]})
    navigation = inputs["navigation"]
    return {"debugRoute": {"label": "原生原语规划", "target": navigation.get("id"), "segments": segments}}
