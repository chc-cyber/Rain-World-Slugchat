"""Store completed room searches for a single native rain cycle per actor."""

from contextlib import closing
import json
from pathlib import Path
import sqlite3


MAX_CHECKED_ROOMS = 64


class FoodCheckStore:
    def __init__(self, directory, identity):
        self.path = Path(directory) / "food-searches.sqlite3"
        self.actor = json.dumps(list(identity), separators=(",", ":"))

    @staticmethod
    def _checks(raw):
        return {room: (first, last, tuple(tuple(tile) for tile in stations))
                for room, (first, last, stations) in json.loads(raw).items()}

    def _latest(self, db):
        return db.execute("SELECT cycle, checks FROM food_search_v1 WHERE actor=?", (self.actor,)).fetchone()

    def load(self, cycle):
        if not self.path.exists():
            return {}
        with closing(sqlite3.connect(self.path, timeout=0.25)) as db:
            table = db.execute("SELECT 1 FROM sqlite_master WHERE name='food_search_v1'").fetchone()
            row = self._latest(db) if table else None
        if row is None or row[0] > cycle:
            return {}
        if row[0] < cycle:
            return self.update(cycle, {}) or {}
        return self._checks(row[1])

    def update(self, cycle, changes):
        """Apply only changed rooms so concurrent writers do not replace one another's facts."""
        self.path.parent.mkdir(parents=True, exist_ok=True)
        with closing(sqlite3.connect(self.path, timeout=0.25)) as db, db:
            db.execute("BEGIN IMMEDIATE")
            db.execute("""CREATE TABLE IF NOT EXISTS food_search_v1 (
                actor TEXT PRIMARY KEY, cycle INTEGER NOT NULL, checks TEXT NOT NULL)""")
            row = self._latest(db)
            if row and row[0] > cycle:
                return None
            checked = self._checks(row[1]) if row and row[0] == cycle else {}
            for room, evidence in changes.items():
                checked.pop(room, None)
                if evidence is not None:
                    checked[room] = evidence
            while len(checked) > MAX_CHECKED_ROOMS:
                checked.pop(next(iter(checked)))
            db.execute("""INSERT INTO food_search_v1 (actor, cycle, checks) VALUES (?, ?, ?)
                ON CONFLICT(actor) DO UPDATE SET cycle=excluded.cycle, checks=excluded.checks""",
                       (self.actor, cycle, json.dumps(checked, separators=(",", ":"))))
        return checked
