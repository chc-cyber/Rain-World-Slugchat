"""Read native horizontal-beam support; no route edges or input policy."""
TILE=20
BEAM_STAND, BEAM_HANG = "beam_stand", "beam_hang"
POSES={"StandOnBeam": BEAM_STAND, "HangFromBeam": BEAM_HANG}

def has_pose(terrain, kind, x, y):
    if not terrain.horizontal_beam(x, y):
        return False
    if kind == BEAM_HANG:
        return terrain.clear(x, y - 1, y - 1)
    return terrain.clear(x, y + 1, y + 1)


def on_horizontal_support(state, terrain, kind, x, y):
    if POSES.get(state.get("animation")) != kind or not has_pose(terrain, kind, x, y):
        return False
    center = x * TILE + 10
    anchor = state["footX"] if kind == BEAM_STAND else state["x"]
    height = state["footY"] if kind == BEAM_STAND else state["y"]
    return (int(anchor // TILE) == x and abs(height - (y * TILE + 10)) <= 10
            and max(abs(state["x"] - center), abs(state["footX"] - center)) <= 24
            and abs(state["y"] - state["footY"]) <= 28)


def horizontal_support(state, terrain):
    if kind := POSES.get(state.get("animation")):
        horizontal, vertical = ("footX", "footY") if kind == BEAM_STAND else ("x", "y")
        x, y = int(state[horizontal] // TILE), int(state[vertical] // TILE)
        if on_horizontal_support(state, terrain, kind, x, y):
            return kind, x, y
    return None
