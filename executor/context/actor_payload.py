"""Project game observations into the views used by the role MCP."""

from input_receipt import scoped_input
from journey_memory import shelter_food_shortfall
from threat_state import (counter_decision_summary, counter_details, counter_outcome_summary,
                          creature_emergences, escape_summary)


MOTION_FIELDS = (
    "status", "room", "slot", "epoch", "tick", "x", "y", "footX", "footY",
    "bodyMode", "animation", "grounded", "air", "submersion", "food",
    "foodPickupCandidate", "itemPickupCandidateKnown", "dangerGeneration", "defenseActive",
    "mushroomTicks", "adrenaline", "physics", "primitiveNavigationSupported", "primitiveNavigation",
)
STATUS_FIELDS = MOTION_FIELDS + (
    "storySession", "sessionMode", "sandboxSessionId", "arenaName", "peers", "viewRoom", "viewSource", "vx", "vy", "facing", "standing", "carried", "lastApplied",
    "appliedInputFinal",
    "intent", "behavior", "navigation",
    "actionRevision", "lastAgreement", "canHearPartner", "partnerOnScreen", "partnerDx", "partnerDy",
    "audibleSlots", "followTargetSlot",
    "pendingMessage", "lastHeardMessage", "heldEdibleIds", "heldItems", "nextThrowHand",
    "itemPickupCandidate", "soloAvailable", "soloTestAllowed",
    "soloCampaign", "soloSaveSlot", "soloSeed", "soloCanContinue", "soloContinueId",
    "soloSettledCycle", "soloSettlementWon", "soloPreviousStorySession", "soloResumeSupported", "cycleLifecycle",
    "coopSettlement",
    "beamAscent", "beamExitBlock",
    "localEncounterPolicySupported",
)
SURVIVAL_FIELDS = ("rainTicks", "foodNeeded", "foodMax")
HABITAT_FIELDS = SURVIVAL_FIELDS + ("campaign", "saveSlot", "seed", "cycle", "region", "karma", "shelter", "gate")
LANDMARK_FIELDS = (
    "kind", "tileX", "tileY", "itemType", "foodCreatureType", "itemId", "reachable", "moveX", "moveY",
    "inwardX", "inwardY", "jump", "weaponMode", "horizontalBeamTiles", "attached",
)
ACTION_EVENTS = ("ownEntry", "ownArrival", "ownTunnelEntry", "ownTunnelArrival", "lastFoodEaten", "nativeMotion")


def fields(data, keys, *, keep_none=False):
    return {key: data[key] for key in keys if key in data and (keep_none or data[key] is not None)}


def _scoped_failure(state, nav):
    """A completed primitive is historical. Its reporting tick is not the failure tick."""
    if (not state.get("room") or nav.get("room") != state["room"]
            or any(type(nav.get(key)) is not int or nav[key] != state.get(key)
                   for key in ("slot", "epoch", "storySession", "actionRevision"))
            or type(nav.get("generation")) is not int or nav["generation"] != state.get("dangerGeneration")
            or type(nav.get("id")) is not int or nav["id"] <= 0):
        return False
    start, end, now = nav.get("startedTick"), nav.get("completedTick"), state.get("tick")
    if not all(type(t) is int for t in (start, end, now)) or not 0 <= start <= end <= now:
        return False
    applied = scoped_input(state) or {}
    return applied.get("action") in (None, 0, nav["id"])


def project_failure(observation, state, goal, scope):
    """Filter only the published copy, never the executor's live state or its wake decision."""
    nav = observation.get("primitiveNavigation")
    if not nav:
        return
    if nav.get("status") not in ("blocked", "failed"):
        if "failureFrame" in nav:
            observation["primitiveNavigation"] = {k: v for k, v in nav.items() if k != "failureFrame"}
        return
    observation.pop("primitiveNavigation")
    if not scope or not _scoped_failure(state, nav):
        return
    if nav.get("source") == "defense":
        # A retreat is not owned by the suspended travel goal.
        escape = state.get("escape") or {}
        if (not state.get("defenseActive") or escape.get("reason") != nav.get("reason")
                or escape.get("generation", nav["generation"]) != nav["generation"]):
            return
    elif goal:
        # execution_diagnostic.evidence comes from SupportRoute.matching_receipt.
        # settled.action can instead be the preceding successful passage.
        owned = (goal.get("diagnostic") or {}).get("evidence") or {}
        if (scope != (tuple(goal.get("actor") or ()), goal.get("storySession"))
                or goal.get("status") not in ("blocked", "failed", "interrupted")
                or goal.get("reason") != nav.get("reason")
                or nav["startedTick"] < goal.get("acceptedTick", 0)
                or any(owned.get(key) != nav.get(key) for key in
                       ("id", "slot", "storySession", "room", "epoch", "actionRevision", "generation",
                        "startedTick", "completedTick", "target", "reason"))):
            return
    receipt = dict(nav)
    frame = receipt.get("failureFrame")
    if (nav["status"] != "blocked" or not isinstance(frame, dict) or frame.get("tick") != nav["completedTick"]
            or frame.get("action") != nav["id"]
            or any(frame.get(k) != nav[k] for k in
                   ("slot", "room", "epoch", "storySession", "generation", "actionRevision"))):
        receipt.pop("failureFrame", None)
    else:
        snapshot = receipt["failureFrame"] = dict(frame)
        last = frame.get("lastInput")
        if (not isinstance(last, dict) or type(last.get("tick")) is not int
                or not nav["startedTick"] <= last["tick"] <= frame["tick"]):
            snapshot.pop("lastInput", None)
        jump, launch = frame.get("lastJumpInputTick"), frame.get("launchTick")
        if (frame.get("launched") is not True or type(jump) is not int or type(launch) is not int
                or not nav["startedTick"] <= launch < jump <= frame["tick"]):
            snapshot.pop("lastJumpInputTick", None)
    observation["primitiveNavigation"] = receipt


def applied_input(state):
    receipt = scoped_input(state)
    scope = ("epoch", "storySession", "slot", "room")
    if (receipt is None or not isinstance(receipt.get("source"), str)
            or not all(key in receipt for key in scope)
            or type(receipt.get("tick")) is not int or type(state.get("tick")) is not int):
        return None
    if receipt["source"] == "defensive_counter" and state.get("appliedInputFinal") is False:
        return None
    # Native danger may advance when publishing the very frame that consumed the preceding input.
    return {**fields(receipt, (*scope, "source", "reason", "tick", "dangerGeneration", "x", "y", "jump", "pickup", "toss")),
            "action": receipt.get("action")}


def moon_sighting(state):
    room = state.get("room")
    if not room or room != state.get("viewRoom") or state.get("status") != "ready":
        return None
    for mark in (state.get("habitat") or {}).get("visible") or ():
        if mark.get("kind") == "story:looks_to_the_moon":
            return {"character": "Looks to the Moon", "tile": [mark["tileX"], mark["tileY"]]}
    return None


def capture_evidence(state):
    capture = state.get("capture") or {}
    result = fields(capture, ("helpMessage",))
    for key in ("self", "partner"):
        if grip := capture.get(key):
            result[key] = scoped_grip(grip)
    if teammates := capture.get("teammates"):
        result["teammates"] = [scoped_grip(grip) for grip in teammates]
    return result


def scoped_grip(grip):
    keys = ("captorId", "creature", "victimId", "slot")
    if grip.get("victimId") and grip.get("slot") in (1, 2, 3, 4):
        keys += ("x", "y")
    return fields(grip, keys)


def observed_facts(state, *, motion=False, local=False, decision_only=False):
    facts = {}
    if escape := escape_summary(state, decision_only=decision_only):
        facts["escape"] = escape
    if shortfall := shelter_food_shortfall(state):
        facts["shelterFood"] = shortfall
    if not motion:
        for key, value in (("capture", capture_evidence(state)), ("storySighting", moon_sighting(state)),
                           ("creatureEmergences", creature_emergences(state, predators=not local, limit=None if local else 3))):
            if value:
                facts[key] = value
    return facts


def short_observation(state, *, motion=False, local=False, target_mouth=None, decision_only=False):
    """Keep live decisions and one optional camera-local view independent of full surveys."""
    result = fields(state, MOTION_FIELDS if motion else STATUS_FIELDS)
    for key in ("breathSurfacing", "breathControl", "appliedBreath"):
        if state.get(key):
            result[key] = True
    if not motion:
        result.update({key: True for key in ("parallelDialogue", "soloSpectatorChatSupported", "rendezvousSupported")
                       if state.get(key) is True})
        if result.get("rendezvousSupported") and state.get("rendezvous"):
            result["rendezvous"] = state["rendezvous"]
    for key in ("x", "y", "footX", "footY", "vx", "vy"):
        if type(result.get(key)) is float:
            result[key] = round(result[key], 2)
    if danger := state.get("danger"):
        result["danger"] = fields(danger, ("creature", "creatureId", "level", "visible", "reason", "episode", "blocksRoute"))
        if not motion:
            result["danger"].update(fields(danger, ("profile", "dangerWeight", "preferredSpacing")))
        if danger.get("beamExitBlocked"):
            result["danger"]["beamExitBlocked"] = True
        if danger.get("visible") and state.get("room") == state.get("viewRoom"):
            result["danger"].update(fields(danger, ("x", "y")))
    if not motion and (environment := state.get("environment")):
        result["environment"] = fields(environment, ("tags", "darkness", "gravity", "lightValueMultiplier",
            "protectLight", "oxygenReserve", "preferSurface", "surfaceDirection", "windExposure", "grip"))
        if state.get("breathReserve") is not None:
            result["environment"]["activeOxygenReserve"] = state["breathReserve"]
    if decision_only:
        details = counter_details(state, state.get("danger"))
        if counter := counter_outcome_summary(details.get("counter")):
            result["counter"] = counter
        if decision := counter_decision_summary(details.get("counterDecision")):
            result["localEncounter"] = {"counterDecision": decision}
    elif not motion and state.get("localEncounterPolicySupported"):
        tactics = state.get("tactics") or {}
        details = counter_details(state)
        if counter := details.get("counter"):
            result["counter"] = counter
        encounter = fields(tactics, ("targetId", "profile", "selected", "activeCourage",
            "activePreference", "activeRescueEnabled", "pressure"))
        if decision := details.get("counterDecision"):
            encounter["counterDecision"] = decision
        elif reason := tactics.get("reason"):
            encounter["reason"] = reason
        if encounter:
            result["localEncounter"] = encounter
    result.update(observed_facts(state, motion=motion, local=local, decision_only=decision_only))
    if decision_only and "localEncounter" in result:
        escape = result.get("escape")
        if escape and (escape.get("lastCounterRejection") or {}).get("decision") == decision:
            escape.pop("lastCounterRejection")
    if state.get("carried"):
        result["carried"] = True
    if receipt := applied_input(state):
        result["appliedInput"] = receipt
    if transfer := state.get("roomTransfer"):
        result["roomTransfer"] = transfer
    habitat = state.get("habitat") or {}
    summary = fields(habitat, SURVIVAL_FIELDS if motion else HABITAT_FIELDS)
    if habitat.get("plannerPending"):
        summary.update(fields(habitat, ("plannerPending", "exitsPending", "plannerSince")))
    if local and state.get("room") and state["room"] == state.get("viewRoom"):
        summary.update(fields(habitat, ("tileX", "tileY", "tiles", "beamFloors")))
        marks = habitat.get("visible") or ()
        if target_mouth is None:
            summary["visible"] = [fields(mark, LANDMARK_FIELDS) for mark in marks]
        else:
            summary["visible"] = [fields(mark, LANDMARK_FIELDS + ("portalRoute", "nativeSegment")) for mark in marks
                                  if mark.get("kind") in ("exit", "tunnel")
                                  and f"{mark.get('tileX')},{mark.get('tileY')}" == target_mouth]
    if summary:
        result["habitat"] = summary
    return result


def step_receipt(result):
    """Keep native action evidence without restating two complete game snapshots."""
    action = result["action"]
    after = result["after"]
    receipt = {key: value for key, value in result.items() if key not in ("before", "after")}
    for key in ("dx", "dy"):
        receipt[key] = round(receipt[key], 2)
    receipt["after"] = short_observation(after, motion=True)
    entry = (result.get("passageAttempt") or {}).get("entry")
    for key in ACTION_EVENTS:
        evidence = after.get(key)
        if evidence and evidence.get("action") == action and evidence != entry:
            receipt["after"][key] = evidence
    interactions = [event for event in after.get("itemInteractions") or () if event.get("action") == action]
    if interactions:
        receipt["after"]["itemInteractions"] = interactions
    return receipt


def omit_duplicate_food_checks(packet):
    summarized = {fact["room"] for fact in packet.get("recalled", ()) if fact["kind"] == "food_checked"}
    if summarized and "foodCheckedThisCycle" in packet:
        remaining = [room for room in packet["foodCheckedThisCycle"] if room not in summarized]
        if remaining:
            packet["foodCheckedThisCycle"] = remaining
        else:
            del packet["foodCheckedThisCycle"]
    return packet


def brief_goal_execution(execution, *, compact=False):
    keys = ("goalId", "kind", "target", "room", "epoch", "status", "reason", "pathFailure", "diagnostic")
    result = fields(execution, keys, keep_none=compact)
    if continuation := execution.get("continuation"):
        continuation_keys = ("room", "target", "status", "reason", "pathFailure") if compact else keys
        result["continuation"] = fields(continuation, continuation_keys, keep_none=compact)
    if evidence := execution.get("evidence"):
        evidence_keys = ("shelterFood", "carried", "roomTransfer")
        if not compact:
            evidence_keys = ("entry", "arrival", "lastFoodEaten", "lastClosure", "observedFood", *evidence_keys)
        facts = fields(evidence, evidence_keys, keep_none=compact)
        if compact and evidence.get("opportunityAttempts") and (meals := evidence.get("foodConsumed")):
            facts["lastFoodEaten"] = meals[-1]
        if facts:
            result["evidence"] = facts
    return result


def brief_context(context, state):
    """Retain decision permissions, current commitments and results in the small context view."""
    result = fields(context, ("cursor", "decisionTriggers", "availableActions", "dialogueTriggers", "dialogueCursor",
                              "agreement", "passageEvidence"))
    result["role"] = fields(context["role"], ("slot", "objective"))
    result["observation"] = {"source": context["observation"]["source"], "value": short_observation(state)}
    result["preferences"] = fields(context["preferences"], ("experience", "storyHints"))
    result["speech"] = fields(context["speech"], ("partnerCanHear", "audibleSlots", "availableMode"))
    if memory := context.get("routeMemory"):
        result["routeMemory"] = {**fields(memory, ("source", "status", "landmarks", "homePlan")),
                                 "connections": (memory.get("connections") or [])[:12]}
    if reports := context.get("teammateReports"):
        result["teammateReports"] = reports[:8]
    if report_status := context.get("teammateReportStatus"):
        result["teammateReportStatus"] = report_status
    if messages := context.get("recentSpeech"):
        result["recentSpeech"] = messages[-1:]
    if "goalCandidates" in context:
        keys = ("kind", "target", "source", "reachable", "pickupCandidate", "canAttempt", "itemType", "distance",
                "x", "y", "traversedDestination", "arrivalMouth", "firstExit", "roomsAway", "routeCue", "requirement",
                "direction", "supportItemId", "placementId", "hand", "foodCreatureType", "blockedReason", "tileX", "tileY",
                "routeEvidence", "reachability", "throwStatus", "throwReason", "throwRock", "throwSource")
        result["goalCandidates"] = [fields(candidate, keys) for candidate in context["goalCandidates"]]
    if execution := context.get("goalExecution"):
        result["goalExecution"] = brief_goal_execution(execution)
    return result
