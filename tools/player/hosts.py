"""Translate one stdio launch into user-selected host configuration. No subprocesses here."""
from copy import deepcopy
from io import StringIO
import json
import os
from pathlib import Path

import tomlkit
from ruamel.yaml import YAML

from contract import ARGS, Problem

KEY = "slugchat-v2"
NAMES = {"slugchat", KEY}
SERVER = "@deepseek-ai/dsh-mcp-manager/server"
CLIENT = "@deepseek-ai/dsh-mcp-client"
FIELDS = ("command", "args", "cwd", "env")
CONFLICT = "发现多个 Slugchat 入口或同名服务。请先在客户端检查并停用旧入口，只保留一个。"
HELP = {
    "codex": "重启 Codex，在新会话的 MCP 设置或 /mcp 中检查 slugchat-v2。",
    "antigravity": "重启 Antigravity，在 Plugins → Installed → MCP Servers 找到 slugchat-v2，点 ⋮ → Restart。",
    "deepseek": "重启 DeepSeek Harness 的所选配置档，在设置 → MCP 查看 slugchat-v2，打开新对话。",
    "generic": "打开客户端设置 → MCP → 添加本地 stdio，按生成的文件填写各栏并重载。只有网址框时请换支持本地工具的软件。"
}


def location(host, profile="desktop"):
    home = Path.home()
    if host == "codex":
        return Path(os.getenv("CODEX_HOME") or home / ".codex") / "config.toml"
    if host == "antigravity":
        return home / ".gemini/config/mcp_config.json"
    if host == "deepseek":
        return Path(os.getenv("DSH_HOME") or home / ".dsh") / "profiles" / profile / "cordis.patch.yml"
    return None


def launch(app, game, old=None):
    env = dict(PYTHONUTF8="1", SLUGCHAT_PORT="38472", SLUGCHAT_GAME_ROOT=str(game),
               SLUGCHAT_DATA_DIR=str(Path(os.environ["LOCALAPPDATA"]) / "Slugchat"),
               SLUGCHAT_DISABLE_MANUAL_MOVE="0")
    previous = (old or {}).get("env", {})
    for key in ("SLUGCHAT_DATA_DIR", "SLUGCHAT_LEGACY_DATA_DIR", "SLUGCHAT_PORT",
                "SLUGCHAT_DISABLE_MANUAL_MOVE", "SLUGCHAT_LEARN_FROM_PLAY"):
        if key in previous:
            value = previous[key]
            if not isinstance(value, str) or (key.endswith("_DIR") and not Path(value).is_absolute()):
                raise Problem("原角色数据目录需要绝对路径，请先在客户端核对。")
            env[key] = str(value)
    if not env["SLUGCHAT_PORT"].isdigit() or not 1 <= int(env["SLUGCHAT_PORT"]) <= 65535:
        raise Problem("原连接端口无效，请核对旧条目。")
    return dict(command=str(app / "runtime/python.exe"), args=ARGS, cwd=str(app / "executor"), env=env)


def unique(pairs):
    result = {}
    for key, val in pairs:
        if key in result:
            raise ValueError("Duplicate JSON key")
        result[key] = val
    return result


def parse(host, data):
    text = data.decode("utf-8-sig")
    if host == "codex":
        return tomlkit.parse(text)
    if host == "deepseek":
        # Round-trip mode keeps !!js scalars inert. Never evaluate templates.
        yaml = YAML(typ="rt")
        yaml.preserve_quotes = True
        rows = yaml.load(text)
        if rows is None and all(not s.strip() or s.lstrip().startswith("#") for s in text.splitlines()):
            return []
        return rows
    return json.loads(text, object_pairs_hook=unique) if text.strip() else {}


def encode(host, doc):
    if host == "codex":
        text = tomlkit.dumps(doc)
    elif host == "deepseek":
        out = StringIO()
        YAML(typ="rt").dump(doc, out)
        text = out.getvalue()
    else:
        text = json.dumps(doc, ensure_ascii=False, indent=2) + "\n"
    return text.encode("utf-8")


def guard_alias(name, entry):
    if name not in NAMES and isinstance(entry, dict):
        args = str(entry.get("args", []))
        if "slugchat_mcp.py" in args or "slugchat.adapters.mcp_actor" in args:
            raise Problem("发现自定义 Slugchat 入口。请先备份并移出旧条目，以免重复启动。")


def find(host, doc):
    """Return (container, key, old launch). Refuse ambiguous migrations."""
    found = []
    if host == "deepseek":
        if not isinstance(doc, list):
            raise ValueError("Expected Cordis patch sequence")
        for patch in doc:
            for row in [patch, *patch.get("insert", [])]:
                cfg = row.get("config", {})
                if not isinstance(cfg, dict):
                    continue
                if row.get("id") == "mcp-manager":
                    servers = cfg.get("servers", {})
                    for name, entry in servers.items():
                        guard_alias(name, entry)
                    for key in NAMES.intersection(servers):
                        found.append((servers, key, servers[key]))
                if row.get("name") in (CLIENT, SERVER):
                    guard_alias(cfg.get("serverName"), cfg)
                if cfg.get("serverName") in NAMES or row.get("id") == "mcp-server-slugchat-v2":
                    if row.get("name") not in (CLIENT, SERVER) or row.get("disabled"):
                        raise Problem(CONFLICT)
                    found.append((row, "config", cfg))
    else:
        table = doc.get("mcp_servers" if host == "codex" else "mcpServers", {})
        for name, entry in table.items():
            guard_alias(name, entry)
        for key in NAMES.intersection(table):
            found.append((table, key, table[key]))
    if len(found) > 1:
        raise Problem(CONFLICT)
    if found:
        old = found[0][2]
        args = " ".join(old.get("args", []))
        if "--host" in args or not any(s in args for s in ("slugchat.adapters.mcp_actor", "slugchat_mcp.py")):
            raise Problem(CONFLICT)
        return found[0]
    return None, None, None


def merge(host, data, app, game):
    doc = parse(host, data)
    table, key, old = find(host, doc)
    spec = launch(app, game, old)
    value = deepcopy(spec)
    if host == "deepseek":
        value.update(transport="stdio", startupTimeoutMs=60000, toolCallTimeoutMs=90000)
        if old is None:
            table, key = {"id": "mcp-server-slugchat-v2", "name": SERVER}, "config"
            doc.append({"insert": [table]})
        if key == "config":
            value["serverName"] = KEY
    else:
        if host == "codex":
            value.update(startup_timeout_sec=60, tool_timeout_sec=90)
        if host == "antigravity":
            value.update(timeoutSeconds=90)
        name = "mcp_servers" if host == "codex" else "mcpServers"
        if name not in doc:
            doc[name] = tomlkit.table() if host == "codex" else {}
        table = doc[name]
    if key and key not in ("config", KEY):
        del table[key]
    table["config" if key == "config" else KEY] = value
    result = encode(host, doc)
    if host == "deepseek" and data.strip() and all(not s.strip() or s.lstrip().startswith(b"#")
                                                   for s in data.splitlines()):
        result = data.rstrip() + b"\n" + result
    check = parse(host, result)
    # ruamel tagged scalars (e.g. !!js) compare by identity, not by content.
    if encode(host, check) != result or find(host, check)[2] != value:
        raise Problem("配置转换后校验失败，原配置保持不变。")
    return result, spec
