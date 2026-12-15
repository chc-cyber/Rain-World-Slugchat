"""Read actual wall/ledge contacts without synthesizing transfers or movement."""
from ledge_navigation import TILE, OPEN, LEDGE_ANIMATIONS
from input_receipt import input_keys
CONTACT_KINDS=("wall_left", "wall_right", "ledge_left", "ledge_right")

def side_for(kind):
    return -1 if kind.endswith("_left") else 1


def verified_wall(terrain, x, y, side):
    return (terrain.tile(x, y) in OPEN
            and all(terrain.tile(x + side, row) == "#" for row in (y, y - 1)))


def verified_lip(terrain, x, y, side):
    return (terrain.tile(x, y - 1) == "#" and terrain.supported(x, y)
            and terrain.supported(x + side, y) and terrain.clear(x - side, y - 1, y + 1))


def contact_support(terrain, state):
    x, y = (int(state[key] // TILE) for key in ("x", "y"))
    if state.get("animation") in LEDGE_ANIMATIONS:
        lips = []
        for side, suffix in ((-1, "left"), (1, "right")):
            for column in (x, x + side):
                lip = (column + (side < 0)) * TILE
                for row in (y, y + 1):
                    if (verified_lip(terrain, column, row, side)
                            and abs(state["x"] - lip) <= 24 and abs(state["footX"] - lip) <= 36
                            and abs(state["y"] - row * TILE) <= 26):
                        lips.append((abs(state["x"] - lip) + abs(state["y"] - row * TILE),
                                     "ledge_" + suffix, column, row))
        if lips:
            return min(lips)[1:]
    elif not state.get("grounded") and (state.get("bodyMode") == "WallClimb" or state.get("nativeWallContact")):
        sides = [(side, name) for side, name, flag in ((-1, "wall_left", "solidLeft"), (1, "wall_right", "solidRight"))
                 if state.get(flag) and verified_wall(terrain, x, y, side)]
        if len(sides) == 1:
            return sides[0][1], x, y
        for side, kind in sides:
            if input_keys(state).get("x") == side:
                return kind, x, y
    return None
