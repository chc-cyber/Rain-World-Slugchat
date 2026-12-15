"""Interpret the native threat report at the planning boundary."""

from input_receipt import ACTOR_SCOPE


EMERGENCE_TICKS = 120
EMERGENCE_FIELDS = ("id", "creatureId", "creature", "room", "slot", "tileX", "tileY", "tick", "predator")
COUNTER_FIELDS = {
    "counterDecision": ("status", "reason", "targetId", "weapon", "hand", "pressure"),
    "counter": ("id", "slot", "room", "epoch", "storySession", "generation", "episode", "targetId", "itemId",
                "itemType", "hand", "choice", "phase", "reason", "plannedTick", "inputTick", "launchTick", "throwId",
                "outcomeTick"),
}


class RouteHazardBlocked(ValueError):
    def __init__(self, hazard):
        super().__init__("route_hazard_blocked")
        self.hazard = hazard


class RouteObstructions:
    """Keep native conflict points for attempted exits until the actor sees the threat move."""

    def __init__(self):
        self.scene = None
        self.contacts = {}
        self.exhausted = {}

    @staticmethod
    def _predators(state):
        return {row["creatureId"]: (row.get("tileX"), row.get("tileY"))
                for row in (state.get("habitat") or {}).get("visible", ())
                if row.get("predator") and row.get("creatureId")}

    def remember_exhausted(self, state, mouth):
        self.blocked_exits(state)
        self.exhausted[state["room"], mouth] = (state["tick"], state["epoch"],
                                               state.get("dangerGeneration"), self._predators(state))

    def _scene(self, state):
        habitat = state.get("habitat") or {}
        return (habitat.get("campaign"), habitat.get("saveSlot"), habitat.get("seed"),
                state.get("slot"), state.get("storySession"), habitat.get("cycle"))

    def remember(self, state, mouth, hazard):
        if (not isinstance(hazard, dict) or hazard.get("reason") != "route_hazard_blocked"
                or not hazard.get("creatureId") or type(hazard.get("atTick")) is not int
                or any(type(hazard.get(key)) is not int for key in ("tileX", "tileY"))):
            return False
        scene = self._scene(state)
        if self.scene != scene:
            self.contacts.clear()
            self.exhausted.clear()
            self.scene = scene
        key = state["room"], mouth, hazard["creatureId"], hazard["tileX"], hazard["tileY"]
        self.contacts[key] = max(self.contacts.get(key, -1), hazard["atTick"])
        return True

    def blocked_exits(self, state, *, all_rooms=False):
        room = state.get("room")
        scene = self._scene(state)
        if self.scene != scene:
            self.contacts.clear()
            self.exhausted.clear()
            self.scene = scene
        predators = self._predators(state) if state.get("viewRoom") == room else {}
        for key, (tick, epoch, danger, previous) in list(self.exhausted.items()):
            changed = key[0] == room and (state.get("epoch") != epoch or state.get("dangerGeneration") != danger
                      or any(creature in predators and predators[creature] != position
                             for creature, position in previous.items()))
            if changed or not 0 <= state.get("tick", tick) - tick < 360:
                del self.exhausted[key]
        visible = {}
        if room and state.get("viewRoom") == room:
            visible = {mark["creatureId"]: mark for mark in (state.get("habitat") or {}).get("visible") or ()
                       if mark.get("creatureId") and mark.get("predator")}
        for key, tick in list(self.contacts.items()):
            origin, _, creature, x, y = key
            if origin != room:
                continue
            mark = visible.get(creature)
            if mark and state["tick"] > tick and all(type(mark.get(a)) is int for a in ("tileX", "tileY")):
                # Leave room for body contact and the native short velocity projection.
                if (mark["tileX"] - x) ** 2 + (mark["tileY"] - y) ** 2 > 4 ** 2:
                    del self.contacts[key]
        return ({(origin, mouth) for origin, mouth, *_ in self.contacts if mouth and (all_rooms or origin == room)}
                | {key for key in self.exhausted if all_rooms or key[0] == room})

    def conflict(self, state, intent):
        """Recognize a new approach through a witnessed conflict tile, including after changing targets."""
        if not self.contacts or self.scene != self._scene(state) or not intent:
            return None
        self.blocked_exits(state)
        for segment in intent.get("segments", ()):
            x, y = segment["x0"], segment["y0"]
            dx, dy = segment["x1"] - x, segment["y1"] - y
            length2 = dx * dx + dy * dy
            if not length2:
                continue
            for (room, _, creature, tx, ty), tick in self.contacts.items():
                if room != state.get("room"):
                    continue
                cx, cy = tx * 20 + 10 - x, ty * 20 + 10 - y
                fraction = (cx * dx + cy * dy) / length2
                if fraction <= 0:
                    continue
                # The receipt locates the conflict within one 20-unit terrain tile.
                t = min(1, fraction)
                if (cx - t * dx) ** 2 + (cy - t * dy) ** 2 <= 15 ** 2:
                    return {"reason": "route_hazard_blocked", "kind": segment["kind"], "creatureId": creature,
                            "tileX": tx, "tileY": ty, "atTick": tick}
        return None


def creature_emergences(state, *, predators=False, limit=None):
    """Return recent witnessed mouths in this actor's room."""
    events = state.get("creatureEmergences")
    if (not isinstance(events, list) or state.get("status") != "ready" or not (room := state.get("room"))
            or type(state.get("tick")) is not int):
        return []
    records = []
    for event in events:
        if (not isinstance(event, dict) or event.get("room") != room
                or "slot" in event and (type(event["slot"]) is not int or event["slot"] != state.get("slot"))
                or any(type(event.get(key)) is not int for key in ("id", "tileX", "tileY", "tick"))
                or event["id"] <= 0 or not 0 <= state["tick"] - event["tick"] < EMERGENCE_TICKS
                or any(not isinstance(event.get(key), str) or not event[key] for key in ("creatureId", "creature"))
                or type(event.get("predator")) is not bool or predators and not event["predator"]):
            continue
        records.append({key: event[key] for key in EMERGENCE_FIELDS if key in event})
    records.sort(key=lambda event: (event["tick"], event["id"]), reverse=True)
    return records[:limit]


def post_counter_blocked(state):
    escape = state.get("escape") or {}
    return escape.get("postCounterBlocked") is True or escape.get("reason") == "counter_unarmed_threat"


def intent_selection_state(state):
    """Permit a new goal during passive guard without releasing native motion."""
    escape = state.get("escape") or {}
    danger = state.get("danger") or {}
    if (escape.get("authorityReason") == "passive_guard" and not post_counter_blocked(state)
            and not state.get("carried") and danger.get("level") in (None, "watch", "caution")
            and escape.get("routeState") != "committed"):
        return {**state, "defenseActive": False}
    return state


def danger_level(state):
    if state.get("defenseActive") or post_counter_blocked(state):
        return "emergency"
    threat = state.get("danger")
    if not threat:
        return None
    level = threat.get("level") if isinstance(threat, dict) else None
    # Older bridges did not distinguish observation from emergency takeover.
    return level if level in ("watch", "caution") else "emergency"


def emergency_danger(state):
    return danger_level(state) == "emergency"


def route_danger(state, *, caution=None, room_wide=False):
    """Use room warnings when scoped route reports are absent or an action explores an unknown route."""
    level = danger_level(state)
    if level == "emergency" or level == "caution" and caution == "any":
        return level
    unscoped = state.get("encounterEventsSupported") is not True
    if (room_wide or unscoped) and (state.get("danger") or {}).get("blocksRoute"):
        return "route_blocked"
    if unscoped and level == "caution" and caution == "unscoped":
        return level
    return None


def route_hazard(state):
    hazard = state.get("routeHazard")
    if (state.get("status") == "ready" and isinstance(hazard, dict) and hazard.get("reason") == "route_hazard_blocked"
            and type(hazard.get("atTick")) is int and type(state.get("tick")) is int
            and 0 <= state["tick"] - hazard["atTick"] <= 12):
        return hazard
    return None


def counter_details(state, target=None):
    """Forward the native decision and throw receipt with the same fields across views."""
    result = {}
    for key, names in COUNTER_FIELDS.items():
        receipt = state.get(key)
        if not isinstance(receipt, dict):
            continue
        if any(field in receipt and field in state and receipt[field] != state[field]
               for field in ACTOR_SCOPE):
            continue
        if target and ("creatureId" in target and "targetId" in receipt and target["creatureId"] != receipt["targetId"]
                       or "episode" in target and "episode" in receipt and target["episode"] != receipt["episode"]):
            continue
        result[key] = {name: receipt[name] for name in names if receipt.get(name) is not None}
    return result


def counter_rejection(state, receipt, target, episode):
    """Project one prior native decision for the same actor, scene, and encounter."""
    if (not isinstance(receipt, dict) or not target or type(episode) is not int or receipt.get("episode") != episode
            or any(field not in state or field not in receipt or type(receipt[field]) is not type(state[field])
                   or receipt[field] != state[field] for field in ACTOR_SCOPE)
            or any(type(receipt.get(key)) is not int for key in ("seq", "tick", "episode"))
            or type(state.get("tick")) is not int or not 0 <= receipt["tick"] <= state["tick"] or receipt["seq"] <= 0
            or type(state.get("seq")) is int and receipt["seq"] >= state["seq"]):
        return None
    decision = counter_details({"counterDecision": receipt.get("decision")}).get("counterDecision", {})
    if decision.get("status") in ("no_candidate", "rejected") and decision.get("targetId") == target and decision.get("reason"):
        return {"seq": receipt["seq"], "tick": receipt["tick"], "episode": episode, "decision": decision}
    return None


def counter_decision_summary(decision):
    """Keep the primary native reason for forming no candidate or rejecting one."""
    if decision and decision.get("status") in ("no_candidate", "rejected") and decision.get("reason"):
        return {key: decision[key] for key in ("status", "reason", "targetId") if key in decision}
    return None


def counter_outcome_summary(receipt):
    """Keep press-without-release and witnessed native flight outcomes."""
    if not receipt or not receipt.get("targetId"):
        return None
    phase = receipt.get("phase")
    summary = {"phase": phase, "targetId": receipt["targetId"]}
    if (phase == "not_thrown" and type(receipt.get("inputTick")) is int and receipt["inputTick"] >= 0
            and receipt.get("launchTick") is None and receipt.get("throwId") is None):
        summary["inputTick"] = receipt["inputTick"]
        if reason := receipt.get("reason"):
            summary["reason"] = reason
        return summary
    if (phase in ("thrown", "hit", "hit_other", "missed", "outcome_unobserved")
            and type(receipt.get("launchTick")) is int and receipt["launchTick"] >= 0
            and type(receipt.get("throwId")) is int and receipt["throwId"] > 0):
        return {**summary, "launchTick": receipt["launchTick"], "throwId": receipt["throwId"]}
    return None


def counter_rejection_summary(rejection):
    if rejection and (decision := counter_decision_summary(rejection["decision"])):
        return {**{key: rejection[key] for key in ("seq", "tick", "episode")}, "decision": decision}
    return None


def escape_summary(state, *, decision_only=False):
    """Evidence for an existing escape decision, without actor or creature positions."""
    if not state:
        return None
    escape = state.get("escape") or {}
    threat = state.get("danger") or {}
    if not (escape or emergency_danger(state) or threat.get("blocksRoute")):
        return None
    result = {"phase": escape.get("phase") or ("executing" if emergency_danger(state) else "blocked"),
              "episode": escape.get("episode", threat.get("episode")),
              "generation": state.get("dangerGeneration")}
    result.update({key: escape[key] for key in ("authorityReason", "holdUntilTick", "quietSinceTick", "postCounterBlocked")
                   if key in escape})
    for key in ("shelter", "shelterTravel", "shelterPlanSource", "shelterSupportTick"):
        if escape.get(key) is not None:
            result[key] = escape[key]
    if cause := (escape.get("reason") if result["phase"] in ("clear", "blocked", "verifying")
                 else "route_blocked" if threat.get("blocksRoute") else threat.get("reason")):
        result["cause"] = cause
    if escape.get("lastProgressTick") is not None:
        result["lastProgressTick"] = escape["lastProgressTick"]
    if result.get("cause") == "primitive_timeout" and escape.get("timeoutReview"):
        result["timeoutReview"] = escape["timeoutReview"]
    if not decision_only:
        result.update(counter_details(state, dict(threat, episode=result["episode"])))
    if rejection := counter_rejection(state, escape.get("lastCounterRejection"), escape.get("targetId"), result["episode"]):
        result["lastCounterRejection"] = counter_rejection_summary(rejection) if decision_only else rejection
    return result


def escape_decision_key(state):
    """Only changes relevant to a decision advance the model cursor."""
    escape = state.get("escape") or {}
    phase = escape.get("phase") if emergency_danger(state) else None
    if phase == "verifying":
        phase = "executing"
    return phase, bool((state.get("danger") or {}).get("blocksRoute") and not state.get("defenseActive"))


def interrupted_by_danger(error):
    reason = str(error)
    if reason == "danger_active":
        return "danger"
    if reason in ("beam_exit_occupied", "route_hazard_blocked"):
        return reason
    if reason == "stale_danger_generation":
        return reason
    return None
