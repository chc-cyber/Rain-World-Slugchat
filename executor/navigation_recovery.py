"""Bounded native navigation retries within one goal."""
from math import dist, isfinite

from support_graph import PRIMITIVES, navigation_terrain, pair


RECOVERABLE_NAV_REASONS = frozenset({
    "primitive_timeout", "no_native_launch", "trajectory_deviation", "jump_returned_to_takeoff", "jump_landed_before_capture",
    "corridor_beam_capture_missed", "same_column_launch_stalled", "beam_takeoff_no_progress", "beam_takeoff_alignment_obstructed", "beam_takeoff_trajectory_unreachable",
    "beam_takeoff_alignment_stalled", "native_replan_limit", "climb_beam_stalled",
})


def recovery_point(state):
    habitat = state.get("habitat") or {}
    if any(type(habitat.get(k)) is not int for k in ("tileX", "tileY")):
        return None
    terrain = navigation_terrain(state)
    if terrain is None or not all(type(state.get(k)) in (int, float) and isfinite(state[k]) for k in ("footX", "footY")):
        return None
    x, y = int(state["footX"] // 20), int(state["footY"] // 20)
    candidates = []
    for dx in range(-5, 6):
        for dy in range(-5, 6):
            distance = dx * dx + dy * dy
            if not 4 <= distance <= 25:
                continue
            tx, ty = x + dx, y + dy
            if tx < 0 or ty < 0:
                continue
            if terrain.supported(tx, ty):
                rank = 0
            elif terrain.vertical_beam(tx, ty) or terrain.horizontal_beam(tx, ty):
                rank = 1
            else:
                continue
            candidates.append((rank, distance, abs(dy), tx, ty))
    if candidates:
        *_, tx, ty = min(candidates)
        return {"kind": "point", "room": state["room"], "x": tx, "y": ty}


class LocalNavigationRecovery:
    def __init__(self):
        self.edges = {}
        self.positions = {}
        self.attempts = []
        self.resigns = 0
        self.repositioned = False

    def record_failure(self, state, scope, receipt):
        step = receipt.get("failedStep")
        if (not isinstance(step, dict) or step.get("kind") not in PRIMITIVES
                or not pair(step.get("takeoffTile")) or not pair(step.get("landingTile"))):
            return False
        edge = {k: step[k] for k in ("kind", "takeoffTile", "landingTile")}
        edges = self.edges.setdefault(scope, [])
        if edge not in edges:
            edges.append(edge)
        if all(type(state.get(k)) in (float, int) and isfinite(state[k]) for k in ("x", "y")):
            self.positions.setdefault(scope, []).append((state["x"], state["y"]))
        return True

    def stationary(self, scope):
        positions = self.positions.get(scope, ())
        return len(positions) >= 2 and dist(positions[-2], positions[-1]) < 30

    def note(self, state, stage, target, reason, **details):
        self.attempts.append({"room": state["room"], "epoch": state["epoch"], "tick": state["tick"],
                              "stage": stage, "target": target, "reason": reason, **details})

    def evidence(self):
        return {"recoveryAttempts": self.attempts, "failedEdges": [
            {"room": room, "epoch": epoch, "target": target, **edge}
            for (room, epoch, target), edges in self.edges.items() for edge in edges]}
