"""Rank observed food by native primitive-plan cost and actual pickup eligibility."""
from dataclasses import dataclass
from input_receipt import input_keys
from support_graph import native_plan

MAX_CANDIDATES = 3
RECHECK_TICKS = 12
SWITCH_ADVANTAGE_TICKS = 16


def food_posture(state):
    if state.get("animation") in ("LedgeCrawl", "LedgeGrab", "GetUpOnBeam", "GetUpToBeamTip"):
        return "transition", state.get("animation")
    return ("floor" if state.get("grounded") else "beam" if state.get("animation") in
            ("ClimbOnBeam", "StandOnBeam", "HangFromBeam", "BeamTip") else "air", state.get("animation"))


def can_switch_food(state):
    return (food_posture(state)[0] in ("floor", "beam") and not state.get("defenseActive")
            and not state.get("carried") and not state.get("breathControl") and not state.get("breathSurfacing")
            and not (state.get("jumpStun") or input_keys(state).get("jump")))


@dataclass(frozen=True)
class FoodCandidate:
    item: str
    estimate: int
    evidence: str
    route: object = None
    fruit: object = None


def food_candidates(state, marks, failed=(), *, retain=None, limit=MAX_CANDIDATES):
    ranked = []
    for mark in marks:
        if mark.get("kind") != "food" or not mark.get("itemId"):
            continue
        if state.get("itemPickupCandidateKnown") and state.get("foodPickupCandidate") == mark["itemId"]:
            ranked.append(FoodCandidate(mark["itemId"], 0, "native_pickup"))
        elif plan := native_plan(state, mark):
            ranked.append(FoodCandidate(mark["itemId"], max(1, int(plan.cost)), "native_primitive_plan", plan))
    ranked.sort(key=lambda row: (row.estimate, row.item))
    return tuple(ranked if limit is None else ranked[:limit])
