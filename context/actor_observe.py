"""Opt-in actor observation. No event collection, planning, acknowledgements or grants."""

import asyncio
from typing import Literal

from context.actor_payload import fields
from event_stream import actor_scope, binding_scope, matches_assignment
from input_receipt import scoped_input


def _body(state, session, binding):
    body = fields(state, ("food", "air", "submersion", "bodyMode", "grounded", "carried",
                          "heldEdibleIds", "heldItems", "defenseActive", "courage", "tacticalPreference"))
    body.update(fields(state.get("habitat") or {}, ("cycle", "rainTicks", "foodNeeded", "foodMax", "shelter")))
    receipt = scoped_input(state)
    controller = "unknown"
    if (receipt and state.get("appliedInputFinal") is True and type(state.get("dangerGeneration")) is int
            and receipt.get("dangerGeneration") == state["dangerGeneration"]):
        controller = receipt.get("source") or "unknown"
    activity = {"controller": controller, **fields(state, ("intent", "followTargetSlot", "behavior"))}
    goal = session.local_forage_goal or session.event
    if (goal and goal.get("status") == "accepted"
            and (tuple(goal.get("actor") or ()), goal.get("storySession")) == binding
            and goal.get("acceptedTick", 0) <= state["tick"]):
        activity["plan"] = fields(goal, ("goalId", "intentKind", "kind", "target"))
    return {"self": body, "activity": activity}


def _surroundings(state):
    if state["room"] != state.get("viewRoom"):
        return {"status": "unavailable", "reason": "outside_camera"}
    marks = (state.get("habitat") or {}).get("visible")
    result = {"camera": "current_room"}
    if isinstance(marks, list):
        result["visible"] = [fields(mark, ("kind", "tileX", "tileY", "itemType", "foodCreatureType",
                                           "reachable")) for mark in marks if isinstance(mark, dict)]
    if state.get("partnerOnScreen") is True:
        result["partner"] = fields(state, ("partnerOnScreen", "partnerDx", "partnerDy"))
    danger = state.get("danger") or {}
    if danger.get("visible") is True:
        result["danger"] = fields(danger, ("creature", "level", "x", "y", "blocksRoute"))
    return {"surroundings": result}


def _memory(state, session, binding):
    # Use only already loaded evidence. Initialising a planner or data directory can write to disk.
    if binding[0][0] == "sandbox":
        return {"status": "unavailable", "reason": "story_memory_unavailable"}
    room = state["room"]
    routes = {}
    for mark in state.get("roomMemory") or ():
        if (isinstance(mark, dict) and mark.get("room") == room and mark.get("kind") == "exit"
                and mark.get("to") and type(mark.get("x")) is int and type(mark.get("y")) is int
                and mark.get("source") in ("traversed", "carried")):
            routes[f"{mark['x']},{mark['y']}"] = fields(mark, ("to", "source"))
    for name in ("planner", "companion_planner"):
        scope = getattr(session, name + "_scope", None)
        if not scope or (tuple(scope[0]), scope[1]) != binding:
            continue
        memory = getattr(getattr(session, name, None), "memory", None)
        if not memory or tuple(memory.data.get("identity") or ()) != binding[0]:
            continue
        for mouth, edge in memory.rooms.get(room, {}).get("exits", {}).items():
            if edge.get("to") and edge.get("source") in ("traversed", "carried"):
                routes.setdefault(mouth, fields(edge, ("to", "source")))
    return {"memory": {"scope": "current_room", "exits": routes, "historical": True}}


def observation_tool(backend):
    async def observe(view: Literal["self", "surroundings", "memory"] = "self") -> dict:
        """Read only after ready. Self reports the body, surroundings the camera, memory prior local exits.
        No wait, cursor, action choices or chat acknowledgement. Empty history is not evidence of no exit.
        """
        menu, session, events = backend._menu_agent, backend.goal_session, backend._p1_events
        binding = binding_scope(session) if session else None
        if not menu or not menu.identity or not menu.assignment or not binding or not events:
            return {"status": "unavailable", "reason": "actor_not_bound"}
        generation, seat, identity = events.generation, menu.assignment, menu.identity
        role_scope = events.role_scope()
        process, executor = events.game_pid, session.decision_session

        def valid():
            return (backend._menu_agent is menu and backend.goal_session is session
                    and backend._p1_events is events and generation is events.generation and role_scope == events.role_scope()
                    and identity == menu.identity == events.registration and seat == menu.assignment
                    and events.ready_tick is not None and events.scope_matches(*binding)
                    and events.game_pid == process and events.executor == session.decision_session == executor
                    and binding_scope(session) == binding
                    and not (seat.solo and menu.first_p1_pending))

        if not valid():
            return {"status": "unavailable", "reason": "actor_not_ready"}
        try:
            async with asyncio.timeout(1), backend.connected() as game:
                reply = await game.request("observe", _peek=True)
                state = reply.get("state") or {}
        except (OSError, ValueError):
            return {"status": "unavailable", "reason": "observation_unavailable"}
        if (not valid() or not matches_assignment(state, seat) or actor_scope(state) != binding
                or events.game_pid is not None and game.game_pid != events.game_pid):
            return {"status": "unavailable", "reason": "actor_scope_changed"}
        if (state.get("status") != "ready" or not state.get("room")
                or type(state.get("epoch")) is not int or type(state.get("tick")) is not int
                or state["tick"] < events.ready_tick):
            return {"status": "unavailable", "reason": "current_frame_unavailable"}
        scene = fields(state, ("room", "slot", "epoch", "storySession", "tick", "dangerGeneration"))
        if view == "surroundings":
            body = _surroundings(state)
        elif view == "memory":
            body = _memory(state, session, binding)
        else:
            body = _body(state, session, binding)
            commitment = getattr(session, "follow_commitment", None)
            if commitment and (summary := commitment.view(state, events.role_scope())):
                body["commitment"] = summary
            if events.mind is not None and (summary := events.mind.summary()):
                body["mind"] = summary
        return {"status": "observed", "view": view, "scene": scene, **body}

    return observe
