"""Bounded evidence about a hungry actor's recent food search in visible rooms."""

from dataclasses import dataclass
import logging
import sqlite3

from actor_session import ActorSessionIdentity, actor_goal_profile
from journey_memory import story_identity
from memory.food_checks import FoodCheckStore, MAX_CHECKED_ROOMS


MIN_SWEEP_TICKS = 120
MAX_SWEEP_TICKS = 360
SAMPLE_INTERVAL = 30
MAX_SAMPLE_GAP = 60
MIN_STATIONS = 3
EMPTY_ROOM_PENALTY = 0.75
LOGGER = logging.getLogger(__name__)


@dataclass
class FoodSweep:
    visit: tuple
    first_tick: int
    last_tick: int
    sample_tick: int
    samples: int
    stations: list[tuple[int, int]]


def live_food(state):
    return bool((state.get("itemPickupCandidateKnown") and state.get("foodPickupCandidate"))
                or any(mark["kind"] == "food" for mark in state["habitat"]["visible"]))


class FoodSourceMemory:
    """Keep completed checks across lives and optionally across process restarts."""

    def __init__(self, identity, *, data_directory=None):
        self.identity = tuple(identity)
        self.cycle = None
        self.checked = {}
        self.sweep = None
        actor = ActorSessionIdentity.from_actor(self.identity)
        self.store = (FoodCheckStore(data_directory, self.identity)
                      if data_directory is not None and actor is not None and actor.persistent else None)
        self.pending_checks = {}
        self.store_warning = False

    def _cycle(self, state):
        if state.get("status") != "ready" or tuple(actor_goal_profile(state) or ()) != self.identity:
            return None
        identity = story_identity(state)
        cycle = state["habitat"].get("cycle") if identity and tuple(identity) == self.identity else None
        return cycle if type(cycle) is int and cycle >= 0 else None

    def _current_cycle(self, state):
        cycle = self._cycle(state)
        if cycle is None or self.cycle is not None and cycle < self.cycle:
            return None
        if self.cycle != cycle:
            self.cycle = cycle
            self.checked.clear()
            self.sweep = None
            self.pending_checks.clear()
            if self.store:
                try:
                    self.checked = self.store.load(cycle)
                except (OSError, sqlite3.Error, ValueError, TypeError, AttributeError) as error:
                    self._warn_store_error(error)
                else:
                    self.store_warning = False
        return cycle

    def _warn_store_error(self, error):
        if not self.store_warning:
            LOGGER.warning("Could not use Slugchat food searches at %s: %s", self.store.path, error)
            self.store_warning = True

    def _persist(self, room, evidence):
        if not self.store:
            return
        self.pending_checks[room] = evidence
        try:
            checked = self.store.update(self.cycle, self.pending_checks)
        except (OSError, sqlite3.Error, ValueError, TypeError, AttributeError) as error:
            self._warn_store_error(error)
        else:
            if checked is not None:
                self.checked = checked
            self.pending_checks.clear()
            self.store_warning = False

    def observe(self, state, *, can_search):
        if self._current_cycle(state) is None:
            self.sweep = None
            return

        room, habitat = state["room"], state["habitat"]
        if not room or state.get("viewRoom") != room or not isinstance(habitat.get("visible"), list):
            self.sweep = None
            return
        if live_food(state):
            if room in self.checked:
                self.checked.pop(room)
                self._persist(room, None)
            self.sweep = None
            return
        if (room in self.checked or state.get("danger") or state.get("defenseActive")
                or state.get("carried") or state.get("heldEdibleIds")
                or habitat.get("shelter") or habitat.get("gate") or habitat.get("rainTicks", 0) <= 2200
                or state["food"] >= habitat["foodNeeded"]):
            self.sweep = None
            return

        tiles = habitat.get("tiles") or ()
        usable = sum(cell in ".|-=" for row in tiles[4:11] for cell in row[8:17])
        position = habitat.get("tileX"), habitat.get("tileY")
        visit = room, state.get("storySession"), state.get("epoch")
        if (usable < 12 or any(type(part) is not int for part in (*position, *visit[1:]))):
            self.sweep = None
            return
        if not (can_search() if callable(can_search) else can_search):
            self.sweep = None
            return

        tick, sweep = state["tick"], self.sweep
        if (sweep is None or sweep.visit != visit or tick - sweep.last_tick > MAX_SAMPLE_GAP
                or tick - sweep.first_tick > MAX_SWEEP_TICKS):
            self.sweep = FoodSweep(visit, tick, tick, tick, 1, [position])
            return
        if tick <= sweep.last_tick:
            return
        sweep.last_tick = tick
        if tick - sweep.sample_tick < SAMPLE_INTERVAL:
            return
        sweep.sample_tick = tick
        sweep.samples += 1
        if len(sweep.stations) < MIN_STATIONS and all(max(abs(position[0] - x), abs(position[1] - y)) >= 3
                                                     for x, y in sweep.stations):
            sweep.stations.append(position)
        if tick - sweep.first_tick >= MIN_SWEEP_TICKS and sweep.samples >= 4 and len(sweep.stations) == MIN_STATIONS:
            if len(self.checked) == MAX_CHECKED_ROOMS:
                self.checked.pop(next(iter(self.checked)))
            self.checked[room] = (sweep.first_tick, tick, tuple(sweep.stations))
            self._persist(room, self.checked[room])
            self.sweep = None

    def penalty(self, state, room):
        """Rank already viable food routes. Never remove a room or target."""
        if self._current_cycle(state) is None or room not in self.checked:
            return 0.0
        if (room == state["room"] == state.get("viewRoom") and isinstance(state["habitat"].get("visible"), list)
                and live_food(state)):
            return 0.0
        return EMPTY_ROOM_PENALTY

    def checked_rooms(self, state, *, rooms=None):
        if self._current_cycle(state) is None or (state.get("habitat") or {}).get("foodNeeded", 0) <= state.get("food", 0):
            return []
        relevant = reversed(self.checked) if rooms is None else dict.fromkeys(rooms)
        return [room for room in relevant if self.penalty(state, room)][:6]
