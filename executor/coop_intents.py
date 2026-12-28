"""Translate six-tool cooperation choices into native dialogue and meeting requests."""

from context.dialogue_audience import delivered, heard_by


COOP_INTENTS = ("follow", "wait", "rendezvous")


def scoped_speech(messages, state):
    story, slot = state.get("storySession"), state.get("slot")
    return [row for row in messages if row.get("storySession") in (None, story)
            and type(row.get("id")) is int and row["id"] > 0
            and (row.get("speaker") == slot or heard_by(row, slot) or
                 state.get("unifiedChat") and type(row.get("wake")) is bool)]


def incoming_speech(messages, state):
    rows = scoped_speech(messages, state)
    slot = state["slot"]
    replied = {row.get("replyTo") for row in rows if row.get("speaker") == slot and (state.get("unifiedChat") or delivered(row))}
    return sorted((row for row in rows if row.get("speaker") != slot and row["id"] not in replied
                   and (not state.get("unifiedChat") or row.get("wake") is True)),
                  key=lambda row: row["id"])


async def role_history(game, state):
    if state.get("unifiedChat"):
        reply = await game.request("chat_read", chatStorySession=state["storySession"], after=0)
    else:
        reply = await game.request("role_inbox", after=0, enabled=False)
    if reply.get("actorSlot", state["slot"]) != state["slot"]:
        raise ValueError("menu_actor_assignment_changed")
    return scoped_speech(reply["messages"], state)


def meeting_platform(state):
    """Suggest a locally observed platform. Native authority rechecks both views."""
    if state.get("room") != state.get("viewRoom"):
        return None
    habitat = state.get("habitat") or {}
    x, y = habitat.get("tileX"), habitat.get("tileY")
    if type(x) is not int or type(y) is not int:
        return None
    terrain = habitat.get("supportTerrain") or {}
    if terrain.get("rows"):
        rows, left, top = terrain["rows"], terrain.get("minX"), terrain.get("maxY")
    else:
        rows, left, top = habitat.get("tiles") or (), x - 12, y + 7
    if type(left) is not int or type(top) is not int:
        return None
    points = []
    for row in range(1, len(rows) - 1):
        above, current, below = rows[row - 1:row + 2]
        if not all(isinstance(line, str) for line in (above, current, below)):
            continue
        for col in range(3, min(len(above), len(current), len(below)) - 3):
            stripe = slice(col - 3, col + 4)
            if above[stripe] == current[stripe] == "......." and set(below[stripe]) <= {"#", "="}:
                points.append((left + col, top - row))
    return min(points, key=lambda p: (abs(p[0] - x) + abs(p[1] - y), p), default=None)


def coop_choices(state, messages, *, meeting_tile=None):
    if state.get("viewRoom") != state.get("room") or not state.get("room"):
        return []
    slot = state.get("slot")
    peers = {peer["slot"]: peer for peer in state.get("peers") or () if peer.get("audible") is True
             and peer.get("slot") in (1, 2, 3, 4) and peer["slot"] != slot}
    meeting = state.get("rendezvous") or {}
    can_meet = state.get("rendezvousSupported") is True
    # Legacy bridges expose only the global flag. Once per-seat authority
    # is present, another AI's approval cannot make a human a signatory.
    scoped = any(peer.get("rendezvousEligible") is not None for peer in peers.values())
    platform = (meeting_tile or meeting_platform(state)) if can_meet and peers else None
    choices = []
    for peer in sorted(peers):
        address = {"target": f"P{peer}", "peerSlot": peer}
        requests = [line for line in messages if line.get("speaker") == peer and line.get("room") == state["room"]
                    and heard_by(line, slot) and 0 <= state["tick"] - line.get("tick", -1) <= 800]
        for kind in ("follow", "wait"):
            agreement = next((line for line in reversed(requests) if line.get("requestedIntent") == kind), None)
            choices.append({**address, "kind": kind, "coopOperation": "accept" if agreement else "select",
                            **({"replyTo": agreement["id"]} if agreement else {})})
        if not can_meet or scoped and peers[peer].get("rendezvousEligible") is not True:
            continue
        if meeting.get("status") == "proposed" and meeting.get("proposerSlot") == peer and (
                meeting.get("storySession"), meeting.get("room")) == (state["storySession"], state["room"]):
            choices.append({**address, "kind": "rendezvous", "coopOperation": "accept", "replyTo": meeting["id"]})
        elif platform:
            choices.append({**address, "kind": "rendezvous", "coopOperation": "propose",
                            "tileX": platform[0], "tileY": platform[1]})
    return choices


async def request_coop_intent(game, state, selected):
    kind, peer, action = selected["kind"], selected.get("peerSlot", 0), selected["coopOperation"]
    guard = {key: state.get(key) for key in ("epoch", "actionRevision", "dangerGeneration")}
    try:
        if kind == "rendezvous":
            if action == "accept":
                op, request = "rendezvous_accept", {"replyTo": selected["replyTo"]}
            else:
                op, request = "rendezvous_propose", {"target": peer, "rendezvousX": selected["tileX"],
                                                     "rendezvousY": selected["tileY"]}
            reply = await game.request(op, **guard, tick=state["tick"], **request)
        elif action == "accept":
            reply = await game.request("accept_agreement", **guard, replyTo=selected["replyTo"], decision=kind)
        else:
            reply = await game.request("role_intent", **guard, decision=kind, target=peer,
                                       slot=state["slot"], chatStorySession=state["storySession"],
                                       mode=state.get("sessionMode") or "story",
                                       expectedSandboxSessionId=state.get("sandboxSessionId"))
    except ValueError as error:
        return {"status": "rejected", "reason": str(error)}
    return {"status": "proposed" if action == "propose" else "accepted", "intentKind": kind,
            **({"target": f"P{peer}"} if peer else {}),
            **({"reason": "awaiting_teammate_agreement"} if action == "propose" else {}),
            **{key: reply[key] for key in ("id", "agreement", "rendezvous", "speech") if key in reply}}


async def release_agreement(game, state):
    """SelectRoleIntent clears this seat's native movement and advances the agreement revision."""
    reply = await request_coop_intent(game, state, {"kind": "manual", "coopOperation": "select"})
    if reply["status"] != "accepted":
        return None, reply["reason"]
    agreement = reply.get("agreement") or {}
    revision = agreement.get("revision")
    if (type(revision) is not int or revision != reply.get("id")
            or revision != state["actionRevision"] + 1 or agreement.get("intent") != "manual"
            or agreement.get("teammateSlot") != 0 or type(agreement.get("tick")) is not int
            or agreement["tick"] < state["tick"]
            or any(agreement.get(k) != state.get(k) for k in ("epoch", "dangerGeneration"))):
        return None, "manual_release_unconfirmed"
    return agreement, None
