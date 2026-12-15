"""Stabilize reported reachability without retaining waypoints or authorizing input."""

from dataclasses import dataclass


@dataclass
class Assessment:
    stable: str
    last_tick: int
    pending: str | None = None
    since: int = 0

    def observe(self, value, tick):
        if tick > self.last_tick:
            self.last_tick = tick
            if value == self.stable:
                self.pending = None
            elif self.pending != value:
                self.pending, self.since = value, tick
            elif tick - self.since >= 3:
                self.stable, self.pending = value, None
        return self.stable


class RouteAssessments:
    def __init__(self):
        self.scope = None
        self.marks = {}
        self.tick = -1

    def observe(self, frame, pid):
        room, tick = frame.get("room"), frame.get("tick")
        habitat = frame.get("habitat") or {}
        scope = (pid, habitat.get("campaign"), habitat.get("saveSlot"), habitat.get("seed"),
                 frame.get("storySession"), frame.get("slot"), room, frame.get("epoch"), frame.get("dangerGeneration"))
        if (not room or room != frame.get("viewRoom") or frame.get("status") != "ready"
                or type(tick) is not int or frame.get("carried") or frame.get("defenseActive")):
            self.marks.clear()
            self.scope = None
            return
        if self.scope != scope or tick < self.tick:
            self.marks.clear()
        self.scope, self.tick = scope, tick
        visible = {}
        for mark in habitat.get("visible") or ():
            if mark.get("kind") not in ("exit", "tunnel"):
                continue
            key = mark["kind"], mark.get("tileX"), mark.get("tileY")
            plan = mark.get("primitivePlan") or {}
            current = "complete" if plan.get("status") == "complete" else "unresolved"
            if current != "complete":
                self.marks.pop(key, None)
                mark["routeAssessment"] = current
                continue  # Missing native plans cannot inherit old successful geometry.
            entry = self.marks.get(key) or Assessment(current, tick)
            mark["routeAssessment"] = entry.observe(current, tick)
            visible[key] = entry
        self.marks = visible
