"""Record local observations that QA can replay without a live bridge."""

import argparse
from contextlib import closing
import json
from pathlib import Path
import sqlite3
from uuid import uuid4

from navigation_feedback import inspect_breakpoint


_DATABASE = "navigation-breakpoints.sqlite3"
_MAX_BYTES = 12000
_MAX_ACTOR_RECORDS = 24
_MAX_RECORDS = 192
_SCOPE = ("room", "slot", "epoch", "storySession", "dangerGeneration", "actionRevision", "tick")
_OBSERVED = ("target", "status", "pose", "facts", "fromSupport", "landingSupports", "terrain", "breakpoint")
_POSE_FIELDS = ("x", "y", "footX", "footY", "vx", "vy", "bodyMode", "animation", "grounded", "groundedBoth",
                "standing", "facing", "jumpStun", "jumpCharge", "submersion")
_NATIVE_RUNNER = "tests/navigation_live.ps1"
_NATIVE_ROOMS = ("SU_A06", "SU_A24")
_NATIVE_IDENTITY = ("White", 2, 5374, 1)


class NavigationBreakpointLog:
    def __init__(self, directory):
        self.path = Path(directory) / _DATABASE

    def record(self, state, inspected, *, waypoint=None):
        habitat = state.get("habitat") or {}
        identity = [habitat.get(key) for key in ("campaign", "saveSlot", "seed")] + [state.get("slot")]
        if (not isinstance(identity[0], str) or not identity[0] or any(type(value) is not int for value in identity[1:])
                or not 1 <= identity[3] <= 4 or type(habitat.get("cycle")) is not int
                or not state.get("room") or any(type(state.get(key)) is not int for key in _SCOPE if key != "room")
                or inspected.get("status") != "observed" or not all(key in inspected for key in _OBSERVED)):
            return None
        reference = uuid4().hex
        fixture = {"version": 1, "source": "actor_observation", "id": reference, "identity": identity,
                   "cycle": habitat["cycle"], "scope": {key: state[key] for key in _SCOPE},
                   "waypoint": waypoint or None, **{key: inspected[key] for key in _OBSERVED}}
        try:
            payload = json.dumps(fixture, separators=(",", ":"), allow_nan=False)
            if len(payload) > _MAX_BYTES:
                return None
            actor = json.dumps(identity, separators=(",", ":"))
            self.path.parent.mkdir(parents=True, exist_ok=True)
            with closing(sqlite3.connect(self.path, timeout=.05)) as db, db:
                db.execute("BEGIN IMMEDIATE")
                db.execute("""CREATE TABLE IF NOT EXISTS breakpoints (
                    id INTEGER PRIMARY KEY, reference TEXT UNIQUE, actor TEXT, payload TEXT)""")
                db.execute("INSERT INTO breakpoints (reference, actor, payload) VALUES (?, ?, ?)", (reference, actor, payload))
                db.execute("""DELETE FROM breakpoints WHERE id IN (SELECT id FROM breakpoints
                    WHERE actor=? ORDER BY id DESC LIMIT -1 OFFSET ?)""", (actor, _MAX_ACTOR_RECORDS))
                db.execute("""DELETE FROM breakpoints WHERE id IN (SELECT id FROM breakpoints
                    ORDER BY id DESC LIMIT -1 OFFSET ?)""", (_MAX_RECORDS,))
        except (OSError, sqlite3.Error, ValueError):
            return None
        return reference

    def load(self, reference):
        with closing(sqlite3.connect(self.path.resolve().as_uri() + "?mode=ro", uri=True, timeout=.05)) as db:
            row = db.execute("SELECT payload FROM breakpoints WHERE reference=?", (reference,)).fetchone()
        if row is None:
            raise ValueError("navigation_breakpoint_not_found")
        return json.loads(row[0])


def replay_breakpoint(fixture):
    """Check observed terrain and supports in a local fixture without executing inputs."""
    if (not isinstance(fixture, dict) or fixture.get("version") != 1 or fixture.get("source") != "actor_observation"
            or fixture.get("status") != "observed"):
        raise ValueError("invalid_breakpoint_fixture")
    try:
        scope, pose, terrain = (fixture[key] for key in ("scope", "pose", "terrain"))
        rows, room = terrain["rows"], scope["room"]
        landings = fixture["landingSupports"]
        if (not isinstance(room, str) or not room or set(scope) != set(_SCOPE)
                or any(type(scope[key]) is not int for key in _SCOPE if key != "room")
                or not 1 <= len(rows) <= 11 or not isinstance(rows[0], str) or not 1 <= len(rows[0]) <= 17
                or any(not isinstance(row, str) or len(row) != len(rows[0]) for row in rows)
                or not 1 <= len(landings) <= 4 or any(type(terrain[key]) is not int for key in ("minX", "maxY"))):
            raise ValueError("invalid_breakpoint_geometry")
        target = fixture["target"]
        mark = dict(fixture["facts"])
        if mark["kind"] == "food":
            mark["itemId"] = target
        state = {**scope, **{key: pose[key] for key in _POSE_FIELDS if key in pose}, "status": "ready", "viewRoom": room,
                 "habitat": {"tiles": rows, "tileX": terrain["minX"] + 12, "tileY": terrain["maxY"] - 7,
                             "supportTerrain": terrain, "visible": [mark]}}
        details = {**scope, "status": "observed", "target": target, "targetKind": mark["kind"]}
        expected_source = fixture["fromSupport"]
        supports = []
        for landing in landings:
            waypoint = (landing["kind"], landing["tileX"], landing["tileY"])
            if fixture["waypoint"] is not None and waypoint != tuple(fixture["waypoint"]):
                raise ValueError("breakpoint_waypoint_mismatch")
            result = inspect_breakpoint(state, target, details, waypoint=waypoint)
            if (result.get("status") != "observed" or result["fromSupport"] != expected_source
                    or any(landing[key] != result["landingSupports"][0][key]
                           for key in ("kind", "tileX", "tileY", "x", "y", "tolerance", "evidence"))):
                raise ValueError("breakpoint_support_mismatch")
            supports.append(waypoint)
    except (AttributeError, IndexError, KeyError, TypeError) as error:
        raise ValueError("invalid_breakpoint_fixture") from error
    return {"room": room, "target": target, "tick": scope["tick"], "observedSupports": supports}


def native_worklist(fixtures):
    """Prepare observed cases for the existing isolated native story runner."""
    cases, excluded = [], []
    for fixture in fixtures:
        observed = replay_breakpoint(fixture)
        reference, identity, cycle = (fixture.get(key) for key in ("id", "identity", "cycle"))
        if (not isinstance(reference, str) or not reference or not isinstance(identity, (list, tuple))
                or len(identity) != 4 or not isinstance(identity[0], str)
                or any(type(value) is not int for value in identity[1:]) or identity[3] != fixture["scope"]["slot"]
                or type(cycle) is not int):
            raise ValueError("invalid_breakpoint_identity")
        room = observed["room"]
        source = fixture["fromSupport"]
        start = [source["tileX"], source["tileY"]]
        reason = None
        if tuple(identity) != _NATIVE_IDENTITY:
            reason = "unsupported_story_identity"
        elif room not in _NATIVE_ROOMS:
            reason = "unsupported_native_room"
        elif fixture["facts"]["kind"] != "exit":
            reason = "native_runner_requires_exit"
        elif not _observed_staging_floor(fixture["terrain"], source):
            reason = "native_runner_requires_clear_standing_tile"
        if reason:
            excluded.append({"fixtureId": reference, "room": room, "identity": identity, "reason": reason})
            continue
        pose = {key: fixture["pose"][key] for key in _POSE_FIELDS if key in fixture["pose"]}
        for (_, x, y), landing in zip(observed["observedSupports"], fixture["landingSupports"]):
            cases.append({"fixtureId": reference, "identity": identity, "sourceCycle": cycle,
                          "sourceTick": observed["tick"], "sourcePose": pose, "sourceSupport": source,
                          "target": {"kind": "exit", "mouth": observed["target"]}, "landingSupport": landing,
                          "arguments": {"Room": room, "RsiStart": start, "RsiMouth": observed["target"],
                                        "RsiFloor": [x, y]}})
    return {"version": 1, "mode": "isolated_story", "runner": _NATIVE_RUNNER,
            "status": "native_validation_pending", "cases": cases, "excluded": excluded}


def _observed_staging_floor(terrain, support):
    x, y = support["tileX"], support["tileY"]
    if support["kind"] != "floor" or min(x, y) < 2:
        return False
    column = x - terrain["minX"]
    rows = terrain["rows"]
    for height in range(y, y + 3):
        row = terrain["maxY"] - height
        if not 0 <= row < len(rows) or not 0 <= column < len(rows[row]) or rows[row][column] not in ".|-=":
            return False
    return True


def load_fixture(path):
    with path.open(encoding="utf-8-sig") as source:
        payload = source.read(_MAX_BYTES + 1)
    if len(payload) > _MAX_BYTES:
        raise ValueError("breakpoint_fixture_too_large")
    return json.loads(payload)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    modes = parser.add_subparsers(dest="mode", required=True)
    export = modes.add_parser("export", help="print one recorded breakpoint as a JSON fixture")
    export.add_argument("directory", type=Path)
    export.add_argument("id")
    replay = modes.add_parser("replay", help="check the observed supports in a local JSON fixture")
    replay.add_argument("fixture", type=Path)
    worklist = modes.add_parser("worklist", help="prepare recorded geometry for the isolated native RSI runner")
    worklist.add_argument("fixtures", nargs="+", type=Path)
    args = parser.parse_args()
    try:
        if args.mode == "export":
            result = NavigationBreakpointLog(args.directory).load(args.id)
        elif args.mode == "replay":
            result = replay_breakpoint(load_fixture(args.fixture))
        else:
            result = native_worklist(load_fixture(path) for path in args.fixtures)
    except (OSError, sqlite3.Error, ValueError) as error:
        parser.error(str(error))
    print(json.dumps(result, ensure_ascii=True))
