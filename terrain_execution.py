"""Execute a terrain skill through the native actor's bounded input lease."""

import asyncio
from time import monotonic

from advanced_movement import confirmed_maneuver_landing
from gameplay_experience import skill_steps
from journey_memory import RETRYABLE_INPUT
from route_intent import route_intent_packet
from threat_state import route_danger, route_hazard


async def perform_terrain_move(game, state, move, deadline, *, summary=None, sample=None, action_revision=None,
                               companion_scope=False, debug_route=None, route_intent=None):
    commands = {k: move[k] for k in ("technique", "x", "boost", "bank", "height")}
    if "dangerGeneration" in state:
        commands["dangerGeneration"] = state["dangerGeneration"]
    if action_revision is not None:
        commands["actionRevision"] = action_revision
    if debug_route:
        commands["debugRoute"] = debug_route
    if route_intent:
        commands["routeIntent"] = route_intent
    else:
        commands.update(route_intent_packet(state, [("landing", (move["bank"] + 8 * move["x"], move["height"]))]))
    try:
        action = (await game.request("maneuver", epoch=state["epoch"], tick=state["tick"], text=summary, **commands))["id"]
    except ValueError as exc:
        if str(exc) in ("breath_recovery_active", "route_hazard_blocked"):
            result = {"id": None, "status": "interrupted", "reason": str(exc)}
            if hazard := getattr(exc, "hazard", None):
                result["routeHazard"] = hazard
            return result
        if str(exc) not in RETRYABLE_INPUT | {"maneuver_requires_clear_ground", "maneuver_requires_throwable_rock_or_spear",
                                             "maneuver_throw_lane_unconfirmed", "invalid_maneuver_landing"}:
            raise
        return {"id": None, "status": "blocked", "reason": str(exc)}
    scope = state["epoch"], state["room"], state["slot"], state.get("storySession")
    phases = []
    try:
        end = min(deadline, monotonic() + 4.1)
        while monotonic() < end:
            after = await game.observe()
            if sample:
                sample(after)
            if (after["epoch"], after["room"], after["slot"], after.get("storySession")) != scope or after["status"] != "ready":
                return {"id": action, "status": "interrupted", "reason": "scene_changed"}
            danger = route_danger(after)
            if danger == "emergency" or after.get("carried"):
                return {"id": action, "status": "interrupted", "reason": "danger_or_carry"}
            if (hazard := route_hazard(after)) and hazard.get("action") == action:
                return {"id": action, "status": "interrupted", "reason": "route_hazard_blocked", "routeHazard": hazard}
            if "dangerGeneration" in state and after.get("dangerGeneration") != state["dangerGeneration"]:
                return {"id": action, "status": "interrupted", "reason": "stale_danger_generation"}
            if action_revision is not None:
                if companion_scope and after.get("parallelDialogue") is not True:
                    return {"id": action, "status": "interrupted", "reason": "native_companion_exit_unsupported"}
                if after.get("actionRevision") != action_revision:
                    return {"id": action, "status": "interrupted", "reason": "stale_action_revision"}
                if danger:
                    return {"id": action, "status": "interrupted", "reason": "danger_or_carry"}
            current = after.get("maneuver")
            if current and current["id"] > action:
                return {"id": action, "status": "interrupted", "reason": "superseded"}
            if current and current["id"] == action:
                if current["phase"] and (not phases or phases[-1] != current["phase"]):
                    phases.append(current["phase"])
                if current["status"] == "running":
                    await asyncio.sleep(.025)
                    continue
                current = dict(current, phases=phases, observedTick=after["tick"])
                if move.get("terrainSkill"):
                    current["terrainSkill"] = move["terrainSkill"]
                if current["status"] == "succeeded" and not confirmed_maneuver_landing(current, after, move):
                    return dict(current, status="blocked", reason="landing_or_throw_unconfirmed")
                if current["status"] == "succeeded" and move.get("terrainSkill"):
                    variant = move["technique"] + ("_boost" if move["boost"] else "")
                    current["terrainSkillSteps"] = skill_steps(variant, phases)
                return current
            await asyncio.sleep(.025)
        return {"id": action, "status": "blocked", "reason": "maneuver_timeout"}
    finally:
        await game.request("release")
