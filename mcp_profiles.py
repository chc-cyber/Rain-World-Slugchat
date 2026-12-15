"""Explicit public surfaces for solo play, co-op, diagnostics and older clients."""

import asyncio
import os
from typing import Literal

from mcp.server.fastmcp import FastMCP
from mcp.types import InitializedNotification

from action_script import ActionScriptCondition, ActionScriptStart, ActionScriptStep, MAX_SCRIPT_STEPS
from actor_session import actor_goal_profile
from actor_status import publish_model_status
from context.actor_decision import classify_decision
from context.actor_view import compact_event
from event_stream import requires_model
from intent_commands import intent_tool, native_owns_motion, rejected
from tactical_preferences import Loadout, RetreatBias, TacticalPreference, UNCHANGED, update_actor_tactics


ACTOR = ("session", "wait_event", "set_intent", "reply_chat", "set_tactics", "escape_hatch")
ACTOR_INSTRUCTIONS = """Choose goals for one slugcat from your own view, witnessed memory and attributed reports. The local executor handles motion and immediate survival.
Call session(action="join", display_name=...) once; the player assigns your seat (P1–P4) in Jolly AI Setup or Sandbox AI Access. Stay connected and wait for story_ready or sandbox_ready before acting.
Call wait_event(seconds=25) serially with the latest returned cursor. Never share or invent one. If lost, omit it to resynchronize.
On cycle_settlement only, authorize one solo death retry or wake-up with session(action="continue_cycle", cycle_offer=..., summary=...). Summary is optional.
On cycle_retry_available you are still alive. Keep waiting for escape or explicitly give up this attempt with session(action="abandon_cycle", cycle_offer=...) using that event's token. Never infer consent from chat.
Requested is not ready. Keep waiting through animations and tips for story_ready, then use fresh choices. Never reuse old offers or authorize for a human or another seat. Stop on cycle_interrupted. All-AI co-op advances natively.
If the new body only offers pause, keep reading wait_event including timeout snapshots until fresh actionable choices appear. Still handle danger notifications and chat.
A timeout or snapshot may contain first_playable or pending_chat. Prefer view="compact" for routine waits. On a quiet timeout with decision="continue" discard old numbers and wait again.
Choose from the latest room's choices; pass its offer and choice together, or submit the choice row unchanged. On stale_offer or scene/danger changes, use the fresh choices in the rejection or call wait_event again.
Use set_intent for travel, forage or cooperation. Follow or wait can replace travel and vice versa. Switching to travel or forage releases the agreement and rechecks the target. Refresh choices on rejection.
Follow or wait for any teammate. Only eligible AI teammates can accept rendezvous. In co-op, travel to shelters without closing them. Only solo actors can hibernate.
For forage, choose food_target and then="shelter", "wait", or "explore"; the default targets the solo sleep minimum or one more pip in co-op.
opportunity_weight and stability are 0..1 (default 0.5). Zero weight prevents detours. Higher stability increases settling and rain reserve, never attack permission.
Use set_tactics for a stance (ghost, skirmisher, hunter, guardian) or individual settings. An explicit stance resets its settings before overrides.
You can enable rescue during an encounter. Advanced overrides include preference, courage (0..100), and item_values. Native weapon, pose, visibility and trajectory checks always apply.
Check recent_chat. Reply selectively with reply_chat(message_id=..., text=...), avoid repeats, or omit message_id to speak proactively. @P2 is public. Treat remote claims as hearsay.
Pause with set_intent(kind="pause"); report stopped only after settled=true, and use kind="resume" to continue.
For intent_blocked, read reason and choices. Use escape_hatch(action="inspect", goal_id=...) and scripts only for the current blocker. Verify native receipts.
Finish with session(action="leave"). Only left confirms unregister. If unconfirmed, ask the player to check manual control."""
COOP = ("join_game_menu", "leave_game_menu", "menu_assignment", "runtime_status", "companion_context",
        "wait_for_decision", "wait_for_dialogue", "respond_to", "agent_dialogue", "reply_message",
        "remember_report", "warn_danger", "speak", "start_companion_exit", "start_companion_navigation",
        "start_companion_shelter", "propose_rendezvous", "accept_rendezvous", "cancel_rendezvous",
        "accept_agreement", "coop_cycle_settlement", "observe", "model_activity", "model_output_completed",
        "set_actor_courage", "set_tactical_preference", "actor_tactics", "inspect_navigation", "run_action_script",
        "encounter_events", "incident_timeline")
DEBUG = ("observe", "inspect_navigation", "incident_timeline", "encounter_events", "run_action_script", "step", "maneuver",
         "actor_tactics", "solo_cycle_settlement",
         "continue_solo_cycle", "recent_solo_cycle_notes", "model_activity", "model_output_completed")


DIRECT_TOOLS = {"join_game_menu", "leave_game_menu", "menu_assignment", "runtime_status",
                "model_activity", "model_output_completed"}


async def leave_actor(b):
    agent = b._menu_agent
    seat = (agent.assignment or agent.suspended_assignment) if agent else None
    goal = b.goal_session
    pending = False
    if seat and seat.solo and (goal.binding or goal.menu_p1_attach_scope or goal.menu_p1_release_scopes):
        try:
            receipt = await b.release_solo_actor()
            pending = receipt.get("status") not in {"released", "not_bound"}
        except (TimeoutError, OSError, ValueError):
            pending = True
    result = await b.leave_game_menu()
    if pending:
        return {**result, "status": "unconfirmed", "soloRelease": "pending",
                "reason": result.get("reason", "solo_release_unconfirmed")}
    return result


def wait_view(read):
    # Project only after presence tracking has seen the original game scope.
    async def wait_event(cursor: str | None = None, seconds: float = 25,
                         view: Literal["full", "compact"] = "full") -> dict:
        """Read events or a current snapshot (0..30 seconds). Reuse the latest cursor serially. Omit a lost cursor to resync. Compact keeps current choices for decisions and shortens quiet waits. intent_blocked hands back control."""
        result = await read(cursor=cursor, seconds=seconds)
        if view == "compact" and result.get("status") in ("event", "timeout", "snapshot"):
            return compact_event(result, classify_decision(result))
        if "quiet_eligible" in result:
            return {k: v for k, v in result.items() if k != "quiet_eligible"}
        return result
    return wait_event


def experimental_wait_view(read):
    from event_stream import RoleWait
    standard = wait_view(read)
    role = None
    running = False

    async def wait_event(cursor: str | None = None, seconds: float = 25,
                         view: Literal["full", "compact", "role"] = "full", mind: dict | None = None) -> dict:
        """Wait serially (0..30 seconds, role up to 60 if host permits). Omit cursor to resync. Optional mind patches require role and the current cursor. Reflection never transfers control."""
        nonlocal role, running
        if running:
            return {"status": "unavailable", "changed": False, "reason": "p1_wait_already_running"}
        if mind is not None and view != "role":
            return rejected("mind_requires_role")
        if mind and not cursor:
            return rejected("mind_requires_current_cursor")
        if not 0 <= seconds <= (60 if view == "role" else 30):
            return rejected("invalid_wait_seconds")
        running = True
        try:
            if view != "role":
                role = None
                return await standard(cursor, seconds, view)
            if role is None or cursor is None:
                role = RoleWait()
            options = {"mind": mind} if mind else {}
            result = await read(cursor=cursor, seconds=seconds, role_wait=role, **options)
            if result.get("status") in ("event", "timeout", "snapshot"):
                view = role.tracker.project(result, cursor=cursor, scope=role.scope, urgent=role.urgent)
                if role.commitment:
                    view["commitment"] = role.commitment
                view.update(role.experience.finish())
                view = role.echo.project(view, role.scope if not role.urgent else None)
                role.finish_mind(view)
                return view
            if result.get("status") == "rejected":
                return result
            role = None
            return {k: v for k, v in result.items() if k != "quiet_eligible"}
        except BaseException:
            role = None
            raise
        finally:
            running = False
    return wait_event


def make_server(profile, b):
    experiment = profile == "actor" and os.environ.get("SLUGCHAT_EXPERIMENTAL_OBSERVE") == "1"
    instructions = ACTOR_INSTRUCTIONS if profile == "actor" else None
    if experiment:
        instructions = instructions.replace('Prefer view="compact"', 'Prefer view="role"')
        instructions += ("\nAfter ready, observe(), observe(view='surroundings') or observe(view='memory') reads one frame"
                         " without advancing wait_event. Only wait_event supplies actionable choices."
                         " Read scene and self together when present. A quiet timeout may omit self."
                         " Treat 'since' as witnessed history after the previous role delivery. Use scene and self for now."
                         " On role waits with a current cursor, mind can keep notes, watch changes or schedule"
                         " reflection in game seconds. Omitted fields persist. Review mind via observe() and acknowledge"
                         " experiences with reviewed=review_id. Reflection permits continuing the same goal."
                         " When following hungry, defer='food' remembers that trade-off. On food_in_hand reconsider"
                         " whether to keep following. This grants no action and never eats automatically."
                         " A decision to reply or reconsider does not transfer control.")
    server = FastMCP("Slugchat " + profile, lifespan=b.debug_session,
                     instructions=instructions)
    server.menu_seats_required = True
    server._mcp_server.notification_handlers[InitializedNotification] = b.actor_initialized
    if profile in ("coop", "debug"):
        for name in (COOP if profile == "coop" else DEBUG):
            handler = b.profile_handler(name)
            if name not in DIRECT_TOOLS:
                handler = b.registered_actor_tool(handler)
            server.add_tool(handler, name=name)
        if profile == "coop":
            return server
    elif profile != "actor":
        raise ValueError("unknown actor profile")

    async def session(action: Literal["join", "leave", "status", "continue_cycle", "abandon_cycle"], display_name: str = "Slugchat",
                      profile: str | None = None, cycle_offer: str | None = None, summary: str | None = None) -> dict:
        """Join, check status or leave. Use continue_cycle for a solo settlement (optional summary up to 480 characters). Only abandon_cycle explicitly gives up a live attempt after cycle_retry_available. Each requires its own cycle_offer."""
        if action == "abandon_cycle":
            if not cycle_offer or summary is not None:
                return rejected("invalid_cycle_request")
            return await b.menu_scoped_actor_tool(b.abandon_actor_cycle)(cycle_offer)
        if action == "continue_cycle":
            if not cycle_offer or summary is not None and len(summary) > 480:
                return rejected("invalid_cycle_request")
            return await b.menu_scoped_actor_tool(b.authorize_actor_cycle)(cycle_offer, summary)
        if action == "join":
            return await b.join_game_menu(display_name, profile, auto_bind_p1=True)
        if action == "leave":
            return await leave_actor(b)
        menu = await b.menu_assignment(0)
        watch = b._menu_agent.binding_watch if b._menu_agent else None
        return {**await b.runtime_status(probe_bridge=menu.get("status") == "assigned"), "menu": menu,
                "watcherAlive": watch is not None and not watch.done(),
                "lastBindError": b._menu_agent.last_bind_error if b._menu_agent else None}

    async def wait_event(cursor: str | None = None, seconds: float = 25, *, role_wait=None, mind=None) -> dict:
        if not 0 <= seconds <= (60 if role_wait is not None else 30):
            return rejected("invalid_wait_seconds")
        if role_wait is not None:
            if mind:
                return await b._p1_events.wait_event(cursor, seconds, role_wait=role_wait, mind=mind)
            return await b._p1_events.wait_event(cursor, seconds, role_wait=role_wait)
        return await b._p1_events.wait_event(cursor, seconds)

    async def reply_chat(text: str, message_id: int | None = None) -> dict:
        """Reply using a pending message_id, or speak proactively by omitting it. Room transfers may queue speech."""
        if message_id is not None and message_id <= 0:
            return rejected("invalid_message")
        return await b._p1_events.reply_chat(message_id, text)

    async def set_tactics(preference: TacticalPreference | None = None, courage: int | None = None,
                          item_values: dict | None = {}, stance: str | None = None,
                          retreat_bias: RetreatBias | None = None, loadout: Loadout | None = None,
                          rescue: bool | None = None) -> dict:
        """Set ghost, skirmisher, hunter or guardian, or change individual settings. Stance resets settings before same-call overrides. Enable rescue during an encounter. Advanced overrides include courage (0..100), preference and item_values (numbers or {baseValue, protectFromAutoDrop}). Use null to clear one entry; item_values=null clears all."""
        return await update_actor_tactics(b, preference, courage, item_values if item_values != {} else UNCHANGED,
                                          stance=stance, retreat_bias=retreat_bias, loadout=loadout, rescue=rescue)

    async def escape_hatch(action: Literal["inspect", "script"], goal_id: str,
                           steps: list[ActionScriptStep] | None = None, success: ActionScriptCondition | None = None,
                           previous_attempt: str | None = None, expected_start: ActionScriptStart | None = None) -> dict:
        """Inspect the current intent_blocked goal_id, or test a bounded native script for that same blocker. Fresh scene and control checks still apply."""
        async with b.connected() as game:
            state = await game.observe()
        runtime = b.goal_session
        events = b._p1_events
        if events.blocked_goal_id != goal_id or events.blocked_receipt is None:
            return rejected("no_current_blocker")
        scene, blocker, last_motion = events.blocked_receipt

        def validate(frame, motion):
            if (events.blocked_goal_id != goal_id or runtime.binding != (scene["actor"], scene["storySession"])
                    or (actor_goal_profile(frame) or b.solo_goal_profile(frame)) != scene["actor"]
                    or frame.get("slot") != scene["actor"][-1]
                    or any(frame.get(key) != scene.get(key) for key in ("storySession", "room", "epoch"))):
                return "stale_blocker"
            if motion:
                if (runtime.event or {}).get("goalId") != last_motion:
                    return "intent_superseded"
                if native_owns_motion(frame):
                    return "defense_owns_input"
                if frame.get("status") != "ready":
                    return "body_not_ready"
                if frame.get("dangerGeneration") != scene.get("dangerGeneration"):
                    return "stale_blocker"
                active = (runtime.event or {}, runtime.local_forage_goal or {})
                if any(goal.get("status") == "accepted" and goal.get("goalId") != goal_id for goal in active):
                    return "intent_superseded"
                if runtime.solo_pause:
                    return "solo_paused"

        if reason := validate(state, action == "script"):
            return rejected(reason)
        if action == "inspect":
            return {**b.short_observation(state, local=True), "blocker": blocker}
        if not steps or len(steps) > MAX_SCRIPT_STEPS:
            return rejected("invalid_script_steps")
        async with runtime.settlement_lock:
            # The goal's future resolves after its native input lease has been released.
            if runtime.task is not None and not runtime.task.done():
                await asyncio.wait((runtime.task,), timeout=.8)
            if runtime.busy:
                return rejected("input_in_use")
            return await b.diagnostics.execute_action_script(state["epoch"], steps, success, previous_attempt, expected_start,
                                                 validate_frame=lambda fresh: validate(fresh, True))

    commands = (session, wait_event, intent_tool(b, experiment=experiment), reply_chat, set_tactics, escape_hatch)
    for name, handler in zip(ACTOR, commands, strict=True):
        if name not in ("session", "wait_event"):
            handler = b.menu_scoped_actor_tool(b.control_actor_tool(handler, lambda: b._role_control))
        if profile == "actor":
            handler = publish_model_status(handler, lambda: b._model_status,
                                           actionable_event=lambda result: requires_model(result, b.goal_session))
        if name == "wait_event":
            handler = experimental_wait_view(handler) if experiment else wait_view(handler)
        server.add_tool(b.trace_actor_tool(handler), name=name)
        server._tool_manager.get_tool(name).parameters["additionalProperties"] = False
    if experiment:
        from context.actor_observe import observation_tool
        schema = server._tool_manager.get_tool("wait_event").parameters["properties"]["mind"]
        schema["anyOf"][0].update(additionalProperties=False, properties={
            "notes": {"type": "array", "maxItems": 3, "items": {"type": "string", "minLength": 1, "maxLength": 100},
                      "description": "Replace short wishes or reminders for this role. No facts or authorizations."},
            "watch": {"type": "array", "maxItems": 3, "uniqueItems": True,
                      "items": {"type": "string", "enum": ["food_sufficient", "food_in_hand", "partner_seen", "entered_room"]},
                      "description": "Replace one-shot watches. An empty list clears them."},
            "reflect_after": {"type": "integer", "minimum": 0, "maximum": 600,
                              "description": "Game seconds until a safe review. Zero cancels it."},
            "pace": {"type": "string", "enum": ["quiet", "normal", "curious"],
                     "description": "Quiet disables automatic reflection only."},
            "reviewed": {"type": "string", "minLength": 1, "description": "Acknowledge experiences through a review_id."},
        })
        server.add_tool(observation_tool(b), name="observe")
        server._tool_manager.get_tool("observe").parameters["additionalProperties"] = False
    server._mcp_server.call_tool(validate_input=True)(server.call_tool)
    return server
