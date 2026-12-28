"""Observe nearby food and beam geometry; native primitives own all movement."""

from dataclasses import dataclass

from corridor_climb import local_tile as tile
from forager import is_bat_mark
from threat_state import danger_level


OPEN = ".|-"
VERTICAL_GRIP = {"ClimbOnBeam", "GetUpToBeamTip", "BeamTip", "HangUnderVerticalBeam"}


@dataclass(frozen=True)
class BeamRoute:
    column: int
    base: int
    top: int

    @property
    def x(self):
        return self.column * 20 + 10


def scope(state):
    return state.get("room"), state.get("epoch"), state.get("storySession")


def safe_to_move(state):
    return (state.get("status") == "ready" and state.get("room") and state["room"] == state.get("viewRoom")
            and not state.get("carried") and state.get("submersion", 0) <= .1
            and danger_level(state) not in ("caution", "emergency")
            and not any(mark.get("predator")
                        and abs(mark["tileX"] * 20 + 10 - state["x"])
                        + abs(mark["tileY"] * 20 + 10 - state["y"]) < 85
                        for mark in state["habitat"]["visible"]))


def food_mark(state, item):
    return next((mark for mark in state["habitat"]["visible"]
                 if is_bat_mark(mark) and mark.get("itemId") == item
                 and mark.get("x") is not None and mark.get("y") is not None), None)


def supported_approach(habitat, start, end, foot_row, head_row):
    return all(tile(habitat, col, foot_row - 1) in "#="
               and all(tile(habitat, col, row) in OPEN for row in range(foot_row, head_row + 1))
               for col in range(min(start, end), max(start, end) + 1))


def food_beside_beam(habitat, route, mark):
    row, col = int(mark["y"] // 20), int(mark["x"] // 20)
    return (route.base + 1 <= row <= route.top and abs(mark["x"] - route.x) <= 55
            and all(tile(habitat, x, row) in OPEN for x in range(min(col, route.column), max(col, route.column) + 1)))


def visible_beam(state, item):
    """Describe a visible beam; this observation does not prove an executable route."""
    if (not item or not safe_to_move(state) or not state.get("itemPickupCandidateKnown")
            or state.get("foodPickupCandidate") or state.get("heldEdibleIds") or not state.get("grounded")
            or state.get("animation") not in (None, "None") or state.get("footX") is None or state.get("footY") is None):
        return None
    habitat = state["habitat"]
    mark = food_mark(state, item)
    if (not mark or not habitat.get("tiles")
            or not {"tileX", "tileY"} <= habitat.keys() or mark["y"] - state["y"] < 55):
        return None
    foot_col, feet = int(state["footX"] // 20), int(state["footY"] // 20)
    head = max(feet + 1, int(state["y"] // 20))
    choices = []
    for column in range(foot_col - 3, foot_col + 4):
        if not supported_approach(habitat, foot_col, column, feet, head):
            continue
        base = feet if tile(habitat, column, feet) == "|" else feet + 1
        top = base
        while tile(habitat, column, top) == "|":
            top += 1
        route = BeamRoute(column, base, top - 1)
        if route.top - route.base >= 3 and food_beside_beam(habitat, route, mark):
            choices.append(route)
    return min(choices, key=lambda route: (abs(route.x - state["x"]), abs(route.x - mark["x"])), default=None)
