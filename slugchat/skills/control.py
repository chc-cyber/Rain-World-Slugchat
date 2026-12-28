"""Instant lifecycle control skill: pause, resume, continue_cycle, abandon_cycle."""

from __future__ import annotations

from typing import Any
from uuid import uuid4

from slugchat.types import ActionOption, ActionRequest, FrameSnapshot, PlanOutcome, ValidatedPlan


class ControlSkill:
    """Instant runtime control actions executed directly by IntentEngine."""

    name = "control"
    actions = ("pause", "resume", "cancel", "continue_cycle", "abandon_cycle")
    control_mode = "instant"

    def offer(self, ctx: Any) -> list[ActionOption]:
        # Pause/resume/cycle actions are structural, surfaced via cycle_prompt or direct action calls
        # so routine Galgame option lists stay focused on world choices.
        return []

    def validate(self, ctx: Any, req: ActionRequest, option: ActionOption | None) -> ValidatedPlan | str:
        frame: FrameSnapshot = ctx.frame
        if frame.scope is None:
            return "story_not_bound"
        action = req.action
        if action in ("continue_cycle", "abandon_cycle"):
            if not req.confirm:
                return "missing_cycle_confirm"
        return ValidatedPlan(
            plan_id=uuid4().hex,
            skill_name=self.name,
            action=str(action),
            target=None,
            control_mode=self.control_mode,
            scope=frame.scope,
            accepted_tick=frame.tick,
            room=frame.room,
            epoch=frame.epoch,
            danger_generation=frame.danger_generation,
            action_revision=frame.action_revision,
            payload={"confirm": req.confirm},
            summary=req.summary,
        )

    async def execute(self, ctx: Any, plan: ValidatedPlan, deadline: float) -> PlanOutcome:
        return PlanOutcome(plan.plan_id, plan.action, None, "succeeded", "instant")

    def can_resume(self, ctx: Any, plan: ValidatedPlan, frame: FrameSnapshot) -> str | None:
        return None
