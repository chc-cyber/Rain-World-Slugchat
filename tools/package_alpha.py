"""Build the Windows Public Alpha from a single committed source tree."""
import argparse
from hashlib import sha256
import json
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
from zipfile import ZipFile, ZipInfo, ZIP_DEFLATED

ROOT = Path(__file__).resolve().parents[1]
VERSION = "0.1.0"
MODS = {
    "slugchat": ("build.ps1", "Slugchat.dll"),
    "slugchat-jolly-ai-ui": ("jolly/build.ps1", "SlugchatJollyAiPreview.dll"),
}


def package(source, output, commit, archive):
    names = (source / "tools/alpha-executor.txt").read_text(encoding="ascii").splitlines()
    actual = {p.relative_to(source).as_posix() for d in ("", "context", "memory")
              for p in (source / d).glob("*.py")}
    if set(names) != actual or len(names) != len(actual) or "slugchat_mcp.py" not in actual:
        raise ValueError(f"Review executor allowlist: {sorted(actual ^ set(names))}")
    files = {"executor/" + name: (source / name).read_bytes() for name in names + ["requirements.txt"]}
    files["configure.py"] = (source / "tools/configure.py").read_bytes()
    readme = (source / "README.md").read_text(encoding="utf-8")
    guide = readme.split("<!-- player-guide -->")
    if len(guide) != 3:
        raise ValueError("Missing player guide boundaries")
    files["README.md"] = guide[1].strip().encode("utf-8") + b"\n"
    versions = {}
    for folder, (_, dll) in MODS.items():
        for name in ("modinfo.json", "plugins/" + dll):
            path = folder + "/" + name
            files[path] = (output / path).read_bytes()
        versions[folder] = json.loads(files[folder + "/modinfo.json"])["version"]
    fingerprint = sha256()
    for name in sorted(names):
        fingerprint.update(name.encode() + b"\0" + sha256(files["executor/" + name]).digest())
    manifest = {"version": VERSION, "channel": "Public Alpha", "gitCommit": commit,
                "modVersions": versions, "executorSourceSha256": fingerprint.hexdigest(),
                "sha256": {k: sha256(v).hexdigest() for k, v in files.items()}}
    files["manifest.json"] = json.dumps(manifest, sort_keys=True, indent=2).encode() + b"\n"
    with ZipFile(archive, "x") as bundle:
        for name, data in sorted(files.items()):
            bundle.writestr(ZipInfo(name), data, compress_type=ZIP_DEFLATED)
    with ZipFile(archive) as bundle:
        if sorted(bundle.namelist()) != sorted(files) or any(bundle.read(k) != v for k, v in files.items()):
            raise ValueError("Archive readback mismatch")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--game-root", type=Path, required=True)
    args = parser.parse_args()
    game = args.game_root.resolve(strict=True)

    def git(*args):
        return subprocess.check_output(["git", *args], cwd=ROOT).strip()

    if git("status", "--porcelain", "--untracked-files=all"):
        raise SystemExit("Use a clean checkout for release builds")
    commit = git("rev-parse", "HEAD").decode("ascii")
    scratch = ROOT / "build/scratch"
    scratch.mkdir(parents=True, exist_ok=True)
    with TemporaryDirectory(dir=scratch, prefix="alpha-dist-") as tmp:
        source, output = Path(tmp) / "source", Path(tmp) / "output"
        snapshot = Path(tmp) / "snapshot.zip"
        git("archive", "--format=zip", "-o", str(snapshot), commit, "--",
            "mod", "jolly/src", "jolly/build.ps1", "jolly/modinfo.json", "build.ps1",
            "tools/qa/NativeBuild.ps1", "tools/alpha-executor.txt", "tools/configure.py",
            "README.md", "requirements.txt", ":(top,glob)*.py", "context", "memory")
        with ZipFile(snapshot) as bundle:
            bundle.extractall(source)
        for folder, (script, _) in MODS.items():
            subprocess.run(["pwsh", "-NoProfile", "-File", source / script, "-GameRoot", game,
                            "-OutputDirectory", output / folder], cwd=source, check=True)
        archive = Path(tmp) / f"Slugchat-v{VERSION}-alpha-{commit[:12]}.zip"
        package(source, output, commit, archive)
        destination = ROOT / "build/current" / archive.name
        destination.parent.mkdir(parents=True, exist_ok=True)
        archive.replace(destination)
        print(destination, sha256(destination.read_bytes()).hexdigest())


if __name__ == "__main__":
    main()
