"""Cooperative follow, wait, and rendezvous skill backed by L0 native agreements."""

from __future__ import annotations

from typing import Any
from uuid import uuid4

from coop_intents import coop_choices, request_coop_intent
from slugchat.types import ActionOption, ActionRequest, FrameSnapshot, PlanOutcome, ValidatedPlan


class CoopSkill:
    """L0-native cooperative movement and rendezvous agreements."""

    name = "coop"
    actions = ("follow", "wait", "rendezvous")
    control_mode = "l0_native"

    def offer(self, ctx: Any) -> list[ActionOption]:
        frame: FrameSnapshot = ctx.frame
        raw = frame.raw
        if frame.scope is None or not raw.get("peers") or not frame.selection_ready:
            return []
        candidates = coop_choices(raw, ctx.messages)
        options: list[ActionOption] = []
        for c in candidates:
            kind = c["kind"]
            target = c["target"]
            if kind == "follow":
                label = f"跟随 {target}"
            elif kind == "wait":
                label = f"原地等待 {target}"
            else:
                label = f"与 {target} 约定在 ({c.get('tileX')},{c.get('tileY')}) 会合"
            meta = {k: c[k] for k in ("tileX", "tileY", "coopOperation") if k in c}
            options.append(
                ActionOption(
                    option_id="",
                    action=kind,
                    target=target,
                    source="peer",
                    status="ready",
                    label=label,
                    skill_name=self.name,
                    meta=meta,
                    internal={"coop": c},
                )
            )
        return options

    def validate(self, ctx: Any, req: ActionRequest, option: ActionOption | None) -> ValidatedPlan | str:
        frame: FrameSnapshot = ctx.frame
        raw = frame.raw
        if frame.scope is None:
            return "story_not_bound"
        if not raw.get("peers"):
            return "coop_peer_unavailable"

        defer = req.params.get("defer")
        if defer is not None and (defer != "food" or req.action != "follow"):
            return "defer_requires_follow"

        tile_x = req.params.get("tileX")
        tile_y = req.params.get("tileY")
        if (tile_x is None) != (tile_y is None) or (tile_x is not None and req.action != "rendezvous"):
            return "invalid_rendezvous_tile"

        coop_row = dict((option.internal or {}).get("coop") or {}) if option else None
        if coop_row is None:
            meeting_tile = (tile_x, tile_y) if tile_x is not None else None
            candidates = coop_choices(raw, ctx.messages, meeting_tile=meeting_tile)
            matches = [c for c in candidates if c["kind"] == req.action and (req.target is None or c["target"] == req.target)]
            if len(matches) != 1:
                return "coop_peer_required" if matches else "coop_peer_unavailable"
            coop_row = matches[0]

        if defer == "food":
            if frame.food_needed is None or frame.food >= frame.food_needed:
                return "food_gap_not_confirmed"

        plan_id = uuid4().hex
        return ValidatedPlan(
            plan_id=plan_id,
            skill_name=self.name,
            action=str(req.action or coop_row["kind"]),
            target=coop_row.get("target"),
            control_mode=self.control_mode,
            scope=frame.scope,
            accepted_tick=frame.tick,
            room=frame.room,
            epoch=frame.epoch,
            danger_generation=frame.danger_generation,
            action_revision=frame.action_revision,
            payload={"coop": coop_row},
            policy={"defer": defer} if defer else {},
            summary=req.summary,
        )

    async def execute(self, ctx: Any, plan: ValidatedPlan, deadline: float) -> PlanOutcome:
        result = await request_coop_intent(ctx.conn, ctx.frame.raw, plan.payload["coop"])
        status = result.get("status")
        if status in ("accepted", "proposed"):
            detail = {k: result[k] for k in ("status", "agreement", "rendezvous", "speech") if k in result}
            return PlanOutcome(
                plan_id=plan.plan_id,
                action=plan.action,
                target=plan.target,
                status="succeeded",
                reason="accepted",
                room=plan.room,
                epoch=plan.epoch,
                detail=detail,
                evidence=result,
            )
        return PlanOutcome(
            plan_id=plan.plan_id,
            action=plan.action,
            target=plan.target,
            status="blocked",
            reason=str(result.get("reason") or "coop_rejected"),
            room=plan.room,
            epoch=plan.epoch,
            evidence=result,
        )

    def can_resume(self, ctx: Any, plan: ValidatedPlan, frame: FrameSnapshot) -> str | None:
        return None
