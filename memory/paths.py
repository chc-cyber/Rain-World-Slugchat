"""Find the player data directory and import the state used by older releases."""

from contextlib import closing
from functools import lru_cache
import json
import os
from pathlib import Path
import re
import shutil
import sqlite3
import sys
from tempfile import TemporaryDirectory
from time import monotonic

from .history import HISTORY_FILE


LEGACY_DIRECTORY = Path(__file__).resolve().parents[1] / "journeys"
LEGACY_DATABASES = (HISTORY_FILE, "teammate-reports.sqlite3")
LEGACY_MAP = re.compile(r"map-[^-]+-\d+-(?:(?:-?\d+|None)-)?\d+\.json")
LEGACY_COURAGE = re.compile(r"courage-[a-f0-9]{24}\.json")


def _data_directory():
    override = os.environ.get("SLUGCHAT_DATA_DIR")
    if override:
        return Path(override).expanduser().absolute()
    if os.name == "nt":
        local = os.environ.get("LOCALAPPDATA")
        return (Path(local) if local else Path.home() / "AppData" / "Local") / "Slugchat"
    if sys.platform == "darwin":
        return Path.home() / "Library" / "Application Support" / "Slugchat"
    xdg = os.environ.get("XDG_DATA_HOME")
    root = Path(xdg) if xdg and Path(xdg).is_absolute() else Path.home() / ".local" / "share"
    return root / "slugchat"


def _copy_database(source, candidate):
    deadline = monotonic() + 3

    def check_progress(status, _remaining, _total):
        if status != sqlite3.SQLITE_DONE and monotonic() >= deadline:
            raise TimeoutError(f"SQLite backup for {source} did not finish in time")

    with closing(sqlite3.connect(f"{source.resolve().as_uri()}?mode=ro", uri=True, timeout=0.25)) as original:
        with closing(sqlite3.connect(candidate)) as copy:
            original.backup(copy, pages=128, progress=check_progress, sleep=0.05)
            copy.execute("PRAGMA journal_mode=DELETE").fetchone()


def _import_file(source, destination):
    if destination.exists():
        return
    destination.parent.mkdir(parents=True, exist_ok=True)
    with TemporaryDirectory(prefix=".import-", dir=destination.parent) as directory:
        candidate = Path(directory) / source.name
        if source.name in LEGACY_DATABASES:
            _copy_database(source, candidate)
        else:
            shutil.copyfile(source, candidate)
            with candidate.open(encoding="utf-8") as copy:
                if not isinstance(json.load(copy), dict):
                    raise ValueError("expected a JSON object")
        try:
            if os.name == "nt":
                candidate.rename(destination)
            else:
                # POSIX rename replaces an existing destination. A link publishes
                # the completed copy atomically only if another process did not win.
                os.link(candidate, destination)
        except FileExistsError:
            pass


@lru_cache(maxsize=16)
def _import_legacy(source, destination):
    if source == destination:
        return
    try:
        files = [path for path in source.iterdir()
                 if path.name in LEGACY_DATABASES or LEGACY_MAP.fullmatch(path.name)
                 or LEGACY_COURAGE.fullmatch(path.name)]
    except FileNotFoundError:
        return
    for path in sorted(files):
        try:
            _import_file(path, destination / path.name)
        except (OSError, sqlite3.Error, ValueError) as error:
            raise OSError(f"Cannot import Slugchat player data from {path} into {destination}: {error}") from error


def player_data_directory(legacy_directory=None):
    """Return the per-user data path, importing existing state without replacing it."""
    directory = _data_directory()
    legacy = legacy_directory if legacy_directory is not None else os.environ.get("SLUGCHAT_LEGACY_DATA_DIR")
    source = Path(legacy).expanduser().absolute() if legacy else LEGACY_DIRECTORY
    _import_legacy(source, directory)
    return directory
