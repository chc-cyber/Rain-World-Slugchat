"""Correlate native food, grasp and applied-input observations."""

from collections import deque
from input_receipt import applied_action


class ForageEvidence:
    def __init__(self):
        self.reset()

    def reset(self):
        self.scope = None
        self.item = None
        self.collect_action = None
        self.possession_tick = None
        self.eat_actions = deque(maxlen=4)

    @staticmethod
    def observation_scope(state):
        h = state.get("habitat") or {}
        if state["status"] == "ready":
            return (state["epoch"], state["slot"], state["room"], h.get("campaign"),
                    h.get("saveSlot"), h.get("seed"), h.get("cycle"))
        return None

    def event(self, stage, state, **details):
        return {"stage": stage, "itemId": self.item, "tick": state["tick"], "epoch": state["epoch"],
                "room": state["room"], "slot": state["slot"], **details}

    def issued(self, state, plan, receipt, target):
        item = target.get("itemId") if target else None
        if plan in ("collect", "track_mobile_target") and item and item not in (state.get("heldEdibleIds") or []):
            first = self.item != item
            if first:
                self.reset()
                self.scope = self.observation_scope(state)
                self.item = item
            self.collect_action = (receipt, state["tick"])
            if first:
                return self.event("visible", state, action=receipt, tileX=target["tileX"], tileY=target["tileY"])
        if plan == "eat" and (held := state.get("heldEdibleIds")):
            scope = self.observation_scope(state)
            if scope is None:
                return None
            if scope != self.scope:
                self.reset()
                self.scope = scope
            self.eat_actions.append((receipt, state["tick"], frozenset(held)))
        return None

    def observe(self, state):
        if self.item is None and not self.eat_actions:
            return None
        if self.observation_scope(state) != self.scope:
            self.reset()
            return None
        held_ids = state.get("heldEdibleIds") or ()
        eaten = state.get("lastFoodEaten")
        eat_action = eaten and next((entry for entry in reversed(self.eat_actions) if entry[0] == eaten["action"]), None)
        if eat_action:
            receipt, since, held_at_issue = eat_action
            item = eaten["itemId"]
            if (item in held_at_issue and item not in held_ids
                    and since < eaten["tick"] <= state["tick"]):
                delta = eaten["foodAfter"] - eaten["foodBefore"]
                acquisition = "observed_collect" if item == self.item and self.possession_tick is not None else "already_held"
                event = self.event("consumed", state, itemId=item, acquisition=acquisition,
                                   action=receipt, consumedTick=eaten["tick"],
                                   foodBefore=eaten["foodBefore"], foodAfter=eaten["foodAfter"],
                                   observedFood=state["food"], meterIncrease=delta > 0 and state["food"] >= eaten["foodAfter"])
                self.reset()
                return event
        if self.item is None:
            return None
        held = self.item in held_ids
        if self.possession_tick is not None and not held:
            self.reset()
        elif self.possession_tick is None and held:
            receipt, since = self.collect_action
            tracking = state.get("mobileTarget") or {}
            caught = (tracking.get("status") == "grasped" and tracking.get("action") == receipt
                      and tracking.get("targetId") == self.item and since < tracking.get("tick", -1) <= state["tick"])
            if caught or applied_action(state) == receipt and state["tick"] > since:
                self.possession_tick = state["tick"]
                return self.event("possessed", state, action=receipt)
            self.reset()
        return None
