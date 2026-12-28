"""Build a self-contained Windows player ZIP from a clean commit."""
import argparse
import ast
from hashlib import sha256
from pathlib import Path
import json
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory
from urllib.request import urlopen
from zipfile import ZipFile, ZipInfo, ZIP_DEFLATED

from check_v2 import FORBIDDEN, executor_root, imported
from player.contract import ARGS, PYTHON, RELEASE_VERSION, REQUIRED, TOOLS, fingerprint, verify

ROOT = Path(__file__).resolve().parents[1]
EMBED = f"https://www.python.org/ftp/python/{PYTHON}/python-{PYTHON}-embed-amd64.zip"
DIGEST = "52b9775fe08eb7344068fb2ea161482cd78fdccbbe921603271cd60aaaec5964"


def executor_files(source):
    # Traverse local imports, including function-local imports and package initializers.
    modules = {}
    for folder in ("", "slugchat", "context", "memory"):
        for path in (source / folder).glob("**/*.py" if folder else "*.py"):
            name = ".".join(path.relative_to(source).with_suffix("").parts).removesuffix(".__init__")
            modules[name] = path
    pending = [name for name in modules if name.split(".")[0] == "slugchat"]
    seen = set()
    while pending:
        name = pending.pop()
        if name in seen:
            continue
        seen.add(name)
        path = modules[name]
        package = name if path.stem == "__init__" else name.rpartition(".")[0]
        tree = ast.parse(path.read_text(encoding="utf-8-sig"))
        for node in ast.walk(tree):
            for dep in imported(node, package):
                top = dep.split(".")[0]
                if top in FORBIDDEN:
                    raise ValueError(f"Legacy dependency {name} -> {dep}")
                while dep:
                    if dep in modules:
                        pending.append(dep)
                    dep = dep.rpartition(".")[0]
    return sorted(modules[name].relative_to(source) for name in seen)


def runtime(source, root, cache, offline):
    cache.mkdir(exist_ok=True, parents=True)
    archive = cache / "python.zip"
    if not archive.exists() and not offline:
        with urlopen(EMBED, timeout=90) as response:
            data = response.read()
        if sha256(data).hexdigest() != DIGEST:
            raise ValueError("CPython download checksum mismatch")
        archive.write_bytes(data)
    if sha256(archive.read_bytes()).hexdigest() != DIGEST:
        raise ValueError("Invalid cached python.zip")
    with ZipFile(archive) as bundle:
        bundle.extractall(root / "runtime")
    (root / "runtime/python314._pth").write_text(
        "python314.zip\n.\n../lib\n../lib/win32\n../lib/win32/lib\n../lib/pywin32_system32\n"
        "../assistant\n../executor\n", encoding="ascii")
    lock = source / "tools/player/win64.lock"
    pip = [sys.executable, "-m", "pip", "--disable-pip-version-check"]
    flags = ["--require-hashes", "--only-binary=:all:", "--python-version", PYTHON, "-r", lock]
    if not offline:
        subprocess.run([*pip, "download", "--dest", cache, *flags], check=True)
    subprocess.run([*pip, "install", "--no-index", "--find-links", cache, "--no-compile",
                    "--target", root / "lib", *flags], check=True)


def assemble(source, tmp, game, commit, offline):
    root = tmp / "player"
    mod = root / "slugchat"
    subprocess.run(["pwsh", "-NoProfile", "-File", source / "build.ps1", "-GameRoot", game,
                    "-OutputDirectory", mod], cwd=source, check=True)
    mod_version = json.loads((mod / "modinfo.json").read_bytes())["version"]
    if f'[BepInPlugin("slugchat", "Slugchat", "{mod_version}")]' not in (
            source / "mod/Plugin.cs").read_text(encoding="utf-8"):
        raise ValueError("Plugin and modinfo versions differ")
    executor = executor_root(source)
    for relative in executor_files(executor):
        dest = root / "executor" / relative
        dest.parent.mkdir(exist_ok=True, parents=True)
        shutil.copyfile(executor / relative, dest)
    runtime(source, root, ROOT / ".venv/dist", offline)
    for path in sorted(REQUIRED):
        if path.startswith("assistant/") or "/" not in path:
            dest = root / path
            dest.parent.mkdir(exist_ok=True, parents=True)
            folder = "docs" if path == "AGENT_INSTALL.md" else "tools/player"
            shutil.copyfile(source / folder / dest.name, dest)
    hashes = {}
    archive = tmp / f"Slugchat-v{RELEASE_VERSION}-v2-win64.zip"
    with ZipFile(archive, "x", compression=ZIP_DEFLATED) as bundle:
        def add(name, data):
            bundle.writestr(ZipInfo(name), data, compress_type=ZIP_DEFLATED)
        for path in sorted(p for p in root.rglob("*") if p.is_file()):
            name = path.relative_to(root).as_posix()
            if name.startswith(("lib/bin/", "lib/Scripts/")):
                continue  # pip-generated CLI shims can contain build paths
            data = path.read_bytes()
            if any(str(p).encode() in data for p in (ROOT, Path.home(), Path(sys.prefix))):
                raise ValueError("Build path in " + name)
            hashes[name] = sha256(data).hexdigest()
            add(name, data)
        manifest = dict(version=RELEASE_VERSION, modVersion=mod_version, channel="v2-win64",
                        gitCommit=commit, python=PYTHON,
                        args=ARGS, tools=TOOLS, executorSourceSha256=fingerprint(hashes), sha256=hashes)
        add("manifest.json", json.dumps(manifest, sort_keys=True, indent=2).encode() + b"\n")
    check = tmp / "unpacked"
    with ZipFile(archive) as bundle:
        bundle.extractall(check)
    verify(check)
    subprocess.run([check / "runtime/python.exe", "-B", "-X", "utf8", check / "assistant/setup.py",
                    "selftest"], cwd=check, check=True, timeout=100)
    return archive


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--game-root", required=True, type=Path)
    parser.add_argument("--offline", action="store_true", help="use verified .venv/dist only")
    args = parser.parse_args()

    def git(*args):
        return subprocess.check_output(["git", *args], cwd=ROOT).strip()

    if git("status", "--porcelain", "--untracked-files=all"):
        raise SystemExit("Use a clean checkout for release builds")
    commit = git("rev-parse", "HEAD").decode("ascii")
    scratch = ROOT / "build/scratch"
    scratch.mkdir(parents=True, exist_ok=True)
    with TemporaryDirectory(dir=scratch) as tmp:
        base = Path(tmp)
        snapshot = base / "snapshot.zip"
        inputs = (["executor"] if executor_root(ROOT) != ROOT else
                  [":(top,glob)*.py", "context", "memory", "slugchat"])
        git("archive", "--format=zip", "-o", str(snapshot), commit, "--", "mod", "jolly/src",
            "jolly/build.ps1", "build.ps1", "tools/qa/NativeBuild.ps1", "tools/player", "docs/AGENT_INSTALL.md",
            *inputs)
        with ZipFile(snapshot) as bundle:
            bundle.extractall(base / "src")
        archive = assemble(base / "src", base, args.game_root.resolve(strict=True), commit, args.offline)
        destination = ROOT / "build/current" / archive.name
        destination.parent.mkdir(parents=True, exist_ok=True)
        archive.replace(destination)
        print(destination, sha256(destination.read_bytes()).hexdigest())


if __name__ == "__main__":
    main()
