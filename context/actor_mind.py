"""Short-lived wishes, one-shot attention and bounded evidence for one bound role."""

from uuid import uuid4

from context.actor_since import ExperienceWindow


_WATCH = ("food_sufficient", "food_in_hand", "partner_seen", "entered_room")
_KEYS = {"notes", "watch", "reflect_after", "pace", "reviewed"}
_PERIODS = {"normal": (60, 120), "curious": (30, 60)}
_HZ = 40


def _validate(update):
    if type(update) is not dict or update.keys() - _KEYS:
        return "invalid_mind"
    notes = update.get("notes", [])
    if (type(notes) is not list or len(notes) > 3
            or any(type(s) is not str or not s.strip() or len(s) > 100 or not s.isprintable() for s in notes)):
        return "invalid_mind_notes"
    watch = update.get("watch", [])
    if (type(watch) is not list or len(watch) > 3 or any(s not in _WATCH for s in watch)
            or len(set(watch)) != len(watch)):
        return "invalid_mind_watch"
    seconds = update.get("reflect_after", 0)
    if type(seconds) is not int or not 0 <= seconds <= 600:
        return "invalid_mind_reflect_after"
    if update.get("pace", "normal") not in ("quiet", "normal", "curious"):
        return "invalid_mind_pace"
    if "reviewed" in update and (type(update["reviewed"]) is not str or not update["reviewed"]):
        return "invalid_mind_reviewed"


def _food_signals(state):
    values = {}
    food, needed = state.get("food"), (state.get("habitat") or {}).get("foodNeeded")
    if type(food) is int and type(needed) is int and food >= 0 and needed >= 0:
        values["food_sufficient"] = food >= needed
    held = state.get("heldEdibleIds")
    if isinstance(held, list) and all(isinstance(item, str) and item.strip() for item in held):
        values["food_in_hand"] = bool(held)
    return values


def _sample(state):
    return tuple(state.get(k) for k in ("slot", "storySession", "room", "epoch", "tick"))


class RoleMind:
    """Owned by a single binding. Only deliver consumes an attention request."""

    def __init__(self):
        self.reset()

    def reset(self):
        self._identity = self._latest = None
        self.notes = self.watch = ()
        self.pace = "normal"
        self._hits = {}
        self._timer = None
        self._start_timer = False
        self._elapsed = 0
        self._history = []
        self._received = self._reviewed = 0
        self._fresh = False
        self._window = ExperienceWindow()
        self.gap()

    def gap(self):
        """Break sample continuity without losing wishes, earned time or pending facts."""
        self._ready = None
        self._signals = {}
        self._window.reset()

    def update(self, mind):
        error = _validate(mind)
        if error:
            return error
        if "reviewed" in mind:
            # A token covers only the prefix that existed when it was issued.
            index = next((i for i, entry in enumerate(self._history) if entry[0] == mind["reviewed"]), None)
            if index is None:
                return "stale_review_id"
            self._reviewed = self._history[index][2]
            del self._history[:index + 1]
            if not self._history:
                self._fresh = False
        if "notes" in mind:
            self.notes = tuple(mind["notes"])
        if "watch" in mind:
            self.watch = tuple(mind["watch"])
            self._hits = {k: v for k, v in self._hits.items() if k in self.watch}
        if "reflect_after" in mind:
            self._timer = mind["reflect_after"] * _HZ or None
            # The actor could have spent time thinking before setting this timer.
            self._start_timer = self._timer is not None
        self.pace = mind.get("pace", self.pace)

    def _hit(self, kind, evidence):
        if kind in self.watch and kind not in self._hits:
            self._hits[kind] = dict(kind=kind, room=evidence["room"], epoch=evidence["epoch"], tick=evidence["tick"])

    def observe(self, state):
        if state and state.get("status") in ("dead", "death_screen", "sleep_screen", "dream_screen", "tip_screen"):
            self.reset()
            return
        if (not state or state.get("status") not in ("ready", "transition", "stunned", "paused")
                or any(type(state.get(k)) is not int for k in ("slot", "storySession", "epoch", "tick"))
                or not state.get("room") and state["status"] != "transition"):
            self.gap()
            return
        current = _sample(state)
        if self._identity is not None and (current[:2] != self._identity or current[-1] < self._latest):
            self.reset()
        self._identity, self._latest = current[:2], current[-1]
        previous, self._ready = self._ready, None
        if state["status"] == "ready":
            self._ready = current
            signals = _food_signals(state)
            if previous and previous[:2] == current[:2] and current[-1] > previous[-1]:
                elapsed = current[-1] - previous[-1]
                self._elapsed += elapsed
                if self._timer is not None and not self._start_timer:
                    self._timer = max(0, self._timer - elapsed)
                for key, value in signals.items():
                    if value and self._signals.get(key) is False:
                        self._hit(key, state)
            self._start_timer = False
            self._signals = signals
        self._window.observe(state, current[:2])
        for row in self._window.finish().get("since", ()):
            if row["kind"] == "partner_seen":
                self._hit("partner_seen", row)
                if self._history:
                    prior = self._history[-1][1]
                    if (prior["kind"] == "partner_seen" and prior["room"] == row["room"]
                            and prior["epoch"] == row["epoch"]):
                        self._history.pop()
            elif row["kind"] == "room_transfer":
                self._hit("entered_room", row)
            if len(self._history) == 6:
                self._history.pop(0)
            self._received += 1
            self._history.append((uuid4().hex, row, self._received))
            self._fresh = True

    def due(self, state):
        # Eligibility only. The caller checks current ownership, safety and priority.
        if not state or state.get("status") != "ready" or self._ready != _sample(state):
            return None
        reasons = [key for key in self.watch if key in self._hits]
        triggered = [dict(self._hits[key]) for key in reasons]
        if self._timer == 0:
            reasons.append("reflect_after")
        if self.pace in _PERIODS:
            early, regular = _PERIODS[self.pace]
            if self._elapsed >= _HZ * (early if self._fresh else regular):
                reasons.append("reflect_on_experience" if self._fresh else "free_reflection")
        if reasons:
            return {"reasons": reasons, **({"triggered": triggered} if triggered else {})}

    def decision(self):
        """An ordinary decision is an opportunity to think, never a review receipt."""
        self._elapsed = 0

    def deliver(self, due):
        if not due:
            return
        for row in due.get("triggered", ()):
            key = row["kind"]
            if key in due["reasons"] and self._hits.get(key) == row:
                del self._hits[key]
                self.watch = tuple(w for w in self.watch if w != key)
        if "reflect_after" in due["reasons"] and self._timer == 0:
            self._timer = None
        self._fresh = False
        self.decision()

    def summary(self):
        result = {}
        if self.notes:
            result["notes"] = list(self.notes)
        if self.watch:
            result["watch"] = list(self.watch)
        if self._timer is not None:
            result["reflect_in"] = (self._timer + _HZ - 1) // _HZ
        if self._history:
            result["experiences"] = [dict(row) for _, row, _ in self._history]
            result["review_id"] = self._history[-1][0]
        # A late acknowledgement must not erase newer coalescing or overflow.
        omitted = self._received - self._reviewed - len(self._history)
        if omitted:
            result["experiences_omitted"] = omitted
        if result or self.pace != "normal":
            result["pace"] = self.pace
        return result
