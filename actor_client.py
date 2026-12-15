"""Shared transport for the API and Codex role clients."""
import asyncio
import json
import os
import re
import sys
from contextlib import asynccontextmanager, suppress
from contextvars import ContextVar
from functools import partial
from pathlib import Path

FATAL_API_ERRORS = {"invalid_config", "invalid_request", "http_400", "http_401", "http_403", "http_404", "http_422"}


decision_kind = ContextVar("resident_decision_kind", default="choice")


class ActorError(RuntimeError):
    """An error code safe to print in the local runner."""


def safe_code(value, default="unavailable"):
    return value if isinstance(value, str) and re.fullmatch(r"[a-z][a-z0-9_]{0,63}", value) else default


def role_tool_payload(reply, tool):
    content = reply.content or ()
    if reply.isError:
        # Only treat an unavailable native bridge as a transport loss. Scope, validation and role errors remain refusals.
        if any(isinstance(line := getattr(item, "text", None), str) and
               "Game bridge unavailable on 127.0.0.1:" in line for item in content):
            raise ConnectionError("game_bridge_unavailable")
        raise ActorError(f"{tool}_failed")
    payload = reply.structuredContent
    if not isinstance(payload, dict) and content:
        with suppress(AttributeError, ValueError):
            payload = json.loads(content[0].text)
    if not isinstance(payload, dict):
        raise ActorError(f"{tool}_invalid_result")
    if payload.get("reason") == "actor_in_use":
        raise ActorError("actor_in_use")
    return payload


@asynccontextmanager
async def mcp_session(env, profile):
    """Open the host or a single role profile using the executor beside this client."""
    from mcp import ClientSession, StdioServerParameters
    from mcp.client.stdio import stdio_client
    from anyio import BrokenResourceError

    root = Path(__file__).resolve().parent
    arguments = ["--host"] if profile is None else ["--actor", "--profile", profile]
    launch = StdioServerParameters(command=sys.executable, args=["-B", str(root / "slugchat_mcp.py"), *arguments],
                                   cwd=root, env=env)
    closing = False
    try:
        async with stdio_client(launch) as streams, ClientSession(*streams) as session:
            await session.initialize()
            yield session
            closing = True
    except (BrokenResourceError, BaseExceptionGroup) as exc:
        # The stdio reader can receive a final notification after ClientSession closed its inbox.
        if not closing:
            raise
        if isinstance(exc, BaseExceptionGroup):
            closed_inbox, other = exc.split(BrokenResourceError)
            if closed_inbox is None:
                raise
            if other is not None:
                raise other from None


async def call_json(session, name, fields):
    result = await session.call_tool(name, fields)
    if result.isError:
        raise ValueError(result.content[0].text)
    return json.loads(result.content[0].text)


class ResidentProvider:
    """Report only the duration of a real Codex/API turn on this role connection."""

    def __init__(self, call, provider):
        self.call = call
        self.provider = provider

    async def complete(self, *args, **kwargs):
        report = getattr(self.call, "report_turn", None)
        if report is None:
            return await self.provider.complete(*args, **kwargs)
        try:
            await report(True)
            return await self.provider.complete(*args, **kwargs)
        finally:
            await report(False)


@asynccontextmanager
async def role_stdio(env, companion, *, name=None, slot=None):
    if not companion:
        env = dict(env, SLUGCHAT_MODEL_LIFECYCLE="1")
    async with mcp_session(env, "coop" if companion else "actor") as session:
        async def call(tool, **fields):
            result = role_tool_payload(await session.call_tool(tool, fields), tool)
            if not companion and tool == "wait_event":
                # Keep the matching end notice tied to this delivery.
                call.report_turn = partial(report_turn, result.get("cursor"))
            return result

        async def report_turn(cursor, active):
            if cursor is None:
                return
            from mcp.shared.exceptions import McpError
            from anyio import BrokenResourceError, ClosedResourceError
            # An unavailable HUD must not prevent the model from replying.
            with suppress(OSError, ValueError, McpError, BrokenResourceError, ClosedResourceError):
                async with asyncio.timeout(.5):
                    await session.call_tool("session", {"action": "status"},
                                            meta={"slugchat/modelTurn": {"cursor": cursor, "active": active}})

        call.schemas = {t.name: t.inputSchema for t in (await session.list_tools()).tools}
        if not companion:
            yield call
            return

        name = name or "Companion"
        try:
            seat = await call("join_game_menu", display_name=name, profile="resident:" + name)
            print(f"Assign {name} a seat in Story AI Access and start the game.", file=sys.stderr)
            while True:
                if seat.get("status") in {"not_registered", "rejected"}:
                    raise ActorError(safe_code(seat.get("reason"), "menu_registration_failed"))
                if seat.get("status") == "assigned":
                    if seat.get("sessionMode") != "story":
                        raise ActorError("legacy_companion_requires_story")
                    if slot is not None and seat.get("slot") != slot:
                        raise ActorError("actor_slot_mismatch")
                    status = await call("runtime_status", probe_bridge=True)
                    bridge = status.get("bridge") or {}
                    if (bridge.get("status"), bridge.get("sessionMode"), bridge.get("slot")) == (
                            "observed", "story", seat["slot"]):
                        break
                    await asyncio.sleep(.25)
                seat = await call("menu_assignment", seconds=5)
            yield call
        finally:
            with suppress(ConnectionError, ActorError, OSError, TimeoutError):
                await call("leave_game_menu")


async def main(tool, arguments, mode="host", profile="actor"):
    async with mcp_session(dict(os.environ, SLUGCHAT_ACTOR_STATUS="off"), profile if mode == "actor" else None) as session:
        print(json.dumps(await call_json(session, tool, json.loads(arguments)), ensure_ascii=True))


async def actor_session():
    """Relay this conversation's explicit tool calls over a single menu-scoped MCP connection."""
    from runtime_status import SOURCE_ROOT, source_sha256

    def emit(value):
        print(json.dumps(value, ensure_ascii=True), flush=True)

    async with mcp_session(dict(os.environ), "actor") as session:
        status = await call_json(session, "session", {"action": "status"})
        if status["executor"]["startupSourceSha256"] != source_sha256(SOURCE_ROOT):
            raise RuntimeError("Actor executor does not match this checkout")
        emit(status)
        while line := await asyncio.to_thread(sys.stdin.readline):
            try:
                request = json.loads(line)
                if (not isinstance(request, dict) or not isinstance(request.get("tool"), str)
                        or not isinstance(request.get("arguments", {}), dict)):
                    raise ValueError("Expected a JSON object with tool and arguments")
                result = await call_json(session, request["tool"], request.get("arguments", {}))
            except ValueError as exc:
                emit({"status": "error", "reason": str(exc)})
            else:
                emit(result)


if __name__ == "__main__":
    asyncio.run(actor_session() if sys.argv[1:] == ["--actor-session"] else main(*sys.argv[1:]))
