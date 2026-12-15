"""Keep native encounter delivery running while the resident model is busy."""

import asyncio
from collections import deque
from time import monotonic_ns


class EncounterMonitor:
    def __init__(self, actor, identity, transient_errors):
        self.actor = actor
        self.identity = tuple(identity)
        self.transient_errors = transient_errors
        self.cursor = None
        self.recent = deque(maxlen=6)
        self.task = None
        self.available = False

    def start(self):
        self.task = asyncio.create_task(self.listen())

    async def stop(self, *, flush=False):
        self.task.cancel()
        await asyncio.gather(self.task, return_exceptions=True)
        if flush:
            # A terminal scene can end the main play loop before its long poll returns.
            await self.listen(polling=False)

    async def read(self, seconds):
        page = await self.actor.call("encounter_events", cursor=self.cursor, seconds=seconds)
        self.available = page.get("status") == "observed" and tuple(page["actor"]) == self.identity
        if not self.available:
            return False
        if page.get("reason") == "encounter_cursor_scope_changed":
            self.recent.clear()
        self.cursor = page["cursor"]
        for row in page["events"]:
            self.actor.emit("encounter_received", receivedNs=monotonic_ns(), frequency=page["frequency"],
                            cursor=self.cursor, eventRow=row)
            self.record(row)
        return page.get("more", False)

    def record(self, row):
        self.recent.append(encounter_summary(row))

    async def listen(self, *, polling=True):
        more = True
        while polling or more:
            try:
                more = await self.read(6 if polling else 0)
            except self.transient_errors as error:
                self.actor.emit("encounter_read_unavailable", reason=type(error).__name__)
                if not polling:
                    return
                await asyncio.sleep(1)
                continue
            if polling and not self.available:
                # Settlement or seat assignment can temporarily have no authenticated actor.
                await asyncio.sleep(.25)


def encounter_summary(row):
    result = {key: row[key] for key in ("seq", "kind", "storySession", "tick", "room", "evidence", "responseTicks",
                                        "reason", "threatId", "distance", "distanceGain", "goalId", "goalKind", "goalTarget")
              if key in row}
    for key, fields in (("danger", ("reason", "creature", "creatureId", "blocksRoute")),
                        ("routeHazard", ("kind", "tileX", "tileY", "creatureId", "airborne", "finishAirborneEdge")),
                        ("appliedInput", ("source", "reason", "x", "y", "jump", "toss", "pickup"))):
        if values := row.get(key):
            result[key] = {field: values[field] for field in fields if field in values}
    if row.get("actorX") is not None and row.get("actorY") is not None:
        result["actorTile"] = [int(row["actorX"] // 20), int(row["actorY"] // 20)]
        foe = row.get("danger") or {}
        if foe.get("visible") and foe.get("x") is not None and foe.get("y") is not None:
            result["danger"]["offsetTiles"] = [round((foe["x"] - row["actorX"]) / 20, 1),
                                               round((foe["y"] - row["actorY"]) / 20, 1)]
    if grip := (row.get("capture") or {}).get("self"):
        result["captor"] = grip.get("captorId") or grip.get("creature")
    return result
