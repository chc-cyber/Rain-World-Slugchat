"""Read native primitive plans. Python does not search terrain or synthesize motion."""

from dataclasses import dataclass, field
from math import isfinite
from corridor_climb import tile_at, corridor_pose
from ledge_navigation import LocalTerrain, TILE, OPEN, LEDGE_ANIMATIONS
from support_beam import horizontal_support
from support_contacts import contact_support
from support_ground import slope_support, SLOPE
from support_water import water_support
from food_beam import VERTICAL_GRIP
from motion_profiles import stability_weight
from threat_state import creature_emergences
from threat_state import route_danger

TILE = 20
PRIMITIVES = frozenset(("Walk", "JumpTo", "PounceTo", "ClimbBeam", "DropFromBeam", "EnterPipe", "CrawlCorridor"))
SUPPORT_KINDS = DRY_SUPPORTS = frozenset(("floor", "stand", "beam", "beam_stand", "beam_hang", "crawl", "slope", "ledge"))


def pair(value):
    return tuple(value) if isinstance(value, (list, tuple)) and len(value) == 2 and all(type(n) is int for n in value) else None


@dataclass(frozen=True)
class Support:
    kind: str
    x: int
    y: int

    @property
    def point(self):
        return self.x * TILE + 10, self.y * TILE + 8

    @property
    def head(self):
        x, y = self.point
        return x, y + 17


@dataclass(frozen=True)
class Transfer:
    kind: str
    source: Support
    target: Support
    ticks: int = 1
    params: dict = field(default_factory=dict, compare=False, hash=False)

    @property
    def key(self):
        return self.kind, self.source, self.target

    @property
    def direction(self):
        return (self.target.x > self.source.x) - (self.target.x < self.source.x)


@dataclass(frozen=True)
class SupportPlan:
    target_tile: tuple
    status: str
    transfers: tuple
    exact: bool = True
    navigation: dict = field(default_factory=dict, compare=False)
    physics: dict = field(default_factory=dict, compare=False)
    cost: float = 0
    reason: str = "native_primitive_plan"


def navigation_target(state, mark):
    kind = mark.get("kind")
    target_kind = "portal" if kind in ("exit", "tunnel") else "food" if kind == "food" else "item" if kind == "item" else "point"
    result = {"kind": target_kind, "room": state["room"], "x": mark["tileX"], "y": mark["tileY"],
              "stability": state.get("stability", .5)}
    identity = mark.get("itemId") or (f"{mark['tileX']},{mark['tileY']}" if target_kind == "portal" else None)
    if identity is not None:
        result["id"] = str(identity)
    return result


def native_plan(state, mark, *, diagnostic=None):
    """Accept executable native plans, including an observed prefix toward a target."""
    diagnostic = diagnostic if diagnostic is not None else {}
    if state.get("primitiveNavigationSupported") is not True:
        diagnostic["reason"] = "native_navigation_unavailable"
        return None
    if (not isinstance(mark, dict) or state.get("status") != "ready" or not state.get("room")
            or state.get("viewRoom") != state.get("room")):
        diagnostic["reason"] = "mapping_not_ready"
        return None
    actual = next((row for row in (state.get("habitat") or {}).get("visible", ()) if row == mark), None)
    if actual is None:
        diagnostic["reason"] = "target_not_observed"
        return None
    mark = actual
    raw = mark.get("primitivePlan")
    if not isinstance(raw, dict) or not (raw.get("status") == "complete" or
            raw.get("status") == "frontier" and raw.get("reason") == "observed_frontier" and raw.get("steps")):
        diagnostic["reason"] = raw.get("reason", "native_plan_unavailable") if isinstance(raw, dict) else "native_plan_unavailable"
        if diagnostic["reason"] == "waiting_for_shelter_door":
            habitat = state.get("habitat") or {}
            if not (raw.get("status") == "waiting" and mark.get("kind") == "exit" and habitat.get("shelter")
                    and habitat.get("doorOpening") and not habitat.get("doorClosing")):
                diagnostic["reason"] = "shelter_door_wait_unconfirmed"
        return None
    physics, current_physics = raw.get("physics"), state.get("physics")
    if (not isinstance(physics, dict) or not isinstance(current_physics, dict)
            or any(type(profile.get("roomGravity")) not in (float, int)
                   or not isfinite(profile["roomGravity"]) or profile["roomGravity"] < 0
                   or any(type(value) in (int, float) and not isfinite(value) for value in profile.values())
                   for profile in (physics, current_physics))):
        diagnostic["reason"] = "invalid_physics"
        return None
    if ("capabilitySignature" in physics and "capabilitySignature" in current_physics
            and physics["capabilitySignature"] != current_physics["capabilitySignature"]):
        diagnostic["reason"] = "PhysicsShift"
        return None
    tile, rows = pair((mark.get("tileX"), mark.get("tileY"))), raw.get("steps")
    if tile is None or not isinstance(rows, list):
        diagnostic["reason"] = "invalid_native_plan"
        return None
    edges = []
    for row in rows:
        if not isinstance(row, dict) or row.get("kind") not in PRIMITIVES:
            diagnostic["reason"] = "unsupported_primitive"
            return None
        origin, destination = pair(row.get("takeoffTile")), pair(row.get("landingTile"))
        if origin is None or destination is None:
            diagnostic["reason"] = "invalid_native_plan"
            return None
        cost = row.get("cost", 1)
        if type(cost) not in (float, int) or not isfinite(cost) or cost < 0:
            diagnostic["reason"] = "invalid_native_plan"
            return None
        source = Support(row.get("fromSupport") or "floor", *origin)
        target = Support(row.get("toSupport") or "floor", *destination)
        edges.append(Transfer(row["kind"], source, target, max(1, int(cost)), dict(row)))
    diagnostic["reason"] = raw.get("reason") or "native_primitive_plan"
    return SupportPlan(tile, raw["status"], tuple(edges), exact=raw["status"] == "complete", navigation=navigation_target(state, mark),
                       physics=raw.get("physics") or {}, cost=raw.get("cost", sum(edge.ticks for edge in edges)),
                       reason=diagnostic["reason"])


def visible_portal(state, mark):
    return bool(mark and mark.get("kind") in ("exit", "tunnel") and state.get("viewRoom") == state.get("room")
                and any(portal_identity(row) == portal_identity(mark) for row in (state.get("habitat") or {}).get("visible", ())))


def portal_identity(mark):
    return (mark.get("kind"), mark.get("tileX"), mark.get("tileY")) if mark else None


def observed_marks(state):
    return (state.get("habitat") or {}).get("visible", ()) if state.get("viewRoom") == state.get("room") else ()


def plan_portal_support_route(state, mark, failed=(), *, diagnostic=None, prefer_transfers=True, search=None):
    return native_plan(state, mark, diagnostic=diagnostic) if visible_portal(state, mark) else None


def plan_food_support_route(state, item_id, failed=(), *, exact_support=None, diagnostic=None, search=None):
    mark = next((row for row in observed_marks(state) if row.get("kind") == "food" and row.get("itemId") == item_id), None)
    return native_plan(state, mark, diagnostic=diagnostic)


def point_plans(state):
    """Index supplied route endpoints; never extrapolate edges from a terrain grid."""
    seen = set()
    for mark in observed_marks(state):
        plan = native_plan(state, mark)
        if not plan:
            continue
        for i, edge in enumerate(plan.transfers):
            endpoint = edge.target
            key = (endpoint.kind, endpoint.x, endpoint.y)
            if key in seen or edge.kind == "EnterPipe":
                continue
            seen.add(key)
            target = {"kind": "point", "room": state["room"], "x": endpoint.x, "y": endpoint.y,
                      "stability": state.get("stability", .5)}
            yield endpoint, SupportPlan((endpoint.x, endpoint.y), "complete", plan.transfers[:i + 1],
                                        navigation=target, physics=plan.physics,
                                        cost=sum(step.ticks for step in plan.transfers[:i + 1]))


def plan_point_support_route(state, target, failed=()):
    tile = tuple(target[-2:])
    return next((plan for endpoint, plan in point_plans(state) if (endpoint.x, endpoint.y) == tile), None)


def plan_support_options(state, options, failed=(), *, target_tile=None, graph=None, allow_frontier=False, visited=(),
                         diagnostic=None, search=None):
    candidates = []
    for key, support, terminal in options:
        plan = plan_point_support_route(state, support, failed)
        if plan is not None:
            candidates.append((plan.cost + terminal, key, plan))
    if not candidates:
        if diagnostic is not None:
            diagnostic["reason"] = "native_plan_unavailable"
        return None
    ticks, key, plan = min(candidates, key=lambda row: row[0])
    return key, plan, int(ticks)


def staged_support_route(state, target):
    plan = plan_point_support_route(state, target)
    return ("complete", plan) if plan else ("native_plan_unavailable", None)


def plan_gate_support_route(state, direction, failed=()):
    gate = state.get("gateState") or {}
    target = pair(gate.get("targetTile"))
    if target is None or not isinstance(gate.get("primitivePlan"), dict):
        return None
    # Both values are same-frame L0 gate facts; the derived view only reuses native-plan validation.
    mark = {"kind": "gate", "tileX": target[0], "tileY": target[1], "primitivePlan": gate["primitivePlan"]}
    view = {**state, "habitat": {**state.get("habitat", {}), "visible": [*observed_marks(state), mark]}}
    return native_plan(view, mark)


class CameraTerrain(LocalTerrain):
    def __init__(self, state):
        habitat = state["habitat"]
        super().__init__(habitat)
        self.view = tuple(state.get(key) for key in ("viewLeft", "viewBottom", "viewRight", "viewTop"))
        layer = habitat.get("supportTerrain") or {}
        rows = layer.get("rows")
        if (isinstance(rows, (tuple, list)) and rows and isinstance(rows[0], str) and rows[0]
                and all(isinstance(row, str) and len(row) == len(rows[0]) for row in rows)
                and type(layer.get("minX")) is int and type(layer.get("maxY")) is int):
            self.tiles = rows
            self.x, self.y = layer["minX"] + 12, layer["maxY"] - 7
            self.beam_floors.update(tuple(point) for point in layer.get("beamFloors") or ())
        self.horizontal_beams = self._overlay(layer, "horizontalBeams")
        self.vertical_beams = self._overlay(layer, "verticalBeams")
        self.slopes = {(x, y): direction for x, y, direction in layer.get("slopes") or ()}
        self.hazards = self._overlay(layer, "wormGrass") or set()
        self.surface = self._overlay(layer, "waterSurface") or set()
        if any(layer.get(flag) for flag in ("waterInverted", "waterLethal", "waterBrine")):
            self.surface.clear()
        self.tick = state.get("tick")
        self.stability = stability_weight(state)
        self.emergences = creature_emergences(state, predators=True) if state.get("viewRoom") == state.get("room") else ()

    def tile(self, x, y):
        left, bottom, right, top = self.view
        if None not in self.view and not (left <= x * TILE + 10 < right and bottom <= y * TILE + 10 < top):
            return "?"
        return "!" if (x, y) in self.hazards else super().tile(x, y)

    @staticmethod
    def _overlay(layer, key):
        return {tuple(point) for point in layer.get(key) or ()} if key in layer else None

    def horizontal_beam(self, x, y):
        tile = self.tile(x, y)
        if tile not in OPEN | {"="}:
            return False
        if self.horizontal_beams is not None:
            return (x, y) in self.horizontal_beams
        return tile == "-" or tile == "|" and self.tile(x - 1, y) == self.tile(x + 1, y) == "-"

    def vertical_beam(self, x, y):
        tile = self.tile(x, y)
        return tile in OPEN | {"="} and (tile == "|" if self.vertical_beams is None else (x, y) in self.vertical_beams)

    def slope(self, x, y):
        return self.slopes.get((x, y))

    def water_surface(self, x, y):
        return (x, y) in self.surface and self.tile(x, y) == "~"

def current_support(state, terrain=None):
    terrain = terrain or navigation_terrain(state)
    if terrain is None or not all(type(state.get(key)) in (int, float) and isfinite(state[key]) for key in ("x", "y", "footX", "footY")):
        return None
    foot_x, foot_y = int(state["footX"] // TILE), int(state["footY"] // TILE)
    head_x, head_y = int(state["x"] // TILE), int(state["y"] // TILE)
    if (state.get("submersion") or 0) > .12:
        if point := water_support(terrain, state):
            return Support("water", *point)
        return None
    if point := corridor_pose(terrain.tile, state):
        return Support("corridor", *point)
    if support := horizontal_support(state, terrain):
        return Support(*support)
    if state.get("animation") in VERTICAL_GRIP:
        search_below = 3 if state.get("animation") in ("BeamTip", "GetUpToBeamTip") else 2
        for row in range(head_y, head_y - search_below, -1):
            if terrain.vertical_beam(head_x, row):
                return Support("beam", head_x, row)
    if contact := contact_support(terrain, state):
        return Support(*contact)
    if (state.get("grounded") and state.get("bodyMode") != "CorridorClimb"
          and state.get("animation") not in LEDGE_ANIMATIONS and terrain.supported(foot_x, foot_y)):
        return Support("floor", foot_x, foot_y)
    if point := slope_support(terrain, state):
        return Support(SLOPE, *point)
    return None

def navigation_terrain(state, **_):
    return CameraTerrain(state) if state.get("viewRoom") == state.get("room") and (state.get("habitat") or {}).get("tiles") else None


food_support_terrain = navigation_terrain
route_origin = current_support
route_start = current_support


class SupportSearch:
    """A shared snapshot of native route hints, with no Python graph search."""
    def __init__(self, state, failed=(), *, for_food=False):
        self.state = state
        self.terrain = navigation_terrain(state)
        self.origin = current_support(state)
        self.plans = tuple(point_plans(state))
        self.diagnostic = {"reason": "native_plan_unavailable"}


def pickup_support(terrain, support, mark):
    return abs(support.point[0] - mark.get("x", float("inf"))) <= 20 and abs(support.point[1] - mark.get("y", float("inf"))) <= 35


def steering_distance(support, mark):
    return abs(support.point[0] - mark["x"]) + abs(support.point[1] - mark["y"])
