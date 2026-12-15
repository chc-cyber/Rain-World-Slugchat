"""Short-lived feedback for the actor that owns the current movement authority."""

from math import isfinite


class ExecutorFeedback:
    COOLDOWN_TICKS = 240
    # These rejections can recur without any change to the physical scene. Stale
    # offers, danger, transport errors and missing observations do not count.
    BLOCKS = {
        "hands_full", "food_below_hibernation_requirement", "no_path_in_current_graph",
        "no_progress", "food_edge_blocked", "target_ledge_unconfirmed", "karma_requirement_unmet",
        "exit_not_currently_usable", "tunnel_not_currently_usable", "no_confirmed_home_route",
        "no_known_route", "target_unavailable",
    }

    def __init__(self):
        self.scene = None
        self.last_tick = None
        self.idle_tick = None
        self.pending = None
        self.previous_failure = None
        self.failure_tick = None
        self.last_reason = None
        self.cooldowns = {}

    def observe(self, state):
        habitat = state.get("habitat") or {}
        tick = state.get("tick")
        terrain = habitat.get("supportTerrain") or {}
        scene = (habitat.get("campaign"), habitat.get("saveSlot"), habitat.get("seed"), habitat.get("cycle"),
                 state.get("slot"), state.get("storySession"), state.get("room"), state.get("epoch"),
                 state.get("actionRevision"), state.get("dangerGeneration"), state.get("intent"),
                 terrain.get("minX"), terrain.get("maxY"), hash(tuple(terrain.get("rows") or ())))
        if self.scene != scene or type(tick) is not int or self.last_tick is not None and tick < self.last_tick:
            self.scene = scene
            self.cooldowns.clear()
            self.previous_failure = self.last_reason = self.pending = None
            self.failure_tick = None
            self.idle_tick = tick
        self.last_tick = tick
        if type(tick) is int:
            self.cooldowns = {key: entry for key, entry in self.cooldowns.items() if tick < entry[0]}
        if self.previous_failure:
            key = self.previous_failure[0]
            if key != self.key(state, *key[:3]) or tick - self.failure_tick >= self.COOLDOWN_TICKS:
                self.previous_failure = None

    @staticmethod
    def key(state, kind, target, via=None):
        def tile(axis):
            v = state.get(axis)
            return int(v // 20) if type(v) in (int, float) and isfinite(v) else None

        habitat = state.get("habitat") or {}
        hands = tuple((item.get("hand"), item.get("itemId")) for item in state.get("heldItems") or ())
        mark = next((m for m in habitat.get("visible", ()) if m.get("kind") == kind and
                     (m.get("itemId") if kind == "food" else f"{m.get('tileX')},{m.get('tileY')}") == target), {})
        hint = mark.get("portalRoute") or {}
        observed = (mark.get("tileX"), mark.get("tileY"), mark.get("reachable"), hint.get("complete"),
                    tuple(hint.get("via") or ()), (mark.get("nativeSegment") or {}).get("status"))
        return (kind, target, tuple(via or ()), tile("footX"), tile("footY"), state.get("bodyMode"),
                state.get("animation"), state.get("grounded"), state.get("facing"), hands, state.get("food"),
                habitat.get("foodNeeded"), habitat.get("karma"), state.get("foodPickupCandidate"), observed)

    def failed(self, state, kind, target, reason, via=None, *, phase=None, detail=None):
        self.observe(state)
        if type(self.last_tick) is not int:
            return
        key = self.key(state, kind, target, via)
        self.last_reason = key, reason, phase, detail
        if reason not in self.BLOCKS:
            self.previous_failure = None
            return
        if self.previous_failure == (key, reason):
            self.cooldowns[key] = self.last_tick + self.COOLDOWN_TICKS, reason
        self.previous_failure = key, reason
        self.failure_tick = self.last_tick

    def started(self, state, kind, target, via):
        self.observe(state)
        self.pending = self.key(state, kind, target, via)
        if self.previous_failure and self.previous_failure[0] != self.pending:
            self.previous_failure = None
        self.idle_tick = None

    def finished(self, state, result):
        self.observe(state)
        key, self.pending = self.pending, None
        self.idle_tick = self.last_tick
        if not key:
            return
        kind, target, via = key[:3]
        diagnostic = result.get("diagnostic") or {}
        evidence = result.get("evidence") or {}
        reason = result.get("reason")
        receipt = diagnostic.get("evidence") or {}
        if (reason == "time_limit" and diagnostic.get("category") == "execution_failed"
                and diagnostic.get("reason") and (receipt.get("launchAction") or receipt.get("appliedAction"))):
            reason = "no_progress"
        if (result.get("status") == "blocked" and not any(evidence.get(name) for name in
                ("passages", "roomTunnels", "foodConsumed")) and key == self.key(state, kind, target, via)):
            self.failed(state, kind, target, reason, via, phase=diagnostic.get("phase"), detail=diagnostic.get("reason"))
        else:
            self.previous_failure = self.last_reason = None

    def cooling(self, state, kind, target, via=None):
        return bool(self.cooldowns) and self.key(state, kind, target, via) in self.cooldowns

    def summary(self, state, *, busy, survival=None):
        self.observe(state)
        tick = self.last_tick
        cause = phase = detail = None
        if self.last_reason:
            key, why, step, message = self.last_reason
            if self.key(state, *key[:3]) == key:
                cause, phase, detail = why, step, message
        status = "waiting_for_decision"
        if state.get("status") != "ready":
            status = "waiting_for_actor"
        elif state.get("defenseActive") or state.get("carried"):
            status = "emergency"
        elif busy:
            status = "running"
        else:
            if survival and survival.get("room") == state.get("room") and survival.get("status") in ("blocked", "waiting"):
                cause = cause or survival.get("reason")
            if cause in self.BLOCKS and (self.previous_failure or
                                         survival and survival.get("reason") == cause):
                status = {"hands_full": "hands_full", "food_below_hibernation_requirement": "needs_food",
                          "karma_requirement_unmet": "gate_blocked"}.get(cause, "route_blocked")
        if status in ("running", "emergency", "waiting_for_actor"):
            self.idle_tick = None
        elif self.idle_tick is None:
            self.idle_tick = tick
        elapsed = tick - self.idle_tick if type(tick) is int and type(self.idle_tick) is int else 0
        record = {"executor_state": status, "last_reject_reason": detail or cause, "idle_seconds": elapsed // 40}
        if phase and cause:
            record["phase"] = phase
        blocked = [[k[0], k[1], list(k[2]), reason] for k, (_, reason) in self.cooldowns.items()
                   if k == self.key(state, *k[:3])]
        if blocked:
            record["cooldowns"] = blocked
        return record
