"""Optional bounded manual action script runner with strict plan_id vs attempt_id separation."""

from __future__ import annotations

import asyncio
from contextlib import suppress
from time import monotonic
from typing import Any

from slugchat.runtime.handoff import native_owns_motion
from slugchat.types import FrameSnapshot


class ManualMoveRunner:
    """Executes bounded low-level key scripts only for a current active blocker."""

    def __init__(self, *, bridge: Any, observer: Any, engine: Any) -> None:
        self.bridge = bridge
        self.observer = observer
        self.engine = engine
        self._revisions: Any = None

    def reset(self) -> None:
        self._revisions = None

    def _get_revisions(self) -> Any:
        if self._revisions is None:
            from action_script_revisions import ActionScriptRevisions

            self._revisions = ActionScriptRevisions()
        return self._revisions

    async def run(
        self,
        *,
        plan_id: str,
        steps: list[Any],
        success: Any = None,
        previous_attempt: str | None = None,
        expected_start: Any = None,
    ) -> dict[str, Any]:
        # Lazy imports keep pydantic outside the core package until manual_move is used.
        from action_script import ActionScriptCondition, ActionScriptStart, ActionScriptStep, MAX_SCRIPT_STEPS, MAX_SCRIPT_TICKS

        blocker = self.engine.last_blocker
        if not blocker or blocker.get("planId") != plan_id:
            return {"status": "rejected", "started": False, "reason": "no_current_blocker"}

        if not steps or len(steps) > MAX_SCRIPT_STEPS:
            return {"status": "rejected", "started": False, "reason": "invalid_script_steps"}

        try:
            parsed_steps = [
                s if isinstance(s, ActionScriptStep) else ActionScriptStep.model_validate(s)
                for s in steps
            ]
            parsed_success = (
                None
                if success is None
                else (success if isinstance(success, ActionScriptCondition) else ActionScriptCondition.model_validate(success))
            )
            parsed_start = (
                None
                if expected_start is None
                else (expected_start if isinstance(expected_start, ActionScriptStart) else ActionScriptStart.model_validate(expected_start))
            )
        except Exception as exc:
            return {"status": "rejected", "started": False, "reason": f"invalid_script_schema:{exc}"}

        total_frames = sum(step.frames for step in parsed_steps)
        if total_frames > MAX_SCRIPT_TICKS:
            return {"status": "rejected", "started": False, "reason": "script_too_long"}

        async with self.engine.settlement_lock:
            if self.engine.busy or self.engine.is_paused:
                return {"status": "rejected", "started": False, "reason": "input_in_use"}

            async with self.bridge.connect() as conn:
                raw = await conn.observe()
                frame, _ = self.observer.ingest(
                    raw,
                    game_pid=conn.game_pid,
                    menu_solo_authorized=bool(raw.get("menuSoloAuthorized")),
                )
                if frame.scope is None or frame.room != blocker.get("room"):
                    return {"status": "rejected", "started": False, "reason": "stale_blocker"}
                if native_owns_motion(frame.raw) or not frame.is_ready:
                    return {
                        "status": "rejected",
                        "started": False,
                        "reason": "defense_owns_input" if native_owns_motion(frame.raw) else "body_not_ready",
                    }
                if parsed_start is not None and not parsed_start.matches(frame.raw):
                    return {"status": "rejected", "started": False, "reason": "unexpected_start_state"}

                revisions = self._get_revisions()
                step_dicts = [s.model_dump(exclude_none=True, by_alias=True) for s in parsed_steps]
                success_dict = parsed_success.model_dump(exclude_none=True, by_alias=True) if parsed_success else None
                try:
                    header = revisions.begin(
                        frame.raw,
                        steps=step_dicts,
                        success=success_dict,
                        previous_attempt=previous_attempt,
                    )
                except ValueError as err:
                    # P6.5 improvement: make clear action did NOT start and do not inherit wrong attempt IDs.
                    return {"status": "rejected", "started": False, "reason": str(err)}

                attempt_id = header["attempt"]
                try:
                    reply = await conn.request(
                        "action_script_start",
                        epoch=frame.epoch,
                        tick=frame.tick,
                        dangerGeneration=frame.danger_generation,
                        actionRevision=frame.action_revision,
                        scriptSteps=step_dicts,
                        **({"scriptSuccess": header["success"]} if header.get("success") else {}),
                    )
                except (OSError, TimeoutError, ValueError) as err:
                    with suppress(ValueError):
                        revisions.abort(attempt_id, str(err))
                    return {"status": "rejected", "started": False, "reason": str(err)}

                script_id = reply.get("id")
                if not script_id:
                    reason = str(reply.get("error") or "action_script_not_started")
                    with suppress(ValueError):
                        revisions.abort(attempt_id, reason)
                    return {"status": "rejected", "started": False, "reason": reason}

                deadline = monotonic() + max(2.0, total_frames / 40.0 + 1.5)
                final_raw = frame.raw
                try:
                    while monotonic() < deadline:
                        final_raw = await conn.observe()
                        receipt = final_raw.get("actionScript") or {}
                        if receipt.get("id") == script_id and receipt.get("status") in (
                            "succeeded",
                            "failed",
                            "interrupted",
                            "timed_out",
                            "cancelled",
                        ):
                            break
                        await asyncio.sleep(0.025)
                except (OSError, TimeoutError, ValueError) as err:
                    with suppress(ValueError):
                        revisions.abort(attempt_id, str(err))
                    return {"status": "interrupted", "started": True, "planId": plan_id, "attemptId": attempt_id, "reason": str(err)}

                final_frame, _ = self.observer.ingest(
                    final_raw,
                    game_pid=conn.game_pid,
                    menu_solo_authorized=bool(final_raw.get("menuSoloAuthorized")),
                )
                receipt = final_raw.get("actionScript") or {}
                summary = revisions.finish(
                    attempt_id,
                    receipt=receipt,
                    after=final_frame.raw,
                    native_id=script_id,
                )
                return {
                    "status": receipt.get("status") or summary.get("result") or "unknown",
                    "started": True,
                    "planId": plan_id,
                    "attemptId": attempt_id,
                    "revision": summary.get("revision"),
                    "comparison": summary.get("comparison"),
                    "progress": summary.get("progress"),
                    "reason": receipt.get("reason") or summary.get("reason"),
                    "receipt": receipt,
                    "self": {
                        "room": final_frame.room,
                        "tick": final_frame.tick,
                        "grounded": final_frame.grounded,
                        "bodyMode": final_raw.get("bodyMode"),
                    },
                }
