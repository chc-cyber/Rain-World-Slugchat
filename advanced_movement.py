"""Choose a bounded native maneuver using only the actor's visible terrain."""

from dataclasses import dataclass
from functools import partial

from corridor_climb import local_tile
from input_receipt import input_keys
from threat_state import emergency_danger

BEAM_GRIP = frozenset(("ClimbOnBeam", "HangFromBeam", "HangUnderVerticalBeam", "GetUpToBeamTip",
                       "BeamTip", "StandOnBeam", "GetUpOnBeam"))
# Measured top of either chunk above the pre-launch foot, including the
# installed Survivor head/rear radii (9/8). Local terrain uses 20-unit tiles.
JUMP_CLEARANCE = 64
POUNCE_CLEARANCE = 31.5
BOOSTED_POUNCE_CLEARANCE = 36


@dataclass(frozen=True)
class TerrainMove:
    technique: str
    direction: int
    boost: bool
    bank: int
    height: int
    approach: int | None = None
    context: str = ""
    skill: str | None = None
    approach_frames: int = 4

    @property
    def key(self):
        return self.technique, self.direction, self.boost, self.bank, self.height

    @property
    def variant(self):
        return self.technique + ("_boost" if self.boost else "")

    def choice(self):
        if self.approach is not None:
            return "approach_maneuver", {"x": self.approach, "frames": self.approach_frames}
        return "terrain_maneuver", {
            "technique": self.technique, "x": self.direction, "boost": self.boost,
            "bank": self.bank, "height": self.height, "terrainContext": self.context,
            **({"terrainSkill": self.skill} if self.skill else {}),
        }


def boost_is_available(state, direction):
    held = next((item for item in state.get("heldItems") or ()
                 if item["hand"] == state.get("nextThrowHand")), None)
    if not held or not held["throwable"] or held["itemType"] not in ("Rock", "Spear"):
        return False
    if state.get("slot") == 1 and state.get("soloAvailable"):
        return True
    dx, dy = state.get("partnerDx"), state.get("partnerDy")
    return bool(state.get("partnerOnScreen") and dx is not None and dy is not None
                and (dx * direction < -35 or abs(dy) > 80))


def plan_terrain(state, destination):
    return next(iter(terrain_options(state, destination)), None)


def ordinary_gap_approach(state, direction, lip, speed):
    """Set up the ordinary jump with the rear chunk still over the takeoff bank."""
    margin = (lip - state["footX"]) * direction
    if margin < 4:
        return -direction, 2
    if speed < -1 or speed > 4.5 or input_keys(state).get("jump"):
        return 0, 2
    if margin > 11:
        return direction, 1 if margin <= 24 else 4
    return None, 4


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


@dataclass(frozen=True)
class RaisedCrossing:
    direction: int
    wall: int
    top: int
    pole: tuple[int, int, int] | None = None

    @property
    def bank(self):
        return (self.wall + (self.direction < 0)) * 20


def raised_exit_crossings(state, destination):
    """Find a visible landing over the wall in front and an optional higher launch support."""
    h = state['habitat']
    footing = exit_footing(state)
    if (not footing or footing[0] not in ('floor', 'crawl') or not h.get('tiles') or emergency_danger(state)
            or state.get('breathSurfacing')):
        return ()

    tile = partial(local_tile, h)
    open_cells = '.|-'
    _, foot, row = footing
    direction = (destination[0] > foot) - (destination[0] < foot)
    if not direction or tile(foot, row - 1) not in '#=':
        return ()
    head = int(state['x'] // 20)
    outside = max(head, foot) if direction > 0 else min(head, foot)
    wall = outside + direction
    bank = (wall + (direction < 0)) * 20
    if ((destination[0] - wall) * direction < 2
            or min(abs(state['x'] - bank), abs(state['footX'] - bank)) > 22):
        return ()
    top = row
    while top <= row + 3 and tile(wall, top) == '#':
        top += 1
    if (top - row not in (2, 3, 4)
            or any(tile(wall + i * direction, top - 1) != '#' for i in (0, 1))
            or any(tile(col, y) not in open_cells for col in (outside, wall, wall + direction)
                   for y in range(top, top + 3))):
        return ()

    result = []
    if top * 20 - state['footY'] <= 53 and all(tile(outside, y) in open_cells for y in range(row, top)):
        result.append(RaisedCrossing(direction, wall, top))
    # A continuous near-side rod supplies a higher launch when just jumping at the wall cannot reach its lip.
    for distance in range(1, 6):
        col = outside - direction * distance
        base = next((y for y in range(row - 1, row + 3) if tile(col, y) == '|'), None)
        if base is None or not all(tile(col, base + rise) == '|' for rise in (1, 2)):
            continue
        tip = base + 2
        while tip < top + 2 and tile(col, tip + 1) == '|':
            tip += 1
        if tip < top - 2:
            continue
        corridor = range(min(foot, col), max(foot, col) + 1)
        if (not all(any(tile(x, y) in '#=/' for y in (row - 1, row - 2)) and tile(x, row) in open_cells
                    for x in corridor)
                or any(tile(x, y) not in open_cells for x in corridor for y in range(top, top + 2))):
            continue
        result.append(RaisedCrossing(direction, wall, top, (col, base, tip)))
        break
    return tuple(result)


def terrain_options(state, destination, *, alternatives=False, include_unmet_boost=False):
    habitat = state["habitat"]
    if (not habitat.get("tiles") or not state.get("grounded") or state.get("carried")
            or emergency_danger(state) or state.get("jumpStun") or state.get("submersion", 0) > .1
            or state.get("animation") not in ("None", "DownOnFours")
            or state.get("bodyMode") not in ("Stand", "Crawl", "Default")):
        return ()
    foot_x, foot_y = state["footX"], state["footY"]
    dx, dy = destination[0] * 20 + 10 - state["x"], destination[1] - int(foot_y // 20)
    if abs(dx) < 28 or dy < -2:
        return ()
    direction = 1 if dx > 0 else -1
    front = max(state["x"], foot_x) if direction == 1 else min(state["x"], foot_x)
    front_col, foot_col, y = int(front // 20), int(foot_x // 20), int(foot_y // 20)

    tile = partial(local_tile, habitat)

    def clear(tx, ty, height):
        return all(tile(tx, ty + offset) in ".|-" for offset in range(height))

    beam_floors = {tuple(p) for p in habitat.get("beamFloors") or ()}

    def floor(tx, ty):
        ground = tile(tx, ty - 1)
        return ground in "#=" or ground in "|-" and (tx, ty - 1) in beam_floors

    if not floor(foot_col, y):
        return ()
    front_supported = floor(front_col, y)
    x = front_col if front_supported else foot_col
    speed = state.get("vx", 0) * direction
    for distance in range(1, 5):
        edge = x + direction * distance
        if not clear(edge, y, 2):
            break
        if floor(edge, y):
            continue
        # Every cell in the flight lane and both landing supports must be seen.
        for width in range(1, 9):
            last_air = edge + direction * (width - 1)
            if not clear(last_air, y, 2) or tile(last_air, y - 1) not in ".|-":
                return ()
            land = edge + direction * width
            if not floor(land, y):
                continue
            if (dy > 4 or (destination[0] - land) * direction < 0
                    or not floor(land + direction, y) or not clear(land, y, 2)
                    or not clear(land + direction, y, 2)):
                return ()
            lip = (edge + (direction < 0)) * 20
            bank = (land + (direction < 0)) * 20
            context = f"gap:{width}:level"

            def flight_clear(height):
                rows = max(2, int((foot_y + height) // 20) - y + 1)
                return all(clear(edge + i * direction, y, rows) for i in range(-1, width + 2))

            moves = []
            if width <= 3:
                if flight_clear(JUMP_CLEARANCE):
                    approach, frames = ordinary_gap_approach(state, direction, lip, speed)
                    moves.append(TerrainMove("jump", direction, False, bank, y * 20 + 8, approach, context,
                                             approach_frames=frames))
                if not alternatives or width == 1:
                    return tuple(moves)
                if not all(floor(land + i * direction, y) and clear(land + i * direction, y, 2)
                           for i in range(2, 5)):
                    return tuple(moves)
            # Existing charged jumps use a slower front-chunk setup. Keep
            # the boost separate because the rear chunk can rise higher.
            boost = width == 8
            height = BOOSTED_POUNCE_CLEARANCE if boost else POUNCE_CLEARANCE
            if (not front_supported or not flight_clear(height)
                    or boost and not (boost_is_available(state, direction) or include_unmet_boost)):
                return tuple(moves)
            margin = (lip - front) * direction
            aligned = state.get("facing") == direction and (
                state["bodyMode"] != "Crawl"
                or state.get("groundedBoth") and (state["x"] - foot_x) * direction > 10)
            approach = None
            if not aligned and margin < 19 or margin < 0:
                approach = -direction
            elif margin > 13 + max(0, speed) * 4 or margin > 13 and abs(speed) < 1:
                approach = direction
            elif abs(speed) > 1.4 or state["animation"] != "None":
                approach = 0
            runway = sum(floor(land + i * direction, y) and clear(land + i * direction, y, 2) for i in range(2, 5))
            moves.append(TerrainMove("pounce", direction, boost, bank, y * 20 + 8, approach, context))
            if (alternatives and 6 <= width <= 7 and runway == 3 and boost_is_available(state, direction)
                    and flight_clear(BOOSTED_POUNCE_CLEARANCE)):
                moves.append(TerrainMove("pounce", direction, True, bank, y * 20 + 8, approach, context))
            return tuple(moves)
        break

    # A two-tile climb needs the higher turnflip arc. The reverse run must
    # fit on the current platform and the wall must have a clear top.
    if not front_supported or dy < 2 or state["animation"] != "None" or abs(speed) > 1.5:
        return ()
    if not all(floor(x - i * direction, y) and clear(x - i * direction, y, 3) for i in range(5)):
        return ()
    for distance in range(1, 4):
        target = x + direction * distance
        top = y + 2
        bank = (target + (direction < 0)) * 20
        if (bank - front) * direction > 28:
            break
        if tile(target, y) == "#" and floor(target, top) and clear(target, top, 2):
            if (destination[0] - target) * direction < 0 or not floor(target + direction, top):
                return ()
            if not clear(target + direction, top, 2):
                return ()
            return (TerrainMove("backflip", direction, False, bank, top * 20 + 8, context="ledge:2:runway5"),)
        if not clear(target, y, 3):
            break
    return ()


def conditional_crossing(state, destination):
    """Describe a calibrated longer jump without granting a throw or picking up an item."""
    if (state.get("slot") != 1 or not state.get("soloAvailable") or state.get("viewRoom") != state.get("room")
            or (state.get("habitat") or {}).get("campaign") != "White"):
        return None
    move = next((move for move in terrain_options(state, destination, include_unmet_boost=True) if move.boost), None)
    if move is None or boost_is_available(state, move.direction):
        return None
    marked = [mark for mark in state["habitat"].get("visible", ()) if mark.get("kind") == "item"
              and mark.get("itemType") in ("Rock", "Spear") and mark.get("itemId")]
    marked.sort(key=lambda mark: abs(mark.get("tileX", 0) * 20 + 10 - state["x"])
                + abs(mark.get("tileY", 0) * 20 + 10 - state["y"]))
    candidate = {"technique": "pounce_boost", "status": "requires_preparation", "evidence": "calibrated_geometry",
                 "landing": [move.bank, move.height], "direction": move.direction,
                 "requirements": [{"kind": "next_throwable", "itemTypes": ["Rock", "Spear"]},
                                  {"kind": "clear_throw_lane"}],
                 "observedItems": [{key: mark[key] for key in ("itemId", "itemType", "tileX", "tileY") if key in mark}
                                   for mark in marked[:4]]}
    return candidate


def exit_terrain_options(state, mark, *, alternatives=False):
    destination = mark["tileX"] - mark.get("inwardX", 0), mark["tileY"] - mark.get("inwardY", 0)
    if any(state.get(key) is None for key in ("x", "footX", "footY")):
        return ()
    moves = terrain_options(state, destination, alternatives=alternatives)
    return tuple(move for move in moves if not (move.technique == "backflip" and mark.get("reachable") and mark.get("moveY")))


def observed_movement_resources(state):
    """Describe actual room resources and effects independently of food goals."""
    if state.get("status") != "ready" or state.get("viewRoom") != state.get("room"):
        return None
    habitat = state.get("habitat") or {}
    mushrooms = [mark for mark in habitat.get("visible", ()) if mark.get("kind") == "item"
                 and mark.get("itemType") == "Mushroom" and mark.get("itemId")][:4]
    held = [item["itemId"] for item in (state.get("heldItems") or ())
            if item.get("itemType") == "Mushroom" and item.get("itemId")]
    ticks = state.get("mushroomTicks") or 0
    if not (mushrooms or held or ticks > 0):
        return None
    return {"mushroom": {"nativeTicks": ticks, "adrenaline": round(state.get("adrenaline") or 0, 3),
                         "foodPoints": 0, "crossingEvidence": "requires_calibration", "heldIds": held,
                         "observedItems": [{key: mark[key] for key in ("itemId", "tileX", "tileY") if key in mark}
                                           for mark in mushrooms]}}


def landed_on_bank(state, move):
    return bool(state.get("grounded") and (state["footX"] - move["bank"]) * move["x"] >= 2
                and abs(state["footY"] - move["height"]) <= 5)


def confirmed_maneuver_landing(receipt, state, move):
    """Require stable native floor contact before crediting an advanced landing."""
    if (receipt.get("source") != "exploration" or not receipt.get("launchTick") or not receipt.get("landingTick")
            or not landed_on_bank(state, move) or move["boost"] and not receipt.get("throwId")):
        return False
    if "motion" not in receipt:
        return True  # Existing bridges and recordings already carry a legacy native landing receipt.
    motion = receipt["motion"] or {}
    return bool(motion.get("action") == receipt["id"] and motion.get("phase") == "settled"
                and motion.get("support") == "floor" and not state.get("jumpStun")
                and state.get("animation") not in BEAM_GRIP and state.get("animation") != "LedgeGrab"
                and (0 < motion.get("inputTick", 0) <= motion.get("launchTick", 0) == receipt["launchTick"]
                     <= motion.get("contactTick", 0) < motion.get("settledTick", 0) <= state["tick"])
                and (move["technique"] != "pounce" or motion["inputTick"] <= motion.get("releaseTick", 0) <=
                     motion["launchTick"] <= motion["releaseTick"] + 3))


def beam_transfer_pending(state, started, height, column, actions):
    """Keep lifting briefly until the original leap actually grips the upper pole."""
    tick = state["tick"]
    if tick - started >= 28:
        return False
    if "nativeMotion" not in state:
        return state.get("animation") not in BEAM_GRIP or state["y"] < height + 30
    motion = state.get("nativeMotion") or {}
    issued = actions.get(motion.get("action"))
    if (not issued or issued[:2] != ("jump_beam_gap", started) or motion.get("fromSupport") != "beam"
            or not started < motion.get("inputTick", 0) <= tick):
        return True
    return not (motion.get("phase") == "settled" and motion.get("support") == "beam"
                and (motion["inputTick"] <= motion.get("detachedTick", 0) <= motion.get("contactTick", 0)
                     and motion["inputTick"] <= motion.get("launchTick", 0) < motion.get("contactTick", 0)
                     < motion.get("settledTick", 0) <= tick)
                and not state.get("jumpStun") and state.get("animation") in BEAM_GRIP
                and min(state["y"], motion.get("contactY", 0)) >= height + 30
                and max(abs(state["x"] - column), abs(motion.get("contactX", column + 11) - column)) <= 10)
