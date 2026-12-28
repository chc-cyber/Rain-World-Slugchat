"""Estimate shelter choices from the same actor map used for movement."""

from dataclasses import dataclass

from companion_context import witnessed_frontier_exits
from journey_memory import portal_key, route_node
from threat_state import emergency_danger, route_danger


RAIN_NEAR_TICKS = 2200


@dataclass(frozen=True)
class ShelterRoute:
    room: str
    mouths: tuple
    travel_ticks: int
    required_ticks: int
    remaining: int

    @property
    def can_attempt(self):
        return not self.mouths or self.remaining > self.travel_ticks

    def packet(self):
        return {"room": self.room, "source": "current_room" if not self.mouths else "actor_memory",
                "firstExit": self.mouths[0] if self.mouths else None,
                "travelTicks": self.travel_ticks, "requiredTicks": self.required_ticks,
                "feasible": self.remaining >= self.required_ticks, "canAttempt": self.can_attempt}


def _witnessed_link(rooms, room, mouth, link):
    if link.get("source") == "traversed":
        return True
    if link.get("source") != "arrival_inference":
        return False
    # The native matching portal from the actor's own outward journey is
    # usable as a return candidate. Its actual reverse passage still matters.
    reverse = rooms.get(link.get("to"), {}).get("exits", {}).get(link.get("arrivedAt"), {})
    return (reverse.get("source") == "traversed" and reverse.get("to") == room
            and reverse.get("arrivedAt") == mouth)


def shelter_routes(state, planner, *, usable_exit, target=None):
    habitat = state.get("habitat") or {}
    remaining, room = habitat.get("rainTicks"), state.get("room")
    if (type(remaining) is not int or not room or not habitat.get("campaign") or habitat.get("gate")
            or state.get("status") != "ready" or state.get("carried") or route_danger(state, room_wide=True)):
        return ()
    budget = planner.return_budget(state)
    reserve = budget.closing + budget.margin
    rooms = planner.memory.rooms
    routes = [ShelterRoute(room, (), 0, reserve, remaining)] if habitat.get("shelter") and target in (None, room) else []
    if state.get("viewRoom") != room:
        return tuple(routes)
    region = room.split("_", 1)[0] + "_"
    seen = {portal_key(mark) for mark in habitat.get("visible", ()) if mark.get("kind") == "exit"
            and usable_exit(state, mark)}
    seen.update(witnessed_frontier_exits(state, planner.memory, getattr(planner, "visited_frontiers", {})))
    local_blocked = planner.local_exit_blocks(state)
    local_blocked.update((room, mouth) for mouth in rooms.get(room, {}).get("exits", {}) if mouth not in seen)
    blocked = {(name, mouth) for name, facts in rooms.items() for mouth, edge in facts.get("exits", {}).items()
               if (not name.startswith(region) or not (edge.get("to") or "").startswith(region)
                   or facts.get("gate") or rooms.get(edge.get("to"), {}).get("gate")
                   or not _witnessed_link(rooms, name, mouth, edge))}
    blocked.update(key for key, count in planner.exit_failures.items() if count >= 2)
    blocked.update(key for key, until in planner.goal_cooldowns.items() if until > state["tick"])
    start = route_node(state)
    for candidate, facts in rooms.items():
        if candidate == room or target not in (None, candidate) or not candidate.startswith(region) or not facts.get("shelter"):
            continue
        route = planner.route(state, candidate, blocked, first_blocked=local_blocked, start_node=start)
        if route:
            travel = planner.travel_ticks(state, route, start_node=start)
            routes.append(ShelterRoute(candidate, route, travel, travel + reserve, remaining))
    return tuple(sorted(routes, key=lambda route: (route.required_ticks, route.room)))


def rain_advice(state, planner, *, usable_exit):
    habitat = state.get("habitat") or {}
    remaining = habitat.get("rainTicks")
    if (type(remaining) is not int or not habitat.get("campaign") or state.get("status") != "ready"
            or not state.get("room") or not {"visible", "shelter", "gate"} <= habitat.keys()):
        return None
    shelters = shelter_routes(state, planner, usable_exit=usable_exit)
    baseline = planner.return_budget(state)
    required = max(RAIN_NEAR_TICKS, shelters[0].required_ticks if shelters else baseline.required)
    follow = {"status": "available" if remaining >= required else "blocked", "requiredTicks": required}
    if remaining < required:
        follow["reason"] = "rain_critical"
    return {"remainingTicks": remaining, "follow": follow,
            "shelters": [route.packet() for route in shelters[:4]]}
