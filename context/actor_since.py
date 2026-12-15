"""Bounded first-hand facts between role waits, built from validated native samples."""

from context.coop_rain import RAIN_NEAR_TICKS


def _matches(receipt, state, keys):
    return all(type(receipt.get(k)) is type(state[k]) and receipt[k] == state[k] for k in keys)


def _new(receipt, after, now):
    tick = receipt.get("tick")
    return type(tick) is int and after < tick <= now


def _meal(state, after):
    meal = state.get("lastFoodEaten") or {}
    item = meal.get("itemId")
    before, end, observed = meal.get("foodBefore"), meal.get("foodAfter"), state.get("food")
    if (_new(meal, after, state["tick"]) and _matches(meal, state, ("slot", "storySession", "room", "epoch"))
            and isinstance(item, str) and item.strip()
            and all(type(v) is int for v in (before, end, observed)) and 0 <= before < end <= observed):
        return dict(kind="ate", source="native_receipt", tick=meal["tick"], foodBefore=before, foodAfter=end)


def _passage(state, origin, carried, after):
    receipt = state.get("roomTransfer") or {}
    mode, evidence = receipt.get("mode"), receipt.get("evidence")
    # RoomTransferWitness supplies the current role's own native crossing, or
    # corroborates a carried change from both sides when callbacks are absent.
    native = evidence == "native_passage" and mode in ("active", "carried")
    witnessed = (evidence == "carried_room_change" and mode == "carried"
                 and carried is True and state.get("carried") is True)
    if (not (native or witnessed) or not _new(receipt, after, state["tick"])
            or receipt.get("from") != origin or receipt.get("to") != state["room"]
            or not _matches(receipt, state, (k for k in ("slot", "storySession", "epoch") if k in receipt))):
        return None
    row = {"kind": "room_transfer", "source": evidence, "mode": mode, "from": origin,
           "to": state["room"], "tick": receipt["tick"]}
    if type(receipt.get("passageId")) is int and receipt["passageId"] > 0:
        row["passageId"] = receipt["passageId"]
    return row


class ExperienceWindow:
    """Keep at most four chronological facts. Never retain a frame, chat or offer."""

    def __init__(self):
        self.reset()

    def reset(self):
        self.identity = self.latest = self.room_tick = self.room = self.epoch = None
        self.partner = self.carried = None
        self.rows = []
        self.omitted = 0

    def observe(self, state, scope):
        if (scope is None or not state or state.get("status") not in ("ready", "stunned", "transition", "paused")
                or any(type(state.get(k)) is not int for k in ("slot", "storySession", "tick", "epoch"))):
            self.reset()
            return
        identity = scope, state["slot"], state["storySession"]
        now, room = state["tick"], state.get("room")
        if identity != self.identity or now < self.latest:
            self.reset()
        self.identity, self.latest = identity, now
        if not room:
            if state.get("status") == "transition":
                # Arrival may bear this very tick. A transition is not a new room
                # baseline and cannot witness a partner entering the camera.
                self.partner = None
            else:
                self.reset()
            return
        visible = state.get("partnerOnScreen") if state.get("viewRoom") == room else None
        if self.room_tick is not None and now > self.room_tick:
            facts = []
            if room != self.room:
                if entry := _passage(state, self.room, self.carried, self.room_tick):
                    facts.append(entry)
            elif self.epoch == state["epoch"] and self.partner is False and visible is True:
                facts.append(dict(kind="partner_seen", source="witnessed", tick=now))
            if meal := _meal(state, self.room_tick):
                facts.append(meal)
            for row in sorted(facts, key=lambda fact: fact["tick"]):
                if row["kind"] == "partner_seen":
                    for prior in self.rows:
                        if (prior["kind"] == "partner_seen" and prior["room"] == room
                                and prior["epoch"] == state["epoch"]):
                            self.rows.remove(prior)
                            self.omitted += 1
                            break
                self.rows.append(dict(row, room=room, epoch=state["epoch"]))
                if len(self.rows) > 4:
                    self.rows.pop(0)
                    self.omitted += 1
        self.room_tick, self.room, self.epoch = now, room, state["epoch"]
        self.partner, self.carried = visible, state.get("carried")

    def finish(self):
        result = {"since": self.rows} if self.rows else {}
        if self.omitted:
            result["since_omitted"] = self.omitted
        self.rows, self.omitted = [], 0
        return result


def _confirmed_transfer(view):
    scene, body = view.get("scene") or {}, view.get("self") or {}
    actor, room = scene.get("actor"), scene.get("room")
    receipt = body.get("roomTransfer") or {}
    mode, evidence = receipt.get("mode"), receipt.get("evidence")
    if (not actor or not room or scene.get("status") not in ("ready", "stunned")
            or view.get("status") not in ("timeout", "snapshot", "event")
            or any(type(scene.get(k)) is not int for k in ("storySession", "epoch", "tick", "dangerGeneration"))
            or not receipt.get("from") or receipt["from"] == room or receipt.get("to") != room
            or not _new(receipt, -1, scene["tick"])
            or (mode, evidence) not in (("active", "native_passage"), ("carried", "native_passage"),
                                        ("carried", "carried_room_change"))
            or view.get("slot", actor[-1]) != actor[-1] or receipt.get("slot", actor[-1]) != actor[-1]
            or not _matches(receipt, scene, (k for k in ("storySession", "epoch") if k in receipt))):
        return None
    # Never keep a whole response or an extension carrying an unrelated credential.
    allowed = {"mode", "evidence", "tick", "from", "to", "slot", "storySession", "epoch", "passageId", "actionId"}
    if receipt.keys() - allowed:
        return None
    return tuple(actor), scene["storySession"], room, scene["epoch"], scene["dangerGeneration"], dict(receipt)


class TransferEcho:
    """Elide only an already delivered crossing on uneventful role timeouts."""

    def __init__(self):
        self.reset()

    def reset(self):
        self.previous = None

    def project(self, view, scope):
        previous, self.previous = self.previous, None
        result = dict(view)
        key = _confirmed_transfer(view) if scope is not None else None
        if key is None:
            return result
        tick, body = view["scene"]["tick"], view["self"]
        self.previous = scope, key, tick
        rain = (body.get("habitat") or {}).get("rainTicks")
        if (not previous or previous[:2] != (scope, key) or tick < previous[2]
                or view["status"] != "timeout" or view.get("changed") is not False
                or view.get("decision") != "continue" or type(rain) is not int or rain <= RAIN_NEAR_TICKS
                or any(view.get(k) for k in ("since", "since_omitted", "first_playable", "situation_change", "event",
                                             "reason", "notification", "blocker", "handoff", "cycle_offer", "cycleLifecycle",
                                             "pending_chat", "recent_chat", "encounter", "detour", "decisionReason"))
                or any(body.get(k) for k in ("danger", "defenseActive", "capture", "rainCritical", "escape",
                                             "soloCanContinue", "soloCanAbandon", "coopSettlement"))
                or (view.get("goalExecution") or {}).get("status") in ("blocked", "needs_model", "failed")
                or any((view.get("choices") or {}).get(k) for k in ("escape_hatch", "reply_chat", "session"))):
            return result
        result["self"] = {k: v for k, v in body.items() if k != "roomTransfer"}
        return result
