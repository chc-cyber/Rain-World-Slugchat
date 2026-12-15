"""Read native water and two-body surface support; no swim execution."""
from math import isfinite
from threat_state import route_danger
from ledge_navigation import TILE, OPEN
WATER_BOTTOMS=frozenset("~#=")

def water_movement_safe(state):
    level, air = state.get("waterSurface"), state.get("air")
    reserve = state.get("breathReserve") or 0
    return (type(level) in (float, int) and isfinite(level) and type(air) in (float, int)
            and type(reserve) in (float, int) and max(.65, reserve + .1) <= air <= 1
            and state.get("status") == "ready" and state.get("room") and state["room"] == state.get("viewRoom")
            and not (state.get("breathControl") or state.get("breathSurfacing") or state.get("carried")
                     or state.get("jumpStun"))
            and not route_danger(state, caution="any", room_wide=True)
            and not (state.get("habitat") or {}).get("doorClosing"))


def is_water_support(terrain, x, y):
    """The native water surface and the clearance above it must both be observed."""
    return (terrain.water_surface(x, y) and terrain.tile(x, y) == "~"
            and terrain.tile(x, y + 1) in OPEN and terrain.tile(x, y - 1) in WATER_BOTTOMS)


def _near_surface(state):
    surface = state["waterSurface"]
    return (.12 < (state.get("submersion") or 0) < .95
            and surface - 12 <= state["y"] <= surface + 20
            and surface - 25 <= state["footY"] <= surface + 17)


def water_support(terrain, state):
    """Resolve both chunks to a row of native surface tiles, accounting for waves."""
    if not water_movement_safe(state) or not _near_surface(state):
        return None
    if abs(state["x"] - state["footX"]) > TILE:
        return None
    front, rear = (int(state[key] // TILE) for key in ("x", "footX"))
    row = int(state["waterSurface"] // TILE)
    for y in (row, row - 1, row + 1):
        columns = range(min(front, rear), max(front, rear) + 1)
        if (all(is_water_support(terrain, x, y) for x in columns)
                and (not state.get("grounded") or all(terrain.tile(x, y - 1) in ("#", "=") for x in columns))):
            return rear, y
    return None
