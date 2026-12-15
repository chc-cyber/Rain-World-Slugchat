"""Bound only decision reads. Motion, danger and incident processing keep polling."""
import asyncio
from time import monotonic

from threat_state import danger_level


def pending_decision(state):
    if not isinstance(state, dict):
        return False
    habitat = state.get("habitat") or {}
    if (state.get("status") != "ready"
            or danger_level(state) in ("caution", "emergency")
            or state.get("rainCritical") or state.get("carried")
            or habitat.get("campaign") and type(habitat.get("rainTicks")) is int and habitat["rainTicks"] < 2200):
        return False
    # With no observed portal, a pending frontier may be the only way out.
    portals = [m for m in habitat.get("visible") or () if m.get("kind") in ("exit", "tunnel")]
    pending = (habitat.get("exitsPending") or not portals and habitat.get("plannerPending")
               or any((m.get("primitivePlan") or {}).get("reason") == "waiting_for_planner" for m in portals))
    return pending and (
        state.get("tick", 0) - habitat.get("plannerSince", state.get("tick", 0)) < 12)


async def decision_read(read):
    deadline = monotonic() + .35
    while True:
        reply = await read()
        if not isinstance(reply, dict):
            return reply
        state = reply.get("state", reply)
        if not pending_decision(state) or monotonic() >= deadline:
            return reply
        await asyncio.sleep(.025)
