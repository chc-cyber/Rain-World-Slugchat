"""Forage skill wrapping solo_intent.execute_solo_intent and ForageController."""

from __future__ import annotations

from typing import Any
from uuid import uuid4

from companion_context import actor_goal_scene, solo_goal_scene
from forage_strategy import ForageStrategy
from goal_execution import nearby_food_interruption
from slugchat.runtime.handoff import recover_after_defense
from slugchat.skills.pickup import has_free_hand
from slugchat.types import ActionOption, ActionRequest, FrameSnapshot, PlanOutcome, ValidatedPlan
from solo_intent import execute_solo_intent, ready_food_scene, visible_food
from threat_state import emergency_danger, route_danger


class ForageSkill:
    """Room-level and immediate foraging skill with configurable food_target and then."""

    name = "forage"
    actions = ("forage",)
    control_mode = "l1_worker"

    def offer(self, ctx: Any) -> list[ActionOption]:
        frame: FrameSnapshot = ctx.frame
        raw = frame.raw
        if frame.scope is None or frame.carried or not frame.selection_ready or not frame.in_camera:
            return []
        if not (actor_goal_scene(raw) or solo_goal_scene(raw)) or emergency_danger(raw):
            return []
        if frame.food_needed is None or (frame.food_max is not None and frame.food >= frame.food_max):
            return []
        planner = ctx.observer.ensure_planner(frame)
        if planner is None:
            return []
        has_held_edible = bool(frame.raw.get("heldEdibleIds"))
        if not has_held_edible and not has_free_hand(frame):
            return []
        has_food = has_held_edible or bool(
            ctx.forage_controller.candidate(raw, planner)
        )
        surplus_mode = frame.food >= frame.food_needed
        if surplus_mode:
            if not has_food or frame.food_max is None or frame.food >= frame.food_max:
                return []
            target_food = frame.food_max
            label = f"在 {frame.room} 补充余粮（当前 {frame.food}/{target_food}，冬眠需 {frame.food_needed}）"
        else:
            target_food = frame.food_needed
            label = f"在 {frame.room} 觅食（当前 {frame.food}/{target_food}）"
        return [
            ActionOption(
                option_id="",
                action="forage",
                target=frame.room,
                source="observed",
                status="ready" if has_food else "search",
                label=label,
                skill_name=self.name,
                meta={"food": frame.food, "food_target": target_food, "food_needed": frame.food_needed, "food_max": frame.food_max},
            )
        ]

    def validate(self, ctx: Any, req: ActionRequest, option: ActionOption | None) -> ValidatedPlan | str:
        frame: FrameSnapshot = ctx.frame
        raw = frame.raw
        if frame.scope is None:
            return "story_not_bound"
        if not frame.in_camera or not (actor_goal_scene(raw) or solo_goal_scene(raw)):
            return "forage_room_not_currently_observed"
        if req.target not in (None, frame.room):
            return "forage_room_not_currently_observed"
        planner = ctx.observer.ensure_planner(frame)
        if planner is None:
            return "actor_identity_unavailable"

        if not raw.get("heldEdibleIds") and not has_free_hand(frame):
            return "hands_full"
        solo = frame.scope.is_solo_story
        habitat = raw.get("habitat") or {}
        needed = habitat.get("foodNeeded")
        food_max = habitat.get("foodMax")
        if type(needed) is not int:
            return "food_target_out_of_range"
        if frame.food < needed:
            default_target = needed
        elif type(food_max) is int and frame.food < food_max:
            default_target = food_max
        else:
            default_target = needed
        food_target = req.params.get("food_target")
        if food_target is None:
            food_target = default_target
        min_target = min(frame.food + 1, food_max) if type(food_max) is int else frame.food + 1
        max_target = food_max if type(food_max) is int else max(needed, frame.food + 1)
        if type(food_target) is not int or not (min_target <= food_target <= max_target):
            return "food_target_out_of_range"

        default_then = (
            "shelter"
            if (solo and frame.scope.mode == "story" and frame.food < needed)
            else "wait"
        )
        then = str(req.params.get("then") or default_then)
        if then not in ("shelter", "wait", "explore"):
            return "invalid_forage_then"
        if frame.scope.mode == "sandbox" and then == "shelter":
            then = "wait"

        planner.observe(raw)
        home = planner.return_budget(raw, witnessed=True)
        if then == "shelter" and home.route is None and not solo:
            then = "wait"

        opp_weight = float(req.params.get("opportunity_weight", 0.5))
        stability = float(req.params.get("stability", 0.5))
        if not 0.0 <= opp_weight <= 1.0 or not 0.0 <= stability <= 1.0:
            return "intent_knob_out_of_range"

        rain_ticks = habitat.get("rainTicks")
        seconds = float(
            req.params.get("seconds")
            or (max(30.0, min(1200.0, rain_ticks / 40.0)) if type(rain_ticks) is int else 30.0)
        )
        plan_id = uuid4().hex
        strategy = ForageStrategy(
            plan_id,
            food_target,
            needed,
            food_max if type(food_max) is int else food_target,
            then,
        )
        goal_payload: dict[str, Any] = {
            "actor": frame.scope.actor,
            "storySession": frame.scope.story_session,
            "room": frame.room,
            "epoch": frame.epoch,
            "acceptedTick": frame.tick,
            "goalId": plan_id,
            "status": "accepted",
            "source": str(req.params.get("source") or "model"),
            "kind": "solo_intent",
            "target": frame.room,
            "legs": [],
            "intentKind": "forage",
            "forageThen": then,
            "foodTarget": food_target,
            "returnShelter": home.shelter,
            "opportunityWeight": opp_weight,
            "stability": stability,
            "survivalAuthorized": bool(ctx.autonomous_survival and solo),
            "ignoreRainCritical": True,
            "cycle": frame.cycle,
            "forageStrategy": strategy.snapshot(),
        }
        if frame.danger_generation is not None:
            goal_payload["dangerGeneration"] = frame.danger_generation
        if frame.action_revision is not None:
            goal_payload["actionRevision"] = frame.action_revision
        if not solo and frame.scope.mode == "story":
            goal_payload["companionExit"] = True

        return ValidatedPlan(
            plan_id=plan_id,
            skill_name=self.name,
            action="forage",
            target=frame.room,
            control_mode=self.control_mode,
            scope=frame.scope,
            accepted_tick=frame.tick,
            room=frame.room,
            epoch=frame.epoch,
            danger_generation=frame.danger_generation,
            action_revision=frame.action_revision,
            payload={"goal": goal_payload, "seconds": seconds, "forageStrategy": strategy},
            policy={"food_target": food_target, "then": then, "opportunity_weight": opp_weight, "stability": stability},
            summary=req.summary,
        )

    async def execute(self, ctx: Any, plan: ValidatedPlan, deadline: float) -> PlanOutcome:
        goal = dict(plan.payload["goal"])
        strategy: ForageStrategy = plan.payload["forageStrategy"]
        planner = ctx.observer.ensure_planner(ctx.frame)
        if planner is None:
            return PlanOutcome(plan.plan_id, "forage", plan.target, "interrupted", "actor_identity_unavailable")
        planner.clear_action_state()

        async def recover(pending_goal: dict[str, Any], limit: float, interruption: str, observed: dict[str, Any] | None):
            fresh, reason = await recover_after_defense(
                ctx.conn,
                plan,
                self,
                ctx,
                limit,
                interruption,
                observed,
                goal_dict=pending_goal,
            )
            if fresh is not None:
                pending_goal["dangerGeneration"] = fresh["dangerGeneration"]
            return fresh, reason

        def phase_changed(state: dict[str, Any], phase: str, target: Any) -> None:
            plan.phase = phase

        result = await execute_solo_intent(
            ctx.conn,
            goal,
            planner,
            deadline,
            trace=lambda *a, **kw: None,
            recover=recover,
            phase_changed=phase_changed,
            priority=ctx.forage_controller,
            strategy=strategy,
            autonomous=goal.get("source") == "local_survival",
        )
        planner.clear_action_state()
        status = result.get("status", "blocked")
        if status not in ("succeeded", "blocked", "interrupted", "cancelled"):
            status = "blocked"
        actual_room = (
            (result.get("pathFailure") or {}).get("room")
            or result.get("room")
            or (ctx.observer.latest.room if ctx.observer.latest else None)
            or plan.room
        )
        progress = ctx.observer.ledger.plan_progress(plan.plan_id)
        evidence = dict(result.get("evidence") or {})
        latest_nav = (ctx.observer.latest.raw.get("primitiveNavigation") or {}) if ctx.observer.latest else {}
        sub_detail = (
            evidence.get("detail")
            or (result.get("pathFailure") or {}).get("detail")
            or latest_nav.get("detail")
            or latest_nav.get("reason")
        )
        if status == "blocked" and sub_detail and "detail" not in evidence:
            evidence["detail"] = sub_detail
        blocker = (
            {
                "planId": plan.plan_id,
                "action": "forage",
                "target": plan.target,
                "reason": result.get("reason"),
                "room": actual_room,
                "progress": progress,
                **({"detail": sub_detail} if sub_detail else {}),
            }
            if status == "blocked"
            else None
        )
        return PlanOutcome(
            plan_id=plan.plan_id,
            action="forage",
            target=plan.target,
            status=status,
            reason=str(result.get("reason") or "unknown"),
            room=actual_room,
            epoch=plan.epoch,
            evidence=evidence,
            blocker=blocker,
            raw_goal=result,
        )

    def can_resume(self, ctx: Any, plan: ValidatedPlan, frame: FrameSnapshot) -> str | None:
        raw = frame.raw
        if not ready_food_scene(raw) or route_danger(raw):
            return "route_unavailable_after_emergency"
        planner = ctx.observer.ensure_planner(frame)
        if planner is None:
            return "route_unavailable_after_emergency"
        if raw.get("heldEdibleIds") or visible_food(raw, (), planner):
            return None
        return None if plan.policy.get("then") in ("wait", "explore") else "target_unavailable"
