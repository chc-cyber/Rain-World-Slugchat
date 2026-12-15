"""Classify one actor wait result without consuming offers, messages or cursors."""


def classify_decision(event):
    """Only choose, reply and reconsider need thought. None grants motion authority.

    The caller owns deduplication, session checks and first_playable tracking.
    A notice may warrant reconsideration while the executor retains control.
    """
    kind = event.get("event")
    status = event.get("status")
    scene = event.get("scene") or {}
    state = event.get("state") or {}
    goal = event.get("goalExecution") or {}
    choices = event.get("choices") or {}
    notice = event.get("notification") or {}
    if status == "unavailable":
        return "continue" if event.get("reason") in ("p1_cursor_not_current", "current_frame_unavailable") else "stop"
    if kind in ("cycle_interrupted", "control_lost", "assignment_lost") or status in ("left", "released"):
        return "stop"

    fresh = status in (None, "event")
    if kind in ("cycle_settlement", "cycle_retry_available"):
        actor = scene.get("actor")
        slot = event.get("slot", actor[-1] if actor else state.get("slot"))
        if (not fresh or not event.get("cycle_offer") or slot != 1 or state.get("slot", 1) != 1
                or actor and actor[-1] != 1):
            return "continue"
        if kind == "cycle_settlement":
            return "choose"
        return "reconsider" if state.get("soloCanAbandon") is True else "continue"

    if event.get("pending_chat") or choices.get("reply_chat"):
        return "reply"
    playable = any(rows for key, rows in choices.items()
                   if key not in ("pause", "resume", "reply_chat", "session"))
    if goal.get("reason") == "native_shelter_closure":
        return "continue"
    if fresh and (kind in ("intent_blocked", "follow_blocked", "danger", "food_in_hand", "reflection") or choices.get("escape_hatch")
                  or notice.get("handoff") is True or goal.get("reason") == "counter_unarmed_threat"
                  or goal.get("status") in ("blocked", "needs_model", "failed")):
        return "reconsider"
    if (event.get("first_playable") and playable and scene.get("status", state.get("status")) == "ready"
            and not state.get("carried") and goal.get("status") not in ("accepted", "resumed")):
        return "choose"
    if not fresh:
        return "continue"
    if kind == "encounter":
        rows = (event.get("encounter") or {}).get("events") or ()
        # A route hazard can reject one local step while the parent plan
        # keeps running. An actual goal failure arrives as intent_blocked.
        active = goal.get("status") in ("accepted", "resumed")
        if any(row.get("kind") in ("emergency", "grabbed") or
               (row.get("kind") == "blocked" and
                not (active and row.get("reason") == "route_hazard_blocked")) for row in rows):
            return "reconsider"
        # Older hosts sent only the envelope. Locally handled opportunities
        # and counter telemetry do not request a fresh tactical approval.
        if not rows and not state.get("localEncounterPolicySupported"):
            return "reconsider"
    if notice.get("handoff") is False:
        return "continue"
    if kind in ("story_ready", "sandbox_ready", "intent_done"):
        if goal.get("status") in ("accepted", "resumed") or event.get("localForage"):
            return "continue"
        if playable or choices.get("resume"):
            return "choose"
        if state.get("defenseActive") or state.get("danger"):
            return "reconsider"
    if kind == "forage_progress" and playable:
        # The explore policy publishes a decision point upon reaching its target.
        policy = event.get("forageStrategy") or {}
        target = policy.get("foodTarget")
        if (policy.get("onTarget") == "explore" and target is not None
                and state.get("food") is not None and state["food"] >= target):
            return "reconsider"
    return "continue"
