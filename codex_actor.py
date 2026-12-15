"""Keep one Codex conversation and one role MCP connection open per AI cat."""

import argparse
import asyncio
from contextlib import asynccontextmanager, suppress
import json
import os
from pathlib import Path
import re
import shutil
import sys
from time import time_ns

from actor_client import ActorError, ResidentProvider, decision_kind, role_stdio
from actor_session import ActorSessionIdentity
from api_actor import actor_error_code, maintain_role_connection, role_environment
from codex_companion import COMPANION_INSTRUCTIONS, CompanionActor
from context.api_decision import INSPECTION_VIEWS, INTENT_KINDS, MAX_OBJECTIVE
from menu_agent import DEFAULT_PORT, ROLE_SLOTS
from model_api import ModelAPIError
from resident_solo import INSTRUCTIONS, SOLO_RESPONSE, play_resident
from navigation_repair import REPAIR_KIND, REPAIR_SCHEMA, repair_response
from tactical_preferences import TACTICAL_PREFERENCES, TACTICAL_PREFERENCE_RULE


ROOT = Path(__file__).resolve().parent
DEFAULT_MODEL = "gpt-5.6-sol"
SUPPORT_SCHEMA = {"type": ["object", "null"], "properties": {
    "kind": {"type": "string", "enum": ["floor", "beam"]}, "x": {"type": "integer"}, "y": {"type": "integer"}},
    "required": ["kind", "x", "y"], "additionalProperties": False}
SCHEMAS = {
    "abandon_cycle": {"type": "boolean"},
    "choice": {"type": ["integer", "null"]},
    "inspect": {"anyOf": [{"type": ["string", "null"], "enum": [*INSPECTION_VIEWS, None]},
                          {"type": "object", "properties": {"view": {"type": "string", "enum": ["navigation"]},
                                                               "target": {"type": "string"}, "via_support": SUPPORT_SCHEMA},
                           "required": ["view", "target", "via_support"], "additionalProperties": False}]},
    "intent": {"type": ["object", "null"], "properties": {"kind": {"type": "string", "enum": list(INTENT_KINDS)},
                                                            "target": {"type": "string"}, "via_support": SUPPORT_SCHEMA},
               "required": ["kind", "target", "via_support"], "additionalProperties": False},
    "summary": {"type": "string"},
    "text": {"type": ["string", "null"]},
    "target_slot": {"type": ["integer", "null"], "enum": [1, 2, 3, 4, None]},
    "tactical_preference": {"type": ["string", "null"], "enum": [*TACTICAL_PREFERENCES, None],
                            "description": TACTICAL_PREFERENCE_RULE.strip()},
}
MAX_SERVER_LINE = 2**20
MENU_RETRY_DELAY = 2


class CodexFault(RuntimeError):
    def __init__(self, code):
        self.code = code
        super().__init__(code)


def write_event(stream, event, **fields):
    row = {"wallNs": time_ns(), "event": {"type": event, **fields}}
    print(json.dumps(row, ensure_ascii=True, separators=(",", ":")), file=stream, flush=True)


class CodexLink:
    """Run one outstanding request or model turn on the app-server stdio stream."""

    def __init__(self, process, emit):
        self.process = process
        self.emit = emit
        self.serial = 0
        self.turn = None

    async def write(self, row):
        try:
            self.process.stdin.write((json.dumps(row, ensure_ascii=False) + "\n").encode())
            await self.process.stdin.drain()
        except (OSError, RuntimeError) as error:
            raise CodexFault("codex_pipe_closed") from error

    async def read(self):
        try:
            while line := await self.process.stdout.readline():
                try:
                    row = json.loads(line)
                except ValueError:
                    continue
                if not isinstance(row, dict):
                    continue
                if "method" in row and "id" in row:
                    await self.write({"id": row["id"], "error": {"code": -32601, "message": "No model-side tools"}})
                    continue
                return row
        except (OSError, ValueError) as error:
            raise CodexFault("codex_pipe_closed") from error
        raise CodexFault("codex_pipe_closed")

    async def request(self, method, params):
        self.serial += 1
        request = self.serial
        await self.write({"id": request, "method": method, "params": params})
        while (row := await self.read()).get("id") != request:
            pass
        result = row.get("result")
        if not isinstance(result, dict):
            raise CodexFault(method.replace("/", "_") + "_rejected")
        return result

    async def run_turn(self, thread, prompt, schema, model, effort, kind):
        self.emit("model.request", threadId=thread, kind=kind, input=prompt)
        reply = await self.request("turn/start", {
            "threadId": thread, "model": model, "effort": effort, "outputSchema": schema,
            "input": [{"type": "text", "text": prompt, "text_elements": []}],
        })
        self.turn = (reply.get("turn") or {}).get("id")
        if not isinstance(self.turn, str):
            raise CodexFault("codex_turn_missing")
        self.emit("turn.started", threadId=thread, turnId=self.turn, inputChars=len(prompt))
        text, usage = None, None
        while True:
            row = await self.read()
            params = row.get("params") or {}
            if params.get("threadId") != thread:
                continue
            method = row.get("method")
            turn = params.get("turn") or {}
            if (params.get("turnId") or turn.get("id")) != self.turn:
                continue
            if method == "thread/tokenUsage/updated":
                usage = params.get("tokenUsage")
            if method == "item/completed" and (item := params.get("item") or {}).get("type") == "agentMessage":
                if isinstance(item.get("text"), str):
                    text = item["text"]
                    self.emit("item.completed", threadId=thread, turnId=self.turn,
                              item={"type": "agent_message", "id": item.get("id"), "text": text})
            if method == "turn/completed":
                status = turn.get("status")
                self.emit("turn.completed", threadId=thread, turnId=self.turn, status=status,
                          tokenUsage=usage, outputChars=len(text) if text else 0)
                self.turn = None
                if status != "completed" or not text:
                    raise CodexFault("codex_turn_" + (status if status in {"failed", "interrupted"} else "empty"))
                return text

    async def interrupt(self, thread):
        turn = self.turn
        self.serial += 1
        request = self.serial
        await self.write({"id": request, "method": "turn/interrupt", "params": {"threadId": thread, "turnId": turn}})
        while True:
            row = await self.read()
            params = row.get("params") or {}
            if row.get("id") == request and "error" in row:
                raise CodexFault("codex_interrupt_rejected")
            if (row.get("method") == "turn/completed" and params.get("threadId") == thread
                    and (params.get("turn") or {}).get("id") == turn):
                self.turn = None
                self.emit("turn.interrupted", threadId=thread, turnId=turn)
                return


class CodexPlanner:
    """Recover the model process without touching the independent game-control session."""

    def __init__(self, spawn, cwd, model, effort, emit, *, objective=None, companion=False, on_thread=None):
        self.spawn = spawn
        self.cwd = cwd
        self.model = model
        self.effort = effort
        self.emit = emit
        self.objective = objective
        self.companion = companion
        self.on_thread = on_thread
        self.thread = None
        self.link = None

    async def connect(self):
        self.link = CodexLink(await self.spawn(), self.emit)
        await self.link.request("initialize", {"clientInfo": {"name": "slugchat-codex-actor", "version": "1"}})
        await self.link.write({"method": "initialized", "params": {}})
        if self.thread is None:
            instructions = "The local executor controls all game tools. Return the requested JSON."
            instructions += "\n" + (COMPANION_INSTRUCTIONS if self.companion else INSTRUCTIONS)
            if self.objective is not None:
                instructions += "\nObjective: " + self.objective
            reply = await self.link.request("thread/start", {
                "cwd": str(self.cwd), "model": self.model, "approvalPolicy": "never", "sandbox": "read-only",
                "developerInstructions": instructions,
            })
        else:
            reply = await self.link.request("thread/resume", {"threadId": self.thread, "excludeTurns": True})
        confirmed = (reply.get("thread") or {}).get("id")
        if not isinstance(confirmed, str) or (self.thread and confirmed != self.thread):
            raise CodexFault("codex_thread_mismatch")
        if reply.get("model", self.model) != self.model:
            raise CodexFault("codex_model_mismatch")
        self.emit("thread.resumed" if self.thread else "thread.started", threadId=confirmed,
                  model=self.model, effort=self.effort)
        self.thread = confirmed
        if self.on_thread:
            self.on_thread(confirmed)

    async def close(self):
        if not self.link:
            return
        process = self.link.process
        self.link = None
        if process.returncode is None:
            process.stdin.close()
            try:
                async with asyncio.timeout(.75):
                    await process.wait()
            except TimeoutError:
                with suppress(ProcessLookupError):
                    process.kill()
                await process.wait()

    async def complete(self, messages, *, max_tokens=160):
        prompt = "\n\n".join(item["content"] for item in messages)
        kind = decision_kind.get()
        if repair_response.get():
            kind = REPAIR_KIND
        keys = {"companion": ("choice", "text", "inspect", "intent", "target_slot"),
                 "cycle": ("summary",), "solo_retry": ("abandon_cycle",), "dialogue": ("text",),
                "choice": ("choice", "inspect", "intent")}.get(kind, ("choice",))
        if kind in {"choice", "companion"}:
            with suppress(ValueError):
                packet = json.loads(messages[-1]["content"])
                if isinstance(packet, dict) and packet.get("tacticalPlan"):
                    keys += ("tactical_preference",)
        schema = {"type": "object", "properties": {key: SCHEMAS[key] for key in keys},
                  "required": list(keys), "additionalProperties": False}
        if kind == "solo":
            schema = SOLO_RESPONSE
        elif kind == REPAIR_KIND:
            schema = REPAIR_SCHEMA
        try:
            if not self.link:
                await self.connect()
            return await self.link.run_turn(self.thread, prompt, schema, self.model, self.effort, kind)
        except asyncio.CancelledError:
            try:
                if self.link and self.link.turn:
                    async with asyncio.timeout(.75):
                        await self.link.interrupt(self.thread)
                else:
                    await self.close()
            except (TimeoutError, CodexFault):
                await self.close()
            raise
        except (CodexFault, OSError) as error:
            code = error.code if isinstance(error, CodexFault) else "codex_unavailable"
            self.emit("codex_error", code=code, threadId=self.thread)
            if code not in {"codex_turn_failed", "codex_turn_interrupted", "codex_turn_empty"}:
                await self.close()
            raise ModelAPIError(code, "Codex did not return a role decision") from None


@asynccontextmanager
async def role_session(port, trace, *, companion=False, name=None, slot=None, journal=None, measure_decision_latency=False):
    env = role_environment(port, "SLUGCHAT_API_KEY")
    env.update(SLUGCHAT_ACTOR_COMPACT="1", SLUGCHAT_ACTOR_TRACE=str(trace) + "-mcp.jsonl",
               SLUGCHAT_RESIDENT_TRACE=str(trace) + "-resident.jsonl")
    if companion:
        env.update(SLUGCHAT_COOP_WAIT_EVENTS="1", SLUGCHAT_MODEL_LIFECYCLE="1")
    if journal:
        env["SLUGCHAT_PLAY_JOURNAL"] = str(journal)
    if measure_decision_latency:
        env["SLUGCHAT_DECISION_TRACE"] = env["SLUGCHAT_RESIDENT_TRACE"]
    async with role_stdio(env, companion, name=name, slot=slot) as call:
        yield call


async def wait_for_stop(path):
    while not path.exists():
        await asyncio.sleep(.15)


class ThreadCheckpoint:
    """A launcher restart may resume only its explicitly selected role's saved thread."""

    def __init__(self, path, port, slot, model):
        self.path = path
        self.identity = {"port": port, "slot": slot, "model": model}
        self.bound = None

    def bind(self, state):
        habitat = state.get("habitat") or {}
        story = {key: habitat.get(key) for key in ("campaign", "saveSlot", "seed")}
        slot = self.identity["slot"] or state.get("slot")
        actor = ActorSessionIdentity.from_actor((*story.values(), slot))
        if state.get("sessionMode") not in (None, "story") or actor is None or not actor.persistent:
            raise ActorError("legacy_companion_requires_story")
        self.bound = {**self.identity, **story, "slot": slot}
        if not self.path.exists():
            return None
        try:
            record = json.loads(self.path.read_text(encoding="utf-8"))
        except (OSError, ValueError) as error:
            raise ActorError("codex_thread_checkpoint_invalid") from error
        if not isinstance(record, dict) or record.get("actor") != self.bound:
            raise ActorError("codex_thread_checkpoint_role_mismatch")
        thread = record.get("threadId")
        if not (isinstance(thread, str) and re.fullmatch(r"[0-9a-zA-Z-]{1,128}", thread)):
            raise ActorError("codex_thread_checkpoint_invalid")
        return thread

    def save(self, thread):
        temporary = self.path.with_name(self.path.name + ".tmp")
        temporary.write_text(json.dumps({"threadId": thread, "actor": self.bound}) + "\n", encoding="utf-8")
        temporary.replace(self.path)


async def run(args, executable):
    cwd = args.trace.parent / "isolated-model-cwd"
    cwd.mkdir(exist_ok=True)
    with Path(f"{args.trace}-codex.jsonl").open("x", encoding="utf-8") as output, \
            Path(f"{args.trace}-codex-stderr.txt").open("wb") as stderr:
        def emit(event, **fields):
            write_event(output, event, **fields)

        async def spawn():
            env = {key: value for key, value in os.environ.items() if key.upper() != "SLUGCHAT_API_KEY"}
            return await asyncio.create_subprocess_exec(
                executable, "app-server", "--listen", "stdio://", "--disable", "shell_tool", "-c", "mcp_servers={}",
                cwd=cwd, env=env, stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE, stderr=stderr,
                limit=MAX_SERVER_LINE,
            )

        companion = args.role == "companion"
        checkpoint = ThreadCheckpoint(args.thread_state, args.actor_port, args.slot, args.model) if companion else None
        provider = CodexPlanner(spawn, cwd, args.model, args.effort, emit, objective=args.objective,
                                companion=companion, on_thread=checkpoint.save if checkpoint else None)

        async def resume_thread(state):
            if provider.thread is None:
                provider.thread = checkpoint.bind(state)

        def open_role_session():
            name = args.menu_agent_name or (f"Codex P{args.slot}" if args.slot else "Codex companion")
            return role_session(args.actor_port, args.trace, companion=companion, name=name, slot=args.slot, journal=args.journal,
                                measure_decision_latency=args.measure_decision_latency)

        async def play():
            actor = None

            async def play_role(call):
                nonlocal actor
                if not companion:
                    return await play_resident(call, ResidentProvider(call, provider), args.objective, name=args.menu_agent_name or "Codex",
                                               timeout=18, continue_cycles=True, emit=emit, slot=args.slot)
                if actor is None:
                    actor = CompanionActor(call, provider, args.objective, timeout=18, slot=args.slot,
                                           save_thread=resume_thread, emit=emit)
                else:
                    actor.reconnect(call)
                return await actor.play()

            await maintain_role_connection(open_role_session, play_role, emit)

        playing = asyncio.create_task(play())
        stop = asyncio.create_task(wait_for_stop(args.stop))
        try:
            await asyncio.wait((playing, stop), return_when=asyncio.FIRST_COMPLETED)
            if playing.done():
                await playing
        finally:
            stop.cancel()
            playing.cancel()
            await asyncio.gather(playing, stop, return_exceptions=True)
            await provider.close()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--role", choices=("solo", "companion"), default="solo")
    parser.add_argument("--slot", choices=ROLE_SLOTS, type=int, help="Require the player to assign this seat")
    parser.add_argument("--actor-port", type=int, default=os.environ.get("SLUGCHAT_PORT", DEFAULT_PORT))
    parser.add_argument("--trace", type=Path, required=True)
    parser.add_argument("--stop", type=Path)
    parser.add_argument("--thread-state", type=Path)
    parser.add_argument("--journal", type=Path)
    parser.add_argument("--measure-decision-latency", action="store_true")
    parser.add_argument("--menu-agent-name")
    parser.add_argument("--objective", required=True)
    parser.add_argument("--model", default=DEFAULT_MODEL)
    parser.add_argument("--effort", default="low")
    args = parser.parse_args()
    if not 1 <= args.actor_port <= 65535 or not 1 <= len(args.objective.strip()) <= MAX_OBJECTIVE:
        parser.error("invalid role port or objective")
    if args.menu_agent_name is not None and not 1 <= len(args.menu_agent_name.strip()) <= 48:
        parser.error("--menu-agent-name requires a name of 1 to 48 characters")
    args.trace = args.trace.resolve()
    args.trace.parent.mkdir(parents=True, exist_ok=True)
    args.stop = (args.stop or Path(f"{args.trace}.stop")).resolve()
    args.thread_state = (args.thread_state or Path(f"{args.trace}-thread.json")).resolve()
    if args.role == "companion":
        args.thread_state.parent.mkdir(parents=True, exist_ok=True)
    if args.journal:
        args.journal = args.journal.resolve()
    if not (executable := shutil.which("codex")):
        parser.error("codex was not found on PATH")
    try:
        asyncio.run(run(args, executable))
    except ActorError as error:
        print(str(error), file=sys.stderr)
        return 1
    except ExceptionGroup as error:
        print(actor_error_code(error) or "mcp_error", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
