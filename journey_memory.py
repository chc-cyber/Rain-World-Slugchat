"""Witness room and tunnel transitions and retain the scoped route graph."""

import json
import os
from dataclasses import dataclass
from heapq import heappop, heappush
from itertools import count, islice
from actor_session import ActorSessionIdentity, actor_goal_profile
from advanced_movement import exit_footing
from threat_state import emergency_danger, escape_summary


def portal_key(mark):
    return f"{mark['tileX']},{mark['tileY']}"


def route_search(start, moves, key, *, budget=None):
    """Walk cheapest ingress-aware paths, letting each caller admit and price its legs."""
    sequence = count(1)
    pending, best = [(0, 0, start, ())], {key(start, ()): 0}
    for _ in islice(count(), budget):
        if not pending:
            return
        score, order, node, legs = heappop(pending)
        if score != best[key(node, legs)]:
            continue
        yield score, order, node, legs
        for leg, cost in moves(node, legs):
            successor = leg.destination
            path = (*legs, leg)
            visit = key(successor, path)
            score_at_exit = score + cost * (1 + leg.transfer_weight)
            if score_at_exit < best.get(visit, float("inf")):
                best[visit] = score_at_exit
                heappush(pending, (score_at_exit, next(sequence), successor, path))


def breath_recovery(state):
    """Follow the in-game air budget and last verified surface approach."""
    if not state.get("breathSurfacing") or emergency_danger(state):
        return None
    route_x = state.get("airRouteX")
    shift = route_x - state["x"] if route_x is not None else 0
    return "surface_for_air", {"frames": 6, "x": int(shift > 7) - int(shift < -7),
                               "y": int(abs(shift) <= 12), "jump": False}


@dataclass(frozen=True)
class RouteNode:
    room: str
    ingress: str | None = None
    footing: tuple | None = None


_TRANSFER_WEIGHTS = {"confirmed": 0., "same_ingress": .1, "other_footing": .25,
                     "unknown": .35, "other_ingress": 1.}


_EXIT_SOURCE_STRENGTH = {"seen": 0, "arrival_inference": 1, "carried": 2, "traversed": 3}


_LINK_SOURCES = ("arrival_inference", "carried", "traversed")


@dataclass(frozen=True)
class RouteLeg:
    """A directed room link and the evidence for using it from this arrival."""

    room: str
    exit: str
    destination: RouteNode
    source: str
    transfer: str

    @property
    def transfer_weight(self) -> float:
        return _TRANSFER_WEIGHTS[self.transfer]


def room_crossing(state):
    entry, arrival = state.get("ownEntry"), state.get("ownArrival")
    if (entry and arrival and entry.get("kind") in (None, "exit") and arrival.get("kind") in (None, "exit")
            and entry.get("id") == arrival.get("id")
            and entry["room"] != arrival["room"] == state["room"]
            and entry["tick"] < arrival["tick"] <= state["tick"]):
        receipt = entry.get("id")
        if (type(receipt) is int and receipt > 0 or receipt is None and
                entry.get("kind") is None and arrival.get("kind") is None):
            return entry, arrival


def shelter_food_shortfall(state):
    """Return the current native food deficit once a free actor is in a shelter."""
    habitat = state.get("habitat") or {}
    food, needed = state.get("food"), habitat.get("foodNeeded")
    if (state.get("status") == "ready" and state.get("room") and habitat.get("shelter")
            and not state.get("carried") and type(food) is int and type(needed) is int and food < needed):
        return {"room": state["room"], "food": food, "foodNeeded": needed, "foodMissing": needed - food}


class RoomTransferWitness:
    """Label the latest room change using evidence from this role's snapshots."""

    def __init__(self):
        self.scope = self.pid = self.room = self.tick = self.receipt = None
        self.was_carried = False

    def observe(self, state, pid=None):
        scope = state.get("slot"), state.get("storySession")
        tick, room = state.get("tick"), state.get("room")
        if type(tick) is not int:
            return
        if (scope != self.scope or pid and self.pid and self.pid != pid
                or self.tick is not None and tick + 120 < self.tick):
            self.scope, self.room, self.tick, self.receipt = scope, None, None, None
            self.was_carried = False
        self.pid = pid or self.pid
        if not room or self.tick is not None and tick < self.tick:
            return
        previous = self.room
        changed = previous is not None and previous != room
        if changed or self.receipt is None:
            native = room_crossing(state)
            if native and changed and (native[0]["room"] != previous or native[1]["tick"] < self.tick):
                native = None
            if native:
                entry, arrival = native
                mode = passage_mode(entry, arrival)
                receipt = {"mode": mode, "from": entry["room"], "to": room, "tick": arrival["tick"],
                           "evidence": "native_passage"}
                if entry.get("id"):
                    receipt["passageId"] = entry["id"]
                if mode == "active" and entry.get("action"):
                    receipt["actionId"] = entry["action"]
                self.receipt = receipt
            elif changed:
                carried = self.was_carried and state.get("carried") is True
                self.receipt = {"mode": "carried" if carried else "unconfirmed", "from": previous, "to": room,
                                "tick": tick, "evidence": "carried_room_change" if carried else "room_observation"}
        self.room, self.tick = room, tick
        self.was_carried = state.get("carried") is True
        return self.receipt


def tunnel_crossing(state):
    entry, arrival = state.get("ownTunnelEntry"), state.get("ownTunnelArrival")
    if (entry and arrival and entry.get("kind") == arrival.get("kind") == "tunnel"
            and all(type(row.get("id")) is int and row["id"] > 0 for row in (entry, arrival))
            and entry["id"] == arrival["id"]
            and not entry.get("carried") and not arrival.get("carried")
            and entry["room"] == arrival["room"] == state["room"]
            and all(type(row.get("tick")) is int for row in (entry, arrival, state))
            and all(type(row.get(axis)) is int for row in (entry, arrival) for axis in ("tileX", "tileY"))
            and entry["tick"] < arrival["tick"] <= state["tick"]):
        return entry, arrival


def passage_mode(entry, arrival):
    if entry.get("carried") or arrival.get("carried"):
        return "carried"
    inward = inward_input(entry)
    return "active" if entry.get("carried") is False and inward else "unconfirmed"


def inward_input(entry):
    return sum((entry.get("input" + axis) or 0) * (entry.get("inward" + axis) or 0) for axis in ("X", "Y")) > 0


def directed_crossing(state):
    crossing = room_crossing(state)
    if crossing and passage_mode(*crossing) == "active":
        return crossing


def passage_action(entry, issued, sampled):
    """Attribute a native passage to this leg's applied movement."""
    if not entry.get("id"):
        return None
    tick = entry["tick"]
    if action := entry.get("action"):
        return action if action in issued and issued[action] <= tick else None
    # Some shortcuts take the actor on momentum after the input lease ends.
    x, y = entry["tileX"] * 20 + 10, entry["tileY"] * 20 + 10
    for action, sampled_tick, sx, sy in reversed(sampled):
        if (action in issued and issued[action] <= sampled_tick <= tick <= sampled_tick + 10
                and abs(x - sx) <= 24 and abs(y - sy) <= 24):
            return action


def native_inward_entry(entry, action):
    return (bool(action) and entry.get("action") == action and not entry.get("carried")
            and inward_input(entry))


def path_failure(state, room, target, *, motion=None, passages=(), tunnels=(), goal=None,
                 reason=None, support=None, transfer=None):
    """Bounded summary of the last navigation leg and its native receipts."""
    summary = {"leg": [room, target]} if target is not None else {"leg": [room]}
    if goal is not None:
        summary["target"] = goal
        summary["reason"] = reason
    if support:
        posture, x, y = support
        summary["support"] = [room, f"{x},{y}", posture]
    if transfer:
        summary["blockedTransfer"] = transfer
    if state and state.get("room") and state.get("x") is not None and state.get("y") is not None:
        at = [state["room"], f"{int(state['x'] // 20)},{int(state['y'] // 20)}"]
        posture = state.get("animation")
        if posture in (None, "None"):
            posture = state.get("bodyMode")
        if posture not in (None, "None", "Default"):
            at.append(posture)
        summary["at"] = at
    if motion:
        summary["move"] = motion
    if escape := escape_summary(state):
        summary["escape"] = escape
    if passages:
        entry, arrival = passages[-1]["entry"], passages[-1]["arrival"]
        summary["cross"] = [entry["room"], portal_key(entry), arrival["room"], portal_key(arrival)]
    if tunnels:
        entry, arrival = tunnels[-1]["entry"], tunnels[-1]["arrival"]
        keys = [entry["room"], portal_key(entry), portal_key(arrival)]
        count = sum([trip["entry"]["room"], portal_key(trip["entry"]), portal_key(trip["arrival"])] == keys
                    for trip in tunnels)
        summary["tunnel"] = [*keys, count]
    return summary


def route_node(state):
    crossing = directed_crossing(state)
    return RouteNode(state["room"], portal_key(crossing[1]) if crossing else None, exit_footing(state))


def same_footing(left, right):
    if left is None or right is None:
        return False
    phase, x, y = left
    other_phase, other_x, other_y = right
    span = 2 if phase in ("floor", "crawl") else 0
    return phase == other_phase and abs(x - other_x) <= span and y == other_y


@dataclass(frozen=True)
class TransferStart:
    scope: tuple
    arrival_tick: int
    footing_tick: int
    node: RouteNode


class MapMemory:
    def __init__(self, path, identity):
        actor = ActorSessionIdentity.from_actor(identity)
        if actor is not None and not actor.persistent:
            path = None
        self.path = path
        self.data = json.loads(path.read_text(encoding="utf-8")) if path and path.exists() else {}
        if self.data and self.data.get("identity") != identity:
            raise ValueError("Map belongs to another campaign or player")
        self.data.setdefault("identity", identity)
        self.rooms = self.data.setdefault("rooms", {})
        self.repair_tunnel_arrivals()
        self.transfer_start = None
        self.interrupted_arrival = None

    def is_tunnel_mouth(self, room, mouth):
        if not isinstance(room, str) or not isinstance(mouth, str):
            return False
        tunnels = self.rooms.get(room, {}).get("tunnels", {})
        return mouth in tunnels or any(link.get("arrivedAt") == mouth for link in tunnels.values())

    def _stored_arrival(self, room, mouth, edge):
        arrival, destination = edge.get("arrivedAt"), edge.get("to")
        if not isinstance(arrival, str) or not arrival:
            return None
        if not self.is_tunnel_mouth(destination, arrival):
            return arrival
        # A legacy landing can be repaired only by a matching passage from this exit.
        transfers = self.rooms.get(room, {}).get("transfers", {})
        witnessed = {sample["arrivedAt"] for samples in transfers.values() for sample in samples
                     if sample.get("exit") == mouth and sample.get("to") == destination
                     and isinstance(sample.get("arrivedAt"), str) and sample["arrivedAt"]
                     and not self.is_tunnel_mouth(destination, sample["arrivedAt"])}
        return witnessed.pop() if len(witnessed) == 1 else None

    def repair_tunnel_arrivals(self):
        """Earlier logs could overwrite a cross-room landing with a room tunnel."""
        for room, info in self.rooms.items():
            for mouth, edge in info.get("exits", {}).items():
                old_arrival = edge.get("arrivedAt")
                arrival = self._stored_arrival(room, mouth, edge)
                if old_arrival == arrival:
                    continue
                if arrival:
                    edge["arrivedAt"] = arrival
                else:
                    edge.pop("arrivedAt")

    def _crosses_exit(self, crossing):
        if crossing:
            entry, arrival = crossing
            return not (self.is_tunnel_mouth(entry["room"], portal_key(entry)) or
                        self.is_tunnel_mouth(arrival["room"], portal_key(arrival)))
        return False

    def observe(self, state):
        room, habitat = state["room"], state["habitat"]
        identity = actor_goal_profile(state)
        if state.get("sessionMode") == "sandbox":
            if identity is None or self.path or identity != self.data["identity"]:
                raise ValueError("Observation belongs to another sandbox or player")
        elif identity is not None and identity != self.data["identity"]:
            raise ValueError("Observation belongs to another campaign, save, or player")
        before = json.dumps(self.rooms.get(room), sort_keys=True)
        info = self.rooms.setdefault(room, {"exits": {}})
        info.update(shelter=habitat["shelter"], gate=habitat["gate"])
        if habitat.get("cycle") is not None:
            info["lastSeenCycle"] = habitat["cycle"]
        for mark in habitat["visible"]:
            if mark["kind"] == "tunnel":
                info.setdefault("tunnels", {}).setdefault(portal_key(mark), {})
            elif mark["kind"] == "exit":
                info["exits"].setdefault(portal_key(mark), {"source": "seen"})
        if passage := tunnel_crossing(state):
            entry, arrival = passage
            info.setdefault("tunnels", {})[portal_key(entry)] = {"arrivedAt": portal_key(arrival)}
        for fact in state.get("roomMemory") or []:
            if (fact.get("room") != room or fact.get("kind") != "exit" or not isinstance(fact.get("to"), str)
                    or not fact["to"]
                    or fact["to"] == room or fact.get("source") not in _LINK_SOURCES
                    or not all(type(fact.get(axis)) is int for axis in ("x", "y"))):
                continue
            mouth = f"{fact['x']},{fact['y']}"
            if self.is_tunnel_mouth(room, mouth):
                continue
            edge = {"to": fact["to"], "source": fact["source"]}
            if all(type(fact.get(axis)) is int for axis in ("arrivalX", "arrivalY")):
                arrived_at = f"{fact['arrivalX']},{fact['arrivalY']}"
                if self.is_tunnel_mouth(fact["to"], arrived_at):
                    continue
                edge["arrivedAt"] = arrived_at
            self.learn_exit(info["exits"], mouth, edge, cached=True)
        changed_edge = False
        if self._crosses_exit(passage := room_crossing(state)):
            entry, arrival = passage
            origin = self.rooms.setdefault(entry["room"], {"exits": {}})
            edge = {"to": room, "source": "carried" if entry.get("carried") or arrival.get("carried") else "traversed",
                    "arrivedAt": portal_key(arrival)}
            exits = origin["exits"]
            changed_edge = self.learn_exit(exits, portal_key(entry), edge)
            reverse = info["exits"].get(portal_key(arrival), {})
            if not reverse.get("to"):
                info["exits"][portal_key(arrival)] = {"to": entry["room"], "source": "arrival_inference",
                                                       "arrivedAt": portal_key(entry)}
        changed_transfer = self.observe_transfer(state)
        if self.path and (changed_edge or changed_transfer or before != json.dumps(info, sort_keys=True)):
            self.path.parent.mkdir(parents=True, exist_ok=True)
            tmp = self.path.with_suffix(f".{os.getpid()}.tmp")
            tmp.write_text(json.dumps(self.data, ensure_ascii=False, indent=2), encoding="utf-8")
            tmp.replace(self.path)

    def interrupt_transfer(self):
        if self.transfer_start:
            self.interrupted_arrival = self.transfer_start.scope, self.transfer_start.arrival_tick
        self.transfer_start = None

    def observe_transfer(self, state):
        habitat = state["habitat"]
        identity = story_identity(state)
        scope = state.get("storySession"), habitat.get("cycle")
        crossing = directed_crossing(state)
        if (identity != self.data["identity"] or None in scope or state.get("qaStartRoom")
                or state.get("carried") or emergency_danger(state)
                or state.get("status", "ready") != "ready"):
            self.interrupt_transfer()
            if crossing and None not in scope:
                self.interrupted_arrival = scope, crossing[1]["tick"]
            return False
        if not self._crosses_exit(crossing):
            if crossing:
                self.interrupt_transfer()
                self.interrupted_arrival = scope, crossing[1]["tick"]
            if self.transfer_start and (self.transfer_start.scope != scope
                                        or self.transfer_start.node.room != state["room"]):
                self.transfer_start = None
            return False

        entry, arrival = crossing
        previous = self.transfer_start
        arrival_id = scope, arrival["tick"]
        changed = False
        if previous and (previous.scope, previous.arrival_tick) != arrival_id:
            self.transfer_start = None
            if (previous.scope == scope and previous.node.room == entry["room"]
                    and previous.arrival_tick <= previous.footing_tick < entry["tick"]):
                changed = self.learn_transfer(previous.node, portal_key(entry), arrival)
        if self.transfer_start is None and arrival_id != self.interrupted_arrival:
            node = route_node(state)
            if node.footing:
                self.transfer_start = TransferStart(scope, arrival["tick"], state["tick"], node)
        return changed

    def learn_transfer(self, node, mouth, arrival):
        recorded = self.rooms[node.room].setdefault("transfers", {}).setdefault(node.ingress, [])
        sample = {"footing": list(node.footing), "exit": mouth, "to": arrival["room"],
                  "arrivedAt": portal_key(arrival)}
        if sample in recorded:
            return False
        recorded.append(sample)
        del recorded[:-32]
        return True

    def _route_edge(self, node, mouth):
        edge = self.rooms.get(node.room, {}).get("exits", {}).get(mouth, {})
        room = edge.get("to")
        if (isinstance(room, str) and room and room != node.room and not self.is_tunnel_mouth(node.room, mouth)
                and (edge.get("source") is None or edge["source"] in _LINK_SOURCES)):
            return edge

    def _route_destination(self, node, mouth, edge):
        arrival = self._stored_arrival(node.room, mouth, edge) if edge.get("source") == "traversed" else None
        return RouteNode(edge["to"], arrival)

    def next_node(self, node, mouth):
        if edge := self._route_edge(node, mouth):
            return self._route_destination(node, mouth, edge)

    def route_leg(self, node: RouteNode, mouth: str) -> RouteLeg | None:
        if edge := self._route_edge(node, mouth):
            destination = self._route_destination(node, mouth, edge)
            return RouteLeg(node.room, mouth, destination, edge.get("source") or "legacy",
                            self._transfer_evidence(node, mouth, destination))

    def transfer_evidence(self, node, mouth):
        leg = self.route_leg(node, mouth)
        return leg.transfer if leg else "unknown"

    def _transfer_evidence(self, node, mouth, destination):
        if node.ingress is None or destination.ingress is None or self.is_tunnel_mouth(node.room, node.ingress):
            return "unknown"
        known = self.rooms.get(node.room, {})
        status = "unknown"
        for ingress, samples in known.get("transfers", {}).items():
            if self.is_tunnel_mouth(node.room, ingress):
                continue
            for sample in samples:
                if (sample.get("exit"), sample.get("to"), sample.get("arrivedAt")) != (
                        mouth, destination.room, destination.ingress):
                    continue
                if ingress == node.ingress:
                    if node.footing is None:
                        return "same_ingress"
                    footing = sample.get("footing")
                    if (not isinstance(footing, (list, tuple)) or len(footing) != 3
                            or type(footing[1]) is not int or type(footing[2]) is not int):
                        continue
                    if same_footing(node.footing, footing):
                        return "confirmed"
                    status = "other_footing"
                elif status == "unknown":
                    status = "other_ingress"
        return status

    @staticmethod
    def learn_exit(exits, key, edge, *, cached=False):
        previous = exits.get(key, {})
        old = _EXIT_SOURCE_STRENGTH.get(previous.get("source"), -1)
        new = _EXIT_SOURCE_STRENGTH.get(edge["source"], -1)
        if previous == edge or old > new:
            return False
        if cached and old == new and previous.get("to"):
            if previous["to"] != edge["to"] or previous.get("arrivedAt"):
                return False
        exits[key] = edge
        return True

    def home_exit(self, start, shelter=None, excluded=(), *, start_node=None):
        route = self.home_route(start, shelter, excluded, start_node=start_node)
        return route[0] if route else None

    def home_route(self, start, shelter=None, excluded=(), *, edge_cost=None, start_node=None,
                   first_excluded=(), context_cost=None):
        start_node = start_node or RouteNode(start)
        if start_node.room != start:
            raise ValueError("Route node belongs to another origin room")

        def moves(node, route):
            room = node.room
            for key in self.rooms.get(room, {}).get("exits", {}):
                # A round trip without a witnessed arrival mouth is not evidence
                # of a new approach to an exit unavailable at the current pose.
                same_unknown_arrival = room == start and node.ingress is None
                if (room, key) in excluded or (not route or same_unknown_arrival) and (room, key) in first_excluded:
                    continue
                connection = self.route_leg(node, key)
                if connection is None or connection.destination.room not in self.rooms:
                    continue
                successor = connection.destination
                if context_cost:
                    ticks = context_cost(node, key, successor, not route)
                else:
                    ticks = edge_cost(room, key, successor.room) if edge_cost else 1
                yield connection, ticks

        for _, _, node, legs in route_search(start_node, moves, lambda node, _: node):
            reached = node.room == shelter if shelter else self.rooms.get(node.room, {}).get("shelter")
            if reached:
                return tuple(leg.exit for leg in legs)
        return None


RETRYABLE_INPUT = {"stale_observation", "transition", "paused", "stunned", "dead", "no_p2", "breath_recovery_active",
                   "beam_exit_occupied", "route_hazard_blocked", "continuous_input_unavailable"}


def story_identity(state):
    identity = ActorSessionIdentity.from_observation(state)
    return identity.actor if identity is not None and identity.persistent else None
