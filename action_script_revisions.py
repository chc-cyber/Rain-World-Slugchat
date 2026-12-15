"""Compare model-authored game scripts using the role's native attempt receipts."""

from copy import deepcopy
from dataclasses import dataclass
from math import isfinite
from struct import pack, unpack
from uuid import uuid4


MAX_REVISIONS = 6
_POSITION_FIELDS = ("x", "y", "footX", "footY")
_MOTION_FIELDS = ("vx", "vy")
_POSTURE_FIELDS = ("bodyMode", "animation", "grounded", "groundedBoth", "standing", "facing", "jumpStun", "jumpCharge")
_TERMINAL = ("succeeded", "failed", "interrupted")
_NATIVE_GOALS = ("hit_enemy", "ate_fly", "arrive_room")


def _scope(frame):
    habitat = frame.get("habitat") or {}
    return (frame.get("slot"), frame.get("room"), frame.get("epoch"), frame.get("storySession"),
            habitat.get("campaign", frame.get("soloCampaign")), habitat.get("saveSlot", frame.get("soloSaveSlot")),
            habitat.get("seed", frame.get("soloSeed")), habitat.get("cycle"))


def _environment(frame):
    danger = frame.get("danger") or {}
    held = frame.get("heldItems") or ()
    return (frame.get("dangerGeneration"), tuple(danger.get(key) for key in ("episode", "creatureId", "level", "visible")),
            frame.get("food"), tuple((item.get("hand"), item.get("itemId")) for item in held))


def _number(value):
    return type(value) is int or type(value) is float and isfinite(value)


def _native_body(frame):
    return (isinstance(frame, dict) and all(_number(frame.get(key)) for key in (*_POSITION_FIELDS, *_MOTION_FIELDS))
            and isinstance(frame.get("bodyMode"), str) and isinstance(frame.get("animation"), str)
            and all(type(frame.get(key)) is bool for key in ("grounded", "groundedBoth", "standing")))


def _condition(data):
    if not isinstance(data, dict) or not isinstance(data.get("kind"), str) or not data["kind"]:
        raise ValueError("action_script_success_required")
    condition = deepcopy({key: value for key, value in data.items() if value is not None})
    if "x" in condition or "y" in condition:
        condition.setdefault("tolerance", 20)
    for key in ("x", "y", "tolerance"):
        if key in condition:
            value = condition[key]
            if not _number(value) or abs(value) > 100_000:
                raise ValueError("invalid_action_script_success")
            # The game bridge represents coordinates as System.Single.
            condition[key] = unpack("f", pack("f", value))[0]
    return condition


def _distance(frame, condition):
    axes = [(axis, rear) for axis, rear in (("x", "footX"), ("y", "footY")) if _number(condition.get(axis))]
    if not axes:
        return None
    return max(max(abs(frame[axis] - condition[axis]), abs(frame[rear] - condition[axis])) for axis, rear in axes)


def _inventory(frame):
    items = frame.get("heldItems")
    if items is None:
        return None
    return tuple(item.get("itemId") if isinstance(item, dict) else item for item in items)


def _target_position(frame, condition):
    field = {"hit_enemy": "creatureId", "ate_fly": "itemId"}.get(condition["kind"])
    if field is None:
        return None
    key = condition["targetId" if field == "creatureId" else "itemId"]
    for mark in (frame.get("habitat") or {}).get("visible") or ():
        if mark.get(field) == key and all(_number(mark.get(axis)) for axis in ("x", "y")):
            return mark["x"], mark["y"]
    return None


def _event_time(event, first_tick, last_tick):
    tick = event.get("tick")
    return type(tick) is int and first_tick <= tick <= last_tick


def _actor_event(event, receipt):
    return (type(event.get("slot")) is int and type(event.get("epoch")) is int and
            all(event.get(key) == receipt[key] for key in ("slot", "epoch", "room")))


def _script_input(event, actions, steps, button=None):
    action = event.get("action")
    if type(action) is not int or action not in actions:
        return False
    index = actions[action]
    return button is None or steps[index].get(button) is True


def _arrived_frame(frame, attempt, receipt):
    return (attempt.success["targetRoom"] != attempt.scope[1] and type(frame.get("slot")) is int and
            frame["slot"] == attempt.scope[0] and frame.get("storySession") == attempt.scope[3] and
            frame.get("room") == attempt.success["targetRoom"] and frame.get("status") == "ready" and
            type(frame.get("epoch")) is int and frame["epoch"] > attempt.scope[2] and
            type(frame.get("tick")) is int and frame["tick"] >= receipt["endTick"])


def _event(record, field):
    value = record.get(field)
    return value if isinstance(value, dict) else {}


def _goal_confirmed(receipt, condition, actions, steps):
    evidence = _event(receipt, "evidence")
    first_tick, end_tick = receipt["startTick"], receipt["endTick"]
    kind = condition["kind"]
    if kind == "hit_enemy":
        launch, hit = _event(evidence, "throw"), _event(evidence, "hit")
        throw_id = launch.get("id")
        return (launch.get("kind") == "thrown" and hit.get("kind") == "hit" and
                hit.get("targetId") == condition["targetId"] and type(throw_id) is int and throw_id > 0 and
                launch.get("throwId") == hit.get("throwId") == throw_id and
                type(hit.get("id")) is int and hit["id"] > throw_id and
                _script_input(launch, actions, steps, "toss") and launch["action"] == hit.get("action") and
                bool(launch.get("itemId")) and launch["itemId"] == hit.get("itemId") and
                _actor_event(launch, receipt) and _actor_event(hit, receipt) and
                _event_time(launch, first_tick + 1, end_tick) and _event_time(hit, launch["tick"], end_tick))
    if kind == "ate_fly":
        food = _event(evidence, "food")
        before, after = food.get("foodBefore"), food.get("foodAfter")
        return (food.get("creatureType") == "Fly" and food.get("itemId") == condition["itemId"] and
                _script_input(food, actions, steps, "pickup") and _actor_event(food, receipt) and
                _event_time(food, first_tick + 1, end_tick) and type(before) is int and type(after) is int and
                0 <= before < after)
    entry, arrival = _event(evidence, "entry"), _event(evidence, "arrival")
    passage = entry.get("id")
    axes = tuple(entry.get(key) for key in ("inputX", "inputY", "inwardX", "inwardY"))
    return (entry.get("kind") == arrival.get("kind") == "exit" and type(passage) is int and passage > 0 and
            entry.get("room") == receipt["room"] and arrival.get("room") == condition["targetRoom"] and
            entry.get("carried") is False and arrival.get("carried") is False and
            entry.get("tileX") == condition["mouthX"] and entry.get("tileY") == condition["mouthY"] and
            all(type(axis) is int and -1 <= axis <= 1 for axis in axes) and axes[0] * axes[2] + axes[1] * axes[3] > 0 and
            _script_input(entry, actions, steps) and entry["action"] == arrival.get("action") and
            arrival.get("id") == passage and _event_time(entry, first_tick, end_tick) and
            _event_time(arrival, entry["tick"] + 1, end_tick))


def _objective_confirmed(frame, condition, distance, applied_actions, first_tick, end_tick):
    kind = condition["kind"]
    if distance is not None and distance > condition["tolerance"]:
        return False
    if kind == "settled_at" and (motion := frame.get("nativeMotion")) is not None:
        settled_tick = motion.get("settledTick")
        if (motion.get("action") not in applied_actions or motion.get("support") != "floor" or
                type(settled_tick) is not int or not first_tick < settled_tick <= end_tick):
            return False
    if kind in ("settled_at", "floor", "grounded"):
        return frame["grounded"]
    if kind == "held_item":
        return bool(condition.get("itemId")) and condition["itemId"] in (_inventory(frame) or ())
    return True


@dataclass
class _Attempt:
    id: str
    parent: str | None
    revision: int
    scope: tuple
    environment: tuple
    tick: int
    steps: list
    success: dict
    target_position: tuple | None = None
    native: dict | None = None
    rank: tuple | None = None


class ActionScriptRevisions:
    """One bounded revision sequence per role MCP session."""

    def __init__(self):
        self._attempts = []
        self._pending = None
        self._best = None

    @staticmethod
    def _header(attempt):
        return {"attempt": attempt.id, "revision": attempt.revision, "parent": attempt.parent,
                "success": deepcopy(attempt.success)}

    def begin(self, before, *, steps, success=None, previous_attempt=None):
        if self._pending is not None:
            raise ValueError("action_script_already_running")
        scope = _scope(before)
        if (scope[0] not in (1, 2, 3, 4) or not scope[1] or type(scope[2]) is not int or
                type(scope[3]) is not int or type(before.get("tick")) is not int):
            raise ValueError("action_script_scene_unavailable")
        if (not isinstance(steps, list) or not 1 <= len(steps) <= 8 or
                any(not isinstance(step, dict) or type(step.get("frames")) is not int or
                    not 1 <= step["frames"] <= 40 for step in steps) or sum(step["frames"] for step in steps) > 120):
            raise ValueError("invalid_action_script_steps")
        if previous_attempt is None:
            effective = _condition(success)
            self._attempts.clear()
            self._best = None
        else:
            if not self._attempts or previous_attempt != self._attempts[-1].id:
                raise ValueError("action_script_parent_not_latest")
            if len(self._attempts) >= MAX_REVISIONS:
                raise ValueError("action_script_revision_limit")
            previous = self._attempts[-1]
            effective = previous.success
            returned_to_origin = (effective["kind"] == "arrive_room" and scope[:2] == previous.scope[:2] and
                                  scope[2] > previous.scope[2] and scope[3:] == previous.scope[3:])
            if scope != previous.scope and not returned_to_origin:
                raise ValueError("action_script_revision_scope_changed")
            if success is not None and _condition(success) != effective:
                raise ValueError("action_script_success_changed")
        attempt = _Attempt(uuid4().hex, previous_attempt, len(self._attempts) + 1, scope, _environment(before),
                           before["tick"], deepcopy(steps), deepcopy(effective), _target_position(before, effective))
        self._pending = attempt
        return self._header(attempt)

    def finish(self, attempt, *, receipt, after=None, native_id=None):
        current = self._take(attempt)
        current.native = deepcopy(receipt) if isinstance(receipt, dict) else None
        progress, reason = self._evidence(current, after, native_id)
        native = current.native or {}
        status = native.get("status")
        result = status if status in ("failed", "interrupted") or status == "succeeded" and current.rank is not None else "inconclusive"
        comparison, comparable, compared_to = self._compare(current)
        if comparison == "inconclusive" and reason is None:
            reason = "initial_setup_not_matched"
        return self._record(current, result, native.get("reason"), progress, reason, comparison, comparable, compared_to)

    def abort(self, attempt, reason):
        current = self._take(attempt)
        return self._record(current, "interrupted", reason, None, "native_evidence_missing", "inconclusive", False, None)

    def _take(self, attempt):
        if self._pending is None or self._pending.id != attempt:
            raise ValueError("action_script_attempt_not_active")
        current = self._pending
        self._pending = None
        return current

    @staticmethod
    def _evidence(attempt, after, native_id):
        native = attempt.native or {}
        if (type(native.get("id")) is not int or native["id"] <= 0 or
                native_id is not None and native["id"] != native_id or native.get("status") not in _TERMINAL):
            return None, "native_receipt_unavailable"
        if tuple(native.get(field) for field in ("slot", "room", "epoch", "storySession")) != attempt.scope[:4]:
            return None, "native_scope_changed"
        succeeded = native["status"] == "succeeded"
        arrived = succeeded and attempt.success["kind"] == "arrive_room"
        if (echo := native.get("successCondition")) is not None:
            try:
                if _condition(echo) != attempt.success:
                    return None, "native_success_condition_changed"
            except ValueError:
                return None, "native_success_condition_changed"
        if (type(native.get("startTick")) is not int or type(native.get("endTick")) is not int or
                not attempt.tick <= native["startTick"] < native["endTick"] or
                not all(_native_body(native.get(key)) for key in ("start", "end"))):
            return None, "native_body_evidence_incomplete"
        role, room = attempt.scope[:2]
        start, end = native["start"], native["end"]
        if (start.get("slot", role) != role or start.get("room", room) != room or
                start.get("epoch", attempt.scope[2]) != attempt.scope[2] or
                start.get("storySession", attempt.scope[3]) != attempt.scope[3]):
            return None, "native_scope_changed"
        if arrived:
            if (not _arrived_frame(end, attempt, native) or end["tick"] != native["endTick"] or
                    after is None or not _arrived_frame(after, attempt, native) or after["epoch"] != end["epoch"] or
                    _scope(after)[4:] != attempt.scope[4:]):
                return None, "native_scope_changed"
        elif (end.get("slot", role) != role or end.get("room", room) != room or
              end.get("epoch", attempt.scope[2]) != attempt.scope[2] or
              end.get("storySession", attempt.scope[3]) != attempt.scope[3] or
              after is not None and (_scope(after) != attempt.scope or after.get("status") != "ready")):
            return None, "native_scope_changed"
        records = native.get("steps")
        if not isinstance(records, list) or len(records) != len(attempt.steps):
            return None, "native_steps_incomplete"
        applied_actions = {}
        total_frames = completed = 0
        for index, record in enumerate(records):
            if not isinstance(record, dict) or record.get("index") != index:
                return None, "native_step_identity_invalid"
            frames, action = record.get("appliedFrames"), record.get("action")
            if type(frames) is not int or frames < 0 or frames > attempt.steps[index]["frames"]:
                return None, "native_applied_frames_invalid"
            if frames:
                if type(action) is not int or action <= 0 or action in applied_actions:
                    return None, "native_step_identity_invalid"
                applied_actions[action] = index
            if record.get("status") == "completed":
                if not frames:
                    return None, "native_steps_incomplete"
                completed += 1
            total_frames += frames
        progress = {"completedSteps": completed, "appliedFrames": total_frames}
        if native["status"] == "interrupted":
            return progress, "native_attempt_interrupted"
        if not total_frames:
            return progress, "no_native_inputs_applied"
        kind = attempt.success["kind"]
        if arrived:
            entry = _event(_event(native, "evidence"), "entry")
            entering_action = entry.get("action")
            if type(entering_action) is not int or entering_action not in applied_actions:
                return progress, "native_passage_step_missing"
            entering_step = applied_actions[entering_action]
            if (any(record.get("status") != "completed" for record in records[:entering_step + 1]) or
                    any(record.get("status") != "skipped" or record["appliedFrames"] for record in records[entering_step + 1:])):
                return progress, "native_passage_step_sequence_invalid"
        elif succeeded and kind in _NATIVE_GOALS:
            if (not completed or any(record.get("status") != "completed" for record in records[:completed]) or
                    any(record.get("status") != "skipped" or record["appliedFrames"] for record in records[completed:])):
                return progress, "native_goal_step_sequence_invalid"
        if type(native.get("success")) is not bool or native["success"] != succeeded or (
                succeeded and kind not in _NATIVE_GOALS and completed != len(records)):
            return progress, "native_success_unconfirmed"
        distance = _distance(native["end"], attempt.success)
        if distance is not None:
            progress["targetDistance"] = distance
        if succeeded and not (_goal_confirmed(native, attempt.success, applied_actions, attempt.steps)
                              if kind in _NATIVE_GOALS else
                              _objective_confirmed(end, attempt.success, distance, applied_actions,
                                                   native["startTick"], native["endTick"])):
            return progress, "native_target_not_met"
        # Completion counts are diagnostic. A revision can split the same movement into more steps.
        attempt.rank = (int(succeeded), distance)
        return progress, None

    @staticmethod
    def _same_start(first, other):
        if first.rank is None or other.rank is None or first.environment != other.environment:
            return False
        a, b = first.native["start"], other.native["start"]
        inventory_a, inventory_b = _inventory(a), _inventory(b)
        target_a, target_b = first.target_position, other.target_position
        target_comparable = (target_a == target_b if target_a is None or target_b is None else
                             all(abs(p - q) <= 20 for p, q in zip(target_a, target_b)))
        return (target_comparable and all(a.get(key) == b.get(key) for key in _POSTURE_FIELDS)
                and (inventory_a is None or inventory_b is None or inventory_a == inventory_b)
                and all(abs(a[key] - b[key]) <= 4 for key in _POSITION_FIELDS)
                and all(abs(a[key] - b[key]) <= 1 for key in _MOTION_FIELDS))

    def _compare(self, current):
        if current.rank is None:
            return "inconclusive", False, None
        baseline = next((attempt for attempt in self._attempts if attempt.rank is not None), None)
        if baseline is None:
            if current.rank[0]:
                self._best = current
            return "baseline", True, None
        if not self._same_start(baseline, current):
            return "inconclusive", False, None
        previous = self._attempts[-1]
        compared = previous if self._same_start(previous, current) else baseline
        outcome, distance = current.rank
        prior_outcome, prior_distance = compared.rank
        if outcome != prior_outcome:
            comparison = "improved" if outcome else "regressed"
        elif not outcome and distance is not None and prior_distance is not None and abs(distance - prior_distance) > 2:
            comparison = "improved" if distance < prior_distance else "regressed"
        else:
            comparison = "unchanged"
        if outcome and self._best is None:
            self._best = current
        return comparison, True, compared.id

    def _record(self, current, result, reason, progress, comparison_reason, comparison, comparable, compared_to):
        self._attempts.append(current)
        best = self._best
        return {**self._header(current), "result": result, "reason": reason, "comparison": comparison,
                "comparisonReason": comparison_reason, "comparable": comparable, "comparedTo": compared_to,
                "bestAttempt": best.id if best is not None else None,
                "bestScript": deepcopy(best.steps) if best is not None else None,
                "canRevise": len(self._attempts) < MAX_REVISIONS, "remainingRevisions": MAX_REVISIONS - len(self._attempts),
                "native": deepcopy(current.native), "progress": progress}
