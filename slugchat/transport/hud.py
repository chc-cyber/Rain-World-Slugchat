"""Optional thin HUD status reporter wrapping ActorModelStatus without blocking."""

from __future__ import annotations

import asyncio
from collections.abc import Callable
from contextlib import suppress
from time import monotonic
from typing import Any

from actor_status import ActorModelStatus


class HudPublisher:
    """Forwards seat, thinking animation, and executor presence to L0 without owning runtime state."""

    def __init__(self, *, explicit: bool = True, enabled: bool = True) -> None:
        self._status = ActorModelStatus(explicit=explicit, thoughts_enabled=enabled)
        self._task: asyncio.Task[None] | None = None

    def start(self, bridge_client: Any, presence_fn: Callable[[], dict[str, Any]]) -> None:
        if self._task is None or self._task.done():
            self._task = asyncio.create_task(self._status.report(bridge_client.connect, presence_fn))

    def mark_initialized(self) -> None:
        if not self._status.explicit:
            self._status.initialized.set()

    def on_seat_change(self, assignment: Any, previous: Any) -> None:
        self._status.change_seat(assignment, previous)
        if self._status.turn is not None:
            self._status.turn = None
            self._status.changed.set()

    def begin_thinking(self, frame: Any, *, dialogue: bool = False) -> None:
        if frame is None or frame.scope is None or not self._status.thoughts_enabled:
            return
        self._status.assigned = True
        self._status.slot = frame.scope.slot
        self._status.dialogue = dialogue
        self._status.turn = (frame.scope.slot, frame.epoch, frame.danger_generation or 0, monotonic())
        self._status.initialized.set()
        self._status.changed.set()

    def end_thinking(self) -> None:
        if self._status.turn is not None:
            self._status.turn = None
            self._status.changed.set()

    def open_turn(self, kind: str = "actor_event", key: Any = "turn") -> None:
        if self._status.explicit:
            return
        self._status.open(kind, key)

    def close_turn(self) -> None:
        if self._status.explicit:
            self.end_thinking()
            return
        self._status.close()

    def snapshot(self) -> dict[str, Any]:
        return self._status.presence(monotonic())

    async def close(self) -> None:
        if self._task is not None:
            self._task.cancel()
            with suppress(asyncio.CancelledError, OSError):
                await self._task
            self._task = None
