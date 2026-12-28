"""Physical handoff invariants: manual release, stationary witness, and defense recovery."""

from __future__ import annotations

import asyncio
from collections.abc import Callable
from contextlib import suppress
from math import hypot
from time import monotonic
from typing import Any

from companion_context import actor_goal_scene
from goal_execution import companion_exit_profile
from input_receipt import scoped_input
from journey_memory import portal_key
from motion_lease import release_motion
from slugchat.types import ActorScope, FrameSnapshot, ValidatedPlan
from threat_state import emergency_danger, intent_selection_state, post_counter_blocked


def native_owns_motion(raw: dict[str, Any]) -> bool:
    return bool(
        raw.get("carried")
        or raw.get("defenseActive")
        or emergency_danger(raw)
        or (raw.get("escape") or {}).get("routeState") == "committed"
    )


def intent_motion_ready(raw: dict[str, Any]) -> bool:
    return raw.get("status") == "ready" and not native_owns_motion(raw)


def intent_selection_ready(raw: dict[str, Any]) -> bool:
    return intent_motion_ready(intent_selection_state(raw))


async def manual_frame(
    conn: Any,
    expected_scope: ActorScope,
    initial_raw: dict[str, Any],
    *,
    agreement: dict[str, Any] | None = None,
    timeout: float = 1.0,
) -> tuple[dict[str, Any], str | None]:
    """Witness release of prior inputs on L0 before transferring control."""
    revision = agreement["revision"] if agreement else initial_raw.get("actionRevision")
    after = agreement["tick"] if agreement else initial_raw.get("tick")
    if any(type(v) is not int for v in (revision, after, initial_raw.get("dangerGeneration"))):
        return initial_raw, "manual_release_unconfirmed"
    frame = initial_raw
    deadline = monotonic() + timeout
    while monotonic() < deadline:
        frame = await conn.observe()
        if (
            not expected_scope.matches_raw(frame)
            or any(
                frame.get(k) != initial_raw.get(k)
                for k in ("slot", "room", "epoch", "viewRoom", "dangerGeneration", "sessionMode", "sandboxSessionId")
            )
            or frame.get("intent") != "manual"
            or frame.get("actionRevision") != revision
            or not intent_motion_ready(frame)
            or frame.get("breathControl")
            or frame.get("breathSurfacing")
            or type(frame.get("tick")) is not int
            or frame["tick"] < initial_raw["tick"]
            or (agreement and (frame.get("lastAgreement") or {}).get("revision") != revision)
        ):
            return frame, "scene_changed_during_replacement"

        keys = scoped_input(frame) or {}
        quiet = (
            frame.get("sessionMode") == "story"
            and keys.get("source") == "input_lock"
            and keys.get("reason") == "menu_authorization"
        )
        if (
            frame["tick"] > after
            and frame.get("appliedInputFinal") is True
            and (quiet or keys.get("source") == "idle")
            and keys.get("dangerGeneration") == frame.get("dangerGeneration")
            and keys.get("action") in (None, 0)
            and not any(keys.get(k) for k in ("x", "y", "jump", "pickup", "toss"))
            and (frame.get("primitiveNavigation") or {}).get("status") != "running"
        ):
            return frame, None
        await asyncio.sleep(0.025)
    return frame, "manual_release_unconfirmed"


async def sandbox_pause_baseline(
    conn: Any,
    expected_scope: ActorScope,
    initial_raw: dict[str, Any],
) -> dict[str, Any]:
    """Wait past any pre-disconnect sandbox frame before witnessing stillness."""
    until = monotonic() + 0.5
    while monotonic() < until:
        fresh = await conn.observe()
        if (
            not expected_scope.matches_raw(fresh)
            or fresh.get("epoch") != initial_raw.get("epoch")
            or fresh.get("room") != initial_raw.get("room")
        ):
            raise ValueError("pause_scope_changed")
        if fresh["tick"] > initial_raw["tick"]:
            if fresh.get("intent") != "manual" or native_owns_motion(fresh):
                raise ValueError("pause_control_changed")
            return fresh
        await asyncio.sleep(0.025)
    raise ValueError("pause_fresh_frame_missing")


async def witness_stop(
    conn: Any,
    expected_scope: ActorScope,
    initial_raw: dict[str, Any],
    pause: dict[str, Any],
    still_paused: Callable[[str], bool],
    *,
    timeout: float = 3.0,
) -> dict[str, Any]:
    """Require fresh neutral input and two stationary body chunks across distinct ticks."""
    deadline = monotonic() + timeout
    previous: tuple[int, int, tuple[Any, ...], str | None] | None = None
    reason = "body_still_in_motion"
    while monotonic() < deadline:
        state = await conn.observe()
        if not still_paused(pause["pauseId"]):
            return {"status": "rejected", "reason": "pause_changed"}
        if not expected_scope.matches_raw(state):
            return {"status": "rejected", "reason": "story_changed"}
        keys = state.get("appliedInput") or {}
        pose = tuple(state.get(k) for k in ("x", "y", "footX", "footY"))
        corridor = state.get("bodyMode") == "CorridorClimb" and state.get("corridorStableSupport") is True
        gravity = (state.get("physics") or {}).get("effectiveGravity")
        vertical_limit = (
            max(0.3, gravity + 0.3)
            if corridor and isinstance(gravity, (int, float)) and gravity > 0
            else 0.3
        )
        danger = state.get("danger") or {}
        safe = (
            not native_owns_motion(state)
            and danger.get("level") not in ("emergency", "caution")
            and not danger.get("blocksRoute")
            and not danger.get("beamExitBlocked")
            and (state.get("primitiveNavigation") or {}).get("status") != "running"
        )
        source_ok = keys.get("source") == "idle" or (
            keys.get("source") == "human" and expected_scope.actor is not None
        )
        scoped = all(keys.get(k) == state.get(k) for k in ("slot", "room", "epoch", "storySession"))
        neutral = (
            state.get("status") == "ready"
            and state.get("appliedInputFinal")
            and safe
            and (state.get("bodyMode") != "CorridorClimb" or corridor)
            and keys.get("tick") == state["tick"]
            and source_ok
            and scoped
            and keys.get("action") in (None, 0)
            and state.get("actionRevision") == initial_raw.get("actionRevision")
            and not any(keys.get(k) for k in ("x", "y", "jump", "pickup", "toss"))
            and all(isinstance(v, (float, int)) for v in pose)
            and abs(state.get("vx", 0)) <= 0.3
            and abs(state.get("footVx", 0)) <= 0.3
            and abs(state.get("vy", 0)) <= vertical_limit
            and abs(state.get("footVy", 0)) <= vertical_limit
        )
        reason = "body_still_in_motion"
        if state.get("sessionMode") == "sandbox":
            if not scoped or not state.get("appliedInputFinal") or keys.get("tick") != state["tick"]:
                reason = "final_input_unconfirmed"
            elif keys.get("source") == "input_lock":
                reason = "input_authority_unconfirmed"
            elif state.get("actionRevision") != initial_raw.get("actionRevision"):
                reason = "pause_revision_changed"
            elif not safe or not source_ok or keys.get("action") not in (None, 0):
                reason = "pause_control_changed"
        if neutral:
            if (
                previous
                and previous[0] == state["epoch"]
                and previous[3] == state["room"]
                and state["tick"] > previous[1]
                and all(hypot(pose[i] - previous[2][i], pose[i + 1] - previous[2][i + 1]) <= 0.6 for i in (0, 2))
            ):
                return {
                    **pause,
                    "settled": True,
                    "settledReceipt": {
                        "epoch": state["epoch"],
                        "room": state["room"],
                        "fromTick": previous[1],
                        "tick": state["tick"],
                        "head": pose[:2],
                        "rear": pose[2:],
                        "inputReason": keys.get("reason"),
                        "actionRevision": state.get("actionRevision"),
                    },
                }
            previous = (state["epoch"], state["tick"], pose, state["room"])
        else:
            previous = None
        await asyncio.sleep(0.05)
    return {**pause, "status": "pause_pending", "settled": False, "reason": reason}


async def _offer_shelter_return_hint(conn: Any, raw: dict[str, Any], planner: Any) -> None:
    if raw.get("viewRoom") != raw.get("room"):
        return
    from companion_context import witnessed_route_leg
    from journey_memory import RouteNode

    budget = planner.return_budget(raw, witnessed=True)
    if not budget.urgent or not budget.route or not budget.shelter:
        return
    leg = witnessed_route_leg(planner.memory, RouteNode(raw["room"]), budget.route[0])
    if leg is None:
        return
    mouth = next(
        (
            mark
            for mark in (raw.get("habitat") or {}).get("visible", ())
            if mark.get("kind") == "exit" and portal_key(mark) == leg.exit
        ),
        None,
    )
    if mouth is None:
        return
    habitat = raw["habitat"]
    hint = {
        "room": raw["room"],
        "destination": leg.destination.room,
        "shelter": budget.shelter,
        "mouthX": mouth["tileX"],
        "mouthY": mouth["tileY"],
        "cycle": habitat["cycle"],
        "storySession": raw["storySession"],
        "requiredTicks": budget.required,
    }
    with suppress(ValueError):
        await conn.request(
            "shelter_return_hint",
            epoch=raw["epoch"],
            tick=raw["tick"],
            dangerGeneration=raw["dangerGeneration"],
            episode=(raw.get("danger") or {}).get("episode"),
            expectedCampaign=habitat["campaign"],
            expectedSaveSlot=habitat["saveSlot"],
            expectedSeed=habitat["seed"],
            shelterReturn=hint,
        )


async def recover_after_defense(
    conn: Any,
    plan: ValidatedPlan,
    skill: Any,
    ctx: Any,
    deadline: float,
    interruption: str,
    observed: dict[str, Any] | None,
    *,
    goal_dict: dict[str, Any],
    on_recovery: Callable[[dict[str, Any], str, dict[str, Any] | None], None] | None = None,
) -> tuple[dict[str, Any] | None, str | None]:
    """Wait out native defense takeover, verify retreat passage if any, and revalidate plan."""
    generation = goal_dict.get("dangerGeneration")
    revision = goal_dict.get("actionRevision")
    if type(generation) is not int or type(revision) is not int:
        return None, interruption
    await release_motion(conn)

    emergency_tick: int | None = None
    blocked_mouth = goal_dict.get("blockedMouth") if interruption == "route_hazard_blocked" else None
    sample = (
        observed
        if observed and (blocked_mouth or observed.get("defenseActive") and emergency_danger(observed))
        else None
    )
    retreat_passage: dict[str, Any] | None = None
    shelter_hint_sent: tuple[Any, int] | None = None
    planner = ctx.observer.ensure_planner(ctx.frame) if ctx.observer else None

    while monotonic() < deadline:
        from_dispatch = sample is not None
        raw = sample if from_dispatch else await conn.observe()
        sample = None

        frame, _ = ctx.observer.ingest(
            raw,
            game_pid=conn.game_pid,
            menu_solo_authorized=bool(raw.get("menuSoloAuthorized")),
            active_plan_id=plan.plan_id,
        )
        raw = frame.raw
        habitat = raw.get("habitat") or {}
        paired = goal_dict.get("companionExit") is True
        if frame.scope is None or frame.scope.key != plan.scope.key:
            return None, "scope_or_control_changed"
        if post_counter_blocked(raw):
            return None, "counter_unarmed_threat"
        if raw.get("carried"):
            return None, "carried"
        if (
            raw.get("status") == "transition"
            and goal_dict.get("kind") == "shelter"
            and raw.get("actionRevision") == revision
        ):
            await asyncio.sleep(0.05)
            continue
        if (
            raw.get("status") != "ready"
            or habitat.get("cycle") != goal_dict.get("cycle")
            or (raw.get("rendezvous") or {}).get("status") == "active"
            or raw.get("intent") != "manual"
            or (not paired and not actor_goal_scene(raw))
        ):
            return None, "scope_or_control_changed"
        if raw.get("actionRevision") != revision:
            return None, "stale_action_revision"

        escape = raw.get("escape") or {}
        if (raw.get("room"), raw.get("epoch")) != (goal_dict.get("room"), goal_dict.get("epoch")):
            passage = raw.get("roomTransfer") or {}
            entry = raw.get("ownEntry") or {}
            route_key = f"exit:{entry.get('tileX')},{entry.get('tileY')}"
            passage_id = passage.get("passageId")
            witnessed_escape = (
                escape.get("routeState") == "crossed"
                and escape.get("routeReason") == "native_room_passage"
                and escape.get("routeKey") == route_key
            )
            verified_escape = retreat_passage is not None and retreat_passage.get("passageId") == passage_id
            if not (
                goal_dict.get("kind") == "shelter"
                and passage.get("mode") == "active"
                and passage.get("evidence") == "native_passage"
                and passage.get("from") == goal_dict.get("room")
                and passage.get("to") == raw.get("room")
                and entry.get("room") == goal_dict.get("room")
                and type(passage_id) is int
                and passage_id == entry.get("id")
                and entry.get("action") in (0, None)
                and goal_dict["acceptedTick"] < entry.get("tick", -1) < passage.get("tick", -1) <= raw["tick"]
                and (witnessed_escape or verified_escape)
            ):
                return None, "scene_changed"
            if retreat_passage is None:
                retreat_passage = {
                    **passage,
                    "routeKey": route_key,
                    "entryTick": entry["tick"],
                    "x": entry.get("inputX", 0),
                    "y": entry.get("inputY", 0),
                }

        if raw["tick"] < goal_dict["acceptedTick"]:
            return None, "scene_changed"
        current_gen = raw.get("dangerGeneration")
        if type(current_gen) is not int or current_gen < generation:
            return None, "stale_danger_generation"

        active_escape = emergency_danger(raw)
        initial_obstruction = bool(blocked_mouth and emergency_tick is None)
        if active_escape or initial_obstruction or escape.get("routeState") == "committed":
            if active_escape and (
                not raw.get("defenseActive")
                or (
                    not blocked_mouth
                    and emergency_tick is None
                    and current_gen <= generation
                    and escape.get("authorityReason") != "passive_guard"
                )
            ):
                return None, interruption
            if emergency_tick is None:
                if planner is not None:
                    planner.pause_for_threat(raw)
                    planner.clear_action_state()
                if on_recovery is not None:
                    on_recovery(raw, "paused", None)
            if active_escape:
                generation = current_gen
            emergency_tick = raw["tick"]
            if not from_dispatch:
                if (
                    active_escape
                    and not paired
                    and ctx.autonomous_survival
                    and raw.get("shelterReturnSupported") is True
                    and planner is not None
                ):
                    hint_scope = (frame.stamp, current_gen)
                    if shelter_hint_sent is None or shelter_hint_sent[0] != hint_scope or raw["tick"] - shelter_hint_sent[1] >= 12:
                        shelter_hint_sent = (hint_scope, raw["tick"])
                        await _offer_shelter_return_hint(conn, raw, planner)
                await asyncio.sleep(0.05)
            continue

        if emergency_tick is None or (not blocked_mouth and current_gen <= generation):
            return None, interruption
        if raw["tick"] <= emergency_tick or raw.get("defenseActive"):
            await asyncio.sleep(0.05)
            continue

        if planner is not None and retreat_passage is not None:
            planner.observe(raw)

        resumed_ctx = ctx.with_frame(frame)
        reason = skill.can_resume(resumed_ctx, plan, frame)
        if reason is not None:
            if (
                blocked_mouth
                and planner is not None
                and (raw["room"], blocked_mouth) in planner.route_obstructions.blocked_exits(raw)
                and reason in ("no_confirmed_shelter_route", "route_authorization_changed", "route_unavailable_after_emergency")
            ):
                await asyncio.sleep(0.05)
                continue
            return None, reason

        if monotonic() >= deadline:
            break
        if on_recovery is not None:
            on_recovery(raw, "continued", retreat_passage)
        return raw, None
    return None, "time_limit"
