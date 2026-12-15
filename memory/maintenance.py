"""Archive older native receipts while keeping the planner's live samples intact."""

import argparse
from contextlib import closing
import json
import math
from pathlib import Path
import sqlite3
from time import monotonic, sleep
import zlib

from .history import HISTORY_FILE, OUTCOME_FIELDS, OUTCOMES, PASSAGE_FIELDS, PASSAGES, SCHEMAS, has_table, receipt_key
from .paths import player_data_directory


FOOTING = "passage_footing_v1"
ARCHIVE = "history_archive_v1"
KEYS = "history_archive_keys_v1"
SUMMARIES = "history_summary_v1"
ARCHIVABLE_KINDS = ("exit", "tunnel", "food", "native_food", "maneuver", "return", "hibernate",
                    "shelter", "gate", "known_route", "spear_ledge")
FOOTING_FIELDS = ("ingress", "posture", "foot_x", "foot_y")
FIELDS = {PASSAGES: PASSAGE_FIELDS, OUTCOMES: OUTCOME_FIELDS}


def _passage_candidates(db, limit):
    footing = has_table(db, FOOTING)
    join = f"LEFT JOIN {FOOTING} f ON f.passage_id=p.rowid" if footing else ""
    stance = "f.ingress, f.posture, f.foot_x, f.foot_y" if footing else "NULL, NULL, NULL, NULL"
    footing_id = "f.passage_id" if footing else "NULL"
    edge = "p.actor, p.origin, p.mouth, p.destination"
    ingress = "f.ingress" if footing else "NULL"
    fields = ", ".join(f"p.{field}" for field in PASSAGE_FIELDS)
    return db.execute(f"""WITH ranked AS (
        SELECT p.rowid AS id, {footing_id} AS footing_id,
            ROW_NUMBER() OVER (PARTITION BY p.actor ORDER BY p.rowid DESC) AS actor_rank,
            ROW_NUMBER() OVER (PARTITION BY {edge} ORDER BY p.rowid DESC) AS edge_rank,
            ROW_NUMBER() OVER (PARTITION BY {edge}, {ingress} ORDER BY p.rowid DESC) AS ingress_rank,
            ROW_NUMBER() OVER (PARTITION BY {edge}, {stance},
                CASE WHEN {footing_id} IS NULL THEN p.x_zone END,
                CASE WHEN {footing_id} IS NULL THEN p.y_zone END
                ORDER BY p.rowid DESC) AS stance_rank
        FROM {PASSAGES} p {join}
    ), eligible AS (
        SELECT r.id FROM ranked r JOIN {PASSAGES} p ON p.rowid=r.id
        WHERE r.actor_rank > 48 AND r.edge_rank > 12 AND r.stance_rank > 1
            AND (r.footing_id IS NULL OR r.ingress_rank > 12)
            AND p.actor IS NOT NULL AND p.run IS NOT NULL AND p.origin IS NOT NULL
            AND p.mouth IS NOT NULL AND p.arrived IS NOT NULL
        ORDER BY r.id LIMIT ?
    ) SELECT p.rowid AS id, {fields}, {footing_id} AS footing_id, {stance}
    FROM eligible e JOIN {PASSAGES} p ON p.rowid=e.id {join} ORDER BY e.id""", (limit,)).fetchall()


def _outcome_candidates(db, limit):
    by_target = tuple(kind for kind in ARCHIVABLE_KINDS if kind not in ("food", "native_food"))
    place_holders = ",".join("?" for _ in by_target)
    fields = ", ".join(f"p.{field}" for field in OUTCOME_FIELDS)
    # Native item IDs vary between cycles. Retain those food samples by room,
    # while retaining route mouths and maneuver variants by meaningful target.
    return db.execute(f"""WITH food_ranks AS (
        SELECT rowid AS id,
            ROW_NUMBER() OVER (PARTITION BY actor, kind ORDER BY rowid DESC) AS actor_rank,
            ROW_NUMBER() OVER (PARTITION BY actor, kind, room ORDER BY rowid DESC) AS room_rank
        FROM {OUTCOMES} WHERE kind IN ('food', 'native_food') AND json_valid(payload)
    ), target_ranks AS (
        SELECT rowid AS id, kind,
            ROW_NUMBER() OVER (PARTITION BY actor, kind ORDER BY rowid DESC) AS actor_rank,
            ROW_NUMBER() OVER (PARTITION BY actor, kind, room ORDER BY rowid DESC) AS room_rank,
            ROW_NUMBER() OVER (PARTITION BY actor, kind, room, target ORDER BY rowid DESC) AS target_rank,
            ROW_NUMBER() OVER (PARTITION BY actor, kind, target, context ORDER BY rowid DESC) AS terrain_rank
        FROM {OUTCOMES} WHERE kind IN ({place_holders}) AND json_valid(payload)
    ), stance_ranks AS (
        SELECT rowid AS id,
            ROW_NUMBER() OVER (PARTITION BY actor, kind, room, target, context,
                json_extract(payload, '$.ingress'), json_extract(payload, '$.footing')
                ORDER BY rowid DESC) AS stance_rank
        FROM {OUTCOMES} WHERE kind IN ('exit', 'tunnel', 'maneuver') AND json_valid(payload)
    ), ranked AS (
        SELECT id FROM food_ranks WHERE actor_rank > 32 AND room_rank > 8
        UNION ALL
        SELECT r.id FROM target_ranks r LEFT JOIN stance_ranks s ON r.id=s.id
        WHERE r.actor_rank > 32 AND r.room_rank > 8 AND r.target_rank > 8
            AND (r.kind != 'maneuver' OR r.terrain_rank > 12) AND coalesce(s.stance_rank, 2) > 1
    ), eligible AS (
        SELECT r.id FROM ranked r JOIN {OUTCOMES} p ON p.rowid=r.id
        WHERE p.actor IS NOT NULL AND p.run IS NOT NULL AND p.room IS NOT NULL
            AND p.target IS NOT NULL AND p.context IS NOT NULL
            AND p.start_tick IS NOT NULL AND p.end_tick IS NOT NULL
        ORDER BY r.id LIMIT ?
    ) SELECT p.rowid AS id, {fields}
    FROM eligible e JOIN {OUTCOMES} p ON p.rowid=e.id ORDER BY e.id""", (*by_target, limit)).fetchall()


def _receipt(table, row):
    entry = {"table": table, "id": row["id"], **{field: row[field] for field in FIELDS[table]}}
    if table == PASSAGES:
        entry["footing"] = ({field: row[field] for field in FOOTING_FIELDS} if row["footing_id"] is not None else None)
    return entry


def _summary_group(entry):
    group = {"actor": entry["actor"]}
    if entry["table"] == PASSAGES:
        group.update({field: entry[field] for field in ("origin", "mouth", "destination")})
        group["footing"] = entry["footing"]
        if group["footing"] is None:
            group.update({field: entry[field] for field in ("x_zone", "y_zone")})
        return group, "succeeded", entry["duration"]

    source = json.loads(entry["payload"])
    payload = source if isinstance(source, dict) else {}
    group.update(kind=entry["kind"], room=entry["room"])
    if entry["kind"] not in ("food", "native_food"):
        group.update(target=entry["target"], context=entry["context"])
    for field in ("ingress", "footing"):
        if payload.get(field) is not None:
            group[field] = payload[field]
    result = payload.get("outcome") or payload.get("result")
    return group, result if isinstance(result, str) else "unknown", payload.get("elapsed")


def _summary_updates(entries):
    updates = {}
    for entry in entries:
        group, result, duration = _summary_group(entry)
        key = entry["table"], json.dumps(group, sort_keys=True, separators=(",", ":"))
        stats = updates.setdefault(key, {"count": 0, "results": {}, "duration_count": 0, "duration_total": 0,
                                         "duration_min": None, "duration_max": None, "example_id": 0})
        stats["count"] += 1
        stats["results"][result] = stats["results"].get(result, 0) + 1
        stats["example_id"] = max(stats["example_id"], entry["id"])
        if type(duration) is int and duration >= 0:
            stats["duration_count"] += 1
            stats["duration_total"] += duration
            stats["duration_min"] = duration if stats["duration_min"] is None else min(stats["duration_min"], duration)
            stats["duration_max"] = duration if stats["duration_max"] is None else max(stats["duration_max"], duration)
    return updates


def _save_summaries(db, entries, archive_id):
    for (table, group), stats in _summary_updates(entries).items():
        old = db.execute(f"SELECT * FROM {SUMMARIES} WHERE table_name=? AND group_json=?", (table, group)).fetchone()
        if old is not None:
            for field in ("count", "duration_count", "duration_total"):
                stats[field] += old[field]
            for result, count in json.loads(old["results"]).items():
                stats["results"][result] = stats["results"].get(result, 0) + count
            for field, choose in (("duration_min", min), ("duration_max", max)):
                if old[field] is not None:
                    stats[field] = old[field] if stats[field] is None else choose(stats[field], old[field])
        example = (old["archive_id"], old["example_id"]) if old and old["example_id"] > stats["example_id"] else (
            archive_id, stats["example_id"])
        db.execute(f"""INSERT OR REPLACE INTO {SUMMARIES} (
            table_name, group_json, count, results, duration_count, duration_total,
            duration_min, duration_max, archive_id, example_id) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)""",
                   (table, group, stats["count"], json.dumps(stats["results"], separators=(",", ":")),
                    stats["duration_count"], stats["duration_total"], stats["duration_min"], stats["duration_max"], *example))


def _archive(db, entries):
    db.execute(f"CREATE TABLE IF NOT EXISTS {ARCHIVE} (id INTEGER PRIMARY KEY, receipts INTEGER NOT NULL, payload BLOB NOT NULL)")
    db.execute(f"CREATE TABLE IF NOT EXISTS {KEYS} (receipt BLOB PRIMARY KEY) WITHOUT ROWID")
    db.execute(f"""CREATE TABLE IF NOT EXISTS {SUMMARIES} (
        table_name TEXT NOT NULL, group_json TEXT NOT NULL, count INTEGER NOT NULL, results TEXT NOT NULL,
        duration_count INTEGER NOT NULL, duration_total INTEGER NOT NULL, duration_min INTEGER, duration_max INTEGER,
        archive_id INTEGER NOT NULL, example_id INTEGER NOT NULL,
        PRIMARY KEY (table_name, group_json)) WITHOUT ROWID""")
    encoded = json.dumps(entries, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
    batch = zlib.compress(encoded)
    archive_id = db.execute(f"INSERT INTO {ARCHIVE} (receipts, payload) VALUES (?, ?)", (len(entries), batch)).lastrowid
    db.executemany(f"INSERT INTO {KEYS} (receipt) VALUES (?)", ((receipt_key(row["table"], row),) for row in entries))
    _save_summaries(db, entries, archive_id)
    passage_ids = [(entry["id"],) for entry in entries if entry["table"] == PASSAGES]
    outcome_ids = [(entry["id"],) for entry in entries if entry["table"] == OUTCOMES]
    if passage_ids:
        if has_table(db, FOOTING):
            db.executemany(f"DELETE FROM {FOOTING} WHERE passage_id=?", passage_ids)
        db.executemany(f"DELETE FROM {PASSAGES} WHERE rowid=?", passage_ids)
    if outcome_ids:
        db.executemany(f"DELETE FROM {OUTCOMES} WHERE rowid=?", outcome_ids)
    return len(passage_ids), len(outcome_ids)


def _select(db, limit):
    passages, outcomes = has_table(db, PASSAGES), has_table(db, OUTCOMES)
    passage_limit = max(1, limit // 2) if outcomes else limit
    first = _passage_candidates(db, passage_limit + 1) if passages else []
    outcome_limit = limit - min(len(first), passage_limit)
    second = _outcome_candidates(db, outcome_limit + 1) if outcomes else []
    if len(second) < outcome_limit and len(first) > passage_limit:
        passage_limit = limit - len(second)
        first = _passage_candidates(db, passage_limit + 1)
    remaining = len(first) > passage_limit or len(second) > outcome_limit
    return [_receipt(PASSAGES, row) for row in first[:passage_limit]] + [
        _receipt(OUTCOMES, row) for row in second[:outcome_limit]], remaining


def _stable_rowids(db):
    """Keep legacy footing references valid through SQLite's physical rewrite."""
    upgrades = []
    for table, fields in FIELDS.items():
        if not has_table(db, table):
            continue
        columns = db.execute(f"PRAGMA table_info({table})").fetchall()
        primary = [row for row in columns if row["pk"]]
        if len(primary) == 1 and primary[0]["name"] == "id" and primary[0]["type"].upper() == "INTEGER":
            if not any(row["origin"] == "pk" for row in db.execute(f"PRAGMA index_list({table})")):
                continue
        if tuple(row["name"] for row in columns) != fields:
            return False
        upgrades.append((table, fields))

    for table, fields in upgrades:
        next_table = f"{table}_stable_ids"
        if has_table(db, next_table):
            return False
        definitions = db.execute("SELECT sql FROM sqlite_master WHERE tbl_name=? AND sql IS NOT NULL "
                                 "AND type IN ('index', 'trigger') ORDER BY name", (table,)).fetchall()
        names = ",".join(fields)
        db.execute(f"CREATE TABLE {next_table} {SCHEMAS[table]}")
        db.execute(f"INSERT INTO {next_table} (id,{names}) SELECT rowid,{names} FROM {table}")
        db.execute(f"DROP TABLE {table}")
        db.execute(f"ALTER TABLE {next_table} RENAME TO {table}")
        for definition in definitions:
            db.execute(definition[0])
    return True


def _reclaim(db, should_stop, min_free_pages):
    free = db.execute("PRAGMA freelist_count").fetchone()[0]
    if free < min_free_pages:
        return False, "no_free_pages"
    if should_stop():
        return False, "deadline"
    db.execute("BEGIN IMMEDIATE")
    try:
        stable = _stable_rowids(db)
        if not stable:
            db.rollback()
            return False, "unsupported_schema"
        db.commit()
    except BaseException:
        db.rollback()
        raise
    if should_stop():
        return False, "deadline"
    db.execute("VACUUM")
    return True, None


def _skip(error):
    code = getattr(error, "sqlite_errorcode", 0) & 255
    if code in (sqlite3.SQLITE_BUSY, sqlite3.SQLITE_LOCKED):
        return "busy"
    if code == sqlite3.SQLITE_INTERRUPT:
        return "deadline"
    raise error


def _size(path):
    try:
        return path.stat().st_size
    except FileNotFoundError:
        return 0


def _checkpoint_wal(db, deadline):
    if db.execute("PRAGMA journal_mode").fetchone()[0] != "wal":
        return "not_wal"
    remaining_ms = min(50, int((deadline - monotonic()) * 1000))
    if remaining_ms <= 0:
        return "deadline"
    db.execute(f"PRAGMA busy_timeout={remaining_ms}")
    busy = db.execute("PRAGMA wal_checkpoint(TRUNCATE)").fetchone()[0]
    return "busy" if busy else None


def compact_history(path, *, max_rows=128, max_seconds=0.15, vacuum=False, min_free_pages=1, archive=True):
    """Run one bounded archive pass. Free-page reclamation is separately reported."""
    if max_rows < 1 or not math.isfinite(max_seconds) or max_seconds <= 0 or min_free_pages < 1:
        raise ValueError("maintenance limits must be positive")
    target = Path(path)
    wal = target.with_name(target.name + "-wal")
    before, wal_before = _size(target), _size(wal)
    result = {"archived_passages": 0, "archived_outcomes": 0, "remaining": None, "skipped": None,
              "vacuumed": False, "vacuum_skipped": "not_requested", "wal_checkpoint_skipped": "not_requested",
              "bytes_before": before + wal_before, "bytes_after": before + wal_before,
              "main_bytes_before": before, "main_bytes_after": before,
              "wal_bytes_before": wal_before, "wal_bytes_after": wal_before}
    if not target.is_file():
        result["skipped"] = "missing"
        return result

    deadline = monotonic() + max_seconds

    def should_stop():
        return monotonic() >= deadline

    uri = f"{target.absolute().as_uri()}?mode=rw"
    with closing(sqlite3.connect(uri, uri=True, timeout=min(0.05, max_seconds))) as db:
        db.row_factory = sqlite3.Row
        db.set_progress_handler(should_stop, 1000)
        if archive:
            try:
                db.execute("BEGIN IMMEDIATE")
                entries, more = _select(db, max_rows)
                if should_stop():
                    db.rollback()
                    result["skipped"] = "deadline"
                else:
                    passages, outcomes = _archive(db, entries) if entries else (0, 0)
                    if should_stop():
                        db.rollback()
                        result["skipped"] = "deadline"
                    else:
                        db.commit()
                        result.update(archived_passages=passages, archived_outcomes=outcomes, remaining=more)
            except sqlite3.OperationalError as error:
                db.rollback()
                result["skipped"] = _skip(error)
        if vacuum:
            if result["skipped"]:
                result["vacuum_skipped"] = result["skipped"]
            else:
                try:
                    result["vacuumed"], result["vacuum_skipped"] = _reclaim(db, should_stop, min_free_pages)
                except sqlite3.OperationalError as error:
                    result["vacuum_skipped"] = _skip(error)
            if result["vacuumed"] or (result["vacuum_skipped"] == "no_free_pages" and _size(wal)):
                try:
                    result["wal_checkpoint_skipped"] = _checkpoint_wal(db, deadline)
                except sqlite3.OperationalError as error:
                    result["wal_checkpoint_skipped"] = _skip(error)
    after, wal_after = _size(target), _size(wal)
    result.update(bytes_after=after + wal_after, main_bytes_after=after, wal_bytes_after=wal_after)
    return result


def compact_history_at_exit(path, *, max_seconds=30, game_reopened=lambda: False):
    """Drain archive batches, then reclaim pages once, after the game exits."""
    deadline = monotonic() + max_seconds
    report = {"archived_passages": 0, "archived_outcomes": 0, "batches": 0, "remaining": None}
    archive = True
    busy_retries = 0
    while (time_left := deadline - monotonic()) > 0:
        if game_reopened():
            return {**report, "status": "deferred", "reason": "game_reopened"}
        result = compact_history(path, max_rows=2048, max_seconds=min(5, time_left),
                                 vacuum=not archive, archive=archive)
        report.setdefault("bytes_before", result["bytes_before"])
        report["bytes_after"] = result["bytes_after"]
        reason = result["skipped"]
        if not archive:
            reason = reason or next((result[key] for key in ("vacuum_skipped", "wal_checkpoint_skipped")
                                     if result[key] in {"busy", "deadline", "unsupported_schema"}), None)
            report["vacuumed"] = result["vacuumed"]
        if reason == "busy" and busy_retries < 2:
            busy_retries += 1
            sleep(min(.15, max(0, deadline - monotonic())))
            continue
        if reason:
            return {**report, "status": "deferred", "reason": reason}
        if not archive:
            return {**report, "status": "complete"}
        report["batches"] += 1
        report["archived_passages"] += result["archived_passages"]
        report["archived_outcomes"] += result["archived_outcomes"]
        report["remaining"] = result["remaining"]
        busy_retries = 0
        archive = result["remaining"]
    return {**report, "status": "deferred", "reason": "deadline"}


def iter_archived_receipts(path):
    """Yield each archived original row, including its original ID and footing."""
    target = Path(path)
    if not target.is_file():
        return
    with closing(sqlite3.connect(f"{target.absolute().as_uri()}?mode=ro", uri=True)) as db:
        if has_table(db, ARCHIVE):
            for archive_id, count, blob in db.execute(f"SELECT id, receipts, payload FROM {ARCHIVE} ORDER BY id"):
                try:
                    entries = json.loads(zlib.decompress(blob))
                except (zlib.error, ValueError) as error:
                    raise ValueError(f"invalid Slugchat history archive batch {archive_id}") from error
                if not isinstance(entries, list) or len(entries) != count or not all(isinstance(row, dict) for row in entries):
                    raise ValueError(f"incomplete Slugchat history archive batch {archive_id}")
                yield from entries


def iter_history_summaries(path):
    """Yield archived aggregates and one traceable example per comparable group."""
    target = Path(path)
    if not target.is_file():
        return
    with closing(sqlite3.connect(f"{target.absolute().as_uri()}?mode=ro", uri=True)) as db:
        db.row_factory = sqlite3.Row
        if has_table(db, SUMMARIES):
            for row in db.execute(f"SELECT * FROM {SUMMARIES} ORDER BY table_name, group_json"):
                entry = dict(row)
                entry.update(table=entry.pop("table_name"), group=json.loads(entry.pop("group_json")),
                             results=json.loads(entry["results"]))
                yield entry


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--db", type=Path, help="gameplay experience SQLite path")
    parser.add_argument("--max-rows", type=int, default=2048, help="maximum receipts archived per invocation")
    parser.add_argument("--max-seconds", type=float, default=5, help="time budget for maintenance")
    parser.add_argument("--no-vacuum", action="store_true", help="leave free pages inside SQLite for reuse")
    output = parser.add_mutually_exclusive_group()
    output.add_argument("--export", metavar="JSONL", help="export archived receipts to a new file, or - for stdout")
    output.add_argument("--summaries", metavar="JSONL", help="export archived summaries to a new file, or - for stdout")
    args = parser.parse_args(argv)
    path = args.db if args.db is not None else player_data_directory() / HISTORY_FILE
    destination = args.export or args.summaries
    if destination is None:
        print(json.dumps(compact_history(path, max_rows=args.max_rows, max_seconds=args.max_seconds,
                                         vacuum=not args.no_vacuum)))
        return 0
    rows = iter_archived_receipts(path) if args.export else iter_history_summaries(path)
    if destination == "-":
        for row in rows:
            print(json.dumps(row, ensure_ascii=True))
    else:
        with Path(destination).open("x", encoding="utf-8") as stream:
            for row in rows:
                stream.write(json.dumps(row, ensure_ascii=False) + "\n")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
