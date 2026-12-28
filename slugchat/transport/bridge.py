"""Pure TCP JSON-lines client for the L0 C# bridge with zero business side effects."""

from __future__ import annotations

import asyncio
from collections.abc import Callable
from contextlib import asynccontextmanager, suppress
import json
import os
from typing import Any

from menu_agent import Assignment, DEFAULT_PORT, exchange
from threat_state import RouteHazardBlocked

# Operations that send motion/action requests to L0.
_MOTION_OPS = frozenset(("act", "navigate", "support_act", "maneuver", "action_script_start", "combat"))


class BridgeConnection:
    """Single TCP JSON-lines connection to L0; duck-type compatible with lower L1 executors."""

    def __init__(
        self,
        reader: asyncio.StreamReader,
        writer: asyncio.StreamWriter,
        *,
        port: int | None = None,
        assignment: Assignment | None = None,
        current_assignment: Callable[[], Assignment | None] | None = None,
        debug_session: str | None = None,
        on_motion_command: Callable[[dict[str, Any], str, dict[str, Any], int | None, str | None], None] | None = None,
    ) -> None:
        self.reader = reader
        self.writer = writer
        self._lock = asyncio.Lock()
        self._desynced = False
        self.port = port
        self.assignment = assignment
        self._current_assignment = current_assignment
        self._debug_session = debug_session
        self._on_motion_command = on_motion_command

        # Compatibility attributes read by lower L1 executors (goal_execution / solo_intent).
        self.request_progress: int = 0
        self.has_input: bool = False
        self.game_pid: int | None = None
        self.incident_state: dict[str, Any] | None = None
        self.local_forage_goal: dict[str, Any] | None = None

    @property
    def usable(self) -> bool:
        return not self._desynced and not self.writer.is_closing()

    def check_assignment(self) -> None:
        if self._current_assignment is not None:
            current = self._current_assignment()
            if self.assignment is None or self.assignment != current:
                raise ValueError("menu_actor_assignment_changed")

    def check_observed_role(self, state: dict[str, Any]) -> None:
        seat = self.assignment
        if seat is None:
            return
        legacy_solo = seat.solo and state.get("slot") == 2 and state.get("status") == "no_p2"
        mode = state.get("sessionMode", "story")
        if (
            mode != seat.mode
            or not (state.get("slot") == seat.slot or legacy_solo)
            or (
                seat.mode == "sandbox"
                and (seat.sandbox_session_id is None or state.get("sandboxSessionId") != seat.sandbox_session_id)
            )
        ):
            raise ValueError("menu_actor_assignment_changed")

    async def request(self, op: str, *, _peek: bool = False, **fields: Any) -> dict[str, Any]:
        if _peek and op != "observe":
            raise ValueError("invalid_peek_operation")
        if self._debug_session is not None:
            fields["debugSession"] = self._debug_session
        payload = json.dumps({"op": op, **fields}, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
        if "debugRoute" in fields and len(payload) > 16384:
            del fields["debugRoute"]
            payload = json.dumps({"op": op, **fields}, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
        motion_request = op in _MOTION_OPS

        async with self._lock:
            if self._desynced:
                raise ConnectionError("bridge_stream_desynced")
            self.check_assignment()
            if op != "observe":
                self.request_progress += 1
            try:
                self.writer.write(payload + b"\n")
                async with asyncio.timeout(2):
                    await self.writer.drain()
                    line = await self.reader.readline()
            except BaseException:
                self._desynced = True
                self.writer.close()
                raise
        if not line:
            self._desynced = True
            raise ConnectionError("Slugchat closed the connection")
        self.check_assignment()
        reply = json.loads(line)
        if not reply.get("ok"):
            err = reply.get("error") or "bridge_request_failed"
            if motion_request and self.incident_state is not None and self._on_motion_command is not None:
                self._on_motion_command(self.incident_state, op, fields, None, err)
            if err == "route_hazard_blocked" and isinstance(reply.get("routeHazard"), dict):
                raise RouteHazardBlocked(reply["routeHazard"])
            raise ValueError(err)

        if type(reply.get("gamePid")) is int:
            self.game_pid = reply["gamePid"]

        state = reply.get("state")
        if op in ("observe", "context") and isinstance(state, dict):
            self.check_observed_role(state)
            if not _peek:
                self.incident_state = state

        if motion_request and self.incident_state is not None and self._on_motion_command is not None:
            self._on_motion_command(self.incident_state, op, fields, reply.get("id"), None)

        if op in ("act", "navigate", "maneuver", "combat"):
            self.has_input = True
        elif op == "release":
            self.has_input = False
        return reply

    async def observe(self) -> dict[str, Any]:
        """Fetch raw state dictionary with zero side effects on game memory or workers."""
        reply = await self.request("observe")
        state = reply.get("state")
        if not isinstance(state, dict):
            raise ConnectionError("invalid_observe_state")
        self.request_progress += 1
        return state

    async def peek(self) -> dict[str, Any]:
        """Explicitly side-effect-free observe alias."""
        reply = await self.request("observe", _peek=True)
        state = reply.get("state")
        if not isinstance(state, dict):
            raise ConnectionError("invalid_observe_state")
        return state

    async def act(self, state: dict[str, Any], **inputs: Any) -> int:
        if "dangerGeneration" in state:
            inputs.setdefault("dangerGeneration", state["dangerGeneration"])
        inputs.setdefault("actionRevision", state.get("actionRevision"))
        if "navigation" in inputs:
            allowed = {
                key: inputs[key]
                for key in ("navigation", "dangerGeneration", "actionRevision", "debugRoute")
                if key in inputs
            }
            return (await self.request("navigate", tick=state["tick"], epoch=state["epoch"], **allowed))["id"]
        return (await self.request("act", tick=state["tick"], epoch=state["epoch"], **inputs))["id"]

    async def close(self) -> None:
        self.writer.close()
        with suppress(OSError):
            await self.writer.wait_closed()


class BridgeClient:
    """Factory for authenticated BridgeConnections without global singletons."""

    def __init__(
        self,
        *,
        port: int | None = None,
        debug_session: str | None = None,
        seat_provider: Any | None = None,
        on_motion_command: Callable[[dict[str, Any], str, dict[str, Any], int | None, str | None], None] | None = None,
    ) -> None:
        self._explicit_port = port
        self.debug_session = debug_session
        self.seat_provider = seat_provider
        self.on_motion_command = on_motion_command
        self._open_connections: set[BridgeConnection] = set()
        self._anchor_lock = asyncio.Lock()
        self._anchor_conn: BridgeConnection | None = None
        self._anchor_assignment: Assignment | None = None

    @property
    def port(self) -> int:
        if self._explicit_port is not None:
            return self._explicit_port
        if self.seat_provider is not None and self.seat_provider.enabled:
            return self.seat_provider.port
        return int(os.environ.get("SLUGCHAT_PORT", DEFAULT_PORT))

    def close_open_connections(self) -> None:
        for conn in tuple(self._open_connections):
            conn.writer.close()
        if self._anchor_conn is not None:
            self._anchor_conn.writer.close()
            self._anchor_conn = None
            self._anchor_assignment = None

    async def close_anchor(self) -> None:
        async with self._anchor_lock:
            conn = self._anchor_conn
            self._anchor_conn = None
            self._anchor_assignment = None
            if conn is not None:
                await conn.close()

    async def _ensure_anchor(self, assignment: Assignment) -> None:
        if self.seat_provider is None:
            return
        async with self._anchor_lock:
            existing = self._anchor_conn
            if (
                existing is not None
                and self._anchor_assignment == assignment
                and existing.usable
                and not existing.writer.is_closing()
                and not existing.reader.at_eof()
            ):
                return
            self._anchor_conn = None
            self._anchor_assignment = None
            if existing is not None:
                await existing.close()
            writer: asyncio.StreamWriter | None = None
            try:
                async with asyncio.timeout(2):
                    reader, writer = await asyncio.open_connection("127.0.0.1", self.port, limit=512 * 1024)
                anchor = BridgeConnection(
                    reader,
                    writer,
                    port=self.port,
                    assignment=assignment,
                    current_assignment=lambda: self.seat_provider.assignment,
                    debug_session=self.debug_session,
                    on_motion_command=self.on_motion_command,
                )
                await self.seat_provider.bind_connection(reader, writer, assignment, debug_session=self.debug_session)
                self._anchor_conn = anchor
                self._anchor_assignment = assignment
            except (OSError, TimeoutError, ValueError):
                if writer is not None:
                    writer.close()
                    with suppress(OSError):
                        await writer.wait_closed()

    @asynccontextmanager
    async def connect(self, *, require_assignment: bool = True):
        port = self.port
        assignment: Assignment | None = None
        current_assignment: Callable[[], Assignment | None] | None = None
        if require_assignment and self.seat_provider is not None and self.seat_provider.enabled:
            assignment = self.seat_provider.assignment
            if assignment is None:
                raise ValueError("menu_actor_not_assigned")
            current_assignment = lambda: self.seat_provider.assignment

        try:
            async with asyncio.timeout(2):
                reader, writer = await asyncio.open_connection("127.0.0.1", port, limit=512 * 1024)
        except (OSError, TimeoutError) as exc:
            raise ConnectionError(
                f"Game bridge unavailable on 127.0.0.1:{port}. Check Remix and start Rain World."
            ) from exc

        conn = BridgeConnection(
            reader,
            writer,
            port=port,
            assignment=assignment,
            current_assignment=current_assignment,
            debug_session=self.debug_session,
            on_motion_command=self.on_motion_command,
        )
        self._open_connections.add(conn)
        try:
            conn.check_assignment()
            if assignment is not None and self.seat_provider is not None:
                await self.seat_provider.bind_connection(reader, writer, assignment, debug_session=self.debug_session)
                conn.check_assignment()
                await self._ensure_anchor(assignment)
            yield conn
        finally:
            self._open_connections.discard(conn)
            await conn.close()

    async def observe_raw(self, *, peek: bool = False) -> tuple[dict[str, Any], int | None]:
        async with self.connect() as conn:
            raw = await (conn.peek() if peek else conn.observe())
            return raw, conn.game_pid

    async def probe_exchange(self, *, include_game_process: bool = False) -> tuple[dict[str, Any], int | None]:
        """Run a raw observe exchange for diagnostics without mutating local state."""
        async with self.connect() as conn:
            fields: dict[str, Any] = {}
            if include_game_process:
                fields["gameProcess"] = True
            if conn.assignment is not None and conn.assignment.solo and self.debug_session is not None:
                fields["debugSession"] = self.debug_session
            reply = await exchange(conn.reader, conn.writer, "observe", fields)
            conn.check_assignment()
            state = reply.get("state")
            if isinstance(state, dict):
                conn.check_observed_role(state)
            return reply, reply.get("gamePid")
