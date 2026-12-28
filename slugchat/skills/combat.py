"""Contextual active CombatSkill: L1 weapon-pickup orchestration + L0 op='combat' execution."""

from __future__ import annotations

import asyncio
from time import monotonic
from typing import Any
from uuid import uuid4

from slugchat.skills.pickup import (
    acquire_item,
    find_nearest_reachable_weapon,
    has_free_hand,
    has_lethal_weapon,
    held_throwable_weapons,
    item_combat_role,
)
from slugchat.types import ActionOption, ActionRequest, FrameSnapshot, PlanOutcome, ValidatedPlan
from threat_state import emergency_danger


_NON_OFFER_CREATURES = frozenset(
    (
        "Slugcat",
        "Fly",
        "Overseer",
        "CicadaA",
        "CicadaB",
        "Snail",
        "TubeWorm",
        "LanternMouse",
        "VultureGrub",
        "Hazer",
        "EggBug",
        "JetFish",
        "GarbageWorm",
        "SmallNeedleWorm",
    )
)
_SCOPE_KEYS = ("slot", "room", "epoch", "storySession")
_VALID_MODES = frozenset(("deter", "hunt"))
_MAX_OFFERED_TARGETS = 2


def _dist2_xy(raw: dict[str, Any], x: float, y: float) -> float:
    dx = x - float(raw.get("x", 0.0))
    dy = y - float(raw.get("y", 0.0))
    return dx * dx + dy * dy


def _is_ally_entity(entity: dict[str, Any], partner_id: str | None) -> bool:
    eid = entity.get("id")
    if partner_id and eid == partner_id:
        return True
    creature = str(entity.get("creature") or "")
    etype = str(entity.get("type") or "")
    return creature == "Slugcat" or etype == "Player"


def _tile_pair(x: Any, y: Any) -> tuple[int, int]:
    if isinstance(x, (int, float)) and isinstance(y, (int, float)):
        return int(x // 20), int(y // 20)
    return 0, 0


def _entity_record(
    raw: dict[str, Any],
    entity: dict[str, Any],
    *,
    is_danger: bool,
) -> dict[str, Any]:
    x = float(entity.get("x", raw.get("x", 0.0)))
    y = float(entity.get("y", raw.get("y", 0.0)))
    tx, ty = _tile_pair(x, y)
    return {
        "id": str(entity["id"]),
        "creature": str(entity["creature"]),
        "x": x,
        "y": y,
        "tileX": tx,
        "tileY": ty,
        "isDanger": is_danger,
        "predator": entity.get("predator"),
        "hostile": entity.get("hostile"),
        "dist2": _dist2_xy(raw, x, y),
    }


def visible_combat_targets(raw: dict[str, Any], *, threats_only: bool) -> list[dict[str, Any]]:
    """Collect visible, alive, non-ally creatures from habitat.entities (and visible danger)."""
    partner_id = (raw.get("combat") or {}).get("partnerId")
    danger = raw.get("danger") if isinstance(raw.get("danger"), dict) else None
    danger_id = (
        str(danger["creatureId"])
        if danger and danger.get("visible") is True and isinstance(danger.get("creatureId"), str) and danger.get("creatureId")
        else None
    )

    found: dict[str, dict[str, Any]] = {}
    for entity in (raw.get("habitat") or {}).get("entities") or ():
        if not isinstance(entity, dict):
            continue
        eid = entity.get("id")
        creature = entity.get("creature")
        if not isinstance(eid, str) or not eid or not isinstance(creature, str) or not creature:
            continue
        if entity.get("alive") is False:
            continue
        if _is_ally_entity(entity, partner_id):
            continue
        is_danger = danger_id is not None and eid == danger_id
        record = _entity_record(raw, entity, is_danger=is_danger)
        if threats_only and not (
            is_danger
            or entity.get("predator") is True
            or entity.get("hostile") is True
            or (entity.get("predator") is not False and creature not in _NON_OFFER_CREATURES)
        ):
            continue
        found[eid] = record

    if danger_id is not None and danger_id not in found and danger is not None:
        creature = str(danger.get("creature") or "")
        if creature and creature != "Slugcat" and danger_id != partner_id:
            dx = float(danger.get("x", raw.get("x", 0.0)))
            dy = float(danger.get("y", raw.get("y", 0.0)))
            tx, ty = _tile_pair(dx, dy)
            found[danger_id] = {
                "id": danger_id,
                "creature": creature,
                "x": dx,
                "y": dy,
                "tileX": tx,
                "tileY": ty,
                "isDanger": True,
                "predator": True,
                "hostile": True,
                "dist2": _dist2_xy(raw, dx, dy),
            }

    return sorted(found.values(), key=lambda r: (0 if r["isDanger"] else 1, r["dist2"]))


def _target_state_in_raw(raw: dict[str, Any], target_id: str) -> str:
    """Return 'alive', 'dead', or 'missing' for target_id in current raw observation."""
    for entity in (raw.get("habitat") or {}).get("entities") or ():
        if isinstance(entity, dict) and entity.get("id") == target_id:
            return "dead" if entity.get("alive") is False else "alive"
    danger = raw.get("danger") if isinstance(raw.get("danger"), dict) else None
    if danger and danger.get("visible") is True and danger.get("creatureId") == target_id:
        return "alive"
    return "missing"


def _combat_receipt_matches(receipt: Any, cmd_id: Any, state: dict[str, Any]) -> bool:
    if not isinstance(receipt, dict):
        return False
    if cmd_id is not None and receipt.get("id") != cmd_id:
        return False
    for key in _SCOPE_KEYS:
        if key in receipt and (type(receipt.get(key)) is not type(state.get(key)) or receipt.get(key) != state.get(key)):
            return False
    return True


def _combat_evidence(receipt: dict[str, Any], fallback_target_id: str, fallback_creature: str, fallback_mode: str) -> dict[str, Any]:
    return {
        "id": receipt.get("id"),
        "targetId": receipt.get("targetId") or fallback_target_id,
        "targetCreature": receipt.get("targetCreature") or fallback_creature,
        "mode": receipt.get("mode") or fallback_mode,
        "throws": receipt.get("throws", 0),
        "hits": receipt.get("hits", 0),
        "targetDead": receipt.get("targetDead"),
        "targetStunned": receipt.get("targetStunned"),
        "phase": receipt.get("phase"),
    }


def _combat_label(creature: str, tx: int, ty: int, mode: str, pickup_mark: dict[str, Any] | None) -> str:
    verb = "攻击" if mode == "hunt" else "驱赶"
    if pickup_mark is not None:
        item_type = str(pickup_mark.get("itemType") or "武器")
        return f"先捡 {item_type} {verb} {creature} ({tx},{ty})"
    if mode == "hunt":
        return f"投矛攻击 {creature} ({tx},{ty})"
    return f"掷石驱赶 {creature} ({tx},{ty})"


def _resolve_target_for_request(raw: dict[str, Any], target_arg: str | None) -> dict[str, Any] | str:
    partner_id = (raw.get("combat") or {}).get("partnerId")
    query = (target_arg or "").strip()
    entities = [e for e in ((raw.get("habitat") or {}).get("entities") or ()) if isinstance(e, dict)]

    if query:
        q_lower = query.lower()
        # Check exact id or species against allies / dead entities first for precise attribution.
        exact_matches = [e for e in entities if e.get("id") == query]
        for entity in exact_matches:
            if _is_ally_entity(entity, partner_id):
                return "target_is_ally"
            if entity.get("alive") is False:
                return "target_already_dead"
        if partner_id and query == partner_id:
            return "target_is_ally"

        alive_targets = visible_combat_targets(raw, threats_only=False)
        for cand in alive_targets:
            if cand["id"] == query:
                return cand
        species_matches = [cand for cand in alive_targets if cand["creature"].lower() == q_lower]
        if species_matches:
            return species_matches[0]

        for entity in entities:
            creature = str(entity.get("creature") or "")
            if creature.lower() == q_lower:
                if _is_ally_entity(entity, partner_id):
                    return "target_is_ally"
                if entity.get("alive") is False:
                    return "target_already_dead"
        return "target_not_visible"

    danger = raw.get("danger") if isinstance(raw.get("danger"), dict) else None
    if danger and danger.get("visible") is True and isinstance(danger.get("creatureId"), str):
        danger_id = danger["creatureId"]
        for cand in visible_combat_targets(raw, threats_only=False):
            if cand["id"] == danger_id:
                return cand
    return "target_not_visible"


class CombatSkill:
    """Active combat skill: L1 acquires a weapon if unarmed with a free hand, then delegates to L0 op='combat'."""

    name = "combat"
    actions = ("attack",)
    control_mode = "l1_worker"

    def offer(self, ctx: Any) -> list[ActionOption]:
        frame: FrameSnapshot = ctx.frame
        raw = frame.raw
        if (
            raw.get("combatActionSupported") is not True
            or frame.scope is None
            or frame.carried
            or not frame.selection_ready
            or not frame.in_camera
            or emergency_danger(raw)
            or frame.defense_active
        ):
            return []

        held_weapons = held_throwable_weapons(frame)
        pickup_mark: dict[str, Any] | None = None
        if held_weapons:
            mode = "hunt" if has_lethal_weapon(frame) else "deter"
        elif has_free_hand(frame):
            pickup_mark = find_nearest_reachable_weapon(raw, prefer_roles=("hunt", "deter"))
            if pickup_mark is None:
                return []
            mode = item_combat_role(pickup_mark) or "deter"
        else:
            return []

        best_by_species: dict[str, dict[str, Any]] = {}
        for target in visible_combat_targets(raw, threats_only=True):
            species = target["creature"]
            prev = best_by_species.get(species)
            if prev is None or (0 if target["isDanger"] else 1, target["dist2"]) < (
                0 if prev["isDanger"] else 1,
                prev["dist2"],
            ):
                best_by_species[species] = target

        ranked = sorted(best_by_species.values(), key=lambda r: (0 if r["isDanger"] else 1, r["dist2"]))[
            :_MAX_OFFERED_TARGETS
        ]

        options: list[ActionOption] = []
        for target in ranked:
            meta: dict[str, Any] = {
                "targetId": target["id"],
                "creature": target["creature"],
                "mode": mode,
                "needsPickup": pickup_mark is not None,
                "tile": [target["tileX"], target["tileY"]],
            }
            if pickup_mark is not None:
                meta["pickupItemType"] = pickup_mark.get("itemType")
                meta["pickupItemId"] = pickup_mark.get("itemId")
            options.append(
                ActionOption(
                    option_id="",
                    action="attack",
                    target=target["creature"],
                    source="observed",
                    status="ready",
                    label=_combat_label(target["creature"], target["tileX"], target["tileY"], mode, pickup_mark),
                    skill_name=self.name,
                    meta=meta,
                    internal={
                        "target": target,
                        "mode": mode,
                        "pickup_mark": pickup_mark,
                    },
                )
            )
        return options

    def validate(self, ctx: Any, req: ActionRequest, option: ActionOption | None) -> ValidatedPlan | str:
        frame: FrameSnapshot = ctx.frame
        raw = frame.raw
        if frame.scope is None:
            return "story_not_bound"
        if raw.get("combatActionSupported") is not True:
            return "combat_action_unsupported"
        if not frame.in_camera:
            return "combat_room_not_currently_observed"
        if frame.carried:
            return "actor_carried"
        if frame.defense_active:
            return "defense_active"
        if emergency_danger(raw):
            return "danger_active"

        req_mode = req.params.get("mode")
        if req_mode is not None and req_mode not in _VALID_MODES:
            return "invalid_combat_mode"

        raw_max_throws = req.params.get("max_throws")
        if raw_max_throws is None and "maxThrows" in req.params:
            raw_max_throws = req.params["maxThrows"]
        if raw_max_throws is None:
            max_throws = 2
        elif type(raw_max_throws) is not int or not (1 <= raw_max_throws <= 4):
            return "invalid_max_throws"
        else:
            max_throws = raw_max_throws

        if option is not None:
            target = dict((option.internal or {}).get("target") or {})
            if not target.get("id") or not target.get("creature"):
                return "target_not_visible"
        else:
            resolved = _resolve_target_for_request(raw, req.target)
            if isinstance(resolved, str):
                return resolved
            target = resolved

        pickup_mark: dict[str, Any] | None = None
        if req_mode is not None:
            mode = req_mode
            if not held_throwable_weapons(frame, mode=req_mode):
                if not has_free_hand(frame):
                    return "hands_full_no_weapon"
                prefer = ("deter", "hunt") if req_mode == "deter" else ("hunt",)
                pickup_mark = find_nearest_reachable_weapon(raw, prefer_roles=prefer, required_mode=req_mode)
                if pickup_mark is None:
                    return "no_usable_weapon"
        else:
            if held_throwable_weapons(frame):
                mode = "hunt" if has_lethal_weapon(frame) else "deter"
            elif not has_free_hand(frame):
                return "hands_full_no_weapon"
            else:
                pickup_mark = find_nearest_reachable_weapon(raw, prefer_roles=("hunt", "deter"))
                if pickup_mark is None:
                    return "no_usable_weapon"
                mode = item_combat_role(pickup_mark) or "deter"
        seconds = float(req.params.get("seconds") or 20.0)
        return ValidatedPlan(
            plan_id=uuid4().hex,
            skill_name=self.name,
            action="attack",
            target=str(target["creature"]),
            control_mode=self.control_mode,
            scope=frame.scope,
            accepted_tick=frame.tick,
            room=frame.room,
            epoch=frame.epoch,
            danger_generation=frame.danger_generation,
            action_revision=frame.action_revision,
            payload={
                "targetId": str(target["id"]),
                "creature": str(target["creature"]),
                "mode": mode,
                "maxThrows": max_throws,
                "pickupMark": dict(pickup_mark) if pickup_mark is not None else None,
                "seconds": seconds,
            },
            summary=req.summary,
        )

    async def execute(self, ctx: Any, plan: ValidatedPlan, deadline: float) -> PlanOutcome:
        target_id = str(plan.payload["targetId"])
        creature = str(plan.payload["creature"])
        mode = str(plan.payload["mode"])
        max_throws = int(plan.payload["maxThrows"])
        pickup_mark = plan.payload.get("pickupMark")

        state = await ctx.conn.observe()
        norm = ctx.observer.normalize(state)

        # Phase 1: L1 weapon-pickup orchestration (L0 op='combat' never seeks weapons).
        if pickup_mark is not None and not held_throwable_weapons(norm, mode=mode):
            plan.phase = "seeking_weapon"
            pickup_outcome = await acquire_item(
                ctx,
                plan_id=plan.plan_id,
                action="attack",
                target=plan.target,
                mark=dict(pickup_mark),
                room=plan.room,
                epoch=plan.epoch,
                deadline=deadline,
                timeout_reason="weapon_pickup_timeout",
            )
            if pickup_outcome.status != "succeeded":
                return pickup_outcome

            state = await ctx.conn.observe()
            if (
                state.get("room") != plan.room
                or state.get("epoch") != plan.epoch
                or state.get("storySession") != plan.scope.story_session
            ):
                return PlanOutcome(
                    plan.plan_id,
                    "attack",
                    plan.target,
                    "interrupted",
                    "scope_changed",
                    room=state.get("room") or plan.room,
                    epoch=state.get("epoch", plan.epoch),
                )
            if state.get("defenseActive"):
                return PlanOutcome(
                    plan.plan_id,
                    "attack",
                    plan.target,
                    "interrupted",
                    "defense_takeover",
                    room=state.get("room") or plan.room,
                    epoch=state.get("epoch", plan.epoch),
                )
            if emergency_danger(state):
                return PlanOutcome(
                    plan.plan_id,
                    "attack",
                    plan.target,
                    "interrupted",
                    "danger",
                    room=state.get("room") or plan.room,
                    epoch=state.get("epoch", plan.epoch),
                )
            tstate = _target_state_in_raw(state, target_id)
            if tstate == "dead":
                return PlanOutcome(
                    plan.plan_id,
                    "attack",
                    plan.target,
                    "succeeded",
                    "target_killed",
                    room=state.get("room") or plan.room,
                    epoch=state.get("epoch", plan.epoch),
                    evidence={"targetId": target_id, "targetCreature": creature, "mode": mode, "targetDead": True},
                )
            if tstate == "missing":
                return PlanOutcome(
                    plan.plan_id,
                    "attack",
                    plan.target,
                    "blocked",
                    "target_left_room",
                    room=state.get("room") or plan.room,
                    epoch=state.get("epoch", plan.epoch),
                    blocker={
                        "planId": plan.plan_id,
                        "action": "attack",
                        "target": plan.target,
                        "targetId": target_id,
                        "reason": "target_left_room",
                        "room": state.get("room") or plan.room,
                    },
                )

        # Phase 2: Delegate high-frequency combat execution to L0 op='combat'.
        plan.phase = "engaging"
        kwargs: dict[str, Any] = {
            "tick": state["tick"],
            "epoch": state["epoch"],
            "combatTargetId": target_id,
            "combatMode": mode,
            "combatMaxThrows": max_throws,
        }
        if "dangerGeneration" in state:
            kwargs["dangerGeneration"] = state["dangerGeneration"]
        if "actionRevision" in state:
            kwargs["actionRevision"] = state["actionRevision"]

        try:
            reply = await ctx.conn.request("combat", **kwargs)
        except ValueError as err:
            reason = str(err)
            room = state.get("room") or plan.room
            return PlanOutcome(
                plan.plan_id,
                "attack",
                plan.target,
                "blocked",
                reason,
                room=room,
                epoch=state.get("epoch", plan.epoch),
                blocker={
                    "planId": plan.plan_id,
                    "action": "attack",
                    "target": plan.target,
                    "targetId": target_id,
                    "reason": reason,
                    "room": room,
                },
            )

        cmd_id = reply.get("id")
        defense_polls = 0
        while True:
            if monotonic() >= deadline:
                return PlanOutcome(
                    plan.plan_id,
                    "attack",
                    plan.target,
                    "blocked",
                    "combat_timeout",
                    room=state.get("room") or plan.room,
                    epoch=state.get("epoch", plan.epoch),
                    blocker={
                        "planId": plan.plan_id,
                        "action": "attack",
                        "target": plan.target,
                        "targetId": target_id,
                        "reason": "combat_timeout",
                        "room": state.get("room") or plan.room,
                    },
                )

            await asyncio.sleep(0.025)
            state = await ctx.conn.observe()
            if (
                state.get("room") != plan.room
                or state.get("epoch") != plan.epoch
                or state.get("storySession") != plan.scope.story_session
            ):
                return PlanOutcome(
                    plan.plan_id,
                    "attack",
                    plan.target,
                    "interrupted",
                    "scope_changed",
                    room=state.get("room") or plan.room,
                    epoch=state.get("epoch", plan.epoch),
                )

            receipt = state.get("combatAction")
            if _combat_receipt_matches(receipt, cmd_id, state):
                assert isinstance(receipt, dict)
                phase = receipt.get("phase")
                if phase:
                    plan.phase = str(phase)
                status = receipt.get("status")
                if status in ("succeeded", "blocked", "interrupted"):
                    reason = str(receipt.get("reason") or status)
                    evidence = _combat_evidence(receipt, target_id, creature, mode)
                    room = state.get("room") or plan.room
                    blocker = (
                        {
                            "planId": plan.plan_id,
                            "action": "attack",
                            "target": plan.target,
                            "targetId": target_id,
                            "reason": reason,
                            "room": room,
                            "phase": receipt.get("phase"),
                            "throws": receipt.get("throws", 0),
                            "hits": receipt.get("hits", 0),
                        }
                        if status == "blocked"
                        else None
                    )
                    return PlanOutcome(
                        plan.plan_id,
                        "attack",
                        plan.target,
                        status,
                        reason,
                        room=room,
                        epoch=state.get("epoch", plan.epoch),
                        tick=state.get("tick"),
                        evidence=evidence,
                        blocker=blocker,
                    )

            if state.get("defenseActive"):
                defense_polls += 1
                if defense_polls >= 8:
                    return PlanOutcome(
                        plan.plan_id,
                        "attack",
                        plan.target,
                        "interrupted",
                        "defense_takeover",
                        room=state.get("room") or plan.room,
                        epoch=state.get("epoch", plan.epoch),
                    )
            else:
                defense_polls = 0

    def can_resume(self, ctx: Any, plan: ValidatedPlan, frame: FrameSnapshot) -> str | None:
        return "combat_requires_fresh_decision"
