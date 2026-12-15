"""One accepted follow preference. No movement authority, promises or persistence."""


def _meter(state):
    habitat = state.get("habitat") or {}
    food, needed = state.get("food"), habitat.get("foodNeeded")
    if type(food) is int and type(needed) is int and food >= 0 and needed >= 0:
        return food, needed


def food_gap(state):
    """Unknown nutrition never proves hunger or satiation."""
    meter = _meter(state or {})
    return meter is not None and meter[0] < meter[1]


_END = {"dead", "death_screen", "sleep_screen", "dream_screen", "tip_screen"}
_LIVE = {"ready", "stunned", "paused", "transition"}


class FollowCommitment:
    """Remember a deferred need only while the accepted native follow remains in force."""

    def __init__(self, state, scope, target, revision=None):
        # The caller has the acceptance receipt. This sample predates the command,
        # so its old intent and followTargetSlot cannot attest the new follow.
        self.scope = scope
        self.slot, self.story = state.get("slot"), state.get("storySession")
        self.since = self.latest = state.get("tick")
        self.target, self.revision = target, revision
        self.peer = int(target[1]) if target in ("P1", "P2", "P3", "P4") else None
        self.active = (scope is not None and type(self.slot) is int and 1 <= self.slot <= 4
                       and type(self.story) is int and type(self.since) is int and self.since >= 0
                       and self.peer is not None and self.peer != self.slot
                       and (revision is None or type(revision) is int and revision > 0)
                       and state.get("status") == "ready" and food_gap(state))
        self._can_review = state.get("heldEdibleIds") == []

    def _bound(self, state):
        # An accepted command may update the same tick. Only the agreement itself
        # can distinguish those frames. Body actionRevision also changes in motion.
        if self.revision is None:
            return state["tick"] > self.since
        revision = (state.get("lastAgreement") or {}).get("revision")
        return type(revision) is int and revision == self.revision

    def observe(self, state, scope):
        """Only this method retires a commitment. Missing samples are inconclusive."""
        if not self.active:
            return
        if scope is not None and scope != self.scope:
            self.active = False
            return
        if not state:
            return
        tick, slot, story = state.get("tick"), state.get("slot"), state.get("storySession")
        if (state.get("status") in _END or type(slot) is int and slot != self.slot
                or type(story) is int and story != self.story or type(tick) is int and tick < self.latest):
            self.active = False
            return
        if (scope is None or state.get("status") not in _LIVE
                or any(type(v) is not int for v in (slot, story, tick))):
            return
        revision = (state.get("lastAgreement") or {}).get("revision")
        if self.revision is not None and type(revision) is int and revision > self.revision:
            self.active = False
            return
        # A later sample without revision can disprove the need or follow,
        # but cannot confirm it for display. A known older receipt cannot do either.
        if not self._bound(state) and not (revision is None and tick > self.since):
            return
        self.latest = tick
        meter, target = _meter(state), state.get("followTargetSlot")
        if (state.get("intent") not in (None, "", "follow") or type(target) is int and target != self.peer
                or meter is not None and meter[0] >= meter[1]):
            self.active = False

    def view(self, state, scope):
        if (not self.active or not state or scope != self.scope or state.get("status") not in _LIVE
                or any(type(state.get(k)) is not int for k in ("slot", "storySession", "tick", "followTargetSlot"))
                or state["slot"] != self.slot or state["storySession"] != self.story or state["tick"] < self.latest
                or not self._bound(state) or state.get("intent") != "follow"
                or state["followTargetSlot"] != self.peer or not food_gap(state)):
            return None
        return dict(intent="follow", target=self.target, defer="food", sinceTick=self.since,
                    food=state["food"], foodNeeded=state["habitat"]["foodNeeded"])

    def review(self, state, scope):
        """A newly held edible changes the trade-off. Nearby pickups do not."""
        if not self._can_review or not self.view(state, scope):
            return False
        items = state.get("heldEdibleIds")
        return (state["tick"] > self.since and state["status"] == "ready"
                and isinstance(items, list) and bool(items)
                and all(isinstance(item, str) and item.strip() for item in items)
                and not any(state.get(k) for k in ("danger", "defenseActive", "carried", "capture",
                                                   "rainCritical", "breathSurfacing"))
                and (state.get("escape") or {}).get("routeState") != "committed")

    def mark_reviewed(self):
        self._can_review = False
