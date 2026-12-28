"""The loopback menu roster and its assignment for one MCP client."""

import asyncio
from contextlib import suppress
from dataclasses import dataclass, replace
from hashlib import sha256
import json
import logging
import os
from pathlib import Path
from secrets import token_hex
from time import monotonic


DEFAULT_PORT = 38472
ROLE_SLOTS = (1, 2, 3, 4)


@dataclass(frozen=True)
class Assignment:
    slot: int
    generation: int
    solo: bool = False
    mode: str = "story"
    sandbox_session_id: int | None = None


class MenuRejected(ValueError):
    pass


def new_identity():
    return token_hex(16), token_hex(32)


def fingerprint(profile):
    return sha256(profile.encode("utf-8")).hexdigest()


def read_identity(path):
    try:
        agent_id, agent_key = json.loads(path.read_text(encoding="utf-8"))
        if not all(isinstance(value, str) and len(value) == size
                   and all(char in "0123456789abcdef" for char in value)
                   for value, size in ((agent_id, 32), (agent_key, 64))):
            raise ValueError
    except (TypeError, ValueError):
        raise ValueError("invalid_saved_menu_agent_identity") from None
    return agent_id, agent_key


def save_identity(path, identity):
    path.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
    temporary = path.parent / (token_hex(16) + ".tmp")
    fd = os.open(temporary, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as stream:
            json.dump(identity, stream)
        # Publish the closed file without replacing another live client's saved identity.
        with suppress(FileExistsError):
            os.link(temporary, path)
    finally:
        temporary.unlink(missing_ok=True)


async def exchange(reader, writer, op, fields):
    payload = json.dumps({"op": op, **fields}, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
    async with asyncio.timeout(2):
        writer.write(payload + b"\n")
        await writer.drain()
        line = await reader.readline()
    if not line:
        raise ConnectionError("Slugchat closed the menu connection")
    try:
        reply = json.loads(line)
    except (ValueError, UnicodeDecodeError):
        raise ConnectionError("Invalid Slugchat menu reply") from None
    if not isinstance(reply, dict):
        raise ConnectionError("Invalid Slugchat menu reply")
    if not reply.get("ok"):
        raise MenuRejected(str(reply.get("error") or "menu_request_rejected"))
    return reply


class MenuAgent:
    def __init__(self, port, on_assignment, *, enabled=False, source="mcp"):
        self.port = port
        self.on_assignment = on_assignment
        self.enabled = enabled
        self.source = source
        self.identity = None
        self.unsaved_identity = None
        self.profile = None
        self.display_name = None
        self.binding_watch = self.last_bind_error = None
        self.auto_bind_p1 = self.first_p1_pending = False
        self.assignment = None
        self.suspended_assignment = None
        self.status = {"status": "not_registered"}
        self._lock = asyncio.Lock()
        self._heartbeat = None

    def auth(self):
        agent_id, agent_key = self.identity
        return {"agentId": agent_id, "agentKey": agent_key}

    async def _request(self, op, **fields):
        async with asyncio.timeout(2):
            reader, writer = await asyncio.open_connection("127.0.0.1", self.port)
        try:
            return await exchange(reader, writer, op, {**self.auth(), **fields})
        finally:
            writer.close()
            with suppress(OSError):
                await writer.wait_closed()

    async def bind(self, reader, writer, assignment, *, debug_session=None):
        reply = await exchange(reader, writer, "menu_actor_bind",
                               {**self.auth(), "agentGeneration": assignment.generation, "mode": assignment.mode,
                                "slot": assignment.slot,
                                **({"debugSession": debug_session} if assignment.solo else {})})
        if reply.get("actorSlot") != assignment.slot:
            raise MenuRejected("menu_actor_slot_mismatch")

    async def _set_assignment(self, next_assignment, *, transient=False):
        previous = self.assignment or self.suspended_assignment
        lost_suspended_seat = not transient and previous is not None and next_assignment is None
        if self.assignment != next_assignment or lost_suspended_seat:
            # While replacing a binding, actor operations cannot open another role connection.
            self.assignment = None
            self.suspended_assignment = previous
            await self.on_assignment(next_assignment, previous, transient)
            self.suspended_assignment = previous if transient else None
            self.assignment = next_assignment

    async def _publish(self, reply):
        entry = reply.get("menuAgent")
        if not isinstance(entry, dict) or entry.get("id") != self.identity[0]:
            raise ConnectionError("Invalid Slugchat menu agent receipt")
        mode = entry.get("sessionMode", "story")
        if mode not in {"menu", "story", "sandbox"}:
            raise ConnectionError("Invalid Slugchat menu session mode")
        if mode == "story" and self.unsaved_identity is not None:
            save_identity(self.unsaved_identity, self.identity)
            self.unsaved_identity = None
        slot, generation = entry.get("slot"), entry.get("joinGeneration")
        assignment = None
        if mode != "menu" and type(slot) is int and slot in ROLE_SLOTS and type(generation) is int and generation >= 0:
            solo = mode == "story" and slot == 1 and reply.get("menuSoloRoute") is True
            assignment = Assignment(slot, generation, solo, mode)
            current = self.assignment or self.suspended_assignment
            if current and replace(current, sandbox_session_id=None) == assignment:
                assignment = current
        await self._set_assignment(assignment)
        result = {key: entry[key] for key in ("id", "name", "source", "status", "slot", "joinGeneration", "sessionMode")
                  if key in entry}
        self.status = {"status": "assigned" if assignment else "waiting_for_assignment", "agent": result, "sessionMode": mode}
        if assignment:
            self.status["slot"] = assignment.slot
            self.status["sandboxSessionId"] = assignment.sandbox_session_id
        return self.status

    async def confirm_sandbox_session(self, assignment, session_id):
        if assignment.mode != "sandbox" or type(session_id) is not int or session_id <= 0:
            return False
        async with self._lock:
            if self.assignment != assignment:
                return False
            if assignment.sandbox_session_id != session_id:
                await self._set_assignment(replace(assignment, sandbox_session_id=session_id))
                self.status = {**self.status, "sandboxSessionId": session_id}
            return True

    async def _register(self):
        return await self._request("menu_agent_register", displayName=self.display_name, agentSource=self.source)

    async def _refresh(self):
        async with self._lock:
            return await self._refresh_locked()

    async def _refresh_locked(self, *, register=False):
        if self.identity is None:
            return self.status
        try:
            if register:
                reply = await self._register()
            else:
                try:
                    reply = await self._request("menu_agent_status")
                except MenuRejected as error:
                    if str(error) != "menu_agent_not_found":
                        raise
                    reply = await self._register()
            return await self._publish(reply)
        except MenuRejected as error:
            await self._set_assignment(None)
            self.status = {"status": "rejected", "reason": str(error)}
        except (OSError, TimeoutError):
            await self._set_assignment(None, transient=True)
            self.status = {"status": "waiting_for_game", "port": self.port}
        return self.status

    async def _keep_registered(self):
        while True:
            await asyncio.sleep(1)
            try:
                await self._refresh()
            except asyncio.CancelledError:
                raise
            except Exception as error:
                self.last_bind_error = {"type": type(error).__name__, "message": str(error)[:240], "source": "menu_refresh"}
                logging.getLogger(__name__).exception("Could not refresh the menu assignment")

    async def join(self, name, profile, identity_directory, *, auto_bind_p1=False):
        name = " ".join(name.split())
        if not name or not name.isprintable():
            return {"status": "rejected", "reason": "invalid_display_name"}
        if profile is not None and not profile.strip():
            return {"status": "rejected", "reason": "invalid_agent_profile"}
        async with self._lock:
            if self.identity is not None:
                if self.profile != profile:
                    return {"status": "rejected", "reason": "leave_current_menu_agent_first"}
                return self.status
            identity = new_identity()
            if profile:
                path = Path(identity_directory) / "menu-agent-identities" / (fingerprint(profile) + ".json")
                try:
                    identity = read_identity(path)
                except FileNotFoundError:
                    self.unsaved_identity = path
            if not self.enabled:
                self.enabled = True
                await self.on_assignment(None, None, False)
            self.identity, self.profile, self.display_name = identity, profile, name
            self.auto_bind_p1 = self.first_p1_pending = auto_bind_p1
            if self._heartbeat is None:
                self._heartbeat = asyncio.create_task(self._keep_registered())
            return await self._refresh_locked(register=True)

    async def wait(self, seconds):
        deadline = monotonic() + seconds
        while True:
            result = await self._refresh()
            remaining = deadline - monotonic()
            if result["status"] in {"assigned", "not_registered", "rejected"} or remaining <= 0:
                return result
            await asyncio.sleep(min(1, remaining))

    async def leave(self):
        async with self._lock:
            self.auto_bind_p1 = self.first_p1_pending = False
            if self._heartbeat is not None:
                self._heartbeat.cancel()
                with suppress(asyncio.CancelledError):
                    await self._heartbeat
                self._heartbeat = None
            result = {"status": "not_registered"}
            if self.identity is not None:
                try:
                    reply = await self._request("menu_agent_unregister")
                    # Older bridges acknowledge with just ok=true.
                    if "menuAgent" in reply:
                        entry = reply["menuAgent"]
                        if (not isinstance(entry, dict) or entry.get("id") != self.identity[0]
                                or entry.get("status") != "offline"):
                            raise MenuRejected("invalid_unregister_receipt")
                    result = {"status": "left", "unregisterConfirmed": True}
                except (OSError, TimeoutError, MenuRejected):
                    result = {"status": "unconfirmed", "reason": "menu_unregister_unconfirmed",
                              "unregisterConfirmed": False}
            await self._set_assignment(None)
            self.identity = self.profile = self.display_name = None
            self.unsaved_identity = None
            self.status = {"status": "not_registered"}
        return result
