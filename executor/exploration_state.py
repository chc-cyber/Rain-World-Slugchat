from __future__ import annotations
from dataclasses import dataclass, field
from journey_memory import same_footing
from food_support_route import SupportWait


@dataclass
class Goal:
    kind: str
    room: str
    key: str
    returning: bool = False
    missing_since: int | None = None
    paused: bool = False
    beam_jump: tuple[int, float] | None = None
    exit_relay: tuple[int, float, int] | None = None
    relay_tried: bool = False
    food_ledge_tried: bool = False
    food_ledge_launch: tuple | None = None
    bat_beam_tried: bool = False
    bat_pursuit: BatPursuit | None = None
    fly: bool = False
    regional_food: bool = False
    failed_terrain: set = field(default_factory=set)
    passage_inputs: set = field(default_factory=set)
    passage_applied: bool = False
    experience_start: dict | None = None
    inputs: dict = field(default_factory=dict)
    experienced_motion: bool = False
    threat: bool = False
    disabled: bool = False
    retries: int = 0
    first_exit_step: tuple | None = None
    confirmed_exit_step: tuple | None = None
    room_portal: bool = False
    capped_beam_tried: bool = False
    short_exit_beam: tuple[int, int, int, bool, int] | None = None
    via_tunnel: str | None = None
    via_tunnel_arrival: str | None = None
    food_tunnels: set = field(default_factory=set)
    failed_food_steps: set = field(default_factory=set)
    food_recovery: SupportRoute | None = None
    food_beam_stage: tuple | None = None
    air_food: AirFoodJump | None = None
    air_food_receipt: dict | None = None
    portal_progress: "PortalProgress | None" = None
    beam_floor_descent: BeamFloorDescent | None = None
    portal_jump: tuple | None = None
    portal_arrivals: dict = field(default_factory=dict)
    portal_beam: BeamTransfer | None = None
    portal_beams_tried: set = field(default_factory=set)
    native_step: "NativeFloorStep | None" = None
    failed_flat_floor_runs: set = field(default_factory=set)
    native_step_receipt: dict | None = None
    corridor_footing: tuple | None = None
    corridor_entry_committed: bool = False
    floor_shaft_exit: FloorShaftExit | None = None
    failed_floor_shafts: set = field(default_factory=set)
    raised_crossing: 'RaisedExitAttempt | None' = None
    tried_crossings: set = field(default_factory=set)
    crawl_escape: CrawlEscape | None = None
    food_support_route: SupportRoute | None = None
    food_support_check: tuple | None = None
    food_position: SupportRoute | None = None
    food_position_check: tuple | None = None
    blue_fruit: BlueFruitRoute | None = None
    blue_fruit_departed: bool = False
    blue_fruit_check: tuple | None = None
    blue_fruit_search: dict = field(default_factory=dict)
    failed_blue_fruit: set = field(default_factory=set)
    blue_fruit_frontiers: set = field(default_factory=set)
    departure_support: SupportRoute | None = None
    departure_check: tuple | None = None
    departure_failures: set = field(default_factory=set)
    support_route: SupportRoute | None = None
    support_wait: SupportWait | None = None
    support_check: tuple | None = None
    support_failures: set = field(default_factory=set)
    ledge_attempt: LedgeAttempt | None = None
    tried_ledges: set = field(default_factory=set)
    spear_passage: SpearPassage | None = None
    tried_spear_landings: set = field(default_factory=set)

    def detail(self):
        return {"kind": self.kind, "room": self.room, "key": self.key}


@dataclass(frozen=True)
class ExitPosture:
    room: str
    mouth: str
    arrival: str | None
    footing: tuple

    def matches(self, other):
        if other is None or (self.room, self.mouth, self.arrival) != (other.room, other.mouth, other.arrival):
            return False
        return same_footing(self.footing, other.footing)


@dataclass(frozen=True)
class FailedExitStep:
    posture: ExitPosture
    step: tuple
    tick: int


@dataclass(frozen=True)
class ReturnBudget:
    remaining: int
    shelter: str | None
    route: tuple | None
    work: int
    travel: int
    closing: int = 1200
    margin: int = 1000
    outbound: tuple | None = None

    @property
    def required(self):
        return self.work + self.travel + self.closing + self.margin

    @property
    def urgent(self):
        return self.remaining < self.required

    def execution_seconds(self, limit=150):
        return max(30, min(limit, self.required / 40))
