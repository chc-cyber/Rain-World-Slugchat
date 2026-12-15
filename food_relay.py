"""Food route safety and shortcut observations; L0 executes all terrain primitives."""
from corridor_climb import local_tile
from threat_state import route_danger
from input_receipt import input_keys


def pair(value):
    return tuple(value) if isinstance(value, (tuple, list)) and len(value) == 2 and all(type(x) is int for x in value) else None


def food_route_safe(state):
    return (state.get("status") == "ready" and state.get("viewRoom") == state["room"]
            and not state.get("carried") and not state.get("jumpStun") and not state.get("breathSurfacing")
            and state.get("submersion", 0) <= .1 and not route_danger(state, caution="any"))


def food_shortcut_retreat(state, inputs, *, allowed_tunnel=None):
    """Keep both body chunks out of an unplanned native shortcut's entrance lane."""
    habitat = state["habitat"]
    if not habitat.get("tiles") or state.get("footX") is None or state.get("footY") is None:
        return None
    for mouth in habitat["visible"]:
        if mouth["kind"] not in ("exit", "tunnel"):
            continue
        if mouth["kind"] == "tunnel" and portal_key(mouth) == allowed_tunnel:
            continue
        x, y = mouth["tileX"], mouth["tileY"]
        ix, iy = mouth.get("inwardX", 0), mouth.get("inwardY", 0)
        if abs(ix) + abs(iy) != 1:
            continue
        dx, dy = inputs.get("x", 0), inputs.get("y", 0)
        pushing = dx * ix + dy * iy > 0
        falling = iy < 0 and not state.get("grounded") and (
            state.get("vy", 0) < -1 or input_keys(state).get("y") == -1)
        for px, py in ((state["x"], state["y"]), (state["footX"], state["footY"])):
            rx, ry = px - (x * 20 + 10), py - (y * 20 + 10)
            depth, offset = -(rx * ix + ry * iy), rx * iy - ry * ix
            lateral = dx * iy - dy * ix
            entering_lane = offset * lateral < 0 and abs(offset) <= 26
            if (not -10 <= depth <= (90 if pushing and iy else 42 if pushing or falling else 18)
                    or not (abs(offset) < 13 or depth <= 25 and entering_lane)):
                continue
            if not pushing and not falling and not entering_lane:
                continue
            length = max(1, int((depth + 10) // 20))
            if any(local_tile(habitat, x - ix * step, y - iy * step) in "#?~"
                   for step in range(1, length + 1)):
                continue
            return {"frames": 4, "x": -ix, "y": -iy}
    return None
