"""Pure projection of a single wait_event result. Never caches offers or consumes messages."""

from input_receipt import scoped_input


def _pick(data, keys):
    return {k: data[k] for k in keys if k in data}


def _chat(view):
    # Pending wins over history. The routing layer already scoped IDs to this session.
    seen = set()
    for key in ("pending_chat", "recent_chat"):
        if key not in view:
            continue
        rows = []
        for row in view[key] or ():
            mid = row.get("id")
            if mid is not None:
                if mid in seen:
                    continue
                seen.add(mid)
            rows.append(row)
        view[key] = rows


def _state(state):
    # Preserve lifecycle, authority and encounter extensions by default.
    omit = {"physics", "nativeMotion", "primitiveNavigation",
            "footX", "footY", "vx", "vy", "mushroomTicks", "adrenaline",
            "appliedInput", "pendingMessage", "lastHeardMessage"}
    result = {k: v for k, v in state.items() if k not in omit and v is not None}
    if applied := scoped_input(state):
        result["appliedInput"] = _pick(applied, ("source", "reason", "action", "tick", "dangerGeneration"))
    nav = state.get("primitiveNavigation")
    if isinstance(nav, dict):
        result["primitiveNavigation"] = {k: v for k, v in nav.items() if v is not None and k not in
                                         ("pounceMotion", "protectionSelection", "retreatOpportunity")}
    return result


def _goal(goal):
    result = dict(goal)
    settled = goal.get("settled")
    if isinstance(settled, dict):
        result["settled"] = {k: v for k, v in settled.items() if k != "nativeNavigation"}
    return result


def _control(state, goal):
    applied = state.get("appliedInput") or {}
    nav = state.get("primitiveNavigation") or {}
    controller = applied.get("source") or "unknown"
    if (state.get("appliedInputFinal") is False or
            applied.get("dangerGeneration", state.get("dangerGeneration")) != state.get("dangerGeneration")):
        controller = "unknown"
    if state.get("carried"):
        controller = "carried"
    elif state.get("defenseActive") and controller in ("unknown", "idle"):
        controller = "defense"
    # A completed primitive can remain published after a new goal or room.
    current = (nav.get("status") == "running"
               and all(nav.get(k) == state.get(k) for k in
                       ("room", "epoch", "storySession", "slot", "actionRevision"))
               and nav.get("generation") == state.get("dangerGeneration")
               and applied.get("action") in (None, nav.get("id")))
    if goal.get("status") in ("blocked", "succeeded", "failed", "cancelled"):
        step = goal["status"]
    elif current:
        step = nav.get("phase") or nav.get("kind")
    else:
        step = goal.get("phase") or state.get("behavior") or goal.get("status")
    return controller, step


def compact_event(event, decision):
    """Keep a request to think separate from an executor returning control."""
    if (event.get("status") == "timeout" and decision == "continue"
            and event.get("quiet_eligible") is True and not event.get("first_playable")):
        return {**_pick(event, ("status", "event", "changed", "cursor", "scene", "sessionMode", "slot",
                                "cycleLifecycle")),
                "decision": decision, "handoff": False, "choices": {}}

    view = {k: v for k, v in event.items() if k != "quiet_eligible"}
    _chat(view)
    state = _state(event.get("state") or {})
    if "state" in event:
        view["state"] = state
    goal = _goal(event.get("goalExecution") or {})
    if "goalExecution" in event:
        view["goalExecution"] = goal
    notice = event.get("notification") or {}
    forage = event.get("localForage") or {}
    purpose = (notice.get("intent") or goal.get("intentKind")
               or ("forage" if forage else goal.get("kind")) or state.get("intent"))
    controller, step = _control(state, goal)
    if isinstance(forage, dict) and goal.get("status") == "accepted":
        step = forage.get("status") or step
    if notice.get("progress"):
        step = notice["progress"]
    handoff = notice.get("handoff", event.get("event") == "intent_blocked") is True
    view.update(decision=decision, purpose=purpose, step=step, controller=controller, handoff=handoff)
    return view


def role_event(event, decision):
    """Experimental single-frame view. Keep the existing offer and delivery contract."""
    packet = compact_event(event, decision)
    state = packet.get("state")
    if not state or not packet.get("scene") or packet.get("cycle_offer"):
        return packet
    # Keep unknown extensions, chat provenance, blocker detail and all choices.
    # A terminal or failed primitive can still explain a currently blocked plan.
    body = dict(state)
    for key in ("primitiveNavigationSupported", "soloTestAllowed", "soloResumeSupported",
                "soloSpectatorChatSupported", "localEncounterPolicySupported", "lastApplied",
                "appliedInputFinal", "appliedInput", "actionRevision"):
        body.pop(key, None)
    scene = packet["scene"]
    for key in ("room", "status", "tick", "epoch", "dangerGeneration", "storySession"):
        if key in scene and body.get(key) == scene[key]:
            body.pop(key, None)
    for key in ("slot", "sessionMode"):
        if key in packet and body.get(key) == packet[key]:
            body.pop(key, None)
    actor = list(scene.get("actor") or ())
    if actor == [state.get(k) for k in ("soloCampaign", "soloSaveSlot", "soloSeed", "slot")]:
        for key in ("soloCampaign", "soloSaveSlot", "soloSeed"):
            body.pop(key, None)
    nav = body.pop("primitiveNavigation", None)
    same_action = (nav and all(state.get(k) is not None and nav.get(k) == state[k]
                               for k in ("room", "epoch", "storySession", "slot", "actionRevision"))
                   and state.get("dangerGeneration") is not None
                   and nav.get("generation") == state["dangerGeneration"])
    if same_action and (packet.get("blocker") or nav.get("reason") or nav.get("status") in ("failed", "blocked")):
        body["navigationReceipt"] = _pick(nav, ("room", "epoch", "storySession", "slot", "generation",
                                                "tick", "id", "status", "phase", "reason", "target"))
        if nav.get("status") in ("failed", "blocked"):
            body["navigationReceipt"].update(_pick(nav, ("source", "actionRevision", "startedTick",
                                                         "lastReplanReason", "replanFailureReason",
                                                         "failedStep", "completedTick", "failureFrame")))
    receipt = state.get("appliedInput") or {}
    if (state.get("appliedInputFinal") is not True or type(state.get("dangerGeneration")) is not int
            or receipt.get("dangerGeneration") != state["dangerGeneration"]):
        packet["controller"] = "unknown"
    if receipt.get("reason") and packet["controller"] != "unknown":
        body["inputReceipt"] = receipt
    habitat = body.get("habitat")
    if habitat and actor == [habitat.get(k) for k in ("campaign", "saveSlot", "seed")] + [state.get("slot")]:
        body["habitat"] = {k: v for k, v in habitat.items() if k not in ("campaign", "saveSlot", "seed")}
    if packet.get("event") != "intent_blocked" and not packet.get("blocker"):
        for key in ("facing", "standing", "animation"):
            body.pop(key, None)
    packet.pop("state")
    packet["self"] = body
    return packet
