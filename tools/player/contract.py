"""Shared archive contract. Stdlib only, also used before importing any client library."""
from hashlib import file_digest, sha256
import json
import re

RELEASE_VERSION = "0.2.0"
PYTHON = "3.14.11"
ARGS = ["-B", "-X", "utf8", "-m", "slugchat.adapters.mcp_actor"]
TOOLS = ["session", "play", "look", "tactics", "manual_move"]
MOD = {"slugchat/modinfo.json", "slugchat/plugins/Slugchat.dll",
       "slugchat/plugins/SlugchatJollyAiPreview.dll"}
REQUIRED = MOD | {"runtime/python.exe", "runtime/python314._pth", "runtime/python314.zip",
                  "executor/slugchat/adapters/mcp_actor.py", "assistant/win64.lock",
                  "assistant/contract.py", "assistant/setup.py", "assistant/hosts.py",
                  "安装 Slugchat.cmd", "检查连接.cmd", "README.md", "AGENT_INSTALL.md",
                  "1 安装协助.txt", "2 连接排错.txt", "3 开始游戏.txt"}


class Problem(Exception):
    """Safe to show verbatim, never contains raw third-party exceptions."""


def digest(path):
    with path.open("rb") as stream:
        return file_digest(stream, "sha256").hexdigest()


def fingerprint(hashes):
    result = sha256()
    for path in sorted(hashes):
        if path.startswith("executor/"):
            result.update(path[9:].encode() + b"\0" + bytes.fromhex(hashes[path]))
    return result.hexdigest()


def verify(root):
    manifest = json.loads((root / "manifest.json").read_bytes())
    hashes = manifest["sha256"]
    actual = {p.relative_to(root).as_posix() for p in root.rglob("*") if p.is_file()}
    # Explorer may leave unrelated files next to the extracted ZIP. No extra code inside.
    inside = {p for p in actual if p.split("/")[0] in ("runtime", "executor", "assistant", "lib", "slugchat")}
    if (manifest.get("version") != RELEASE_VERSION
            or manifest.get("python") != PYTHON or manifest.get("channel") != "v2-win64"
            or not REQUIRED <= hashes.keys() <= actual or inside - hashes.keys()
            or {p for p in hashes if p.startswith("slugchat/")} != MOD
            or "executor/slugchat_mcp.py" in hashes
            or manifest["args"] != ARGS or manifest["tools"] != TOOLS
            or not re.fullmatch("[0-9a-f]{40}", manifest["gitCommit"])
            or manifest["executorSourceSha256"] != fingerprint(hashes)):
        raise Problem("文件不全或混入其他版本。请重新下载并解压到新的空文件夹。")
    for name, expected in hashes.items():
        if digest(root / name) != expected:
            raise Problem("文件校验失败（" + name.split("/")[0] + "）。请重新下载并完整解压。")
    info = json.loads((root / "slugchat/modinfo.json").read_bytes())
    dll = (root / "slugchat/plugins/Slugchat.dll").read_bytes()
    if (info["id"] != "slugchat" or info["version"] != manifest.get("modVersion")
            or b"RecordQaCombatInput" in dll or b"QaDebugOverlay" in dll):
        raise Problem("检测到版本冲突或调试插件，请使用同一份正式构建。")
    return manifest
