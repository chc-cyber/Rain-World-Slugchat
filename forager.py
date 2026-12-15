"""Choose direct food inputs from observed actor and food state."""

from dataclasses import dataclass
from corridor_climb import terrain_cell
from input_receipt import applied_action, input_keys
from threat_state import danger_level, emergency_danger
from throw_forage import ThrowForage
from journey_memory import portal_key, route_node
from shelter_rest import ShelterRest


def native_food_mark(state, marks=None, *, creature=None):
    if not state.get("itemPickupCandidateKnown") or not (item := state.get("foodPickupCandidate")):
        return None
    visible = (state.get("habitat") or {}).get("visible", ()) if marks is None else marks
    return next((mark for mark in visible if mark.get("kind") == "food" and mark.get("itemId") == item
                 and (creature is None or mark.get("foodCreatureType") == creature)), None)


def is_bat_mark(mark):
    if not mark or mark.get("kind") != "food":
        return False
    species = mark.get("foodCreatureType")
    return species == "Fly" if species is not None else mark.get("itemType") == "Creature"


@dataclass
class FlyPickup:
    seen: int
    presses: int = 0


@dataclass
class ForageHandAttempt:
    scope: tuple
    started: int
    previous_action: int | None
    pressed_at: int | None = None
    released: bool = False


class Forager:
    BEAM_GRIP = {"ClimbOnBeam", "HangFromBeam", "HangUnderVerticalBeam", "GetUpToBeamTip", "BeamTip", "StandOnBeam"}
    FRUIT_JUMP_BEAM_SUPPORT = {"BeamTip", "StandOnBeam"}
    FRUIT_JUMP_ALIGNMENT = 22
    FRUIT_JUMP_BEAM_ALIGNMENT = 28
    FRUIT_JUMP_WINDOW = 36
    FRUIT_JUMP_LEASE = 10

    @staticmethod
    def feedback_frames(plan, inputs):
        return 4 if "navigation" in inputs or plan in ("eat", "shelter_rest", "shelter_release") else inputs.get("frames", 4)

    def __init__(self):
        self.shelter_rest = ShelterRest()
        self.visited = set()
        self.failed = {}
        self.previous = None
        self.cycle = None
        self.karma = None
        self.explore_direction = 1
        self.last_room = None
        self.sweep_anchor = None
        self.shaft_y = 0
        self.collect_target = None
        self.target = None
        self.obstruction = None
        self.fruit_jump = None
        self.throw_forage = ThrowForage()
        self.defense_pickup = None
        self.fly_pickup_scope = None
        self.fly_pickups = {}
        self.forage_hand_attempt = None

    @staticmethod
    def hands_full(state):
        return len(state.get("heldItems") or ()) >= 2

    @classmethod
    def can_press_food_pickup(cls, state):
        return not cls.hands_full(state) and not any(item.get("carryValue") == "consumable"
                                                      for item in state.get("heldItems") or ())

    def forage_hand_scope(self, state, mark, *, keep_food=False):
        """Identify the exact inventory and scene in which a blocking item can be set down."""
        h = state["habitat"]
        hands = state.get("heldItems") or ()
        if not mark or not hands or any(not hand.get("itemId") or hand.get("hand") not in (0, 1) for hand in hands):
            return None
        first = min(hands, key=lambda hand: hand["hand"])
        mushroom = first.get("itemType") == "Mushroom"
        spare_rock = (is_bat_mark(mark) and len(hands) == 2 and first.get("itemType") == "Rock"
                      and any(hand["hand"] == 1 and hand.get("itemType") in ("Rock", "Spear", "Mushroom") for hand in hands))
        if (not (mushroom or spare_rock)
                or state.get("status") != "ready" or state.get("viewRoom") != state["room"]
                or danger_level(state) is not None or state.get("carried") or state.get("jumpStun")
                or state.get("breathControl") or state.get("breathSurfacing")
                or h.get("doorClosing") or (not keep_food and state.get("heldEdibleIds"))
                or state.get("submersion", 0) > .1 or not state.get("grounded")
                or state.get("bodyMode") not in ("Stand", "Crawl")
                or state.get("animation") in self.BEAM_GRIP or abs(state.get("vx", 0)) > 2.5
                or state.get("footX") is None or state.get("footY") is None
                or h.get("tileX") is None or h.get("tileY") is None):
            return None
        row = int(state["footY"] // 20) - 1 - h["tileY"]
        if any(self.local_tile(h, int(state[key] // 20) - h["tileX"], row) != "#"
               for key in ("footX", "x")):
            return None
        return (mushroom, tuple(state.get(key) for key in ("room", "epoch", "slot", "storySession"))
                + tuple(sorted((hand["hand"], hand["itemId"]) for hand in hands)))

    def make_fly_hand(self, state, mark, *, keep_food=False):
        """Set a blocking first-hand item down on verified floor before picking up or eating food."""
        if not (placement := self.forage_hand_scope(state, mark, keep_food=keep_food)):
            return None
        mushroom, scope = placement
        tick = state["tick"]
        attempt = self.forage_hand_attempt
        if not attempt or attempt.scope != scope or tick - attempt.started >= 100:
            self.forage_hand_attempt = ForageHandAttempt(scope, tick, applied_action(state, coast=True))
            self.target, self.previous, self.fruit_jump = mark["itemId"], None, None
            # GrabUpdate examines five native down samples before it can place an object.
            return "prepare_forage_hand", {"frames": 6, "y": -1}
        if (attempt.pressed_at is None and 6 <= tick - attempt.started <= 9 and (action := applied_action(state))
                and action != attempt.previous_action and input_keys(state).get("y") == -1
                and not any(input_keys(state).get(key) for key in ("pickup", "x", "jump"))):
            attempt.pressed_at = tick
            self.target, self.previous, self.fruit_jump = mark["itemId"], None, None
            return "free_forage_hand", {"frames": 3, "y": -1, "pickup": True}
        if (mushroom and not attempt.released and attempt.pressed_at is not None
                and 0 < tick - attempt.pressed_at <= 5 and input_keys(state).get("pickup") and input_keys(state).get("y") == -1):
            attempt.released = True
            return "finish_forage_placement", {"frames": 3, "y": -1}
        if not mushroom and attempt.pressed_at is not None and tick - attempt.pressed_at <= 6:
            return "food_wait_free_hand", {"frames": 3}
        return None

    @staticmethod
    def native_fly_candidate(state):
        if state.get("status") != "ready" or state.get("viewRoom") != state["room"]:
            return None
        return native_food_mark(state, creature="Fly")

    def fly_pickup_move(self, state, mark):
        """Give the current native candidate a neutral, bounded pickup edge."""
        habitat = state["habitat"]
        if (state.get("carried")
                or state.get("jumpStun") or state.get("breathControl") or state.get("breathSurfacing")
                or state.get("submersion", 0) > .1 or danger_level(state) in ("caution", "emergency")
                or habitat.get("doorClosing") or state.get("heldEdibleIds")
                or state.get("heldItems") is None or not self.can_press_food_pickup(state)):
            return None
        scope = tuple(state.get(key) for key in ("room", "epoch", "slot", "storySession"))
        tick, item = state["tick"], mark["itemId"]
        if self.fly_pickup_scope != scope:
            self.fly_pickups.clear()
            self.fly_pickup_scope = scope
        self.fly_pickups = {key: attempt for key, attempt in self.fly_pickups.items() if tick - attempt.seen <= 14}
        attempt = self.fly_pickups.setdefault(item, FlyPickup(tick))
        attempt.seen = tick
        if attempt.presses >= 2:
            return None
        self.target = item
        self.previous = None
        self.collect_target = None
        if input_keys(state).get("pickup"):
            return "release_pickup", {"frames": 2}
        attempt.presses += 1
        self.collect_target = mark
        return "collect", {"frames": 3, "pickup": True}

    @staticmethod
    def eat_inputs(state):
        held = state.get("heldEdibleIds") or ()
        creature = any(item.get("itemType") == "Creature" and item.get("itemId") in held
                       for item in state.get("heldItems") or ())
        # Renew the continuous eat hold while the same edible is still in a hand.
        # A prompt observation on consumption leaves a clean edge for the next Fly.
        return {"frames": 12 if creature else 60, "pickup": True}

    def food_pickup_move(self, state, mark):
        if not mark or state.get("foodPickupCandidate") != mark.get("itemId"):
            return None
        if not self.can_press_food_pickup(state):
            return self.make_fly_hand(state, mark) or ("food_hands_full", {"frames": 3})
        if is_bat_mark(mark):
            return self.fly_pickup_move(state, mark)
        self.collect_target = mark
        return ("release_pickup", {"frames": 2}) if input_keys(state).get("pickup") else ("collect", {"frames": 3, "pickup": True})

    def eat_move(self, state):
        food_ids = state.get("heldEdibleIds") or ()
        held = set(food_ids)
        hands = sorted((item for item in state.get("heldItems") or () if item.get("hand") in (0, 1)),
                       key=lambda item: item["hand"])
        edible = next((item for item in hands if item.get("itemId") in held
                       or item.get("carryValue") == "consumable"), None)
        if held and edible and edible.get("carryValue") == "consumable":
            # The native bite uses hand order. A positive item in the other hand does not protect this one.
            return self.make_fly_hand(state, {"itemId": food_ids[0]}, keep_food=True) or (
                "food_wait_free_hand", {"frames": 3})
        return "eat", self.eat_inputs(state)

    def held_food_move(self, state):
        supported = state.get("grounded", not state.get("habitat", {}).get("tiles")) or state.get("animation") in self.BEAM_GRIP
        if state.get("bodyMode") == "CorridorClimb":
            motion = state.get("vx"), state.get("vy")
            supported = supported or all(type(axis) in (int, float) and abs(axis) <= 1 for axis in motion)
        return self.eat_move(state) if supported else ("land_with_food", {"frames": 3})

    @staticmethod
    def local_tile(h, dx, dy):
        return terrain_cell(h.get("tiles"), 12 + dx, 7 - dy)






    def nearby_defense_item(self, state):
        """Take a loose weapon already in the native pickup window."""
        hand = state.get("heldItems")
        candidate = state.get("itemPickupCandidate")
        if (state.get("slot") != 1 or not state.get("soloAvailable") or not state.get("grounded")
                or state.get("viewRoom") != state.get("room") or state.get("submersion", 0) > .1
                or state.get("carried") or state.get("jumpStun") or danger_level(state) is not None
                or hand != [] or not state.get("itemPickupCandidateKnown") or not candidate
                or state.get("foodPickupCandidate") or self.fruit_jump or self.throw_forage.attempt):
            return None
        item = next((mark for mark in state["habitat"]["visible"]
                     if mark["kind"] == "item" and mark.get("itemId") == candidate), None)
        if not item or item.get("itemType") not in ("Rock", "Spear") or item.get("weaponMode") != "Free":
            return None
        attempt = state["room"], state["epoch"], candidate
        if self.defense_pickup == attempt:
            return None
        if input_keys(state).get("pickup"):
            return "release_pickup", {"frames": 2}
        self.defense_pickup = attempt
        return "collect_defense_item", {"frames": 3, "pickup": True}

    def note_shelter_input(self, state, plan, action, inputs):
        self.shelter_rest.note(state, plan, action)

    def choose(self, s, memory, return_home=False, home_shelter=None, preferred_exit=None, *,
               home_exit_override=None, return_after_rooms=True, collect_reserve=False, allow_food=True):
        from support_graph import native_plan
        h, room = s["habitat"], s["room"]
        self.collect_target = self.target = self.obstruction = None
        self.visited.add(room)
        if emergency_danger(s):
            return "native_defense", {"frames": 8}
        if s.get("breathControl") or s.get("breathSurfacing"):
            return "surface_for_air", {"frames": 6}
        fed = s["food"] >= h["foodNeeded"]
        if return_home and h["shelter"] and (not home_shelter or room == home_shelter):
            if h.get("doorClosing"):
                return "shelter_closing", {"frames": 24}
            self.shelter_rest.observe_input(s)
            return self.shelter_rest.choose(s, fed=fed)
        if s.get("heldEdibleIds") and (not fed or collect_reserve) and s["food"] < h.get("foodMax", h["foodNeeded"]):
            return self.held_food_move(s)
        if not return_home and h.get("rainTicks", 0) > 2200 and (arms := self.nearby_defense_item(s)):
            return arms
        blocked = {key for key, until in self.failed.items() if until > s["tick"]}
        candidates = []
        for mark in h.get("visible", ()):
            kind = mark.get("kind")
            key = mark.get("itemId") or portal_key(mark)
            if (room, key) in blocked:
                continue
            if kind == "food" and allow_food and not return_home and (collect_reserve or not fed):
                if s.get("itemPickupCandidateKnown") and s.get("foodPickupCandidate") == key:
                    self.target = key
                    self.collect_target = mark
                    return self.food_pickup_move(s, mark) or ("release_pickup", {"frames": 2})
                priority = 1
            elif kind in ("exit", "tunnel"):
                priority = 0 if key == (home_exit_override if return_home else preferred_exit) else 3
                if return_home and home_exit_override and key != home_exit_override:
                    continue
            else:
                continue
            plan = native_plan(s, mark)
            if plan:
                candidates.append((priority, plan.cost, str(key), mark, plan))
        if not candidates:
            return "native_plan_unavailable", {"frames": 8}
        _, _, key, mark, plan = min(candidates, key=lambda row: row[:3])
        self.target = key
        return "primitive_navigation", {"frames": 8, "navigation": plan.navigation}
