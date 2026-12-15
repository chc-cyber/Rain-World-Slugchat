"""Retain sampled facts, native encounter events and terminal goal receipts."""

import re
from collections import OrderedDict, deque
from dataclasses import dataclass, field
from time import monotonic_ns, time_ns

from actor_session import ActorSessionIdentity, actor_goal_profile
from context.actor_payload import fields
from input_receipt import scoped_input
from threat_state import (counter_decision_summary, counter_details, counter_outcome_summary, counter_rejection,
                          counter_rejection_summary)


ACTOR_LIMIT = 8
ROW_LIMIT = 480
TERMINAL_LIMIT = 32
ARCHIVE_LIMIT = 4
ENCOUNTER_LIMIT = 256
ENCOUNTER_STREAM_LIMIT = 4
TERMINAL_STATUSES = frozenset(("succeeded", "blocked", "interrupted", "cancelled", "failed"))
FRAME_FIELDS = ("room", "viewRoom", "slot", "epoch", "tick", "storySession", "actionRevision", "dangerGeneration",
                "status", "x", "y", "footX", "footY", "vx", "vy", "animation", "bodyMode", "grounded", "carried",
                "defenseActive", "intent", "navigation", "food", "jumpStun", "submersion", "breathControl")
INPUT_FIELDS = ("action", "source", "reason", "x", "y", "jump", "pickup", "toss", "tick", "dangerGeneration")
STARTUP_FIELDS = ("room", "viewRoom", "slot", "epoch", "tick", "gamePid", "monotonicNs")
OWNED_INPUT_SOURCES = frozenset(("command", "flat_floor", "corridor", "maneuver"))
ENCOUNTER_FIELDS = ("seq", "kind", "storySession", "slot", "room", "epoch", "tick", "status", "dangerGeneration",
                    "monotonicTicks", "detectionSeq", "detectionTick", "detectionMonotonicTicks", "reason", "threatId",
                    "distanceStartTick", "startDistance", "distance", "distanceGain", "actorX", "actorY", "episode")
DANGER_FIELDS = ("episode", "level", "reason", "creature", "creatureId", "x", "y", "visible", "blocksRoute",
                 "lastSeenTick", "beamExitBlocked")
CAPTURE_FIELDS = ("victimId", "captorId", "slot", "creature", "x", "y")
ROUTE_HAZARD_FIELDS = ("reason", "kind", "creatureId", "tileX", "tileY", "segmentIndex", "atTick", "action",
                       "airborne", "finishAirborneEdge")
INPUT_KINDS = frozenset(("defense_input", "blocked_input", "route_recovery_input", "self_rescue_input"))
STREAM_NAME = re.compile(r"[-.A-Za-z0-9_]{1,96}")


def elapsed_observed_ms(start, end):
    return round((end["monotonicNs"] - start["monotonicNs"]) / 1e6, 2)


def actor_key(identity):
    actor = ActorSessionIdentity.from_actor(identity)
    return tuple(actor.actor) if actor is not None else None


def incident_actor(state):
    slot = state.get("slot")
    if actor := actor_goal_profile(state):
        return actor_key(actor)
    if state.get("sessionMode") in (None, "story") and slot == 1 and state.get("soloAvailable"):
        return actor_key([state.get(key) for key in ("soloCampaign", "soloSaveSlot", "soloSeed")] + [slot])
    return None


def encounter_actor(state):
    identity = incident_actor(state)
    if identity is not None:
        return identity
    if state.get("sessionMode") == "sandbox":
        return None
    current = state.get("storySession")
    solo_story = state.get("soloPreviousStorySession")
    if state.get("slot") == 1 and type(solo_story) is int and current in (solo_story, solo_story + 1):
        return actor_key([state.get(key) for key in ("soloCampaign", "soloSaveSlot", "soloSeed")] + [1])
    settlement = state.get("coopSettlement")
    coop_story = settlement.get("storySession") if isinstance(settlement, dict) else None
    if type(coop_story) is int and current in (coop_story, coop_story + 1):
        return actor_key([settlement.get(key) for key in ("campaign", "saveSlot", "seed")] + [state.get("slot")])
    return None


def bindable_p1_actor(state):
    """Recognize the authenticated native observation that permits attaching to P1."""
    ticket = state.get("soloRebind")
    if (state.get("status") != "no_p2" or state.get("slot") != 2
            or state.get("menuSoloAuthorized") is not True or state.get("soloAvailable") is not True
            or any(type(state.get(key)) is not int for key in ("storySession", "epoch", "tick"))
            or ticket and ticket.get("status") != "available"):
        return None
    return actor_key([state.get(key) for key in ("soloCampaign", "soloSaveSlot", "soloSeed")] + [1])


def encounter_cursor(cursor):
    if cursor is None:
        return None, 0
    stream, _, sequence = cursor.rpartition(":")
    if not STREAM_NAME.fullmatch(stream) or len(sequence) > 19 or not sequence.isascii() or not sequence.isdecimal():
        raise ValueError("invalid_encounter_cursor")
    after = int(sequence)
    if after > 2**63 - 1:
        raise ValueError("invalid_encounter_cursor")
    return stream, after


def encounter_event(row, *, slot, story, frequency):
    """Use native timestamps and only claim a final input when its receipt matches the event."""
    if (not isinstance(row, dict) or type(row.get("storySession")) is not int or not 0 <= row["storySession"] <= story
            or type(row.get("slot")) is not int or row["slot"] != slot or not isinstance(row.get("kind"), str)
            or row["kind"] in ("opportunity", "directive")
            or any(type(row.get(key)) is not int for key in ("seq", "epoch", "tick", "monotonicTicks"))):
        return None
    result = fields(row, ENCOUNTER_FIELDS)
    for key, names in (("danger", DANGER_FIELDS), ("routeHazard", ROUTE_HAZARD_FIELDS)):
        if isinstance(row.get(key), dict):
            result[key] = fields(row[key], names)
    capture = row.get("capture")
    if isinstance(capture, dict):
        # A release can carry the preceding grasp as evidence of what ended.
        grip = capture.get("self", capture)
        if isinstance(grip, dict):
            result["capture"] = {"self": fields(grip, CAPTURE_FIELDS)}
    result["evidence"] = "native_observation"
    applied = row.get("appliedInput")
    scope = ("slot", "storySession", "room", "epoch", "tick", "dangerGeneration")
    matched = isinstance(applied, dict) and all(key in row and key in applied and row[key] == applied[key] for key in scope)
    if row["kind"] in ("counter_decision", "counter_attempt"):
        details = counter_details(row)
        key = "counterDecision" if row["kind"] == "counter_decision" else "counter"
        if key not in details or details[key].get("targetId") != row.get("threatId"):
            return None
        result[key] = details[key]
        if (key == "counter" and matched and applied.get("source") == "defensive_counter"
                and applied.get("toss") is True and details[key].get("inputTick") == row["tick"]):
            result["appliedInput"] = fields(applied, INPUT_FIELDS)
            if details[key].get("phase") == "input_consumed":
                result["evidence"] = "native_final"
    if row["kind"] == "clear":
        if rejection := counter_rejection(row, row.get("lastCounterRejection"), row.get("threatId"), row.get("episode")):
            result["lastCounterRejection"] = rejection
    if row["kind"] in INPUT_KINDS:
        if not matched:
            return None
        moving = any(applied.get(key) for key in ("x", "y", "jump", "pickup", "toss"))
        hazard = result.get("routeHazard") or {}
        witnessed = {
            "defense_input": applied.get("source") in ("defense", "defensive_counter") and moving,
            "blocked_input": applied.get("reason") == "route_hazard_blocked" and not moving,
            "route_recovery_input": applied.get("source") == "route_recovery" and applied.get("reason") == "route_air_steering"
            and type(applied.get("x")) is int and applied["x"] in (-1, 1)
            and hazard.get("airborne") is True and hazard.get("finishAirborneEdge") is False,
            "self_rescue_input": applied.get("source") == "self_rescue" and applied.get("toss") is True
            and applied.get("reason") == "native_grasp_release",
        }
        if not witnessed[row["kind"]]:
            return None
        result["appliedInput"] = fields(applied, INPUT_FIELDS)
        result["evidence"] = "native_final"
        if type(row.get("detectionTick")) is int and 0 <= row["detectionTick"] <= row["tick"]:
            result["responseTicks"] = row["tick"] - row["detectionTick"]
        detected = row.get("detectionMonotonicTicks")
        if type(detected) is int and 0 < detected <= row["monotonicTicks"]:
            result["responseMs"] = round((row["monotonicTicks"] - detected) * 1000 / frequency, 3)
    return result


def encounter_summary(event):
    """Project material counter outcomes for normal play without changing the diagnostic history."""
    kind = event["kind"]
    if kind in ("counter_decision", "counter_attempt"):
        key = "counterDecision" if kind == "counter_decision" else "counter"
        receipt = (counter_decision_summary(event.get(key)) if kind == "counter_decision"
                   else counter_outcome_summary(event.get(key)))
        if receipt is None:
            return None
        return {**fields(event, ("seq", "kind", "storySession", "slot", "room", "epoch", "tick",
                                 "dangerGeneration", "episode", "evidence")), key: receipt}
    if rejection := counter_rejection_summary(event.get("lastCounterRejection")):
        return {**event, "lastCounterRejection": rejection}
    return event


@dataclass
class EncounterHistory:
    frequency: int
    story: int
    rows: dict = field(default_factory=dict)
    latest: int = 0

    def ingest(self, rows, latest):
        self.latest = max(self.latest, latest)
        for row in rows:
            self.rows.setdefault(row["seq"], row)
        if len(self.rows) > ENCOUNTER_LIMIT:
            for seq in sorted(self.rows)[:-ENCOUNTER_LIMIT]:
                del self.rows[seq]

    def after(self, sequence, limit, watermark):
        rows = [row for seq, row in sorted(self.rows.items()) if sequence < seq <= watermark]
        dropped = bool(rows and rows[0]["seq"] > sequence + 1)
        # Stop at a hole so the next cursor always exposes any lost interval.
        end = next((i for i in range(1, min(len(rows), limit)) if rows[i]["seq"] != rows[i - 1]["seq"] + 1),
                   limit)
        return rows[:end], dropped


@dataclass
class ActorTimeline:
    rows: deque = field(default_factory=lambda: deque(maxlen=ROW_LIMIT))
    terminals: OrderedDict = field(default_factory=OrderedDict)
    archives: OrderedDict = field(default_factory=OrderedDict)
    encounters: OrderedDict = field(default_factory=OrderedDict)
    story_startups: OrderedDict = field(default_factory=OrderedDict)
    last_sample: tuple | None = None
    dropped: int = 0

    def startup_for(self, story, game_pid):
        startup = self.story_startups.get(story)
        previous = (startup or {}).get("gamePid")
        if startup is None or previous is not None and game_pid is not None and previous != game_pid:
            startup = self.story_startups[story] = {}
            self.story_startups.move_to_end(story)
            if len(self.story_startups) > ARCHIVE_LIMIT + 1:
                self.story_startups.popitem(last=False)
        if game_pid is not None:
            startup["gamePid"] = game_pid
        return startup

    def observe_bindable(self, state, game_pid):
        startup = self.startup_for(state["storySession"], game_pid)
        if "firstReadyObserved" not in startup and "firstBindableObserved" not in startup:
            startup["firstBindableObserved"] = {**fields(state, STARTUP_FIELDS), "monotonicNs": monotonic_ns()}
            if game_pid is not None:
                startup["firstBindableObserved"]["gamePid"] = game_pid

    def observe_startup(self, row):
        """Keep first sampled startup milestones across ring rollover."""
        if (row.get("slot") != 1 or row.get("status") != "ready" or row.get("carried")
                or not row.get("room") or type(row.get("storySession")) is not int or type(row.get("tick")) is not int):
            return
        startup = self.startup_for(row["storySession"], row.get("gamePid"))
        if "firstReadyObserved" not in startup:
            ready = startup["firstReadyObserved"] = fields(row, STARTUP_FIELDS)
            if (bindable := startup.get("firstBindableObserved")) and bindable["tick"] <= ready["tick"]:
                startup["bindableToReadyObservedMs"] = elapsed_observed_ms(bindable, ready)
        ready = startup["firstReadyObserved"]
        applied = row.get("appliedInput") or {}
        if (row["tick"] < ready["tick"] or row.get("inputEvidence") != "native_final"
                or applied.get("source") not in OWNED_INPUT_SOURCES or type(applied.get("action")) is not int
                or applied.get("dangerGeneration") != row.get("dangerGeneration")):
            return
        moving = bool(applied.get("x") or applied.get("y") or applied.get("jump"))
        pickup, toss = applied.get("pickup") is True, applied.get("toss") is True
        milestones = {}
        if moving or pickup or toss:
            milestones["firstGoalInputObserved"] = "readyToInputObservedMs"
        if moving:
            milestones["firstGoalMovementObserved"] = "readyToMovementObservedMs"
        if pickup and not moving and not toss:
            milestones["firstGoalPickupOnlyObserved"] = "readyToPickupOnlyObservedMs"
        pending = milestones.keys() - startup.keys()
        if not pending:
            return

        for issued in reversed(self.rows):
            if issued["monotonicNs"] < ready["monotonicNs"]:
                break
            if (issued.get("event") == "command_accepted" and issued.get("goalId") and
                    issued.get("action") == applied["action"] and issued.get("tick", -1) <= row["tick"] and
                    all(issued.get(key) == row.get(key) for key in ("storySession", "slot", "epoch", "room", "dangerGeneration"))):
                sample = {**fields(row, STARTUP_FIELDS), "goalId": issued["goalId"], "appliedInput": applied}
                elapsed = elapsed_observed_ms(ready, sample)
                for milestone in pending:
                    startup[milestone] = sample
                    startup[milestones[milestone]] = elapsed
                return

    def freeze(self, story):
        if story in self.archives:
            return
        rows = deque((row for row in self.rows if row.get("storySession") == story), maxlen=ROW_LIMIT)
        if rows:
            self.archives[story] = rows
            if len(self.archives) > ARCHIVE_LIMIT:
                self.archives.popitem(last=False)


class IncidentTimeline:
    def __init__(self):
        self.actors = OrderedDict()

    def _timeline(self, identity):
        identity = actor_key(identity)
        if identity is None:
            return None
        if (result := self.actors.get(identity)) is None:
            result = self.actors[identity] = ActorTimeline()
        self.actors.move_to_end(identity)
        if len(self.actors) > ACTOR_LIMIT:
            self.actors.popitem(last=False)
        return result

    def record(self, identity, event, state=None, **details):
        timeline = self._timeline(identity)
        if timeline is None:
            return
        if len(timeline.rows) == ROW_LIMIT:
            timeline.dropped += 1
        row = {"event": event, "wallNs": time_ns(), "monotonicNs": monotonic_ns(),
               **fields(state or {}, FRAME_FIELDS), **details}
        if event == "observation":
            timeline.observe_startup(row)
        timeline.rows.append(row)
        if event == "goal_lifecycle" and details.get("lifecycle", {}).get("phase") == "terminal":
            if (archive := timeline.archives.get(row.get("storySession"))) is not None:
                archive.append(row)

    def observe(self, state, *, game_pid=None):
        if identity := bindable_p1_actor(state):
            self._timeline(identity).observe_bindable(state, game_pid)
        identity = incident_actor(state)
        if identity is None:
            return
        timeline = self._timeline(identity)
        receipt = scoped_input(state)
        final = (tuple(receipt.get(key) for key in INPUT_FIELDS)
                 if receipt and state.get("appliedInputFinal") is True else None)
        previous = timeline.last_sample
        if previous and previous[-1] is not None and game_pid is not None and previous[-1] != game_pid:
            previous = None
        known_pid = game_pid if game_pid is not None or previous is None else previous[-1]
        sample = tuple(state.get(key) for key in ("storySession", "epoch", "tick", "status", "dangerGeneration"))
        sample += (final, known_pid)
        if previous and sample[:-1] == previous[:-1]:
            if game_pid is not None:
                timeline.last_sample = sample
            return
        if previous and sample[0] != previous[0]:
            timeline.freeze(previous[0])
        if previous and sample[:2] == previous[:2] and sample[2] is not None and previous[2] is not None:
            if sample[2] < previous[2]:
                return
        timeline.last_sample = sample
        detail = fields(state.get("habitat") or {}, ("cycle", "rainTicks"))
        if game_pid is not None:
            detail["gamePid"] = game_pid
        if receipt:
            detail["appliedInput" if state.get("appliedInputFinal") is not False else "reportedInput"] = fields(receipt, INPUT_FIELDS)
            detail["inputEvidence"] = ("native_final" if state.get("appliedInputFinal") is True else "bridge_report")
        elif "appliedInput" not in state and type(state.get("lastApplied")) is int:
            detail["legacyLastApplied"] = state["lastApplied"]
        if danger := state.get("danger"):
            detail["danger"] = fields(danger, DANGER_FIELDS)
        if escape := state.get("escape"):
            detail["escape"] = fields(escape, ("phase", "reason", "episode", "lastProgressTick", "targetX", "targetY"))
        if grip := (state.get("capture") or {}).get("self"):
            detail["capture"] = {"self": fields(grip, CAPTURE_FIELDS)}
        detail.update(fields(state, ("beamAscent", "beamExitBlock", "flatFloor")))
        loss = sample[3] in ("dead", "death_screen")
        new_status = not previous or sample[0] != previous[0] or sample[3] != previous[3]
        event = "actor_loss_observed" if loss and new_status else "observation"
        if new_status or (state.get("room") is not None and not loss):
            self.record(identity, event, state, **detail)
        if loss and new_status:
            timeline.freeze(sample[0])

    def ingest_encounters(self, state, wire, *, requested_stream=None, requested_after=0):
        if not isinstance(wire, dict):
            return None
        identity = actor_key([wire.get(key) for key in ("campaign", "saveSlot", "seed", "slot")])
        if identity is None:
            return None
        story, name = wire.get("storySession"), wire.get("stream")
        frequency, oldest, latest = (wire.get(key) for key in ("frequency", "oldest", "latest"))
        if (type(story) is not int or type(state.get("storySession")) is not int
                or story != state["storySession"] or not isinstance(name, str)
                or not STREAM_NAME.fullmatch(name) or type(frequency) is not int or frequency <= 0
                or type(oldest) is not int or type(latest) is not int or not 1 <= oldest <= latest + 1
                or not isinstance(wire.get("events"), list)):
            return None
        if encounter_actor(state) != identity:
            # The death screen can lose habitat metadata. Only use a stream this
            # bridge has already verified for that actor in the same story.
            timeline = self.actors.get(identity)
            history = timeline.encounters.get(name) if timeline else None
            if (state.get("habitat") or state.get("soloCampaign") or state.get("slot") != identity[3]
                    or state.get("status") not in ("dead", "death_screen") or history is None or history.story != story):
                return None
        rows = [encounter_event(row, slot=identity[3], story=story, frequency=frequency) for row in wire["events"]]
        after = requested_after if requested_stream == name and type(requested_after) is int else 0
        first = max(oldest, after + 1)
        if (bool(rows) != (first <= latest)
                or rows and (None in rows or rows[0]["seq"] != first or rows[-1]["seq"] > latest
                             or any(next_row["seq"] != row["seq"] + 1 for row, next_row in zip(rows, rows[1:])))):
            return None
        streams = self._timeline(identity).encounters
        if name not in streams:
            streams[name] = EncounterHistory(frequency, story)
        history = streams[name]
        if history.frequency != frequency:
            return None
        streams.move_to_end(name)
        if len(streams) > ENCOUNTER_STREAM_LIMIT:
            streams.popitem(last=False)
        history.story = max(history.story, story)
        history.ingest(rows, latest)
        return (identity, name), rows[-1]["seq"] if rows else None

    def encounter_page(self, state, scope, previous, after, limit, *, watermark=None, sampled_ticks=None):
        identity, stream = scope
        timeline = self.actors.get(identity)
        if timeline is None or stream not in timeline.encounters:
            return {"status": "unavailable", "reason": "encounter_scope_unavailable", "changed": False}
        history = timeline.encounters[stream]
        latest = history.latest if watermark is None else watermark
        reset = previous is not None and (previous != stream or after > latest)
        if reset:
            after = 0
        rows, dropped = history.after(after, limit, latest)
        if not rows and after < latest and not reset:
            # A delayed reply can precede the oldest row still in the shared cache.
            return {"status": "unavailable", "reason": "encounter_page_unavailable", "changed": False}
        cursor = rows[-1]["seq"] if rows else after
        clock = {}
        if type(sampled_ticks) is int and sampled_ticks > 0:
            clock["sampledMonotonicTicks"] = sampled_ticks
            rows = [
                {**row, "ageAtReadMs": round((sampled_ticks - row["monotonicTicks"]) * 1000 / history.frequency, 3)}
                if 0 <= row["monotonicTicks"] <= sampled_ticks else row
                for row in rows
            ]
        return {"status": "observed", "changed": bool(rows or reset), "actor": list(identity), "storySession": state["storySession"],
                "cursor": f"{stream}:{cursor}", "events": rows, "more": cursor < latest, "dropped": dropped,
                "frequency": history.frequency, **clock, **({"reason": "encounter_cursor_scope_changed"} if reset else {})}

    def retain_terminal(self, goal, lifecycle):
        if not goal or goal.get("status") not in TERMINAL_STATUSES:
            return
        timeline = self._timeline(goal.get("actor"))
        if timeline is None:
            return
        timeline.terminals[goal["goalId"]] = goal, lifecycle
        timeline.terminals.move_to_end(goal["goalId"])
        if len(timeline.terminals) > TERMINAL_LIMIT:
            timeline.terminals.popitem(last=False)

    def terminal(self, identity, goal_id):
        timeline = self.actors.get(actor_key(identity))
        return timeline.terminals.get(goal_id) if timeline else None

    def window(self, identity, story_session, start, end, limit):
        timeline = self.actors.get(actor_key(identity))
        if timeline is None:
            return {"rows": [], "limited": False}
        archive = timeline.archives.get(story_session)
        source = archive if archive is not None else timeline.rows
        rows = [row for row in source if row.get("storySession") == story_session and
                (start is None or row.get("tick") is not None and row["tick"] >= start) and
                (end is None or row.get("tick") is not None and row["tick"] <= end)]
        startup = timeline.story_startups.get(story_session)
        return {"rows": rows[-limit:], "limited": len(rows) > limit, "retentionDrops": timeline.dropped,
                "archived": archive is not None, **({"storyStartup": startup.copy()} if startup else {})}
