"""Print a local stdio MCP server definition without editing the host."""
import argparse
import json
from pathlib import Path
import sys


def configuration(root, game):
    executor = root / "executor"
    python = executor / ".venv/Scripts/python.exe"
    script = executor / "slugchat_mcp.py"
    for path in (python, script, game / "RainWorld_Data/StreamingAssets/mods/slugchat/plugins/Slugchat.dll"):
        if not path.is_file():
            raise FileNotFoundError(path)
    return {"mcpServers": {"slugchat": {
        "command": str(python), "args": ["-B", "-u", str(script), "--actor"],
        "cwd": str(executor), "env": {"PYTHONUTF8": "1", "SLUGCHAT_PORT": "38472",
                                      "SLUGCHAT_GAME_ROOT": str(game)}}}}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("game", type=Path)
    args = parser.parse_args()
    try:
        print(json.dumps(configuration(Path(__file__).resolve().parent, args.game.resolve()), indent=2))
    except FileNotFoundError as error:
        sys.exit(f"Missing file: {error}")
