"""Launch a Windows watcher that survives the MCP session and follows the game process."""

import argparse
from datetime import datetime, timezone
from hashlib import sha256
import json
import os
from pathlib import Path
import socket
import sqlite3
import subprocess
import sys
from tempfile import NamedTemporaryFile
from threading import Lock, Thread
from time import monotonic

from .game_process import game_identity, unique_watcher, wait_for_game_exit
from .history import HISTORY_FILE
from .paths import _data_directory, player_data_directory


PROBE_INTERVAL = 2
EXIT_REPORT = "history-maintenance-last.json"
_lock = Lock()
_last_probe = {}
_started = {}


def _start_watcher(port, pid):
    game = None
    try:
        game = game_identity(pid)
        if not game:
            return
        with _lock:
            if _started.get(port) == game:
                return
            _started[port] = game
        pid, started = game
        subprocess.Popen(
            [sys.executable, "-B", "-m", "memory.exit_history", str(port), str(pid), str(started)],
            cwd=Path(__file__).resolve().parents[1], close_fds=True,
            stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
            creationflags=subprocess.DETACHED_PROCESS | subprocess.CREATE_NEW_PROCESS_GROUP,
        )
    except OSError as error:
        print(f"Slugchat could not watch the game exit: {error}", file=sys.stderr)
        with _lock:
            if game is not None and _started.get(port) == game:
                del _started[port]
            _last_probe[port] = (pid, monotonic() + 30)


def watch_connected_game(port, pid):
    if os.name != "nt" or type(pid) is not int or not 0 < pid <= 0xffffffff:
        return
    with _lock:
        now = monotonic()
        previous = _last_probe.get(port)
        if previous and previous[0] == pid and now - previous[1] < PROBE_INTERVAL:
            return
        _last_probe[port] = (pid, now)
        try:
            Thread(target=_start_watcher, args=(port, pid), daemon=True, name="slugchat-game-exit").start()
        except RuntimeError as error:
            print(f"Slugchat could not start the game-exit probe: {error}", file=sys.stderr)


def _save_report(directory, report):
    path = directory / EXIT_REPORT
    temporary = None
    try:
        with NamedTemporaryFile(mode="w", encoding="utf-8", dir=directory, prefix=".history-exit-",
                                suffix=".tmp", delete=False) as output:
            temporary = Path(output.name)
            output.write(json.dumps(report, indent=2) + "\n")
        temporary.replace(path)
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)


def _bridge_listening(port):
    try:
        with socket.create_connection(("127.0.0.1", port), timeout=.1):
            return True
    except OSError:
        return False


def maintain_after_exit(port, pid, started):
    from .maintenance import compact_history_at_exit

    directory = _data_directory().resolve()
    key = sha256(os.path.normcase(str(directory)).encode()).hexdigest()[:24]
    with unique_watcher(f"Local\\SlugchatHistory-{key}-{pid}-{started}") as owner:
        if not owner or not wait_for_game_exit(pid, started):
            return
        report = {"game_pid": pid, "game_created": started,
                  "game_exited_at": datetime.now(timezone.utc).isoformat()}
        try:
            database = player_data_directory() / HISTORY_FILE
            if not database.is_file():
                return
            report.update(compact_history_at_exit(database, game_reopened=lambda: _bridge_listening(port)))
        except (OSError, sqlite3.Error, ValueError) as error:
            report.update(status="failed", reason=str(error))
        if directory.is_dir():
            _save_report(directory, report)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("port", type=int)
    parser.add_argument("pid", type=int)
    parser.add_argument("started", type=int)
    args = parser.parse_args()
    if os.name == "nt":
        maintain_after_exit(args.port, args.pid, args.started)


if __name__ == "__main__":
    main()
