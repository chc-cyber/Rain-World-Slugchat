"""Travel, frontier exploration, and karma gate skill wrapping goal_execution/opportunity."""

from __future__ import annotations

from typing import Any
from time import monotonic
from uuid import uuid4

from companion_context import (
    actor_goal_scene,
    frontier_visible_exits,
    room_frontier_candidates,
    solo_gate_scene,
    solo_goal_candidates,
    solo_goal_scene,
    visible_gate_goal,
    witnessed_frontier_exits,
    witnessed_route_leg,
)
from context.coop_rain import shelter_routes
from goal_execution import companion_exit_profile, execute_model_goal
from journey_memory import RouteNode, portal_key, route_node
from navigation_feedback import portal_reachability, usable_exit_route
from opportunity import execute_opportunity_route
from route_planning import shelter_door_opening
from slugchat.runtime.handoff import recover_after_defense
from slugchat.types import ActionOption, ActionRequest, FrameSnapshot, PlanOutcome, ValidatedPlan
from support_graph import staged_support_route
from threat_state import emergency_danger, route_danger

_MAX_FRONTIER_SCREENS = 3


def _rain_urgent(raw: dict[str, Any], planner: Any) -> bool:
    if raw.get("status") != "ready" or not (actor_goal_scene(raw) or solo_gate_scene(raw)):
        return False
    return bool(planner.return_budget(raw).urgent)


def _make_blocker(plan: ValidatedPlan, result: dict[str, Any], progress: list[str]) -> dict[str, Any]:
    detail = result.get("pathFailure") or {}
    return {
        "planId": plan.plan_id,
        "action": plan.action,
        "target": plan.target,
        "reason": result.get("reason"),
        "room": detail.get("room") or plan.room,
        "progress": progress,
        "detail": detail,
    }


class TravelSkill:
    """Handles room exits, tunnels, witnessed multi-room routes, frontiers, and region gates."""

    name = "travel"
    actions = ("travel", "explore", "gate")
    control_mode = "l1_worker"

    def offer(self, ctx: Any) -> list[ActionOption]:
        frame: FrameSnapshot = ctx.frame
        raw = frame.raw
        if frame.scope is None or frame.carried or not frame.selection_ready:
            return []
        planner = ctx.observer.ensure_planner(frame)
        if planner is None:
            return []

        options: list[ActionOption] = []
        if solo_gate_scene(raw):
            for c in room_frontier_candidates(raw, ctx.visited_frontiers):
                options.append(self._to_option(c))
            if gate := visible_gate_goal(raw):
                options.insert(0, self._to_option(gate))
            return options

        if not (actor_goal_scene(raw) or solo_goal_scene(raw)):
            return []

        homes = None
        if not frame.scope.is_solo_story and frame.scope.mode == "story":
            homes = {
                r.room: r.mouths
                for r in shelter_routes(raw, planner, usable_exit=usable_exit_route)
                if r.can_attempt and r.mouths
            }
        candidates = solo_goal_candidates(
            raw,
            planner.memory,
            shelter_paths=homes,
            blocked_first=planner.local_exit_blocks(raw),
            context_cost=planner.route_context_cost(raw, None),
            food_failures=planner.food_support_failures(raw),
            visited_frontiers=ctx.visited_frontiers,
        )
        urgent = _rain_urgent(raw, planner)
        has_shelter = any(c["kind"] == "shelter" for c in candidates)

        for c in candidates:
            kind = c["kind"]
            if kind not in ("exit", "tunnel", "known_route", "room_frontier", "gate"):
                continue
            if ctx.feedback.cooling(raw, kind, c["target"]):
                continue
            if not c.get("canAttempt", c.get("reachable", True)):
                continue
            options.append(self._to_option(c))
        return options

    def _to_option(self, candidate: dict[str, Any]) -> ActionOption:
        kind = candidate["kind"]
        target = candidate["target"]
        if kind == "room_frontier":
            action = "explore"
            label = f"向{target}探索当前房间未知区域"
        elif kind == "gate":
            action = "gate"
            label = f"通过区域门 {target}"
        else:
            action = "travel"
            dest = candidate.get("traversedDestination") or (target if kind == "known_route" else None)
            if dest:
                label = f"前往 {dest}"
            elif kind == "tunnel":
                label = f"经房内通道 {target} 移动"
            else:
                label = f"经出口 {target} 前往未知区域"

        meta: dict[str, Any] = {}
        if "traversedDestination" in candidate:
            meta["to"] = candidate["traversedDestination"]
        if "roomsAway" in candidate:
            meta["roomsAway"] = candidate["roomsAway"]
        if "firstExit" in candidate:
            meta["firstExit"] = candidate["firstExit"]
        if "description" in candidate:
            meta["description"] = candidate["description"]

        source_map = {
            "visible": "observed_exit",
            "room_frontier": "room_frontier",
            "actor_memory": "witnessed_route",
            "visible_native_gate_glyph": "observed_gate",
        }
        status = "complete" if candidate.get("reachable", True) else "partial"
        return ActionOption(
            option_id="",
            action=action,
            target=target,
            source=source_map.get(candidate.get("source", ""), str(candidate.get("source") or "observed")),
            status=status,
            label=label,
            skill_name=self.name,
            meta=meta,
            internal={"candidate": candidate},
        )

    def validate(self, ctx: Any, req: ActionRequest, option: ActionOption | None) -> ValidatedPlan | str:
        frame: FrameSnapshot = ctx.frame
        raw = frame.raw
        if frame.scope is None:
            return "story_not_bound"
        planner = ctx.observer.ensure_planner(frame)
        if planner is None:
            return "actor_identity_unavailable"

        candidate = dict((option.internal or {}).get("candidate") or {}) if option else None
        if candidate is None:
            matches = [o for o in self.offer(ctx) if o.action == req.action and (req.target is None or o.target == req.target)]
            if not matches:
                if req.target:
                    for m in (raw.get("habitat") or {}).get("visible") or ():
                        if (
                            isinstance(m, dict)
                            and m.get("kind") in ("exit", "tunnel", "gate")
                            and f"{m.get('tileX')},{m.get('tileY')}" == req.target
                            and m.get("reachable") is False
                        ):
                            return "target_unreachable"
                return "target_not_observed"
            if len(matches) > 1 and req.target is None:
                return "ambiguous_target"
            candidate = dict(matches[0].internal["candidate"])

        kind = candidate["kind"]
        target = candidate["target"]
        if kind == "gate" and not candidate.get("canAttempt", True):
            return "karma_requirement_unmet"
        if not candidate.get("canAttempt", candidate.get("reachable", True)):
            return "target_no_longer_usable"

        budget = planner.return_budget(raw, kind, target, planned_legs=candidate.get("legs"))
        if kind == "known_route" and budget.outbound is None:
            return "target_no_longer_usable"

        opp_weight = float(req.params.get("opportunity_weight", 0.5))
        stability = float(req.params.get("stability", 0.5))
        if not 0.0 <= opp_weight <= 1.0 or not 0.0 <= stability <= 1.0:
            return "intent_knob_out_of_range"

        seconds = float(req.params.get("seconds") or (45.0 if kind == "gate" else 30.0))
        if kind == "exit" and shelter_door_opening(raw):
            seconds = max(seconds, 30.0)
        if kind == "known_route" and len(candidate.get("legs") or ()) > 4:
            seconds = min(120.0, max(seconds, budget.work / 40.0 + 6.0))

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
            "kind": kind,
            "target": target,
            "intentKind": req.action or "travel",
            "opportunityWeight": opp_weight,
            "stability": stability,
            "survivalAuthorized": bool(ctx.autonomous_survival and frame.scope.is_solo_story),
            "ignoreRainCritical": True,
            "cycle": frame.cycle,
        }
        if frame.danger_generation is not None:
            goal_payload["dangerGeneration"] = frame.danger_generation
        if frame.action_revision is not None:
            goal_payload["actionRevision"] = frame.action_revision
        if not frame.scope.is_solo_story and frame.scope.mode == "story":
            goal_payload["companionExit"] = True
        if kind == "room_frontier":
            goal_payload.update(
                point=list(candidate["point"]),
                support=candidate.get("support"),
                frontierVisible=frontier_visible_exits(raw),
            )
        elif kind == "known_route":
            goal_payload["legs"] = candidate["legs"]
        elif kind == "gate":
            for k in ("fromRegion", "direction", "requirement", "karmaIndex"):
                if k in candidate:
                    goal_payload[k] = candidate[k]

        return ValidatedPlan(
            plan_id=plan_id,
            skill_name=self.name,
            action=req.action or "travel",
            target=target,
            control_mode=self.control_mode,
            scope=frame.scope,
            accepted_tick=frame.tick,
            room=frame.room,
            epoch=frame.epoch,
            danger_generation=frame.danger_generation,
            action_revision=frame.action_revision,
            payload={"goal": goal_payload, "seconds": seconds},
            policy={"opportunity_weight": opp_weight, "stability": stability},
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

        use_opp = (
            goal.get("survivalAuthorized")
            and ctx.autonomous_survival
            and goal.get("kind") in ("exit", "known_route")
        )
        if use_opp:
            result = await execute_opportunity_route(
                ctx.conn,
                goal,
                planner,
                deadline,
                priority=ctx.forage_controller,
                trace=lambda *a, **kw: None,
                recover=recover,
            )
        elif goal.get("kind") == "room_frontier":
            initial_exits = {(m["kind"], m.get("tileX"), m.get("tileY")) for m in frontier_visible_exits(ctx.frame.raw)}
            screens_advanced = 0
            prev_norm = ctx.frame
            current_goal = goal
            while True:
                screens_advanced += 1
                result = await execute_model_goal(
                    ctx.conn,
                    current_goal,
                    planner.memory,
                    deadline,
                    agent=planner,
                    trace=lambda *a, **kw: None,
                    recover=recover,
                )
                if (
                    result.get("status") != "succeeded"
                    or screens_advanced >= _MAX_FRONTIER_SCREENS
                    or monotonic() >= deadline
                ):
                    break
                fresh_raw = await ctx.conn.observe()
                if (
                    fresh_raw.get("room") != plan.room
                    or fresh_raw.get("epoch") != plan.epoch
                    or fresh_raw.get("defenseActive")
                    or emergency_danger(fresh_raw)
                    or ((fresh_raw.get("danger") or {}).get("visible") is True)
                ):
                    break
                curr_exits = {(m["kind"], m.get("tileX"), m.get("tileY")) for m in frontier_visible_exits(fresh_raw)}
                if curr_exits - initial_exits:
                    break
                curr_norm, curr_facts = ctx.observer.ingest(
                    fresh_raw,
                    game_pid=getattr(ctx.conn, "game_pid", None),
                    menu_solo_authorized=bool(fresh_raw.get("menuSoloAuthorized")),
                    active_plan_id=plan.plan_id,
                )
                if ctx.check_see_watch is not None and ctx.check_see_watch(prev_norm, curr_norm, curr_facts):
                    break
                next_candidates = room_frontier_candidates(
                    fresh_raw,
                    ctx.visited_frontiers,
                    direction=goal["target"],
                )
                if not next_candidates:
                    break
                nxt = next_candidates[0]
                current_goal = {
                    **current_goal,
                    "acceptedTick": fresh_raw["tick"],
                    "point": list(nxt["point"]),
                    "support": nxt.get("support"),
                    "frontierVisible": frontier_visible_exits(fresh_raw),
                }
                if "dangerGeneration" in fresh_raw:
                    current_goal["dangerGeneration"] = fresh_raw["dangerGeneration"]
                if "actionRevision" in fresh_raw:
                    current_goal["actionRevision"] = fresh_raw["actionRevision"]
                prev_norm = curr_norm
                planner.clear_action_state()
            evidence = dict(result.get("evidence") or {})
            evidence["screensAdvanced"] = screens_advanced
            result = {**result, "evidence": evidence}
        else:
            result = await execute_model_goal(
                ctx.conn,
                goal,
                planner.memory,
                deadline,
                agent=planner,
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
        blocker = _make_blocker(plan, result, progress) if status == "blocked" else None
        if blocker is not None:
            blocker["room"] = actual_room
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
        room = frame.room
        habitat = raw.get("habitat") or {}
        if not room or frame.view_room != room or route_danger(raw):
            return "route_unavailable_after_emergency"
        planner = ctx.observer.ensure_planner(frame)
        if planner is None:
            return "route_unavailable_after_emergency"
        goal = plan.payload["goal"]
        kind, target = goal["kind"], goal["target"]
        if kind == "room_frontier":
            if route_danger(raw, caution="any", room_wide=True):
                return "route_unavailable_after_emergency"
            return None if room_frontier_candidates(raw, ctx.visited_frontiers, direction=target) else "route_unavailable_after_emergency"
        legs = goal.get("legs") if kind == "known_route" else None
        if kind == "known_route" and (not legs or legs[0]["from"] != room):
            return "route_authorization_changed"
        mouth = legs[0]["exit"] if legs else target
        portal_kind = "tunnel" if kind == "tunnel" else "exit"
        marks = habitat.get("visible", ())
        mark = next((m for m in marks if m.get("kind") == portal_kind and portal_key(m) == mouth), None)
        if (
            kind == "known_route"
            and mark is None
            and (room, mouth) not in planner.local_exit_blocks(raw)
            and mouth in witnessed_frontier_exits(raw, planner.memory, ctx.visited_frontiers)
        ):
            return None
        if mark is None or (room, mouth) in planner.local_exit_blocks(raw):
            return "target_no_longer_visible" if mark is None else "route_authorization_changed"
        if not usable_exit_route(raw, mark) and not (
            legs and planner.memory.transfer_evidence(route_node(raw), mouth) in ("confirmed", "same_ingress")
        ):
            return "route_unavailable_after_emergency"
        return None
