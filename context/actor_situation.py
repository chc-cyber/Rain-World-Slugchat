"""Narrow role-view heartbeat for repeated, witnessed capture. No event consumption."""

from hashlib import sha256
import json

from context.actor_decision import classify_decision
from context.actor_view import role_event
from context.coop_rain import RAIN_NEAR_TICKS


def capture_identity(state):
    """Only a native self capture identifies a captor. Never infer one from a stun."""
    if state.get("status") != "stunned" or state.get("carried") is not True:
        return None
    capture = (state.get("capture") or {}).get("self") or {}
    if capture.get("slot", state.get("slot")) != state.get("slot"):
        return None
    actor = capture.get("captorId")
    return actor if isinstance(actor, str) and actor.strip() else None


def _without(row, keys):
    return {k: v for k, v in row.items() if k not in keys}


def _signature(packet, view, cursor):
    state = packet.get("state") or {}
    scene = packet.get("scene") or {}
    actor = scene.get("actor")
    body = view.get("self") or {}
    rain = (body.get("habitat") or {}).get("rainTicks")
    if (not cursor or packet.get("cursor") != cursor or packet.get("status") != "timeout"
            or packet.get("changed") is not False or view["decision"] != "continue" or view.get("handoff")
            or not capture_identity(state) or not actor or actor[-1] != state.get("slot")
            or not scene.get("room") or type(rain) is not int or rain <= RAIN_NEAR_TICKS
            or any(type(scene.get(k)) is not int for k in ("storySession", "tick", "epoch", "dangerGeneration"))
            or any(scene.get(k) != state.get(k) for k in
                   ("storySession", "tick", "room", "epoch", "dangerGeneration", "status"))
            or packet.get("choices") != {"pause": [{"kind": "pause"}]}
            or any(packet.get(k) for k in ("event", "reason", "first_playable", "pending_chat", "recent_chat",
                                           "cycle_offer", "cycleLifecycle", "notification", "encounter", "blocker",
                                           "localForage", "detour", "decisionReason", "_wait_urgent"))
            or any(state.get(k) for k in ("danger", "defenseActive", "rainCritical", "pendingMessage",
                                          "soloCanAbandon", "soloCanContinue", "coopSettlement", "escape"))
            or (packet.get("goalExecution") or {}).get("status") not in ("idle", "blocked", "interrupted")):
        return None
    # Keep only a digest. Offers are renewed independently. Camera coordinates, rain
    # countdown and lighting fluctuate even when the same creature keeps its grip.
    stable = _without(view, ("offer", "scene", "self"))
    stable["scene"] = _without(scene, ("tick",))
    stable["self"] = _without(body, ("x", "y", "habitat", "capture", "environment"))
    stable["habitat"] = _without(body["habitat"], ("rainTicks",))
    stable["capture"] = {**body["capture"], "self": _without(body["capture"]["self"], ("x", "y"))}
    stable["environment"] = _without(body.get("environment") or {}, ("darkness",))
    stable["revision"] = state.get("actionRevision")
    stable["heard"] = state.get("lastHeardMessage")
    return sha256(json.dumps(stable, sort_keys=True, separators=(",", ":")).encode()).digest()


class SituationTracker:
    """Per-stream continuity. Any uncertain sample breaks the heartbeat chain."""

    def __init__(self):
        self.previous = None

    def project(self, packet, *, cursor, scope, urgent=False):
        previous, self.previous = self.previous, None
        view = role_event(packet, classify_decision(packet))
        if scope is None or urgent:
            return view
        signature = _signature(packet, view, cursor)
        if signature is None:
            return view
        tick = packet["scene"]["tick"]
        self.previous = scope, signature, tick
        if not previous or previous[:2] != (scope, signature) or previous[2] >= tick:
            return view
        body = view["self"]
        brief = _without(body, ("x", "y", "bodyMode", "grounded", "itemPickupCandidateKnown",
                                "viewRoom", "viewSource", "canHearPartner", "soloAvailable", "soloCanContinue",
                                "soloSettlementWon", "environment", "roomTransfer"))
        brief["habitat"] = {k: v for k, v in body["habitat"].items() if k in ("rainTicks", "foodNeeded", "cycle")}
        return {**view, "self": brief, "sustained_capture": True}
