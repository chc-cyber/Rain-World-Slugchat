"""Remember bounded navigation scripts with an actual two-body landing receipt."""

from contextlib import closing
import json
from math import isfinite
from pathlib import Path
import sqlite3

from action_script import ActionScriptCondition, ActionScriptStep
from action_script_revisions import ActionScriptRevisions
from input_receipt import input_keys
from support_graph import CameraTerrain, current_support
from ledge_navigation import FLOOR_HEIGHT, TILE
from navigation_feedback import breakpoint_departure


_DATABASE = "rsi-navigation.sqlite3"
_MAX_SAMPLES = 96
_MAX_TILE_GAP = 12
_SCOPE = ("slot", "room", "epoch", "storySession")
_POSITION = ("x", "y", "footX", "footY")
_VELOCITY = ("vx", "vy")
_POSTURE = ("bodyMode", "animation", "grounded", "groundedBoth", "standing", "facing", "jumpCharge", "jumpStun")


def _number(value):
    return type(value) is int or type(value) is float and isfinite(value)


def _identity(state):
    habitat = state.get("habitat") or {}
    campaign, save, seed = (habitat.get(key) for key in ("campaign", "saveSlot", "seed"))
    slot = state.get("slot")
    if (isinstance(campaign, str) and campaign and type(save) is int and save >= 0 and type(seed) is int
            and type(slot) is int and 1 <= slot <= 4):
        return campaign, save, seed, slot
    return None


def _clear_scene(state):
    habitat = state.get("habitat") or {}
    return (state.get("status") == "ready" and bool(state.get("room")) and state.get("viewRoom") == state["room"]
            and state.get("intent") in (None, "manual") and not (state.get("danger") or state.get("defenseActive")
            or state.get("carried") or state.get("breathControl") or state.get("breathSurfacing") or state.get("jumpStun")
            or (state.get("submersion") or 0) > .1 or habitat.get("doorClosing"))
            and all(type(state.get(key)) is int for key in ("tick", "epoch", "storySession", "dangerGeneration"))
            and type(habitat.get("cycle")) is int and bool(habitat.get("tiles"))
            and all(type(habitat.get(key)) is int for key in ("tileX", "tileY")))


def _support_key(support):
    if isinstance(support, dict):
        support = tuple(support.get(key) for key in ("kind", "x", "y"))
    if (isinstance(support, (list, tuple)) and len(support) == 3 and support[0] in ("floor", "beam", "ground_contact")
            and all(type(value) is int and 0 <= value <= 5000 for value in support[1:])):
        return tuple(support)
    return None


def _seen_support(frame, terrain, *, departure=False):
    if not all(_number(frame.get(key)) for key in _POSITION):
        return None
    support = breakpoint_departure(frame, terrain) if departure else current_support(frame, terrain)
    return (support.kind, support.x, support.y) if support else None


def _inventory(frame):
    items = frame.get("heldItems")
    if not isinstance(items, list) or any(not isinstance(item, dict) or type(item.get("hand")) is not int
                                          or not item.get("itemType") or not item.get("itemId") for item in items):
        return None
    return sorted([item["hand"], item["itemType"], item["itemId"]] for item in items)


def _pose(frame):
    items = _inventory(frame)
    jumped = input_keys(frame).get("jump")
    if (items is None or not all(_number(frame.get(key)) for key in (*_POSITION, *_VELOCITY))
            or not all(isinstance(frame.get(key), str) and frame[key] for key in ("bodyMode", "animation"))
            or type(jumped) is not bool
            or not all(type(frame.get(key)) is bool for key in ("grounded", "groundedBoth", "standing"))
            or not all(type(frame.get(key)) is int for key in ("facing", "jumpCharge", "jumpStun"))):
        return None
    return {**{key: frame[key] for key in (*_POSITION, *_VELOCITY, *_POSTURE)},
            "appliedJump": jumped, "heldItems": items}


def _matching_pose(a, b):
    return (a is not None and b is not None and all(a[key] == b[key] for key in (*_POSTURE, "appliedJump", "heldItems"))
            and all(abs(a[key] - b[key]) <= 4 for key in _POSITION)
            and all(abs(a[key] - b[key]) <= 1 for key in _VELOCITY))


def _geometry(terrain, source, target):
    _, ax, ay = source
    _, bx, by = target
    if max(abs(ax - bx), abs(ay - by)) > _MAX_TILE_GAP or not terrain.supported(bx, by):
        return None
    left, bottom = max(0, min(ax, bx) - 1), max(0, min(ay, by) - 1)
    right, top = max(ax, bx) + 1, max(ay, by) + 2
    rows = ["".join(terrain.tile(x, y) for x in range(left, right + 1)) for y in range(bottom, top + 1)]
    return {"west": left, "south": bottom, "rows": rows} if all("?" not in row for row in rows) else None


def _same_geometry(terrain, geometry, *, require_visible):
    for y, row in enumerate(geometry["rows"], geometry["south"]):
        for x, previous in enumerate(row, geometry["west"]):
            present = terrain.tile(x, y)
            if present != previous and (require_visible or present != "?"):
                return False
    return True


def _on_target(terrain, frame, target):
    settled = _seen_support(frame, terrain)
    if not settled or settled[0] != "floor" or settled[2] != target[2] or abs(settled[1] - target[1]) > 1:
        return False
    return all(terrain.supported(x, target[2]) for x in range(min(settled[1], target[1]), max(settled[1], target[1]) + 1))


def _still_on_target(terrain, end, after, target):
    floor_y = target[2] * TILE + FLOOR_HEIGHT
    for frame in (end, after):
        if (not _on_target(terrain, frame, target) or not all(_number(frame.get(key)) for key in _VELOCITY)
                or any(abs(frame[key]) > 2.5 for key in _VELOCITY) or abs(frame["footY"] - floor_y) > 5):
            return False
        head_x = int(frame["x"] // TILE)
        rear_x = int(frame["footX"] // TILE)
        if not all(terrain.supported(x, target[2]) for x in range(min(head_x, rear_x), max(head_x, rear_x) + 1)):
            return False
    return after["tick"] > end["tick"] and all(abs(end[key] - after[key]) <= 5 for key in _POSITION)


def _sample(before, after, result, steps, source, target, settled_prior):
    identity = _identity(before)
    if not identity or identity != _identity(after) or not (_clear_scene(before) and _clear_scene(after)):
        return None
    if (any(before.get(key) != after.get(key) for key in (*_SCOPE, "dangerGeneration", "actionRevision"))
            or before["habitat"]["cycle"] != after["habitat"]["cycle"]):
        return None
    if (not source or not target or target[0] != "floor" or source == target
            or result.get("result") != "succeeded" or result.get("status", "succeeded") != "succeeded"):
        return None
    receipt = result.get("native") or {}
    start, end = receipt.get("start") or {}, receipt.get("end") or {}
    motion = end.get("nativeMotion") or {}
    condition, attempt = result.get("success") or {}, result.get("attempt")
    if (not isinstance(attempt, str) or not 0 < len(attempt) <= 64 or condition.get("kind") not in ("settled_at", "floor")
            or not isinstance(receipt.get("successCondition"), dict) or receipt.get("status") != "succeeded"
            or not all(_number(condition.get(key)) for key in ("x", "y"))
            or int(condition["x"] // TILE) != target[1] or not 0 <= condition["y"] - target[2] * TILE <= 24
            or not _number(tolerance := condition.get("tolerance", 20)) or tolerance > 24):
        return None
    started, ended = receipt.get("startTick"), receipt.get("endTick")
    launched, contact, settled = (motion.get(key) for key in ("launchTick", "contactTick", "settledTick"))
    contacts = ("floor", "ledge") if condition["kind"] == "floor" else ("floor",)
    if (not all(type(tick) is int for tick in (started, ended, launched, contact, settled))
            or not before["tick"] <= started < launched < contact < settled <= ended <= after["tick"]
            or start.get("tick") != started or end.get("tick") != ended or motion.get("support") not in contacts
            or any(start.get(key) != before[key] or end.get(key) != after[key] for key in _SCOPE)):
        return None
    start_pose = _pose(start)
    if (not _matching_pose(start_pose, _pose(before)) or _inventory(end) != start_pose["heldItems"]
            or _inventory(after) != start_pose["heldItems"]):
        return None
    terrain, fresh = CameraTerrain(before), CameraTerrain(after)
    if (_seen_support(start, terrain, departure=True) != source or not _on_target(fresh, end, target)
            or (geometry := _geometry(terrain, source, target)) is None
            or not _same_geometry(fresh, geometry, require_visible=False)):
        return None
    # Native motion may record first contact while the rear chunk is still below
    # a lip. A final floor predicate also requires both chunks to remain supported.
    if condition["kind"] == "floor":
        prior = settled_prior or end
        if (any(prior.get(key) != after.get(key) for key in _SCOPE) or type(prior.get("tick")) is not int
                or not ended <= prior["tick"] < after["tick"] <= ended + 48
                or not _still_on_target(fresh, prior, after, target)):
            return None
    try:
        wire_success = ActionScriptCondition.model_validate(condition).model_dump(by_alias=True, exclude_none=True)
        wire_steps = [ActionScriptStep.model_validate(step).model_dump(by_alias=True, exclude_none=True,
                                                                      exclude_defaults=True) for step in steps]
        if any(step.get("pickup") or step.get("toss") for step in wire_steps):
            return None
        book = ActionScriptRevisions()
        request = book.begin(before, steps=wire_steps, success=wire_success)
        verified = book.finish(request["attempt"], receipt=receipt, after=after, native_id=receipt["id"])
    except (ValueError, TypeError, KeyError):
        return None
    if (verified["result"] != "succeeded" or not any(step.get("jump") and record.get("action") == motion.get("action")
            and record.get("appliedFrames", 0) > 0 for step, record in zip(wire_steps, receipt["steps"]))):
        return None
    return {"identity": list(identity), "room": before["room"], "attempt": attempt,
            "sourceSupport": list(source), "targetSupport": list(target), "conditions": start_pose,
            "geometry": geometry, "steps": wire_steps, "success": wire_success,
            "evidence": {"cycle": before["habitat"]["cycle"], "storySession": before["storySession"],
                         "epoch": before["epoch"], "nativeId": receipt["id"], "launchAction": motion["action"],
                         "startTick": started, "launchTick": launched, "contactTick": contact,
                         "nativeContact": motion["support"], "settledTick": settled,
                         "endTick": ended, "confirmedTick": after["tick"],
                         "landing": {key: after[key] for key in _POSITION}}}


class RSINavigationMemory:
    """Per-profile observations of successful scripts, available as advice for a later decision."""

    def __init__(self, directory):
        self.path = Path(directory) / _DATABASE

    def record(self, before, after, result, steps, *, source_support, target_support, settled_prior=None):
        sample = _sample(before, after, result, steps, _support_key(source_support), _support_key(target_support), settled_prior)
        if sample is None:
            return None
        actor = json.dumps(sample["identity"], separators=(",", ":"))
        try:
            self.path.parent.mkdir(parents=True, exist_ok=True)
            with closing(sqlite3.connect(self.path, timeout=.05)) as db, db:
                db.execute("BEGIN IMMEDIATE")
                db.execute("""CREATE TABLE IF NOT EXISTS navigation_scripts_v1 (id INTEGER PRIMARY KEY,
                    actor TEXT, room TEXT, attempt TEXT, payload TEXT, UNIQUE(actor, attempt))""")
                db.execute("""INSERT OR IGNORE INTO navigation_scripts_v1 (actor, room, attempt, payload)
                    VALUES (?, ?, ?, ?)""", (actor, sample["room"], sample["attempt"], json.dumps(sample)))
                db.execute("""DELETE FROM navigation_scripts_v1 WHERE id IN (SELECT id FROM navigation_scripts_v1
                    WHERE actor=? ORDER BY id DESC LIMIT -1 OFFSET ?)""", (actor, _MAX_SAMPLES))
        except (OSError, sqlite3.Error):
            return None
        return {key: sample[key] for key in ("attempt", "room", "sourceSupport", "targetSupport", "conditions", "evidence")}

    def matching(self, state, *, target_support=None, limit=3):
        identity = _identity(state)
        target = _support_key(target_support) if target_support is not None else None
        pose = _pose(state)
        if (not identity or not _clear_scene(state) or not pose or not self.path.is_file()
                or target_support is not None and target is None or not 1 <= limit <= 3):
            return []
        terrain = CameraTerrain(state)
        source = _seen_support(state, terrain, departure=True)
        if source is None:
            return []
        try:
            with closing(sqlite3.connect(self.path.resolve().as_uri() + "?mode=ro", uri=True, timeout=.05)) as db:
                rows = db.execute("""SELECT payload FROM navigation_scripts_v1 WHERE actor=? AND room=?
                    ORDER BY id DESC LIMIT ?""", (json.dumps(identity, separators=(",", ":")), state["room"],
                                                 _MAX_SAMPLES)).fetchall()
        except (OSError, sqlite3.Error):
            return []
        applicable = []
        for (payload,) in rows:
            try:
                saved = json.loads(payload)
                if (tuple(saved["sourceSupport"]) != source or target and tuple(saved["targetSupport"]) != target
                        or not _matching_pose(pose, saved["conditions"])
                        or not _same_geometry(terrain, saved["geometry"], require_visible=True)):
                    continue
                applicable.append({key: saved[key] for key in ("attempt", "sourceSupport", "targetSupport", "steps", "success")})
            except (ValueError, TypeError, KeyError):
                continue
            if len(applicable) >= limit:
                break
        return applicable
