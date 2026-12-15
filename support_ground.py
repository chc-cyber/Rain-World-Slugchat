"""Read native slope geometry and current grounded support only."""
from ledge_navigation import TILE, LEDGE_ANIMATIONS
SLOPE="slope"

def slope_rise(terrain, x, y):
    """Return the signed rise to the right using Room.IdentifySlope's floor geometry."""
    if terrain.tile(x, y) != "/":
        return 0
    native = getattr(terrain, "slope", None)
    direction = native(x, y) if native else None
    if direction is not None:
        return {"UpLeft": 1, "UpRight": -1, 1: 1, -1: -1}.get(direction, 0)
    left, right = terrain.tile(x - 1, y), terrain.tile(x + 1, y)
    if terrain.tile(x, y - 1) != "#" or "?" in (left, right):
        return 0
    return -1 if left == "#" else int(right == "#")


def can_support_slope(terrain, x, y):
    return bool(slope_rise(terrain, x, y) and terrain.clear(x, y + 1, y + 2))


def slope_height(terrain, x, y, at):
    offset = at - TILE * x
    return TILE * y + (offset if slope_rise(terrain, x, y) > 0 else TILE - offset)


def slope_support(terrain, state):
    """Read the slope underneath the native grounded rear chunk, including its upper lip."""
    if (not state.get("grounded") or state.get("bodyMode") in ("CorridorClimb", "Swimming", "ZeroG")
            or state.get("animation") in LEDGE_ANIMATIONS or state.get("footX") is None or state.get("footY") is None):
        return None
    foot, height = state["footX"], state["footY"]
    x, row = int(foot // TILE), int(height // TILE)
    for y in range(row, row - 2, -1):
        if can_support_slope(terrain, x, y) and 4 <= height - slope_height(terrain, x, y, foot) <= 20:
            return x, y
    return None
