"""Menu roster registration, seat lock, and P1 solo attachment lifecycle."""

from __future__ import annotations

import asyncio
from collections.abc import Awaitable, Callable
from contextlib import suppress
from time import monotonic
from typing import Any

from actor_session import ActorSessionIdentity, actor_scope
from companion_context import solo_goal_profile
from memory.paths import _data_directory
from menu_agent import Assignment, DEFAULT_PORT, MenuAgent, exchange
from role_control import RoleControl
from runtime_status import SOURCE_ROOT, ExecutorRuntime, bridge_status, installed_plugin, role_scope


def _ready_solo_body(raw: dict[str, Any]) -> bool:
    from companion_context import solo_gate_scene, solo_goal_scene

    return (
        raw.get("slot") == 1
        and raw.get("status") == "ready"
        and not raw.get("carried")
        and (solo_goal_scene(raw) or solo_gate_scene(raw))
    )


def _attachable_solo_body(raw: dict[str, Any]) -> bool:
    return (
        (raw.get("status") == "no_p2" and raw.get("slot") == 2)
        or (
            raw.get("sessionMode") == "story"
            and raw.get("menuSoloAuthorized") is True
            and _ready_solo_body(raw)
        )
    )


class SeatManager:
    """Owns MenuAgent registration, per-slot RoleControl mutex, and solo P1 attachment."""

    def __init__(
        self,
        *,
        port: int | None = None,
        menu_required: bool = True,
        on_seat_change: Callable[[Assignment | None, Assignment | None, bool], Awaitable[None]] | None = None,
        on_bound: Callable[[], None] | None = None,
    ) -> None:
        self._explicit_port = port
        self.menu_required = menu_required
        self._on_seat_change = on_seat_change
        self._on_bound = on_bound
        self._menu_agent: MenuAgent | None = None
        self._role_control: RoleControl | None = None
        self._watch_task: asyncio.Task[None] | None = None
        self._executor_runtime = ExecutorRuntime(SOURCE_ROOT)
        self._debug_session: str | None = None
        self._bridge_client: Any = None
        self._binding: tuple[list[Any], int] | None = None
        self._follow_menu_p1 = False
        self._p1_game_pid: int | None = None
        self._p1_retry_at: float = 0.0
        self._p1_release_scopes: tuple[tuple[list[Any], int], ...] = ()
        self._bind_lock = asyncio.Lock()
        self.last_bind_error: dict[str, str] | None = None

    def attach_bridge(self, bridge_client: Any, debug_session: str) -> None:
        self._bridge_client = bridge_client
        self._debug_session = debug_session
        port = self.port
        self._menu_agent = MenuAgent(port, self._handle_assignment_change, enabled=self.menu_required)
        if not self.menu_required:
            self._role_control = RoleControl(port, 2)

    @property
    def port(self) -> int:
        if self._explicit_port is not None:
            return self._explicit_port
        return int(os_environ_port())

    @property
    def enabled(self) -> bool:
        return bool(self._menu_agent and self._menu_agent.enabled)

    @property
    def assignment(self) -> Assignment | None:
        return self._menu_agent.assignment if self._menu_agent else None

    @property
    def suspended_assignment(self) -> Assignment | None:
        return self._menu_agent.suspended_assignment if self._menu_agent else None

    @property
    def registration(self) -> tuple[str, str] | None:
        return self._menu_agent.identity if self._menu_agent else None

    @property
    def binding(self) -> tuple[list[Any], int] | None:
        return self._binding

    @property
    def follow_menu_p1(self) -> bool:
        return self._follow_menu_p1

    @property
    def first_p1_pending(self) -> bool:
        return bool(self._menu_agent and self._menu_agent.first_p1_pending)

    @property
    def role_control(self) -> RoleControl | None:
        return self._role_control

    @property
    def menu_status(self) -> dict[str, Any]:
        return dict(self._menu_agent.status) if self._menu_agent else {"status": "not_registered"}

    def start_watch(self) -> None:
        if self._menu_agent is not None and (self._watch_task is None or self._watch_task.done()):
            self._watch_task = asyncio.create_task(self._watch_loop())
            self._menu_agent.binding_watch = self._watch_task

    async def stop_watch(self) -> None:
        if self._watch_task is not None:
            self._watch_task.cancel()
            with suppress(asyncio.CancelledError):
                await self._watch_task
            self._watch_task = None

    async def bind_connection(
        self,
        reader: asyncio.StreamReader,
        writer: asyncio.StreamWriter,
        assignment: Assignment,
        *,
        debug_session: str | None = None,
    ) -> None:
        if self._menu_agent is not None:
            await self._menu_agent.bind(reader, writer, assignment, debug_session=debug_session)

    async def confirm_sandbox_session(self, assignment: Assignment, session_id: int | None) -> bool:
        if self._menu_agent is None or session_id is None:
            return False
        return await self._menu_agent.confirm_sandbox_session(assignment, session_id)

    async def join(
        self,
        display_name: str = "Slugchat",
        profile: str | None = None,
        *,
        auto_bind_p1: bool = True,
    ) -> dict[str, Any]:
        if self._menu_agent is None:
            return {"status": "rejected", "reason": "seat_manager_not_initialized"}
        try:
            data_dir = _data_directory() if profile else None
            result = await self._menu_agent.join(display_name, profile, data_dir, auto_bind_p1=auto_bind_p1)
        except (OSError, ValueError):
            return {"status": "rejected", "reason": "menu_agent_identity_unavailable"}
        self.start_watch()
        if self._menu_agent.first_p1_pending and result.get("status") != "rejected":
            return {**result, "p1AutoBind": "armed"}
        return result

    async def status(self, *, probe_bridge: bool = False) -> dict[str, Any]:
        menu = await self._menu_agent.wait(0) if self._menu_agent is not None else {"status": "not_registered"}
        bridge = bridge_status()
        if probe_bridge and menu.get("status") == "assigned" and self._bridge_client is not None:
            try:
                async with asyncio.timeout(3):
                    reply, _ = await self._bridge_client.probe_exchange(include_game_process=True)
                bridge = (
                    bridge_status(reply)
                    if isinstance(reply.get("state"), dict)
                    else bridge_status(reason="observation_missing")
                )
            except ValueError as err:
                known = {
                    "menu_actor_not_assigned",
                    "menu_actor_assignment_changed",
                    "actor_binding_required",
                    "actor_in_use",
                }
                reason = str(err)
                bridge = bridge_status(reason=reason if reason in known else "bridge_rejected")
            except (OSError, TimeoutError):
                bridge = bridge_status(reason="bridge_unavailable")
        return {
            "executor": self._executor_runtime.report(None),
            "installedDll": installed_plugin(None),
            "bridge": bridge,
            "menu": menu,
            "watcherAlive": self._watch_task is not None and not self._watch_task.done(),
            "lastBindError": self.last_bind_error,
            **role_scope(menu),
        }

    async def leave(self) -> dict[str, Any]:
        if self._menu_agent is None:
            return {"status": "not_registered"}
        seat = self._menu_agent.assignment or self._menu_agent.suspended_assignment
        pending_release = False
        if seat and seat.solo and (self._binding is not None or self._p1_release_scopes):
            try:
                receipt = await self.release_solo()
                pending_release = receipt.get("status") not in {"released", "not_bound"}
            except (OSError, TimeoutError, ValueError):
                pending_release = True
        self._menu_agent.auto_bind_p1 = False
        self._menu_agent.first_p1_pending = False
        result = await self._menu_agent.leave()
        if self._role_control is not None:
            self._role_control.close()
        self._binding = None
        if pending_release:
            return {
                **result,
                "status": "unconfirmed",
                "soloRelease": "pending",
                "reason": result.get("reason", "solo_release_unconfirmed"),
            }
        return result

    async def release_solo(self) -> dict[str, Any]:
        async with self._bind_lock:
            self._follow_menu_p1 = False
            if self._binding is not None:
                self._p1_release_scopes = (*self._p1_release_scopes, self._binding)
                self._binding = None
            if not self._p1_release_scopes:
                self._p1_game_pid = None
                return {"status": "not_bound"}
            return await self._finish_solo_release()

    def update_binding(self, scope: tuple[list[Any], int] | None) -> None:
        self._binding = scope

    async def _finish_solo_release(self) -> dict[str, Any]:
        if self._bridge_client is None:
            return {"status": "not_bound"}
        try:
            async with self._bridge_client.connect() as conn:
                raw = await conn.observe()
                observed = solo_goal_profile(raw), raw.get("storySession")
                pid = conn.game_pid
                same_game = self._p1_game_pid in (None, pid) or pid is None
                if (
                    same_game
                    and observed[0] is None
                    and any(s[1] == observed[1] for s in self._p1_release_scopes)
                ):
                    return {"status": "pending", "reason": "solo_release_unconfirmed"}
                released = same_game and observed in self._p1_release_scopes
                if released:
                    await conn.request("solo_control", epoch=raw["epoch"], enabled=False)
        except (OSError, TimeoutError, ValueError):
            return {"status": "pending", "reason": "solo_release_unconfirmed"}
        self._p1_release_scopes = ()
        self._p1_game_pid = None
        if released:
            return {"status": "released", "room": raw.get("room")}
        return {"status": "not_bound"}

    async def _handle_assignment_change(
        self,
        assignment: Assignment | None,
        previous: Assignment | None,
        transient: bool,
    ) -> None:
        if self._bridge_client is not None:
            self._bridge_client.close_open_connections()
        same_p1 = (
            self._follow_menu_p1
            and previous is not None
            and previous.solo
            and (transient or assignment is not None and assignment.solo)
        )
        if not same_p1:
            self._binding = None
            self._follow_menu_p1 = False
            if self._menu_agent is not None:
                self._menu_agent.first_p1_pending = bool(
                    assignment and assignment.solo and self._menu_agent.auto_bind_p1
                )
        if self._role_control is not None:
            self._role_control.close()
        self._role_control = RoleControl(self.port, assignment.slot) if assignment else None
        if self._on_seat_change is not None:
            await self._on_seat_change(assignment, previous, transient)

    async def _watch_loop(self) -> None:
        delay = 0.25
        while True:
            await asyncio.sleep(delay)
            seat = self.assignment
            try:
                if seat is not None:
                    if seat.solo:
                        await self._maintain_p1_binding(seat)
                    else:
                        await self._maintain_role_binding(seat)
            except asyncio.CancelledError:
                raise
            except Exception as exc:
                if seat != self.assignment:
                    delay = 0.25
                    continue
                self.last_bind_error = {
                    "type": type(exc).__name__,
                    "message": str(exc)[:240],
                    "source": "role_binding",
                }
                delay = min(0.75, delay * 2)
            else:
                delay = 0.25

    async def _maintain_role_binding(self, seat: Assignment) -> None:
        control = self._role_control
        if control is None or self._bridge_client is None:
            return
        if err := control.claim():
            raise ValueError(err)
        try:
            async with self._bridge_client.connect() as conn:
                while conn.usable:
                    raw = (await exchange(conn.reader, conn.writer, "observe", {})).get("state") or {}
                    conn.check_assignment()
                    if (
                        seat.mode == "sandbox"
                        and raw.get("sessionMode") == "sandbox"
                        and raw.get("sandboxSessionId") != seat.sandbox_session_id
                    ):
                        await self.confirm_sandbox_session(seat, raw.get("sandboxSessionId"))
                        return
                    conn.check_observed_role(raw)
                    scope = actor_scope(raw)
                    if scope and raw.get("status") == "ready" and self._binding != scope:
                        self._binding = scope
                        control.accepted = True
                        self.last_bind_error = None
                        if self._on_bound is not None:
                            self._on_bound()
                    await asyncio.sleep(0.25)
        finally:
            if not control.accepted and not control.active_calls and not control.releasing:
                control.close()

    async def _maintain_p1_binding(self, seat: Assignment) -> None:
        if self._bridge_client is None or self._menu_agent is None:
            return
        initial = self._menu_agent.first_p1_pending and self._binding is None
        if (
            not (initial or self._follow_menu_p1 or self._p1_release_scopes)
            or seat.slot != 1
            or not seat.solo
        ):
            return
        control = self._role_control
        if control is None or control.claim() is not None:
            return
        try:
            if self._p1_release_scopes:
                async with self._bind_lock:
                    if self._p1_release_scopes:
                        await self._finish_solo_release()
                return
            if initial:
                bound = await self._attach_initial_p1(seat)
                if bound:
                    control.accepted = True
                    self.last_bind_error = None
                    if self._on_bound is not None:
                        self._on_bound()
                return
            async with self._bridge_client.connect() as conn:
                previous = self._binding
                await self._reattach_p1_if_needed(conn)
                if self._follow_menu_p1 and self._binding and self._binding != previous:
                    control.accepted = True
                    if self._on_bound is not None:
                        self._on_bound()
        finally:
            if not self._follow_menu_p1 and not control.active_calls and not control.releasing:
                control.close()

    async def _attach_initial_p1(self, seat: Assignment) -> bool:
        async with self._bind_lock, self._bridge_client.connect() as conn:
            raw = await conn.observe()
            identity = solo_goal_profile(raw)
            story = raw.get("storySession")
            if (
                not self._menu_agent.first_p1_pending
                or self._menu_agent.assignment != seat
                or self._binding is not None
                or identity is None
                or type(story) is not int
                or (raw.get("slot"), raw.get("status")) not in ((2, "no_p2"), (1, "ready"))
            ):
                return False
            if raw.get("slot") != 1:
                await conn.request("solo_control", epoch=raw["epoch"], enabled=True)
                for _ in range(20):
                    raw = await conn.observe()
                    if raw.get("slot") == 1 or raw.get("storySession") != story:
                        break
                    await asyncio.sleep(0.05)
            if (solo_goal_profile(raw), raw.get("storySession")) != (identity, story) or not _ready_solo_body(raw):
                if raw.get("slot") == 1:
                    with suppress(ValueError):
                        await conn.request("solo_control", epoch=raw["epoch"], enabled=False)
                return False
            self._binding = (identity, story)
            self._follow_menu_p1 = True
            if conn.game_pid is not None:
                self._p1_game_pid = conn.game_pid
            self._menu_agent.first_p1_pending = False
            return True

    async def _reattach_p1_if_needed(self, conn: Any) -> None:
        binding = self._binding
        if not self._follow_menu_p1 or binding is None:
            return
        raw = await conn.observe()
        if not self._follow_menu_p1 or self._binding != binding:
            return
        identity, prev_story = binding
        profile, story = solo_goal_profile(raw), raw.get("storySession")
        pid = conn.game_pid
        if (pid is not None and self._p1_game_pid not in (None, pid)) or (profile is not None and profile != identity):
            await self.release_solo()
            return
        if pid is not None:
            self._p1_game_pid = pid
        if not raw.get("menuSoloAuthorized") or type(story) is not int or story <= prev_story:
            return
        # Handle modern soloRebind offer or attachable body on new story session.
        offer = raw.get("soloRebind") or {}
        if offer.get("status") == "available" and type(offer.get("id")) is int:
            with suppress(ValueError):
                await conn.request(
                    "solo_rebind",
                    epoch=raw["epoch"],
                    resumeId=offer["id"],
                    expectedCampaign=identity[0],
                    expectedSaveSlot=identity[1],
                    expectedSeed=identity[2],
                )
            for _ in range(20):
                raw = await conn.observe()
                if raw.get("slot") == 1 and raw.get("status") == "ready":
                    self._binding = (identity, raw["storySession"])
                    return
                await asyncio.sleep(0.05)
            return
        if profile == identity and _attachable_solo_body(raw) and monotonic() >= self._p1_retry_at:
            self._p1_retry_at = monotonic() + 1.0
            await conn.request("solo_control", epoch=raw["epoch"], enabled=True)
            for _ in range(10):
                raw = await conn.observe()
                if raw.get("slot") == 1 and raw.get("status") == "ready":
                    self._binding = (identity, raw["storySession"])
                    return
                await asyncio.sleep(0.05)

    async def close(self) -> None:
        await self.stop_watch()
        with suppress(OSError, TimeoutError, ValueError):
            await self.leave()


def os_environ_port() -> int:
    import os

    return int(os.environ.get("SLUGCHAT_PORT", DEFAULT_PORT))
