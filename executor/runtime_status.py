"""Report the executor and installed plugin fingerprints without reading player data."""

import json
import os
import platform
import re
from datetime import datetime, timezone
from hashlib import file_digest, sha256
from pathlib import Path
from uuid import uuid4


SOURCE_ROOT = Path(__file__).resolve().parent
PLUGIN_DIRECTORY = Path("RainWorld_Data/StreamingAssets/mods/slugchat")
OBSERVED_FLAGS = (
    "primitiveNavigationSupported", "actionScriptsSupported", "soloResumeSupported", "soloSpectatorChatSupported",
    "shelterReturnSupported", "dryCorridorSupported", "flatFloorSupported",
    "inputLeaseSupported", "mobileTargetSupported", "equipmentControlSupported", "equipmentPlacementSupported", "toolForageSupported",
    "localEncounterPolicySupported", "motionProfilesSupported",
)


def source_sha256(root):
    """Match the release fingerprint using disk bytes, never manifest-supplied paths."""
    if (root / "slugchat").is_dir():
        paths = list(root.glob("*.py"))
        for package in ("slugchat", "context", "memory"):
            paths.extend((root / package).rglob("*.py"))
    elif (root / "slugchat_mcp.py").is_file():
        # Public Alpha 1 shipped only top-level modules and two flat packages.
        paths = [p for folder in (root, root / "context", root / "memory") for p in folder.glob("*.py")]
    else:
        return None
    files = sorted(path.relative_to(root).as_posix() for path in paths if path.is_file())
    if not files:
        return None
    digest = sha256()
    try:
        for name in files:
            digest.update(name.encode("utf-8") + b"\0")
            with (root / name).open("rb") as source:
                digest.update(file_digest(source, "sha256").digest())
    except OSError:
        return None
    return digest.hexdigest()


def _release_fingerprint(root):
    if root.name != "executor" or not (root / "slugchat").is_dir():
        return None
    try:
        manifest = json.loads((root.parent / "manifest.json").read_bytes())
    except (OSError, ValueError):
        return None
    expected = manifest.get("executorSourceSha256") if isinstance(manifest, dict) else None
    return expected if isinstance(expected, str) and re.fullmatch("[0-9a-fA-F]{64}", expected) else None


def hashes_match(actual, expected):
    return actual == expected.lower() if actual and expected else None


class ExecutorRuntime:
    def __init__(self, source_root):
        self.source_root = source_root
        # Public source has executor/ below the repository root. Releases ship a sibling manifest.
        checkout = (source_root / ".git").exists() or (
            source_root.name == "executor" and (source_root.parent / ".git").exists()
            and not (source_root.parent / "manifest.json").is_file()
        )
        self.source_kind = "checkout" if checkout else "standalone"
        self.started_at = datetime.now(timezone.utc).isoformat(timespec="seconds")
        self.instance_id = uuid4().hex
        self.startup_sha256 = source_sha256(source_root)

    def report(self, expected):
        disk_sha256 = source_sha256(self.source_root)
        if expected is None:
            expected = _release_fingerprint(self.source_root)
        return {
            "instanceId": self.instance_id, "startedAtUtc": self.started_at, "pid": os.getpid(),
            "pythonVersion": platform.python_version(), "sourceKind": self.source_kind,
            "startupSourceSha256": self.startup_sha256, "diskSourceSha256": disk_sha256,
            "matchesSourceOnDisk": hashes_match(self.startup_sha256, disk_sha256),
            "matchesExpectedSource": hashes_match(self.startup_sha256, expected),
        }


def game_root():
    override = os.environ.get("SLUGCHAT_GAME_ROOT")
    if override:
        return Path(override)
    steam = Path(os.environ.get("ProgramFiles(x86)", "C:/Program Files (x86)")) / "Steam"
    default = steam / "steamapps/common/Rain World"
    # Legacy hosts may omit the game directory. Consult Steam's library list
    # without relying on a particular secondary drive letter.
    try:
        lines = (steam / "steamapps/libraryfolders.vdf").read_text(encoding="utf-8").splitlines()
    except (OSError, UnicodeError):
        return default
    for line in lines:
        fields = line.split('"')
        if len(fields) >= 5 and fields[1] == "path":
            candidate = Path(fields[3].replace("\\\\", "\\")) / "steamapps/common/Rain World"
            if (candidate / PLUGIN_DIRECTORY / "plugins/Slugchat.dll").is_file():
                return candidate
    return default


def installed_plugin(expected):
    root = game_root() / PLUGIN_DIRECTORY
    try:
        with (root / "plugins" / "Slugchat.dll").open("rb") as plugin:
            digest = file_digest(plugin, "sha256").hexdigest()
    except FileNotFoundError:
        return {"status": "missing", "sha256": None, "matchesExpectedSha256": None}
    except OSError:
        return {"status": "unreadable", "sha256": None, "matchesExpectedSha256": None}
    return {"status": "read", "sha256": digest, "matchesExpectedSha256": hashes_match(digest, expected)}


def bridge_status(reply=None, *, reason=None):
    state = reply.get("state") if reply else None
    observed = isinstance(state, dict)
    flags = {key: state[key] if observed and type(state.get(key)) is bool else None for key in OBSERVED_FLAGS}
    game_pid = reply.get("gamePid") if observed else None
    return {
        "status": "observed" if observed else "not_requested" if reason is None else "unavailable",
        "reason": reason,
        "gamePid": game_pid if type(game_pid) is int and game_pid > 0 else None,
        **role_scope(state if observed else {}),
        "protocolVersion": None,
        "loadedDllSha256": None,
        "capabilities": {
            **flags,
            "encounterEventsSupported": True if observed and "nativeIncidentEvents" in reply else None,
        },
    }


def role_scope(state):
    slot, mode, session = (state.get(key) for key in ("slot", "sessionMode", "sandboxSessionId"))
    return {
        "slot": slot if type(slot) is int and 1 <= slot <= 4 else None,
        "sessionMode": mode if mode in ("menu", "story", "sandbox") else None,
        "sandboxSessionId": session if mode == "sandbox" and type(session) is int and session > 0 else None,
    }


if __name__ == "__main__":
    print(json.dumps({"sourceSha256": source_sha256(SOURCE_ROOT)}))
