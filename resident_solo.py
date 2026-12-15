"""Run a resident model on the same event stream and tools as a direct actor client."""

import asyncio
import json
from contextlib import suppress

from actor_client import ActorError, FATAL_API_ERRORS, decision_kind, safe_code
from context.actor_decision import classify_decision
from context.actor_view import compact_event
from model_api import ModelAPIError
from p1_event_wait import motion_choices, owns_plan


MODEL_TOOLS = ("set_intent", "reply_chat", "set_tactics", "escape_hatch")
SOLO_RESPONSE = {
    "type": "object", "additionalProperties": False, "required": ["actions"],
    "properties": {"actions": {"type": "array", "maxItems": 4, "items": {
        "type": "object", "additionalProperties": False, "required": ["tool", "arguments"],
        "properties": {"tool": {"type": "string", "enum": list(MODEL_TOOLS)},
                       "arguments": {"type": "string", "description": "Tool arguments as a JSON object string."}}}}},
}
INSTRUCTIONS = """Play your assigned seat from its current observation, witnessed routes and attributed reports.
Reply to pending chat in its language with reply_chat and the supplied message_id.
Select sustained goals with set_intent. Use the displayed offer and choice when selecting a numbered row.
The local executor handles movement, food and immediate danger while you deliberate.
Use set_tactics for advance preferences. After a blocked goal you may inspect it via escape_hatch.
Return JSON with an actions array. Each entry contains tool and arguments (a JSON-encoded object).
An empty array waits for a new event.
Only on cycle_retry_available, return the requested abandon_cycle boolean instead of actions."""


async def choose_retry(provider, objective, event, timeout, emit):
    # Keep the single-use offer local. The model only decides whether to
    # abandon this living body, and cannot issue other session commands.
    prompt = ("You are alive but held. The game now allows a retry. Escape may still be possible. "
              "Retrying forfeits this attempt and applies normal death consequences. "
              'Return only {"abandon_cycle":true} to retry or {"abandon_cycle":false} to wait. '
              "If uncertain, wait. Objective: " + objective)
    packet = {k: event[k] for k in ("event", "cycle", "scene", "state") if k in event}
    messages = [{"role": "system", "content": prompt},
                {"role": "user", "content": json.dumps(packet, ensure_ascii=False)}]
    token = decision_kind.set("solo_retry")
    try:
        async with asyncio.timeout(timeout):
            decision = json.loads(await provider.complete(messages, max_tokens=100))
        return (isinstance(decision, dict) and set(decision) == {"abandon_cycle"}
                and decision["abandon_cycle"] is True)
    except (ModelAPIError, TimeoutError, ValueError) as error:
        reason = safe_code(getattr(error, "code", None), "invalid_or_late_reply")
        if reason in FATAL_API_ERRORS:
            raise ActorError(reason) from None
        emit("model_result", kind="solo_retry", reason=reason)
        return False
    finally:
        decision_kind.reset(token)


def actions_from(text):
    value = json.loads(text)
    actions = value.get("actions") if isinstance(value, dict) else None
    if not isinstance(actions, list) or len(actions) > 4:
        raise ValueError("invalid_actions")
    result = []
    for row in actions:
        if not isinstance(row, dict) or row.get("tool") not in MODEL_TOOLS:
            raise ValueError("invalid_model_tool")
        fields = json.loads(row["arguments"]) if isinstance(row.get("arguments"), str) else None
        if not isinstance(fields, dict):
            raise ValueError("invalid_tool_arguments")
        result.append((row["tool"], fields))
    return result


async def play_resident(call, provider, objective, *, name, timeout, continue_cycles, emit, slot=None):
    joined = await call("session", action="join", display_name=name, profile="resident:" + name)
    if joined.get("status") == "rejected":
        raise ActorError(safe_code(joined.get("reason"), "menu_registration_failed"))
    emit("menu_registered", status=joined.get("status"))
    cursor = first_story = resident_actor = None
    requested_cycle = awaiting_choices = reviewed_retry = retry_ticket = None
    try:
        while True:
            event = await call("wait_event", cursor=cursor, seconds=25)
            cursor = event.get("cursor", cursor)
            if event.get("status") == "unavailable":
                if event.get("reason") == "p1_cursor_not_current":
                    cursor = event.get("cursor")
                    continue
                raise ActorError(safe_code(event.get("reason"), "event_stream_unavailable"))
            scene = event.get("scene") or {}
            story = scene.get("storySession")
            kind = event.get("event")
            # A new body may still be defending on story_ready. Only the first
            # playable snapshot of that same body supplies the missing choices.
            playable = (scene.get("status") == "ready" and motion_choices(event)
                        and not (event.get("state") or {}).get("carried"))
            first_choices = playable and (event.get("first_playable") is True or (
                awaiting_choices == (scene.get("actor"), story) and not event.get("localForage")
                and not owns_plan(event.get("state") or {}, event.get("goalExecution") or {})))
            if first_choices:
                event = {**event, "first_playable": True}
            if event.get("status") != "event" and not first_choices:
                continue
            if first_choices:
                awaiting_choices = None
            if kind == "cycle_interrupted":
                # The game can release a captured player after accepting the
                # request but before starting the death screen. Reuse no action.
                result = event.get("cycleLifecycle") or {}
                if (retry_ticket is not None and result.get("id") == retry_ticket
                        and result.get("sameBody") is True and result.get("abandonCycle") is True
                        and event.get("reason") in ("solo_restraint_ended", "solo_abandon_unavailable")):
                    retry_ticket = None
                    emit("cycle_retry", status="cancelled", reason=event["reason"])
                    continue
                raise ActorError(safe_code(event.get("reason"), "cycle_interrupted"))
            settlement = kind == "cycle_settlement"
            retry = kind == "cycle_retry_available"
            if kind in ("story_ready", "sandbox_ready") or settlement or retry or first_choices:
                retry_ticket = None
                if first_story is None:
                    first_story = story
                if actor := scene.get("actor"):
                    if slot is not None and actor[-1] != slot:
                        raise ActorError("actor_slot_mismatch")
                    if resident_actor is not None and actor != resident_actor:
                        emit("role_scope_changed", slot=actor[-1])
                        return
                    resident_actor = actor
                awaiting_choices = ((resident_actor, story) if (kind == "story_ready" or retry) and resident_actor
                                    and not playable else None)
            closed = (event.get("goalExecution") or {}).get("reason") == "native_shelter_closure"
            if not continue_cycles and (settlement or closed
                    or scene.get("status") in ("dead", "sleep_screen", "death_screen", "starve_screen")
                    or first_story is not None and story is not None and story != first_story):
                emit("cycle_settled", status=scene.get("status"))
                return
            if retry:
                offer = event.get("cycle_offer")
                if (not continue_cycles or not actor or actor[-1] != 1 or not offer or offer == reviewed_retry
                        or (event.get("state") or {}).get("soloCanAbandon") is not True):
                    continue
                reviewed_retry = offer
                if not await choose_retry(provider, objective, event, timeout, emit):
                    emit("cycle_retry", status="waiting")
                    continue
                reply = await call("session", action="abandon_cycle", cycle_offer=offer)
                emit("cycle_retry", status=reply.get("status"), reason=reply.get("reason"))
                if reply.get("status") == "requested":
                    retry_ticket = (reply.get("cycleLifecycle") or {}).get("id")
                elif reply.get("status") == "unavailable":
                    cursor = None
                continue
            if settlement:
                # The resident's continue-cycles setting authorizes only the
                # server's current offer. The next story_ready supplies new choices.
                offer = event.get("cycle_offer")
                if not offer or offer == requested_cycle or not actor or actor[-1] != 1:
                    continue
                reply = await call("session", action="continue_cycle", cycle_offer=offer)
                emit("cycle_continue", status=reply.get("status"), reason=reply.get("reason"))
                if reply.get("status") == "requested":
                    requested_cycle = offer
                elif reply.get("status") == "unavailable":
                    cursor = None
                continue
            if kind == "intent_done" and not event.get("pending_chat") and closed:
                # Closure can precede the menu by many ticks. It has no continuation authority.
                continue
            decision = classify_decision(event)
            if decision not in ("choose", "reply", "reconsider"):
                continue
            packet = {k: v for k, v in compact_event(event, decision).items()
                      if k not in ("cursor", "status", "changed")}
            signatures = {k: v for k, v in call.schemas.items() if k in MODEL_TOOLS and
                          (k != "escape_hatch" or packet.get("blocker"))}
            messages = [{"role": "system", "content": INSTRUCTIONS + "\nObjective: " + objective
                         + "\nTools: " + json.dumps(signatures, separators=(",", ":"))},
                        {"role": "user", "content": json.dumps(packet, ensure_ascii=False, separators=(",", ":"))}]
            for attempt in range(3):
                token = decision_kind.set("solo")
                try:
                    async with asyncio.timeout(timeout):
                        actions = actions_from(await provider.complete(messages, max_tokens=650))
                except (ModelAPIError, TimeoutError, ValueError) as error:
                    reason = safe_code(getattr(error, "code", None), "invalid_or_late_reply")
                    if reason in FATAL_API_ERRORS:
                        raise ActorError(reason) from None
                    emit("model_result", kind="solo", reason=reason)
                    if attempt < 2:
                        await asyncio.sleep(2 ** attempt)
                    continue
                finally:
                    decision_kind.reset(token)
                results = []
                for tool, fields in actions:
                    reply = await call(tool, **fields)
                    emit("role_action", tool=tool, status=reply.get("status"), reason=reply.get("reason"))
                    results.append({"tool": tool, "result": reply})
                    if reply.get("status") in ("rejected", "unavailable"):
                        break
                if not results or all(r["tool"] != "escape_hatch" and r["result"].get("status") not in
                                      ("rejected", "unavailable") for r in results):
                    break
                messages.append({"role": "user", "content": json.dumps({"results": results}, ensure_ascii=False)})
    finally:
        with suppress(ConnectionError, ActorError, TimeoutError):
            await call("session", action="leave")
