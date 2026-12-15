"""Schema and receipt identities shared by the writer and history maintenance."""

from hashlib import sha256
import json


HISTORY_FILE = "gameplay-experience.sqlite3"
PASSAGES = "passages_v1"
OUTCOMES = "play_outcomes_v1"
PASSAGE_FIELDS = ("actor", "run", "session", "origin", "mouth", "destination", "start_tick", "arrived",
                  "x_zone", "y_zone", "duration")
OUTCOME_FIELDS = ("actor", "run", "kind", "room", "target", "context", "start_tick", "end_tick", "payload")
KEY_FIELDS = {
    PASSAGES: ("actor", "run", "origin", "mouth", "arrived"),
    OUTCOMES: OUTCOME_FIELDS[:-1],
}

SCHEMAS = {
    PASSAGES: """(id INTEGER PRIMARY KEY,
        actor TEXT, run TEXT, session INTEGER, origin TEXT, mouth TEXT, destination TEXT,
        start_tick INTEGER, arrived INTEGER, x_zone INTEGER, y_zone INTEGER, duration INTEGER,
        UNIQUE(actor, run, origin, mouth, arrived))""",
    OUTCOMES: """(id INTEGER PRIMARY KEY,
        actor TEXT, run TEXT, kind TEXT, room TEXT, target TEXT, context TEXT,
        start_tick INTEGER, end_tick INTEGER, payload TEXT,
        UNIQUE(actor, run, kind, room, target, context, start_tick, end_tick))""",
}


def has_table(db, table):
    return db.execute("SELECT 1 FROM sqlite_master WHERE type='table' AND name=?", (table,)).fetchone() is not None


def receipt_key(table, row):
    fields = [table, *(row[field] for field in KEY_FIELDS[table])]
    return sha256(json.dumps(fields, separators=(",", ":")).encode()).digest()


def already_archived(db, table, fields):
    return has_table(db, "history_archive_keys_v1") and db.execute(
        "SELECT 1 FROM history_archive_keys_v1 WHERE receipt=?", (receipt_key(table, fields),)
    ).fetchone() is not None
