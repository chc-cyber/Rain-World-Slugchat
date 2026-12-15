"""Read visible food identity, scene scope and native safety only; navigation is primitive-based."""
from math import isfinite
from food_beam import is_bat_mark, safe_to_move
from food_relay import food_route_safe
EXACT_ATTEMPT_TICKS=120

def scope(state):
    h = state.get("habitat") or {}
    return (state.get("slot"), state.get("room"), state.get("epoch"), state.get("storySession"),
            h.get("campaign"), h.get("saveSlot"), h.get("seed"), h.get("cycle"))


def visible_bats(state):
    return {mark["itemId"]: mark for mark in (state.get("habitat") or {}).get("visible", ())
            if is_bat_mark(mark) and mark.get("itemId") and mark.get("x") is not None and mark.get("y") is not None}


def pursuit_safe(state):
    h = state.get("habitat") or {}
    grid, visible, rain = h.get("tiles"), h.get("visible"), h.get("rainTicks")
    return (state.get("room") and isinstance(grid, (list, tuple)) and grid and all(isinstance(row, str) for row in grid)
            and isinstance(visible, (list, tuple))
            and all(type(h.get(key)) is int for key in ("tileX", "tileY"))
            and all(type(state.get(key)) in (int, float) and isfinite(state[key]) for key in ("x", "y", "footX", "footY"))
            and type(state.get("submersion", 0)) in (int, float)
            and (rain is None or type(rain) in (int, float) and rain >= EXACT_ATTEMPT_TICKS)
            and all(isinstance(mark, dict) and (not mark.get("predator") or
                    all(type(mark.get(key)) is int for key in ("tileX", "tileY")))
                    for mark in visible)
            and not h.get("doorClosing") and not state.get("breathControl")
            and food_route_safe(state) and safe_to_move(state))
