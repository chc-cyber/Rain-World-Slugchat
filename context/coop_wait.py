"""Track changes worth returning while a cooperative actor waits."""

from collections import OrderedDict
from hashlib import sha256
import json

from companion_context import witnessed_entry
from context.actor_payload import capture_evidence, creature_emergences, fields, moon_sighting
from context.coop_rain import RAIN_NEAR_TICKS
from context.dialogue_audience import heard_by
from input_receipt import scoped_input
from threat_state import danger_level, escape_decision_key


def cooperative_wait_scene(state):
    return state.get("parallelDialogue") and not state.get("soloAvailable") and state.get("slot") in (1, 2, 3, 4)


def _evidence_key(evidence):
    evidence = evidence or {}
    return tuple(evidence.get(key) for key in
                 ("id", "tick", "room", "tileX", "tileY", "mode", "evidence", "from", "to"))


def _rescue_key(state):
    combat = state.get("combat") or {}
    capture = capture_evidence(state)
    return (tuple(combat.get(key) for key in ("partnerHeld", "partnerAlive", "captorId")),
            *((capture.get(which) or {}).get("captorId") for which in ("self", "partner")),
            capture.get("helpMessage"), tuple((grip.get("slot"), grip.get("captorId")) for grip in capture.get("teammates", ())))


def _rendezvous_key(state):
    receipt = state.get("rendezvous") or {}
    status = receipt.get("status")
    own = receipt.get("ownStatus")
    outcome = own if own in ("blocked", "waiting", "arrived") else None
    reason = receipt.get("reason") if status == "cancelled" or outcome is not None else None
    return receipt.get("id"), status, outcome, reason


def _follow_blocked(state):
    return (state.get("intent") == "follow"
            and "follow_blocked" in (state.get("behavior"), state.get("navigation")))


def coop_wait_snapshot(state, rain_floor=None):
    h = state.get("habitat") or {}
    danger = state.get("danger") or {}
    settlement = state.get("coopSettlement") or {}
    rain = h.get("rainTicks")
    rain_floor = rain_floor or RAIN_NEAR_TICKS
    exits = sorted((mark.get("tileX"), mark.get("tileY")) for mark in h.get("visible") or ()
                   if mark.get("kind") == "exit" and type(mark.get("tileX")) is int and type(mark.get("tileY")) is int)
    applied = (scoped_input(state) or {}).get("x") or 0
    blocked = applied != 0 and abs(state.get("vx") or 0) < .1 and bool(
        state.get("solidRight" if applied > 0 else "solidLeft"))
    rendezvous = _rendezvous_key(state)
    local_travel = state.get("intent") == "follow" or (rendezvous[1] == "active" and rendezvous[2] is None)
    behavior, navigation = state.get("behavior"), state.get("navigation")
    lost = "out_of_sight" in (behavior, navigation)
    return {
        "scene": tuple(state.get(k) for k in ("slot", "storySession", "epoch", "room", "status")) +
            tuple(h.get(k) for k in ("campaign", "saveSlot", "seed", "cycle", "region")),
        "danger": (state.get("dangerGeneration"), bool(state.get("defenseActive")), danger_level(state),
                   danger.get("episode"), danger.get("creatureId"), bool(danger and state.get("dangerWarned")),
                   escape_decision_key(state)),
        "predator_emerged": max((event["id"] for event in creature_emergences(state, predators=True)), default=0),
        "agreement": tuple(state.get(k) for k in ("intent", "actionRevision", "agreementMessage", "appliedActionRevision",
                                                  "experience", "storyHints", "companionGoal")),
        "dialogue": (state.get("lastHeardMessage") or 0, state.get("pendingMessage") or 0),
        "rescue": (bool(state.get("carried")), _rescue_key(state)),
        "rendezvous": rendezvous,
        "story": bool(moon_sighting(state)),
        "follow": _follow_blocked(state),
        "passage": tuple(_evidence_key(state.get(key)) for key in
                         ("ownEntry", "ownArrival", "ownTunnelEntry", "ownTunnelArrival", "roomTransfer")),
        "partner_passage": _evidence_key(entry) if (entry := witnessed_entry(state)) else None,
        "settlement": tuple(settlement.get(k) for k in ("status", "cycle", "resumedCycle", "canContinue", "outcome")),
        "rain_floor": rain_floor,
        "survival": (state.get("food"), h.get("foodNeeded"), bool(state.get("breathSurfacing")), h.get("gateMode"),
                     (state.get("gateState") or {}).get("requirement"), h.get("karma"), h.get("gate"),
                     h.get("shelter"), h.get("doorClosing"), h.get("doorOpening"),
                     bool(h.get("campaign") and isinstance(rain, int) and rain < rain_floor)),
        "equipment": (tuple((item.get("itemId"), item.get("itemType"), item.get("hand")) for item in state.get("heldItems") or ()),
                      state.get("foodPickupCandidate"), state.get("nextThrowHand")),
        "nearby": (state.get("viewRoom") if not local_travel else None,
                   bool(state.get("partnerOnScreen")) if not local_travel else False,
                   bool(state.get("canHearPartner")) if not local_travel else False,
                   tuple(state.get("audibleSlots") or ()) if not local_travel else (),
                   lost, bool(danger.get("visible")), bool(danger.get("blocksRoute")),
                   blocked and not local_travel, tuple(exits) if not local_travel and len(exits) >= 2 else ()),
    }


class CoopWaitHistory:
    def __init__(self):
        self.checkpoints = OrderedDict()

    def remember(self, cursor, state, *, rain_floor=None):
        snapshot = coop_wait_snapshot(state, rain_floor)
        watch = sha256(json.dumps((cursor, snapshot), ensure_ascii=True).encode()).hexdigest()[:24]
        for key in (cursor, watch):
            self.checkpoints[key] = snapshot
            self.checkpoints.move_to_end(key)
        while len(self.checkpoints) > 32:
            self.checkpoints.popitem(last=False)
        return watch

    def get(self, cursor):
        return self.checkpoints.get(cursor)


class CoopWaitChanges:
    def __init__(self, baseline, wait_seconds):
        self.baseline = baseline
        self.nearby_stability_seconds = min(.6, wait_seconds / 2)
        self.pending_nearby = None
        self.pending_since = None

    def observed(self, state, now):
        current = coop_wait_snapshot(state, self.baseline.get("rain_floor"))
        events = [key for key in current if key != "nearby" and current[key] != self.baseline[key]
                  and (key != "partner_passage" or current[key] is not None)
                  and (key != "story" or current[key])
                  and (key != "predator_emerged" or current[key] > self.baseline[key])]
        nearby = current["nearby"]
        if nearby == self.baseline["nearby"]:
            self.pending_nearby = self.pending_since = None
        elif nearby != self.pending_nearby:
            self.pending_nearby, self.pending_since = nearby, now
        elif now - self.pending_since >= self.nearby_stability_seconds:
            events.append("nearby")
        return events


def coop_wait_context(context, packet, baseline, events):
    """Project each update against the cursor that the caller acknowledged."""
    state = packet["state"]
    value = context["observation"]["value"]
    keys = ("slot", "status", "epoch", "room", "storySession", "tick", "intent", "actionRevision",
            "dangerGeneration", "defenseActive", "danger", "carried", "food", "coopSettlement", "habitat")
    result = fields(context, ("cursor", "waitCursor", "dialogueCursor", "decisionTriggers", "tacticalPlan"))
    result["waitEvents"] = events
    scene_change = "scene" in events or "settlement" in events
    if state.get("intent") == "follow" and not _follow_blocked(state):
        hidden = {"visible_junction", "blocked", "partner_on_other_screen"}
        if "out_of_sight" not in (state.get("behavior"), state.get("navigation")):
            hidden.add("lost_partner")
        result["decisionTriggers"] = [reason for reason in result.get("decisionTriggers", ()) if reason not in hidden]
    if scene_change:
        result.update(fields(context, ("role", "speech")))
    if (scene_change or "story" in events) and (sighting := moon_sighting(state)):
        result["storySighting"] = sighting
    if scene_change or any(reason in events for reason in ("agreement", "danger", "survival", "rendezvous", "rescue")):
        result.update(fields(context, ("availableActions",)))
    if scene_change or "survival" in events:
        result.update(fields(context, ("goalCandidates",)))
    if scene_change or any(reason in events for reason in ("survival", "agreement", "follow", "dialogue", "passage", "nearby")):
        result.update(fields(context, ("coopRain", "availableActions")))
    if "agreement" in events or scene_change:
        keys += ("lastAgreement",)
        result["agreement"] = context.get("agreement")
        if receipt := fields(state, ("appliedActionRevision", "agreementAppliedTick")):
            result["appliedAgreement"] = receipt
    if any(reason in events for reason in ("nearby", "follow", "danger", "rescue")) or scene_change:
        keys += ("viewRoom", "behavior", "navigation", "partnerOnScreen", "canHearPartner", "audibleSlots",
                 "followTargetSlot", "partnerDx", "partnerDy")
    if "follow" in events:
        result["followBlocked"] = _follow_blocked(state)
    if "rendezvous" in events or scene_change:
        keys += ("rendezvousSupported",)
        if state.get("rendezvous") or "rendezvous" in events:
            result["rendezvous"] = fields(state.get("rendezvous") or {},
                                          ("id", "room", "tileX", "tileY", "proposerSlot", "partnerSlot", "ownTileX", "ownTileY", "ownStatus",
                                           "status", "reason")) or None
    if "danger" in events or state.get("defenseActive"):
        keys += ("escape",)
    if "equipment" in events or scene_change:
        keys += ("foodPickupCandidate", "itemPickupCandidateKnown", "heldItems", "nextThrowHand")
    if "passage" in events or scene_change:
        result.update(fields(context, ("passageEvidence",)))
        keys += ("roomTransfer",)
    elif "nearby" in events or "partner_passage" in events:
        partner_entry = (context.get("passageEvidence") or {}).get("partnerEntry") or {}
        if partner_entry.get("status") == "witnessed":
            result["passageEvidence"] = {"partnerEntry": partner_entry}
    if "survival" in events and state.get("lastFoodEaten"):
        result["lastFoodEaten"] = state["lastFoodEaten"]
    if "rescue" in events:
        combat = state.get("combat") or {}
        capture = capture_evidence(state)
        keys += ("capture",)
        evidence = fields(combat, ("partnerHeld", "partnerAlive", "captorId", "captorX", "captorY"))
        if partner := capture.get("partner"):
            evidence.update(partnerHeld=True, partnerAlive=True, **partner)
        if teammates := capture.get("teammates"):
            evidence["teammates"] = teammates
        result["rescueEvidence"] = evidence or None
    if "dialogue" in events:
        keys += ("pendingMessage", "lastHeardMessage")
        result.update(fields(context, ("dialogueTriggers",)))
        previous = baseline["dialogue"][0]
        if (state.get("lastHeardMessage") or 0) < previous:
            previous = 0
        heard = [message for message in packet.get("messages") or ()
                 if heard_by(message, state["slot"]) and message.get("speaker") != state["slot"]]
        messages = [message for message in heard if message.get("id", 0) > previous]
        # A previously heard proposal may become pending again without new speech.
        pending = state.get("pendingMessage")
        if pending and pending != baseline["dialogue"][1] and not any(m.get("id") == pending for m in messages):
            messages += [m for m in heard if m.get("id") == pending]
        if messages:
            result["recentSpeech"] = [fields(m, ("id", "speaker", "target", "heardBy", "heardSlots", "room", "text",
                                                  "replyTo", "requestedIntent", "kind", "source"))
                                      for m in sorted(messages, key=lambda m: m["id"])]
    current = fields(value, keys)
    if scene_change or "predator_emerged" in events:
        if emergences := creature_emergences(state, predators=True, limit=3):
            current["creatureEmergences"] = emergences
    if "danger" in events:
        current["danger"] = value.get("danger")
    if "rescue" in events:
        current["capture"] = value.get("capture")
    result["observation"] = {"source": context["observation"]["source"], "value": current}
    return result
