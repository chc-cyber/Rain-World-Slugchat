"""Read observed corridor tiles and native passage receipts. Movement belongs to L0."""
from threat_state import emergency_danger

CARDINAL = ((-1, 0), (1, 0), (0, -1), (0, 1))
TILE = 20
OPEN = frozenset((".", "|", "-"))
BEAM_GRIP = frozenset(("ClimbOnBeam", "HangFromBeam", "HangUnderVerticalBeam", "GetUpToBeamTip",
                       "BeamTip", "StandOnBeam", "GetUpOnBeam"))


def corridor_finished_after(before, after, hint):
    previous = before.get("dryCorridor") or {}
    current = after.get("dryCorridor") or {}
    return (previous.get("phase") in ("aligning", "climbing", "exiting")
            and current.get("phase") in ("cleared", "blocked")
            and current.get("startedTick") == previous.get("startedTick")
            and all(hint[key] == current.get(key) == previous.get(key) for key in ("column", "direction"))
            and all(before.get(key) == after.get(key) for key in ("slot", "room", "epoch", "storySession", "dangerGeneration"))
            and after["tick"] > before["tick"])


def terrain_cell(rows, column, row, outside="?"):
    if rows and 0 <= row < len(rows) and 0 <= column < len(rows[row]):
        return rows[row][column]
    return outside


def local_tile(habitat, x, y):
    return terrain_cell(habitat.get("tiles"), x - habitat["tileX"] + 12, habitat["tileY"] + 7 - y)


def beam_floor(habitat, x, y):
    return any(tuple(cell) == (x, y) for layer in (habitat, habitat.get("supportTerrain") or {})
               for cell in layer.get("beamFloors") or ())


def tile_at(habitat, x, y):
    wide = habitat.get("supportTerrain") or {}
    rows, min_x, max_y = wide.get("rows"), wide.get("minX"), wide.get("maxY")
    tile = "?"
    if type(min_x) is int and type(max_y) is int:
        tile = terrain_cell(rows, x - min_x, max_y - y)
    if tile in ("?", "U"):
        local = local_tile(habitat, x, y)
        # The local observation can identify a mouth left unclassified in the wide grid.
        if tile == "?" or local in ("O", "X"):
            tile = local
    return "=" if tile in "|-" and beam_floor(habitat, x, y) else tile


def corridor_scope(state):
    return tuple(state.get(key) for key in ("slot", "room", "epoch", "storySession", "dangerGeneration", "actionRevision"))


def exit_footing(state):
    """Return a stable native posture and foot tile for local navigation failures."""
    x, y = state.get("footX"), state.get("footY")
    if (x is None or y is None or state.get("carried") or state.get("jumpStun") or state.get("submersion", 0) > .12
            or state.get("status", "ready") != "ready" or state.get("viewRoom", state["room"]) != state["room"]):
        return None
    animation = state.get("animation")
    mode = state.get("bodyMode")
    if animation in BEAM_GRIP or animation == "LedgeGrab":
        posture = animation
    elif mode == "CorridorClimb":
        posture = mode
    elif state.get("grounded"):
        posture = "crawl" if mode == "Crawl" or animation == "DownOnFours" else "floor"
    else:
        return None
    return posture, int(x // 20), int(y // 20)


def dry_pose(state):
    habitat = state.get("habitat") or {}
    if (state.get("status") == "ready" and state.get("viewRoom", state.get("room")) == state.get("room")
            and not state.get("carried") and not state.get("breathSurfacing") and (state.get("submersion") or 0) <= .1
            and not emergency_danger(state) and not habitat.get("doorClosing") and habitat.get("tiles")
            and all(state.get(key) is not None for key in ("x", "y", "footX", "footY"))):
        return habitat
    return None


def corridor_straight(tile, x, y, horizontal):
    if tile(x, y) not in OPEN:
        return False
    if horizontal:
        return all(tile(x, y + side) in "#=" for side in (-1, 1))
    return all(tile(x + side, y) == "#" for side in (-1, 1))


def corridor_cell(tile, x, y):
    """Read a straight section, elbow, or junction of an observed dry corridor."""
    if tile(x, y) not in OPEN:
        return False
    left, right, bottom, top = (tile(x + dx, y + dy) for dx, dy in CARDINAL)
    if (left == right == "#" or bottom in "#=" and top in "#="):
        return True
    # At elbows and T junctions, the diagonal inside at least one turn
    # supplies the missing side wall. Require both observed channels.
    return any(horizontal in OPEN and vertical in OPEN and tile(x + dx, y + dy) == "#"
               and (tile(x - dx, y) == "#" or tile(x, y - dy) in "#=")
               for dx, horizontal in ((-1, left), (1, right))
               for dy, vertical in ((-1, bottom), (1, top)))


def corridor_pose(tile, state):
    if state.get("bodyMode") != "CorridorClimb":
        return None
    head, rear = (tuple(int(state[key] // TILE) for key in keys)
                  for keys in (("x", "y"), ("footX", "footY")))
    if not all(corridor_cell(tile, *point) for point in (head, rear)):
        return None
    dx, dy = abs(head[0] - rear[0]), abs(head[1] - rear[1])
    if dx + dy <= 1 or (dx == dy == 1 and any(corridor_cell(tile, *pivot)
            for pivot in ((head[0], rear[1]), (rear[0], head[1])))):
        return rear
    return None
