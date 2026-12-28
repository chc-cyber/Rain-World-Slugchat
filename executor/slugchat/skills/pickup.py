"""Contextual, class-aggregated PickupSkill (Spear/Rock or explicit itemId) for all slots P1-P4."""

from __future__ import annotations

import asyncio
from time import monotonic
from typing import Any
from uuid import uuid4

from equipment import inventory_receipt, loose_equipment
from food_support_route import SupportRoute, issue_guarded_support_move
from slugchat.types import ActionOption, ActionRequest, FrameSnapshot, PlanOutcome, ValidatedPlan
from support_graph import native_plan
from threat_state import emergency_danger, route_danger


_OFFERED_TYPES = ("Spear", "Rock")
_COMBAT_ROLES = frozenset(("hunt", "deter"))
# Used only when a raw observation omits the "combatRole" field (legacy/offline fixtures).
_FALLBACK_ROLE_BY_TYPE = (("Spear", "hunt"), ("Rock", "deter"))


def has_free_hand(frame: FrameSnapshot) -> bool:
    return len({h.get("hand") for h in frame.hands if h.get("hand") in (0, 1)}) < 2


def item_combat_role(item: dict[str, Any], *, held: bool = False) -> str | None:
    """Return L0's authoritative combatRole ('hunt' | 'deter'), or None if unusable in combat."""
    if held and item.get("throwable") is not True:
        return None
    if "combatRole" in item:
        role = item.get("combatRole")
        return role if role in _COMBAT_ROLES else None
    item_type = str(item.get("itemType") or "")
    for known_type, known_role in _FALLBACK_ROLE_BY_TYPE:
        if item_type == known_type:
            return known_role
    return None


def role_matches_mode(role: str | None, mode: str) -> bool:
    if mode == "hunt":
        return role == "hunt"
    return role in _COMBAT_ROLES


def held_throwable_weapons(frame: FrameSnapshot, *, mode: str | None = None) -> list[dict[str, Any]]:
    weapons: list[dict[str, Any]] = []
    for item in frame.hands:
        role = item_combat_role(item, held=True)
        if role is None:
            continue
        if mode is not None and not role_matches_mode(role, mode):
            continue
        weapons.append(item)
    return weapons


def has_lethal_weapon(frame: FrameSnapshot) -> bool:
    return bool(held_throwable_weapons(frame, mode="hunt"))


def _dist2(raw: dict[str, Any], mark: dict[str, Any]) -> float:
    dx = float(mark.get("x", 0.0)) - float(raw.get("x", 0.0))
    dy = float(mark.get("y", 0.0)) - float(raw.get("y", 0.0))
    return dx * dx + dy * dy


def _is_reachable_mark(raw: dict[str, Any], mark: dict[str, Any]) -> bool:
    if mark.get("reachable") is True:
        return True
    if raw.get("itemPickupCandidate") == mark.get("itemId"):
        return True
    return native_plan(raw, mark) is not None


def find_nearest_reachable_weapon(
    raw: dict[str, Any],
    *,
    prefer_roles: tuple[str, ...] = ("hunt", "deter"),
    required_mode: str | None = None,
) -> dict[str, Any] | None:
    """Return the nearest reachable loose weapon mark obeying L0 combatRole priority."""
    equipment = list(loose_equipment(raw))
    for wanted_role in prefer_roles:
        candidates: list[dict[str, Any]] = []
        for mark in equipment:
            role = item_combat_role(mark, held=False)
            if role != wanted_role:
                continue
            if required_mode is not None and not role_matches_mode(role, required_mode):
                continue
            if _is_reachable_mark(raw, mark):
                candidates.append(mark)
        if candidates:
            return dict(min(candidates, key=lambda m: _dist2(raw, m)))
    return None


async def acquire_item(
    ctx: Any,
    *,
    plan_id: str,
    action: str,
    target: str | None,
    mark: dict[str, Any],
    room: str | None,
    epoch: int,
    deadline: float,
    timeout_reason: str = "pickup_timeout",
) -> PlanOutcome:
    """Reusable L1 item-acquisition loop shared by PickupSkill and CombatSkill."""
    item_id = mark["itemId"]
    planner = ctx.observer.ensure_planner(ctx.frame)
    state = await ctx.conn.observe()
    nav_plan = native_plan(state, mark)
    route = SupportRoute(nav_plan, state, item_id=item_id) if nav_plan is not None else None
    issued_pickup = False
    pickup_issued_tick: int | None = None
    pickup_retried = False
    nav_active = False
    grasp_fallback_used = False

    while True:
        if monotonic() >= deadline:
            return PlanOutcome(
                plan_id,
                action,
                target,
                "blocked",
                timeout_reason,
                room=state.get("room") or room,
                epoch=state.get("epoch", epoch),
            )
        if inventory_receipt(state, mark, exact=True):
            return PlanOutcome(
                plan_id,
                action,
                target,
                "succeeded",
                "item_picked_up",
                room=state.get("room") or room,
                epoch=state.get("epoch", epoch),
                evidence={"itemId": item_id, "itemType": mark.get("itemType")},
            )
        if state.get("room") != room or state.get("epoch") != epoch:
            return PlanOutcome(
                plan_id,
                action,
                target,
                "interrupted",
                "scope_changed",
                room=state.get("room") or room,
                epoch=state.get("epoch", epoch),
            )
        if state.get("defenseActive"):
            return PlanOutcome(
                plan_id,
                action,
                target,
                "interrupted",
                "defense_takeover",
                room=state.get("room") or room,
                epoch=state.get("epoch", epoch),
            )
        if emergency_danger(state):
            return PlanOutcome(
                plan_id,
                action,
                target,
                "interrupted",
                "danger",
                room=state.get("room") or room,
                epoch=state.get("epoch", epoch),
            )
        can_retry_pickup = (
            issued_pickup
            and not pickup_retried
            and pickup_issued_tick is not None
            and type(state.get("tick")) is int
            and state["tick"] - pickup_issued_tick >= 8
        )
        if not nav_active and state.get("itemPickupCandidate") == item_id and (not issued_pickup or can_retry_pickup):
            if issued_pickup:
                pickup_retried = True
            issued_pickup = True
            pickup_issued_tick = state.get("tick") if type(state.get("tick")) is int else None
            extra = {"actionRevision": state["actionRevision"]} if "actionRevision" in state else {}
            await ctx.conn.request(
                "act",
                tick=state["tick"],
                epoch=state["epoch"],
                x=0,
                y=0,
                jump=False,
                pickup=True,
                frames=2,
                **extra,
            )
        elif route is not None:
            status, move = route.choose(state)
            if status == "arrived":
                nav_active = False
                if not issued_pickup:
                    issued_pickup = True
                    pickup_issued_tick = state.get("tick") if type(state.get("tick")) is int else None
                    extra = {"actionRevision": state["actionRevision"]} if "actionRevision" in state else {}
                    await ctx.conn.request(
                        "act",
                        tick=state["tick"],
                        epoch=state["epoch"],
                        x=0,
                        y=0,
                        jump=False,
                        pickup=True,
                        frames=2,
                        **extra,
                    )
            elif status in ("blocked", "interrupted"):
                if (
                    status == "blocked"
                    and route.failure == "native_target_grasp_unconfirmed"
                    and not grasp_fallback_used
                    and state.get("itemPickupCandidate") == item_id
                ):
                    grasp_fallback_used = True
                    nav_active = False
                    route = None
                    issued_pickup = True
                    pickup_issued_tick = state.get("tick") if type(state.get("tick")) is int else None
                    extra = {"actionRevision": state["actionRevision"]} if "actionRevision" in state else {}
                    await ctx.conn.request(
                        "act",
                        tick=state["tick"],
                        epoch=state["epoch"],
                        x=0,
                        y=0,
                        jump=False,
                        pickup=True,
                        frames=2,
                        **extra,
                    )
                else:
                    return PlanOutcome(
                        plan_id,
                        action,
                        target,
                        "blocked" if status == "blocked" else "interrupted",
                        str(route.failure or "pickup_route_blocked"),
                        room=state.get("room") or room,
                        epoch=state.get("epoch", epoch),
                    )
            elif move is not None:
                nav_active = True
                plan_name, inputs = move
                await issue_guarded_support_move(ctx.conn, state, planner, route, plan_name, inputs)
        await asyncio.sleep(0.025)
        state = await ctx.conn.observe()


class PickupSkill:
    """Contextual item pickup: shows at most 1 nearest Spear and 1 nearest Rock when a hand is free."""

    name = "pickup"
    actions = ("pickup",)
    control_mode = "l1_worker"

    def offer(self, ctx: Any) -> list[ActionOption]:
        frame: FrameSnapshot = ctx.frame
        raw = frame.raw
        if (
            frame.scope is None
            or frame.carried
            or not frame.selection_ready
            or not frame.in_camera
            or emergency_danger(raw)
            or not has_free_hand(frame)
        ):
            return []

        best_by_type: dict[str, tuple[float, str, dict[str, Any]]] = {}
        for mark in loose_equipment(raw):
            role = item_combat_role(mark, held=False)
            if role not in _COMBAT_ROLES:
                continue
            item_type = str(mark.get("itemType") or "")
            if not item_type or not _is_reachable_mark(raw, mark):
                continue
            d2 = _dist2(raw, mark)
            prev = best_by_type.get(item_type)
            if prev is None or d2 < prev[0]:
                best_by_type[item_type] = (d2, role, mark)

        ordered = sorted(
            best_by_type.items(),
            key=lambda kv: (
                0 if kv[1][1] == "hunt" else 1,
                _OFFERED_TYPES.index(kv[0]) if kv[0] in _OFFERED_TYPES else len(_OFFERED_TYPES),
                kv[0],
            ),
        )
        options: list[ActionOption] = []
        for item_type, (_d2, role, mark) in ordered:
            meta: dict[str, Any] = {
                "itemId": mark["itemId"],
                "tile": [mark["tileX"], mark["tileY"]],
            }
            if "combatRole" in mark:
                meta["combatRole"] = role
            options.append(
                ActionOption(
                    option_id="",
                    action="pickup",
                    target=item_type,
                    source="observed",
                    status="ready",
                    label=f"捡起 {item_type} ({mark['tileX']},{mark['tileY']})",
                    skill_name=self.name,
                    meta=meta,
                    internal={"mark": mark},
                )
            )
        return options

    def validate(self, ctx: Any, req: ActionRequest, option: ActionOption | None) -> ValidatedPlan | str:
        frame: FrameSnapshot = ctx.frame
        raw = frame.raw
        if frame.scope is None:
            return "story_not_bound"
        if not frame.in_camera:
            return "pickup_room_not_currently_observed"
        if not has_free_hand(frame):
            return "hands_full"

        mark = dict((option.internal or {}).get("mark") or {}) if option else None
        if mark is None:
            target = (req.target or "").strip()
            if not target:
                return "missing_pickup_target"
            t_lower = target.lower()
            candidates: list[dict[str, Any]] = []
            seen_unreachable = False
            for m in loose_equipment(raw):
                if m.get("itemId") == target or str(m.get("itemType") or "").lower() == t_lower:
                    if _is_reachable_mark(raw, m):
                        candidates.append(m)
                    else:
                        seen_unreachable = True
            if not candidates:
                if not seen_unreachable:
                    for m in (raw.get("habitat") or {}).get("visible") or ():
                        if (
                            isinstance(m, dict)
                            and m.get("kind") == "item"
                            and (m.get("itemId") == target or str(m.get("itemType") or "").lower() == t_lower)
                            and m.get("reachable") is False
                        ):
                            return "target_unreachable"
                return "target_unreachable" if seen_unreachable else "target_not_observed"
            mark = dict(min(candidates, key=lambda m: _dist2(raw, m)))

        plan_id = uuid4().hex
        return ValidatedPlan(
            plan_id=plan_id,
            skill_name=self.name,
            action="pickup",
            target=str(mark.get("itemType") or mark.get("itemId")),
            control_mode=self.control_mode,
            scope=frame.scope,
            accepted_tick=frame.tick,
            room=frame.room,
            epoch=frame.epoch,
            danger_generation=frame.danger_generation,
            action_revision=frame.action_revision,
            payload={"mark": mark, "seconds": float(req.params.get("seconds") or 15.0)},
            summary=req.summary,
        )

    async def execute(self, ctx: Any, plan: ValidatedPlan, deadline: float) -> PlanOutcome:
        return await acquire_item(
            ctx,
            plan_id=plan.plan_id,
            action="pickup",
            target=plan.target,
            mark=dict(plan.payload["mark"]),
            room=plan.room,
            epoch=plan.epoch,
            deadline=deadline,
            timeout_reason="pickup_timeout",
        )

    def can_resume(self, ctx: Any, plan: ValidatedPlan, frame: FrameSnapshot) -> str | None:
        raw = frame.raw
        if not frame.in_camera or route_danger(raw):
            return "route_unavailable_after_emergency"
        if not has_free_hand(frame):
            return "hands_full"
        item_id = plan.payload["mark"].get("itemId")
        for m in loose_equipment(raw):
            if m.get("itemId") == item_id and _is_reachable_mark(raw, m):
                return None
        return "target_unavailable"
