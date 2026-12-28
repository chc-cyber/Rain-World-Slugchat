"""Shelter travel and solo hibernation skill."""

from __future__ import annotations

from typing import Any
from uuid import uuid4

from companion_context import known_shelter_route, planned_route_legs, route_leg_plan
from context.coop_rain import shelter_routes
from goal_execution import execute_model_goal
from journey_memory import route_node, shelter_food_shortfall
from navigation_feedback import usable_exit_route
from slugchat.runtime.handoff import recover_after_defense
from slugchat.types import ActionOption, ActionRequest, FrameSnapshot, PlanOutcome, ValidatedPlan
from solo_intent import execute_committed_target
from threat_state import route_danger


class ShelterSkill:
    """Personal shelter travel (co-op) and full shelter closure (solo hibernate)."""

    name = "shelter"
    actions = ("shelter", "hibernate")
    control_mode = "l1_worker"

    def offer(self, ctx: Any) -> list[ActionOption]:
        frame: FrameSnapshot = ctx.frame
        raw = frame.raw
        if frame.scope is None or frame.scope.mode == "sandbox" or frame.carried or not frame.selection_ready:
            return []
        planner = ctx.observer.ensure_planner(frame)
        if planner is None:
            return []
        solo = frame.scope.is_solo_story
        if solo and shelter_food_shortfall(raw):
            # In shelter already but food short: do not offer immediate hibernate in current shelter.
            pass

        routes = shelter_routes(raw, planner, usable_exit=usable_exit_route)
        options: list[ActionOption] = []
        for r in routes:
            if not r.can_attempt:
                continue
            if solo and r.room == frame.room and shelter_food_shortfall(raw):
                continue
            action = "hibernate" if (solo and raw.get("soloAvailable")) else "shelter"
            label = f"前往避难所 {r.room}" + ("并冬眠" if action == "hibernate" else "（不关门）")
            options.append(
                ActionOption(
                    option_id="",
                    action=action,
                    target=r.room,
                    source="visible" if not r.mouths else "witnessed_route",
                    status="complete",
                    label=label,
                    skill_name=self.name,
                    meta={"roomsAway": len(r.mouths), "firstExit": r.mouths[0] if r.mouths else None},
                    internal={"route": r},
                )
            )
        return options

    def validate(self, ctx: Any, req: ActionRequest, option: ActionOption | None) -> ValidatedPlan | str:
        frame: FrameSnapshot = ctx.frame
        raw = frame.raw
        if frame.scope is None:
            return "story_not_bound"
        if frame.scope.mode == "sandbox":
            return "shelter_unavailable_in_sandbox"
        solo = frame.scope.is_solo_story
        if req.action == "hibernate" and not solo:
            return "hibernate_requires_solo_story"
        if req.action == "hibernate" and (deficit := shelter_food_shortfall(raw)):
            return "food_below_hibernation_requirement"

        planner = ctx.observer.ensure_planner(frame)
        if planner is None:
            return "actor_identity_unavailable"

        route = (option.internal or {}).get("route") if option else None
        if route is None:
            routes = shelter_routes(raw, planner, usable_exit=usable_exit_route, target=req.target)
            if not routes:
                return "no_confirmed_shelter_route"
            route = routes[0]
        if not route.can_attempt:
            return "rain_critical"

        start = route_node(raw)
        legs_objs = planned_route_legs(planner.memory, start, route.mouths) if route.mouths else []
        legs = [route_leg_plan(leg) for leg in legs_objs] if legs_objs else []
        close_shelter = req.action == "hibernate" and solo
        seconds = float(req.params.get("seconds") or min(120.0, max(18.0, route.travel_ticks / 40.0 + 6.0)))
        plan_id = uuid4().hex
        goal_payload: dict[str, Any] = {
            "actor": frame.scope.actor,
            "storySession": frame.scope.story_session,
            "room": frame.room,
            "epoch": frame.epoch,
            "acceptedTick": frame.tick,
            "goalId": plan_id,
            "status": "accepted",
            "source": "model",
            "kind": "shelter",
            "target": route.room,
            "closeShelter": close_shelter,
            "cycle": frame.cycle,
            "legs": legs,
            "intentKind": req.action,
            "survivalAuthorized": bool(ctx.autonomous_survival and solo),
        }
        if close_shelter and frame.food_needed is not None:
            goal_payload["foodNeeded"] = frame.food_needed
        if frame.danger_generation is not None:
            goal_payload["dangerGeneration"] = frame.danger_generation
        if frame.action_revision is not None:
            goal_payload["actionRevision"] = frame.action_revision
        if not solo:
            goal_payload["companionExit"] = True

        return ValidatedPlan(
            plan_id=plan_id,
            skill_name=self.name,
            action=req.action or ("hibernate" if close_shelter else "shelter"),
            target=route.room,
            control_mode=self.control_mode,
            scope=frame.scope,
            accepted_tick=frame.tick,
            room=frame.room,
            epoch=frame.epoch,
            danger_generation=frame.danger_generation,
            action_revision=frame.action_revision,
            payload={"goal": goal_payload, "seconds": seconds},
            summary=req.summary,
        )

    async def execute(self, ctx: Any, plan: ValidatedPlan, deadline: float) -> PlanOutcome:
        goal = dict(plan.payload["goal"])
        planner = ctx.observer.ensure_planner(ctx.frame)
        if planner is None:
            return PlanOutcome(plan.plan_id, plan.action, plan.target, "interrupted", "actor_identity_unavailable")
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

        priority = ctx.forage_controller if (goal.get("survivalAuthorized") and goal.get("closeShelter")) else None
        result, _ = await execute_committed_target(
            ctx.conn,
            goal,
            planner,
            deadline,
            priority=priority,
            trace=lambda *a, **kw: None,
            recover=recover,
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
        blocker = (
            {
                "planId": plan.plan_id,
                "action": plan.action,
                "target": plan.target,
                "reason": result.get("reason"),
                "room": actual_room,
                "progress": progress,
            }
            if status == "blocked"
            else None
        )
        return PlanOutcome(
            plan_id=plan.plan_id,
            action=plan.action,
            target=plan.target,
            status=status,
            reason=str(result.get("reason") or "unknown"),
            room=actual_room,
            epoch=plan.epoch,
            evidence=result.get("evidence") or {},
            blocker=blocker,
            raw_goal=result,
        )

    def can_resume(self, ctx: Any, plan: ValidatedPlan, frame: FrameSnapshot) -> str | None:
        raw = frame.raw
        if frame.view_room != frame.room or route_danger(raw):
            return "route_unavailable_after_emergency"
        planner = ctx.observer.ensure_planner(frame)
        if planner is None:
            return "route_unavailable_after_emergency"
        goal = plan.payload["goal"]
        if goal.get("closeShelter"):
            budget = planner.return_budget(raw, witnessed=True, home_target=plan.target)
            if budget.route is None:
                return "no_confirmed_shelter_route"
            return "rain_critical" if budget.remaining <= budget.travel else None
        routes = shelter_routes(raw, planner, usable_exit=usable_exit_route, target=plan.target)
        if not routes:
            return "no_confirmed_shelter_route"
        return "rain_critical" if not routes[0].can_attempt else None
