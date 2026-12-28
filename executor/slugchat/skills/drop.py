"""Thin DropSkill: lets L2 explicitly drop a held item (exact P1 placement or P1-P4 crouch-drop)."""

from __future__ import annotations

import asyncio
from time import monotonic
from typing import Any
from uuid import uuid4

from equipment import carry_value, item_can_be_placed, placement_ready
from slugchat.types import ActionOption, ActionRequest, FrameSnapshot, PlanOutcome, ValidatedPlan
from threat_state import emergency_danger


def _hand_has_item(state: dict[str, Any], item_id: str) -> dict[str, Any] | None:
    for item in state.get("heldItems") or ():
        if isinstance(item, dict) and item.get("itemId") == item_id:
            return item
    return None


def _select_held_item(frame: FrameSnapshot, req: ActionRequest) -> dict[str, Any] | str:
    hands = [h for h in frame.hands if isinstance(h, dict) and h.get("hand") in (0, 1) and h.get("itemId")]
    if not hands:
        return "hands_empty"

    req_hand = req.params.get("hand")
    if req_hand is not None:
        if type(req_hand) is not int or req_hand not in (0, 1):
            return "invalid_hand"
        found = next((h for h in hands if h.get("hand") == req_hand), None)
        return dict(found) if found is not None else "hand_empty"

    target = (req.target or "").strip()
    if not target:
        chosen = next((h for h in hands if h.get("hand") == 0), hands[0])
        return dict(chosen)

    if target in ("0", "1"):
        hand_idx = int(target)
        found = next((h for h in hands if h.get("hand") == hand_idx), None)
        return dict(found) if found is not None else "hand_empty"

    exact = next((h for h in hands if h.get("itemId") == target), None)
    if exact is not None:
        return dict(exact)

    t_lower = target.lower()
    by_type = [
        h
        for h in hands
        if str(h.get("itemType") or "").lower() == t_lower
        or str(h.get("creatureType") or "").lower() == t_lower
    ]
    if by_type:
        chosen = next((h for h in by_type if h.get("hand") == 0), by_type[0])
        return dict(chosen)
    return "item_not_in_hand"


class DropSkill:
    """Semantic-only drop skill (does not clutter routine options); frees a hand for L2 multi-step plans."""

    name = "drop"
    actions = ("drop",)
    control_mode = "l1_worker"

    def offer(self, ctx: Any) -> list[ActionOption]:
        return []

    def validate(self, ctx: Any, req: ActionRequest, option: ActionOption | None) -> ValidatedPlan | str:
        frame: FrameSnapshot = ctx.frame
        raw = frame.raw
        if frame.scope is None:
            return "story_not_bound"
        if not frame.in_camera:
            return "drop_room_not_currently_observed"
        if frame.carried:
            return "actor_carried"
        if frame.defense_active:
            return "defense_active"
        if emergency_danger(raw):
            return "danger_active"

        selected = _select_held_item(frame, req)
        if isinstance(selected, str):
            return selected
        if raw.get("bodyMode") == "CorridorClimb" and not (placement_ready(raw) and item_can_be_placed(raw, selected)):
            return "cannot_drop_in_corridor"

        label = str(selected.get("creatureType") or selected.get("itemType") or selected["itemId"])
        return ValidatedPlan(
            plan_id=uuid4().hex,
            skill_name=self.name,
            action="drop",
            target=label,
            control_mode=self.control_mode,
            scope=frame.scope,
            accepted_tick=frame.tick,
            room=frame.room,
            epoch=frame.epoch,
            danger_generation=frame.danger_generation,
            action_revision=frame.action_revision,
            payload={
                "item": selected,
                "seconds": float(req.params.get("seconds") or 5.0),
            },
            summary=req.summary,
        )

    async def execute(self, ctx: Any, plan: ValidatedPlan, deadline: float) -> PlanOutcome:
        target_item = dict(plan.payload["item"])
        item_id = str(target_item["itemId"])
        state = await ctx.conn.observe()
        current = _hand_has_item(state, item_id)
        if current is None:
            return PlanOutcome(
                plan.plan_id,
                "drop",
                plan.target,
                "succeeded",
                "item_dropped",
                room=state.get("room") or plan.room,
                epoch=state.get("epoch", plan.epoch),
                evidence={"itemId": item_id},
            )

        if state.get("room") != plan.room or state.get("epoch") != plan.epoch:
            return PlanOutcome(plan.plan_id, "drop", plan.target, "interrupted", "scope_changed", room=state.get("room") or plan.room, epoch=state.get("epoch", plan.epoch))
        if state.get("defenseActive"):
            return PlanOutcome(plan.plan_id, "drop", plan.target, "interrupted", "defense_takeover", room=state.get("room") or plan.room, epoch=state.get("epoch", plan.epoch))
        if emergency_danger(state):
            return PlanOutcome(plan.plan_id, "drop", plan.target, "interrupted", "danger", room=state.get("room") or plan.room, epoch=state.get("epoch", plan.epoch))

        extra = {"actionRevision": state["actionRevision"]} if "actionRevision" in state else {}
        if placement_ready(state) and item_can_be_placed(state, current):
            await ctx.conn.request(
                "act",
                tick=state["tick"],
                epoch=state["epoch"],
                x=0,
                y=0,
                frames=1,
                avoidDanger=True,
                equipmentDropItem=item_id,
                equipmentDropKind=carry_value(state, current),
                equipmentDropHand=current["hand"],
                **extra,
            )
        else:
            if state.get("bodyMode") == "CorridorClimb":
                return PlanOutcome(
                    plan.plan_id,
                    "drop",
                    plan.target,
                    "blocked",
                    "cannot_drop_in_corridor",
                    room=state.get("room") or plan.room,
                    epoch=state.get("epoch", plan.epoch),
                )
            # Universal P1-P4 native drop path: if target is in hand 1 with hand 0 occupied, double-tap pickup to swap first.
            hands_now = [h for h in (state.get("heldItems") or ()) if isinstance(h, dict) and h.get("hand") in (0, 1)]
            if current.get("hand") == 1 and any(h.get("hand") == 0 for h in hands_now):
                await ctx.conn.request("act", tick=state["tick"], epoch=state["epoch"], x=0, y=0, pickup=True, frames=1, **extra)
                await asyncio.sleep(0.03)
                state = await ctx.conn.observe()
                extra = {"actionRevision": state["actionRevision"]} if "actionRevision" in state else {}
                await ctx.conn.request("act", tick=state["tick"], epoch=state["epoch"], x=0, y=0, pickup=False, frames=1, **extra)
                await asyncio.sleep(0.03)
                state = await ctx.conn.observe()
                extra = {"actionRevision": state["actionRevision"]} if "actionRevision" in state else {}
                await ctx.conn.request("act", tick=state["tick"], epoch=state["epoch"], x=0, y=0, pickup=True, frames=1, **extra)
                await asyncio.sleep(0.05)
                state = await ctx.conn.observe()
                extra = {"actionRevision": state["actionRevision"]} if "actionRevision" in state else {}
                if _hand_has_item(state, item_id) is None:
                    return PlanOutcome(
                        plan.plan_id,
                        "drop",
                        plan.target,
                        "succeeded",
                        "item_dropped",
                        room=state.get("room") or plan.room,
                        epoch=state.get("epoch", plan.epoch),
                        evidence={"itemId": item_id},
                    )
                if state.get("defenseActive"):
                    return PlanOutcome(plan.plan_id, "drop", plan.target, "interrupted", "defense_takeover", room=state.get("room") or plan.room, epoch=state.get("epoch", plan.epoch))
                if emergency_danger(state):
                    return PlanOutcome(plan.plan_id, "drop", plan.target, "interrupted", "danger", room=state.get("room") or plan.room, epoch=state.get("epoch", plan.epoch))

            # Two-phase native crouch-drop: hold down to enter Crawl before pressing down+pickup.
            for attempt in range(2):
                if state.get("bodyMode") == "CorridorClimb":
                    return PlanOutcome(
                        plan.plan_id,
                        "drop",
                        plan.target,
                        "blocked",
                        "cannot_drop_in_corridor",
                        room=state.get("room") or plan.room,
                        epoch=state.get("epoch", plan.epoch),
                    )
                if state.get("bodyMode") != "Crawl":
                    await ctx.conn.request(
                        "act",
                        tick=state["tick"],
                        epoch=state["epoch"],
                        x=0,
                        y=-1,
                        jump=False,
                        pickup=False,
                        frames=10,
                        **extra,
                    )
                    crouch_until = min(deadline, monotonic() + 0.28)
                    while monotonic() < crouch_until:
                        await asyncio.sleep(0.025)
                        state = await ctx.conn.observe()
                        if state.get("room") != plan.room or state.get("epoch") != plan.epoch:
                            return PlanOutcome(plan.plan_id, "drop", plan.target, "interrupted", "scope_changed", room=state.get("room") or plan.room, epoch=state.get("epoch", plan.epoch))
                        if _hand_has_item(state, item_id) is None:
                            return PlanOutcome(plan.plan_id, "drop", plan.target, "succeeded", "item_dropped", room=state.get("room") or plan.room, epoch=state.get("epoch", plan.epoch), evidence={"itemId": item_id, "hand": current.get("hand")})
                        if state.get("defenseActive"):
                            return PlanOutcome(plan.plan_id, "drop", plan.target, "interrupted", "defense_takeover", room=state.get("room") or plan.room, epoch=state.get("epoch", plan.epoch))
                        if emergency_danger(state):
                            return PlanOutcome(plan.plan_id, "drop", plan.target, "interrupted", "danger", room=state.get("room") or plan.room, epoch=state.get("epoch", plan.epoch))
                        if state.get("bodyMode") == "Crawl":
                            break
                    extra = {"actionRevision": state["actionRevision"]} if "actionRevision" in state else {}

                await ctx.conn.request(
                    "act",
                    tick=state["tick"],
                    epoch=state["epoch"],
                    x=0,
                    y=-1,
                    jump=False,
                    pickup=True,
                    frames=8,
                    **extra,
                )
                press_until = min(deadline, monotonic() + 0.28)
                while monotonic() < press_until:
                    await asyncio.sleep(0.025)
                    state = await ctx.conn.observe()
                    if state.get("room") != plan.room or state.get("epoch") != plan.epoch:
                        return PlanOutcome(plan.plan_id, "drop", plan.target, "interrupted", "scope_changed", room=state.get("room") or plan.room, epoch=state.get("epoch", plan.epoch))
                    if _hand_has_item(state, item_id) is None:
                        return PlanOutcome(plan.plan_id, "drop", plan.target, "succeeded", "item_dropped", room=state.get("room") or plan.room, epoch=state.get("epoch", plan.epoch), evidence={"itemId": item_id, "hand": current.get("hand")})
                    if state.get("defenseActive"):
                        return PlanOutcome(plan.plan_id, "drop", plan.target, "interrupted", "defense_takeover", room=state.get("room") or plan.room, epoch=state.get("epoch", plan.epoch))
                    if emergency_danger(state):
                        return PlanOutcome(plan.plan_id, "drop", plan.target, "interrupted", "danger", room=state.get("room") or plan.room, epoch=state.get("epoch", plan.epoch))
                if attempt == 0 and monotonic() + 0.5 < deadline:
                    extra = {"actionRevision": state["actionRevision"]} if "actionRevision" in state else {}
                    await ctx.conn.request(
                        "act",
                        tick=state["tick"],
                        epoch=state["epoch"],
                        x=0,
                        y=0,
                        jump=False,
                        pickup=False,
                        frames=4,
                        **extra,
                    )
                    await asyncio.sleep(0.12)
                    state = await ctx.conn.observe()
                    extra = {"actionRevision": state["actionRevision"]} if "actionRevision" in state else {}
                else:
                    break

        while monotonic() < deadline:
            await asyncio.sleep(0.025)
            state = await ctx.conn.observe()
            if state.get("room") != plan.room or state.get("epoch") != plan.epoch:
                return PlanOutcome(
                    plan.plan_id,
                    "drop",
                    plan.target,
                    "interrupted",
                    "scope_changed",
                    room=state.get("room") or plan.room,
                    epoch=state.get("epoch", plan.epoch),
                )
            if _hand_has_item(state, item_id) is None:
                return PlanOutcome(
                    plan.plan_id,
                    "drop",
                    plan.target,
                    "succeeded",
                    "item_dropped",
                    room=state.get("room") or plan.room,
                    epoch=state.get("epoch", plan.epoch),
                    evidence={"itemId": item_id, "hand": current.get("hand")},
                )
            if state.get("defenseActive"):
                return PlanOutcome(
                    plan.plan_id,
                    "drop",
                    plan.target,
                    "interrupted",
                    "defense_takeover",
                    room=state.get("room") or plan.room,
                    epoch=state.get("epoch", plan.epoch),
                )
            if emergency_danger(state):
                return PlanOutcome(
                    plan.plan_id,
                    "drop",
                    plan.target,
                    "interrupted",
                    "danger",
                    room=state.get("room") or plan.room,
                    epoch=state.get("epoch", plan.epoch),
                )

        return PlanOutcome(
            plan.plan_id,
            "drop",
            plan.target,
            "blocked",
            "drop_timeout",
            room=state.get("room") or plan.room,
            epoch=state.get("epoch", plan.epoch),
        )

    def can_resume(self, ctx: Any, plan: ValidatedPlan, frame: FrameSnapshot) -> str | None:
        return "drop_requires_fresh_decision"
