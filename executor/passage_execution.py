"""Attribute native passages and settled arrivals without producing movement input."""
from dataclasses import dataclass
from journey_memory import portal_key, room_crossing, tunnel_crossing
from support_graph import current_support

def pose(state):
    habitat = state.get("habitat") or {}
    return {"room": state.get("room"), "tile": [habitat.get("tileX"), habitat.get("tileY")],
            "posture": state.get("animation"), "bodyMode": state.get("bodyMode"),
            "grounded": state.get("grounded"), "tick": state.get("tick")}


def passage_blocker(category, state, target, attempts, memory, summary):
    habitat = state.get("habitat") or {}
    marks = habitat.get("visible") or ()
    food = [mark for mark in marks if mark.get("kind") == "food"]
    alternatives = []
    for mark in marks:
        if mark.get("kind") != "exit" or not mark.get("reachable") or (mouth := portal_key(mark)) == target:
            continue
        known = memory.rooms.get(state.get("room"), {}).get("exits", {}).get(mouth, {})
        alternatives.append({"mouth": mouth, "room": known.get("to")})
    rain = habitat.get("rainTicks")
    danger = state.get("danger") or {}
    return {"category": category, "summary": summary, "where": {**pose(state), "target": target},
            "whatTried": list(attempts), "localContext": {
                "hands": [item.get("itemType") for item in state.get("heldItems") or ()],
                "visibleFoodCount": len(food), "reachableFoodCount": sum(bool(item.get("reachable")) for item in food),
                "blockingCreature": danger.get("creatureId") if danger.get("blocksRoute") else None,
                "alternativeExits": alternatives, "rainSec": rain // 40 if type(rain) is int else None},
            "suggestedNext": [f"switch_exit:{item['mouth']}" for item in alternatives] or ["escape_hatch:inspect"]}


@dataclass
class PassageArrival:
    """Record a crossing; only the matching native action can report egress completion."""
    mouth: str
    scope: tuple

    @staticmethod
    def current(state):
        candidates = (trip for trip in (room_crossing(state), tunnel_crossing(state))
                      if trip and not any(row.get("carried") for row in trip))
        return max(candidates, key=lambda trip: trip[1]["tick"], default=None)

    @staticmethod
    def scene(state):
        return (state.get("slot"), state["room"], state["epoch"], state.get("storySession"),
                (state.get("habitat") or {}).get("cycle"))

    @classmethod
    def receipt_scope(cls, state, arrival):
        return (*cls.scene(state), arrival.get("kind"), arrival.get("id"), arrival["tick"])

    @classmethod
    def begin(cls, state, arrival):
        return cls(portal_key(arrival), cls.receipt_scope(state, arrival))

    @classmethod
    def evidence(cls, state):
        if trip := cls.current(state):
            return {"entry": trip[0], "arrival": trip[1]}
        return {}

    def step(self, state):
        trip = self.current(state)
        if not trip or self.receipt_scope(state, trip[1]) != self.scope:
            return "blocked", {"reason": "arrival_scope_changed"}
        navigation = state.get("primitiveNavigation") or {}
        action = trip[0].get("action")
        if (type(action) is not int or action <= 0 or trip[1].get("action") != action
                or navigation.get("id") != action
                or any(navigation.get(key) != state.get(key) for key in ("slot", "room", "epoch", "storySession"))):
            return "blocked", {"reason": "native_pipe_receipt_missing"}
        status = navigation.get("status")
        if status in ("blocked", "failed", "interrupted", "cancelled"):
            return "blocked", {"reason": navigation.get("reason") or "native_pipe_navigation_failed"}
        if status == "running":
            return "waiting", None
        if (status != "succeeded" or navigation.get("reason") != "native_pipe_settled"
                or navigation.get("inputTick", 0) <= trip[1]["tick"]):
            return "blocked", {"reason": "native_pipe_settlement_unconfirmed"}
        support = current_support(state)
        # Support is descriptive evidence, never a Python movement/resting gate.
        # A known CorridorClimb contact is as valid as any other native support.
        return "settled", {"tick": state["tick"], "mouth": list(map(int, self.mouth.split(","))),
            "support": [support.kind, support.x, support.y] if support else None,
            "action": action, "head": [state["x"], state["y"]], "rear": [state["footX"], state["footY"]],
            "where": pose(state), "nativeNavigation": dict(navigation)}
