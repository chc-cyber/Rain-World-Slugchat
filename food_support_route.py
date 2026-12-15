"""Thin supervision of a native primitive executor; no per-frame movement policy."""

from support_graph import native_plan
from threat_state import route_danger
from journey_memory import tunnel_crossing

SCOPE = ("slot", "room", "epoch", "storySession")


class SupportWait:
    """Bound acquisition of a native start to one target and authority scope."""
    def __init__(self):
        self.scope = None

    def expired(self, state, target, now, reason="waiting_for_support"):
        scope = (target, reason, *(state.get(k) for k in (*SCOPE, "dangerGeneration", "actionRevision")))
        if self.scope != scope:
            self.scope, self.tick, self.started = scope, state["tick"], now
        ticks, seconds = {"waiting_for_shelter_door": (320, 10),
                          "waiting_for_planner": (120, 3.5)}.get(reason, (40, 1.5))
        return state["tick"] - self.tick >= ticks or now - self.started >= seconds


class SupportRoute:
    def __init__(self, plan, state, *, item_id=None, portal=None, flat_walk=True):
        self.plan, self.portal, self.item_id = plan, portal, item_id
        self.scope = tuple(state.get(key) for key in SCOPE)
        self.started = state["tick"]
        self.authority = state.get("dangerGeneration"), state.get("actionRevision")
        self.cycle = (state.get("habitat") or {}).get("cycle")
        self.action = None
        self.index = 0
        self.failure = self.receipt = None
        self.prefix = "primitive_navigation"

    @property
    def edge(self):
        return self.plan.transfers[self.index] if self.plan and self.index < len(self.plan.transfers) else None

    def current(self, state):
        return self.scope == tuple(state.get(key) for key in SCOPE)

    def reconcile_passage(self, state):
        """Adopt only a local transfer already claimed by this native action."""
        if self.current(state):
            return True
        trip = tunnel_crossing(state)
        return bool(trip and self.accept_passage(state, *trip))

    def owns_tunnel_entry(self, state):
        """Allow transition snapshots while L0 still owns the pre-arrival scope."""
        entry = state.get("ownTunnelEntry") or {}
        native = state.get("primitiveNavigation") or {}
        return (self.native_owner(state, original_scope=True)
                and type(entry.get("action")) is int and entry.get("action") == self.action
                and entry.get("kind") == "tunnel"
                and type(entry.get("id")) is int and entry["id"] > 0 and not entry.get("carried")
                and entry.get("room") == self.scope[1]
                and type(state.get("epoch")) is int and state["epoch"] >= self.scope[2]
                and native.get("status") == "running" and native.get("entry") == entry
                and type(entry.get("tick")) is int and self.started < entry["tick"] <= state["tick"]
                and type(native.get("tick")) is int and entry["tick"] <= native["tick"] <= state["tick"])

    def native_owner(self, state, *, original_scope=False):
        return (self.matching_receipt(state, original_scope=original_scope) is not None
                and (self.scope[1] == state.get("room") or original_scope
                     and state.get("status") == "transition" and state.get("room") is None)
                and self.authority == (state.get("dangerGeneration"), state.get("actionRevision"))
                and (self.cycle == (state.get("habitat") or {}).get("cycle")
                     or state.get("status") == "transition" and (state.get("habitat") or {}).get("cycle") is None)
                and not state.get("carried") and not route_danger(state))

    def note(self, plan, action, state):
        if plan == "primitive_navigation" and self.current(state):
            self.action = action

    def intent_transfers(self, state, **_):
        return self.plan.transfers[self.index:]

    def debug(self, state):
        return {"status": self.plan.status, "stepIndex": self.index, "evidence": "native_primitive_plan"}

    def continuation(self, state):
        return self.choose(state)[1]

    def matching_receipt(self, state, *, original_scope=False):
        receipt = state.get("primitiveNavigation") or {}
        scope = self.scope if original_scope else tuple(state.get(key) for key in SCOPE)
        if (type(self.action) is int and self.action > 0 and type(receipt.get("id")) is int and receipt["id"] == self.action
                and self.scope[0] == state.get("slot") and self.scope[3] == state.get("storySession")
                and tuple(receipt.get(key) for key in SCOPE) == scope
                and receipt.get("generation") == state.get("dangerGeneration")
                and receipt.get("actionRevision") == state.get("actionRevision")
                and type(receipt.get("tick")) is int and self.started <= receipt["tick"] <= state["tick"]
                and self.target_matches(receipt.get("target"))):
            return receipt
        return None

    def choose(self, state):
        if self.plan is None:
            self.failure = "native_plan_unavailable"
            return "blocked", None
        if not self.reconcile_passage(state):
            self.failure = "scene_changed"
            return "interrupted", None
        if route_danger(state) or state.get("carried") or state.get("breathControl"):
            self.failure = "danger" if route_danger(state) else "body_unavailable"
            return "interrupted", None
        if receipt := self.matching_receipt(state):
            self.receipt = receipt
            self.index = max(0, int(receipt.get("stepIndex", 0)))
            status = receipt.get("status")
            if status in ("succeeded", "arrived", "completed"):
                return "arrived", None
            if status in ("blocked", "failed", "interrupted", "cancelled"):
                self.failure = receipt.get("reason") or "native_navigation_blocked"
                return "blocked", None
        if not self.plan.navigation or self.plan.status not in ("complete", "frontier"):
            self.failure = "native_plan_unavailable"
            return "blocked", None
        # Repeating the target renews one native action. L0 owns its queue and replanning.
        return "move", ("primitive_navigation", {"frames": 8, "navigation": self.plan.navigation})

    def target_matches(self, target):
        if not isinstance(target, dict):
            return False
        expected = self.plan.navigation
        fields = (("kind", "room", "id") if expected.get("kind") in ("food", "item")
                  else ("kind", "room", "id", "x", "y"))
        return all(target.get(key) == expected.get(key) for key in fields)

    def accept_passage(self, state, entry, arrival):
        native = state.get("primitiveNavigation") or {}
        trip = tunnel_crossing(state)
        if (self.current(state) or not trip or trip != (entry, arrival)
                or not self.native_owner(state)
                or any(type(row.get("action")) is not int or row["action"] != self.action for row in (entry, arrival))
                or state.get("room") != self.scope[1] or entry.get("room") != self.scope[1]
                or type(state.get("epoch")) is not int or state["epoch"] <= self.scope[2]
                or state.get("status") != "ready"
                or not self.started < entry.get("tick", -1) < arrival.get("tick", -1) <= state["tick"]):
            return False
        # landingTile is an egress support, not the shortcut mouth. L0 owns
        # topology and may have replanned since Python observed the initial plan.
        if (native.get("originRoom") != self.scope[1]
                or native.get("originEpoch") != self.scope[2]
                or native.get("entry") != entry or native.get("arrival") != arrival
                or native.get("status") not in ("running", "succeeded", "blocked", "failed", "interrupted", "cancelled")
                or type(native.get("startedTick")) is not int
                or not self.started <= native["startedTick"] <= entry["tick"]
                or type(native.get("tick")) is not int or not arrival["tick"] <= native["tick"] <= state["tick"]):
            return False
        self.scope = tuple(state.get(key) for key in SCOPE)
        return True


async def issue_guarded_support_move(game, state, planner, route, name, inputs, *, label=None):
    if "navigation" not in inputs:
        raise ValueError("native_navigation_required")
    action = await game.act(state, actionRevision=state.get("actionRevision"), **inputs)
    if route is not None:
        route.note(name, action, state)
    return True, action
