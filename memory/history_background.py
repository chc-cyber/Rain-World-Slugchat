"""Schedule bounded history maintenance at a quiet game lifecycle boundary."""

from pathlib import Path
from stat import S_ISREG
import sys
from threading import Lock, Thread
from time import monotonic


MIN_DATABASE_BYTES = 4 * 1024 * 1024
MIN_INTERVAL_SECONDS = 10 * 60
BASE_BATCH_SECONDS = 0.15
MAX_BATCH_SECONDS = 0.5
_lock = Lock()
_worker = None
_last_started = {}


def _regular_size(path):
    try:
        info = path.stat()
    except FileNotFoundError:
        return 0
    return info.st_size if S_ISREG(info.st_mode) else 0


def _database_bytes(path):
    size = _regular_size(path)
    return size + _regular_size(path.with_name(path.name + "-wal")) if size else 0


def _compact(database):
    from .maintenance import compact_history

    size_ratio = max(1, _database_bytes(database) / MIN_DATABASE_BYTES)
    budget = min(MAX_BATCH_SECONDS, BASE_BATCH_SECONDS * size_ratio)
    return compact_history(database, max_rows=128, max_seconds=budget, vacuum=True, min_free_pages=8)


def _run(database):
    global _worker
    try:
        result = _compact(database)
        reason = result.get("skipped")
        vacuum_reason = result.get("vacuum_skipped")
        checkpoint_reason = result.get("wal_checkpoint_skipped")
        deferred = {"busy", "deadline", "unsupported_schema"}
        if deferred.intersection((reason, vacuum_reason, checkpoint_reason)):
            print(f"Slugchat history maintenance deferred for {database}: "
                  f"archive={reason}, space_recovery={vacuum_reason}, WAL={checkpoint_reason}", file=sys.stderr)
    except Exception as error:
        print(f"Slugchat history maintenance failed for {database}: {error}", file=sys.stderr)
    finally:
        with _lock:
            _worker = None


def schedule_history_maintenance(database):
    """Queue one daemon batch if the database is large enough and the worker is idle."""
    global _worker
    try:
        with _lock:
            if _worker is not None:
                return False
            database = Path(database).resolve()
            now = monotonic()
            if database in _last_started and now - _last_started[database] < MIN_INTERVAL_SECONDS:
                return False
            if _database_bytes(database) < MIN_DATABASE_BYTES:
                return False
            worker = Thread(target=_run, args=(database,), name="slugchat-history-maintenance", daemon=True)
            _worker = worker
            try:
                worker.start()
            except Exception:
                _worker = None
                raise
            for path, started in tuple(_last_started.items()):
                if now - started >= MIN_INTERVAL_SECONDS:
                    del _last_started[path]
            _last_started[database] = now
            return True
    except Exception as error:
        print(f"Slugchat could not schedule history maintenance for {database}: {error}", file=sys.stderr)
        return False
