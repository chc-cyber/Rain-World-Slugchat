"""Windows player assistant. Launch using the embedded interpreter only."""
from contextlib import ExitStack
from datetime import datetime
import asyncio
import json
import os
from pathlib import Path
import re
import shutil
import socket
import subprocess
import sys
from tempfile import TemporaryDirectory
from uuid import uuid4

from contract import MOD, TOOLS, Problem, digest, verify

ROOT = Path(__file__).resolve().parents[1]
MODS = Path("RainWorld_Data/StreamingAssets/mods")
OLD = "slugchat-jolly-ai-ui"


def valid_game(path):
    return (path / "RainWorld.exe").is_file() and (path / MODS).is_dir()


def discover(steam_roots):
    libraries = set(steam_roots)
    for root in steam_roots:
        try:
            text = (root / "steamapps/libraryfolders.vdf").read_text(encoding="utf-8-sig")
            for value in re.findall(r'"path"\s+"([^"]+)"', text, re.I):
                libraries.add(Path(value.replace("\\\\", "\\")))
        except (OSError, UnicodeError):
            continue
    return sorted(game for lib in libraries if valid_game(game := lib / "steamapps/common/Rain World"))


def steam_games():
    import winreg
    roots = [Path(os.environ.get("ProgramFiles(x86)", r"C:\Program Files (x86)")) / "Steam"]
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, r"Software\Valve\Steam") as key:
            roots.append(Path(winreg.QueryValueEx(key, "SteamPath")[0]))
    except OSError:
        pass
    return discover(roots)


def choose_game():
    games = steam_games()
    for number, game in enumerate(games, 1):
        print(number, game)
    answer = input("选游戏编号，或粘贴 Steam → 管理 → 浏览本地文件 打开的目录（仅一份可回车）\n> ").strip()
    if not answer and len(games) == 1:
        return games[0].resolve()
    if answer.isdigit() and 1 <= int(answer) <= len(games):
        return games[int(answer) - 1].resolve()
    if answer:
        return Path(answer.strip('"')).resolve()
    raise Problem("没有选中游戏。请从 Steam 复制含 RainWorld.exe 的文件夹路径。")


async def probe(spec):
    """Only initialize and list. Never call any role tool or inherit a player's data."""
    from mcp import ClientSession, StdioServerParameters
    from mcp.client.stdio import stdio_client
    with TemporaryDirectory() as tmp, open(os.devnull, "w") as errors:
        env = dict(spec["env"], SLUGCHAT_PORT="0", SLUGCHAT_DATA_DIR=tmp, SLUGCHAT_LEGACY_DATA_DIR=tmp)
        expected = TOOLS[:-1] if env["SLUGCHAT_DISABLE_MANUAL_MOVE"] == "1" else TOOLS
        params = StdioServerParameters(**{**spec, "env": env})
        async with asyncio.timeout(55), stdio_client(params, errlog=errors) as streams:
            async with ClientSession(*streams) as session:
                hello = await session.initialize()
                names = [item.name for item in (await session.list_tools()).tools]
                if hello.serverInfo.name != "Slugchat v2" or sorted(names) != sorted(expected):
                    raise Problem("工具版本不符。请重新安装 v2。")
    return names


def handshake(spec):
    try:
        return asyncio.run(probe(spec))
    except Exception as exc:
        raise Problem("执行器启动或工具握手失败。关闭旧进程，重新解压并安装完整包。") from exc


def online(port):
    try:
        with socket.create_connection(("127.0.0.1", int(port)), timeout=2) as sock:
            sock.sendall(b'{"op":"runtime_handshake","gameProcess":true}\n')
            with sock.makefile("rb") as stream:
                reply = json.loads(stream.readline(4096))
            return (isinstance(reply, dict) and reply.get("ok") is True
                    and type(reply.get("gamePid")) is int and reply["gamePid"] > 0)
    except (OSError, ValueError):
        return False


def mod_ok(game, manifest):
    mods = game / MODS
    return (not (mods / OLD).exists()
            and {p.relative_to(mods).as_posix() for p in (mods / "slugchat").rglob("*") if p.is_file()} == MOD
            and all(digest(mods / name) == manifest["sha256"][name] for name in MOD))


def read(path):
    return path.read_bytes() if path.is_file() else b""


def atomic(path, data):
    path.parent.mkdir(exist_ok=True, parents=True)
    tmp = path.with_name("." + uuid4().hex + ".tmp")
    try:
        tmp.write_bytes(data)
        tmp.replace(path)
    finally:
        tmp.unlink(missing_ok=True)


def plan(base, game, host, config):
    import hosts
    if not valid_game(game):
        raise Problem("游戏目录不对。请从 Steam 复制含 RainWorld.exe 的文件夹路径。")
    if (config.is_symlink() or not config.is_absolute() or config.is_relative_to(base / "app")
            or config.is_relative_to(game / MODS)):
        raise Problem("配置使用链接或相对路径，请选择实际文件。")
    if host == "deepseek" and len(config.parents) >= 3:
        shared = config.parents[2] / "cordis.patch.yml"
        if shared.exists() and b"slugchat" in shared.read_bytes().lower():
            raise Problem("共享配置也包含 Slugchat，请先核对 DeepSeek 的全局入口以免重复加载。")
    if config.exists() and not config.is_file():
        raise Problem("请选择客户端配置文件。")
    original = read(config)
    try:
        merged, spec = hosts.merge(host, original, base / "app", game)
    except Problem:
        raise
    except Exception as exc:
        raise Problem("无法安全合并配置。请检查格式或选择「其他」导出本机参数，原文件未改动。") from exc
    return original, merged, spec


def install(source, base, game, host, config, prepared, *, verified=None):
    """Stage on each destination volume. Roll back every completed replacement in reverse."""
    manifest = verified or verify(source)
    app, mods = base / "app", game / MODS
    original, merged, spec = prepared
    if (base.is_relative_to(game / MODS) or source.is_relative_to(game / MODS)
            or any(p.is_symlink() or p.is_junction() for p in (app, mods / "slugchat", mods / OLD))):
        raise Problem("请解压到模组目录之外的独立文件夹，并检查安装目录是否为链接。")
    if prepared != plan(base, game, host, config):
        raise Problem("配置已变化，请关闭客户端并重新安装。")
    tag = datetime.now().strftime("%Y%m%d-%H%M%S-") + uuid4().hex[:6]
    backup = base / "backups" / tag
    native_backup = game / "Slugchat-backups" / tag
    receipt = base / "installed.json"
    same = False
    if app.exists():
        try:
            same = verify(app) == manifest
        except (OSError, ValueError, KeyError, Problem):
            pass
    replace_mod = not mod_ok(game, manifest)
    base.mkdir(parents=True, exist_ok=True)
    def swap(stack, target, saved, staged=None):
        if target.exists():
            saved.parent.mkdir(parents=True, exist_ok=True)
            target.rename(saved)
            stack.callback(saved.rename, target)
        if staged:
            staged.rename(target)
            stack.callback(target.rename, staged)

    def publish(stack, target, saved, before, after):
        if read(target) != before:
            raise Problem("配置已变化。请关闭客户端后重试。")
        if before == after:
            return
        if target.exists():
            saved.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(target, saved)
            stack.callback(atomic, target, before)
        else:
            stack.callback(target.unlink, missing_ok=True)
        atomic(target, after)
        if read(target) != after:
            raise Problem("写入后校验失败，请检查目录权限和磁盘空间。")

    with TemporaryDirectory(dir=base) as local, TemporaryDirectory(dir=game) as native:
        stage = Path(local) / "app"
        if not same:
            for name in [*manifest["sha256"], "manifest.json"]:
                dest = stage / name
                dest.parent.mkdir(parents=True, exist_ok=True)
                shutil.copyfile(source / name, dest)
            if verify(stage) != manifest:
                raise Problem("暂存校验失败，请重新解压。")
        plugin = Path(native) / "slugchat"
        if replace_mod:
            shutil.copytree(source / "slugchat", plugin)
        with ExitStack() as undo:
            if not same:
                swap(undo, app, backup / "app", stage)
            if replace_mod:
                swap(undo, mods / OLD, native_backup / OLD)
                swap(undo, mods / "slugchat", native_backup / "slugchat", plugin)
            publish(undo, config, backup / config.name, original, merged)
            if verify(app) != manifest or not mod_ok(game, manifest):
                raise Problem("安装读回失败，请核对游戏目录并退出游戏后重试。")
            if plan(base, game, host, config)[1:] != (merged, spec):
                raise Problem("客户端配置读回失败，请退出客户端并重试。")
            tools = handshake(spec)
            record = dict(tools=tools, game=str(game), config=str(config), host=host, version=manifest["version"],
                          modVersion=manifest["modVersion"], gitCommit=manifest["gitCommit"],
                          manifest=digest(app / "manifest.json"),
                          dll={name: digest(mods / name) for name in MOD if name.endswith(".dll")})
            # publish() compares bytes. MOD iteration can differ between installer processes.
            payload = json.dumps(record, indent=2, sort_keys=True).encode()
            publish(undo, receipt, backup / receipt.name, read(receipt), payload)
            undo.pop_all()
    return tag if backup.exists() or native_backup.exists() else None


def inspect_install(base):
    # Never execute a command read from an existing client file.
    if not (base / "installed.json").is_file():
        raise Problem("未找到安装记录。请先双击「安装 Slugchat」。")
    record = json.loads((base / "installed.json").read_bytes())
    app, game = base / "app", Path(record["game"])
    if not (app / "manifest.json").exists() or digest(app / "manifest.json") != record["manifest"]:
        raise Problem("执行器清单不匹配，请重新安装。")
    manifest = verify(app)
    if (record["gitCommit"] != manifest["gitCommit"] or record["version"] != manifest["version"]
            or record.get("modVersion") != manifest["modVersion"]
            or record["dll"] != {n: manifest["sha256"][n] for n in MOD if n.endswith(".dll")}):
        raise Problem("安装记录与当前版本不符，请核对安装目录。")
    if not mod_ok(game, manifest):
        raise Problem("游戏模组缺件、版本不符或发现旧菜单。请退出游戏并重新安装。")
    config, host = Path(record["config"]), record["host"]
    before, merged, spec = plan(base, game, host, config)
    import hosts
    if not before or hosts.find(host, hosts.parse(host, before))[2] != hosts.find(host, hosts.parse(host, merged))[2]:
        raise Problem("客户端启动配置缺失或已改变，请重新运行安装助手并选择该客户端。")
    tools = handshake(spec)
    connected = online(spec["env"]["SLUGCHAT_PORT"])
    if sorted(record.get("tools", tools)) != sorted(tools):
        raise Problem("本机工具集合已变化。请核对客户端配置并重新安装。")
    return dict(host=host, version=manifest["version"], modVersion=manifest["modVersion"],
                gitCommit=manifest["gitCommit"],
                tools=tools, bridge="responded" if connected else "no_response",
                next=next_step(host, connected))


def next_step(host, connected=None):
    import hosts
    if connected is None:
        return hosts.HELP[host]
    if not connected:
        return "游戏桥未应答。请在 Remix 启用 Jolly Co-op 和 Slugchat，应用并重启游戏。"
    return "游戏桥已应答。请把「2 连接排错」发给当前 AI，核对同一会话的工具、席位和进场回执。"


def version_label(info):
    return f"Slugchat v{info['version']}（Remix 模组 {info['modVersion']}）"


def diagnose(base):
    if not (base / "installed.json").is_file():
        print("未找到安装记录。请先双击「安装 Slugchat」。")
        return
    result = inspect_install(base)
    print(version_label(result), "执行器和两个插件校验通过", result["gitCommit"][:12])
    print("本机握手通过", ", ".join(result["tools"]))
    print("客户端实际工具待确认 · 分席待确认 · 进场待确认")
    print(result["next"])


def require_game_closed():
    tasks = subprocess.check_output([Path(os.environ["SystemRoot"]) / "System32/tasklist.exe", "/FI", "IMAGENAME eq RainWorld.exe", "/NH"])
    if b"rainworld.exe" in tasks.lower():
        raise Problem("请先退出 Rain World。")


def wizard(base, manifest):
    import hosts
    print(version_label(manifest), "· 请先退出游戏、旧执行器和要配置的客户端。")
    require_game_closed()
    game = choose_game()
    answer = input("选择电脑上的 AI 软件\n1 Codex   2 Antigravity   3 DeepSeek Harness   4 其他（导出配置）\n> ")
    host = {"1": "codex", "2": "antigravity", "3": "deepseek", "4": "generic"}.get(answer)
    if not host:
        raise Problem("没有选择客户端，已取消。")
    profile = "desktop"
    if host == "deepseek":
        profile = input("配置档名称（桌面版直接回车，网页版填 web）\n> ").strip() or "desktop"
        if not re.fullmatch("[a-zA-Z0-9_-]+", profile):
            raise Problem("请填写配置档名称。")
    config = hosts.location(host, profile) or base / "stdio.json"
    if host != "generic":
        print("将合并到", config)
        other = input("沿用此位置请回车。若软件显示其他配置位置，请粘贴完整文件路径\n> ").strip()
        if other:
            config = Path(other.strip('"'))
            if config.name != hosts.location(host, profile).name:
                raise Problem("文件名与所选软件不符，请选择对应客户端的配置文件。")
    prepared = plan(base, game, host, config)
    print("游戏目录", game, "\n程序目录", base / "app", "\n配置文件", config)
    mods = game / MODS
    for name in ("slugchat", OLD):
        if (mods / name).exists():
            try:
                version = json.loads((mods / name / "modinfo.json").read_bytes())["version"]
            except (OSError, ValueError, KeyError):
                version = "版本未知或损坏"
            print("已检测到游戏模组", name, version)
    if hosts.find(host, hosts.parse(host, prepared[0]))[2]:
        print("将更新已有 Slugchat 启动条目。旧版下载目录请保留，以便回退。")
    print("替换前会备份旧文件。保留角色和存档。确认旧执行器已关闭。")
    if input("输入 Y 安装，其他键取消\n> ").strip().lower() != "y":
        return
    print("正在校验、备份并测试本机连接，首次安装可能需要几分钟。请勿关闭窗口。", flush=True)
    tag = install(ROOT, base, game, host, config, prepared, verified=manifest)
    print("本机安装和握手已通过。客户端加载与游戏进场待确认。")
    if tag:
        print("备份编号", tag, "· 恢复方法见 README")
    print(hosts.HELP[host])
    if host == "generic":
        print(config)
        subprocess.run([Path(os.environ["SystemRoot"]) / "System32/notepad.exe", config], check=False)
    print("在 Remix 启用 Jolly Co-op 和 Slugchat，应用后重启游戏。")
    print("把「3 开始游戏」发给 AI。在 Jolly 把 P2 的「人类」切换为在线 AI。")


def agent(base, argv):
    """One JSON result, including after a restart. No paths or customer data."""
    import argparse
    import hosts

    class Parser(argparse.ArgumentParser):
        def error(self, message):
            raise Problem("请核对 AGENT_INSTALL.md 中的操作名、宿主和参数。")

    parser = Parser(allow_abbrev=False, add_help=False)
    parser.add_argument("action", choices=("plan", "install", "resume"))
    parser.add_argument("--host", choices=tuple(hosts.HELP))
    parser.add_argument("--profile")
    parser.add_argument("--game", type=Path)
    parser.add_argument("--config", type=Path)
    parser.add_argument("--yes", action="store_true")
    args = parser.parse_args(argv)
    if args.action == "resume":
        if len(argv) != 1:
            raise Problem("重启检查只接受 agent resume。")
        return dict(status="checked", **inspect_install(base))
    if not args.host or args.yes != (args.action == "install"):
        raise Problem("请指定 --host。仅在已获安装授权时使用 install --yes。")
    if args.profile is not None and (args.host != "deepseek" or not re.fullmatch("[a-zA-Z0-9_-]+", args.profile)):
        raise Problem("仅 DeepSeek Harness 可指定有效的配置档名称。")
    if args.game is None:
        games = steam_games()
        if len(games) != 1:
            raise Problem("未找到唯一游戏。请在 Steam 浏览本地文件，用 --game 指定游戏根目录。")
        game = games[0].resolve()
    else:
        if not args.game.is_absolute():
            raise Problem("请给出游戏根目录的绝对路径。")
        game = args.game.resolve()
    host = args.host
    config = hosts.location(host, args.profile or "desktop") or base / "stdio.json"
    if args.config is not None:
        if host == "generic" or args.config.name != config.name or not args.config.is_absolute():
            raise Problem("请核对配置文件名和绝对路径。通用模式只导出 stdio.json。")
        config = args.config
    require_game_closed()
    manifest = verify(ROOT)
    prepared = plan(base, game, host, config)
    before, merged, spec = prepared
    result = dict(host=host, version=manifest["version"], modVersion=manifest["modVersion"],
                  gitCommit=manifest["gitCommit"],
                  tools=TOOLS[:-1] if spec["env"]["SLUGCHAT_DISABLE_MANUAL_MOVE"] == "1" else TOOLS)
    if args.action == "plan":
        return dict(status="planned", **result, existingApp=(base / "app").exists(),
                    existingMod=(game / MODS / "slugchat").exists(),
                    legacyMenu=(game / MODS / OLD).exists(), configChange=before != merged,
                    next="核对目标及授权，关闭旧 Slugchat 服务后使用相同参数执行 install --yes。")
    tag = install(ROOT, base, game, host, config, prepared, verified=manifest)
    return dict(status="installed", **result, backup=tag, next=next_step(host))


def agent_main(base, argv):
    report = dict(clientTools="pending", seat="pending", story="pending", bridge="pending")
    try:
        report.update(agent(base, argv))
    except Problem as exc:
        report.update(status="blocked", next=str(exc))
    except Exception:
        report.update(status="blocked", next="请核对完整解压、程序是否退出及目录权限，再检查安装记录与备份。")
    print(json.dumps(report, ensure_ascii=False))
    return 1 if report["status"] == "blocked" else 0


def main(mode):
    base = Path(os.environ["LOCALAPPDATA"]) / "SlugchatPlayer"
    if mode == "agent":
        sys.exit(agent_main(base, sys.argv[2:]))
    print("Slugchat · 正在检查，请稍候…", flush=True)
    if mode == "check":
        diagnose(base)
        return
    manifest = verify(ROOT)
    if mode == "selftest":
        import hosts
        spec = hosts.launch(ROOT, ROOT)
        for toggle in ("0", "1"):
            spec["env"]["SLUGCHAT_DISABLE_MANUAL_MOVE"] = toggle
            print("MCP", handshake(spec))
    elif mode == "install":
        wizard(base, manifest)
    else:
        raise Problem("请使用随包的双击入口。")


if __name__ == "__main__":
    try:
        main(sys.argv[1])
    except (KeyboardInterrupt, EOFError):
        sys.exit("已中止。请重新运行助手检查安装状态。")
    except Problem as exc:
        sys.exit(str(exc))
    except Exception:
        sys.exit("操作未完成。请确认已完整解压、退出游戏和客户端且目录可写。升级时请核对备份和「检查连接」。")
