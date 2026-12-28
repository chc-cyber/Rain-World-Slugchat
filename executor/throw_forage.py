"""Throw receipt attribution and read-only shot inspection. ToolForage owns authorized item interaction."""
THROW_PLANS = frozenset(("tool_forage",))

from input_receipt import input_keys


from dataclasses import dataclass


from corridor_climb import local_tile


from threat_state import danger_level


@dataclass
class ThrowEvidence:
    weapon: str
    since: int
    action: int | None = None
    launch: dict | None = None

    def observe(self, state):
        keys = ("room", "epoch", "slot", "storySession") if self.action is not None else ("room", "epoch", "slot")
        events = [event for event in state.get("itemInteractions") or () if event.get("itemId") == self.weapon
                  and self.since < event["tick"] <= state["tick"]
                  and all(event.get(key) == state.get(key) for key in keys)]
        if self.launch is None:
            self.launch = next((event for event in events if event["kind"] == "thrown"
                                and event.get("action", 0) > 0 and event.get("throwId") == event["id"]
                                and (self.action is None or event["action"] == self.action)), None)
        if self.launch is None:
            return ()
        return [event for event in events if event.get("throwId") == self.launch["id"]
                and event.get("action") == self.launch["action"] and event["tick"] >= self.launch["tick"]]


def fruit_effect(events, target, *, previous_hit=None):
    """Require an ordered pair unless the autonomous attempt keeps hits across observations."""
    events = [event for event in events if event.get("targetId") == target]
    hit_tick = min((event["tick"] for event in events if event.get("kind") == "fruit_hit"
                    and event.get("targetAttached") is True), default=None)
    hit_tick = min(value for value in (previous_hit, hit_tick) if value is not None) if previous_hit is not None or hit_tick is not None else None
    hit = hit_tick is not None
    return hit, next((event for event in events if hit and event.get("kind") == "fruit_detached"
                      and event.get("targetAttached") is False
                      and hit_tick <= event["tick"]), None)


class ThrowForage:
    MAX_ATTEMPTS = 2

    RAIN_RESERVE = 3200

    SHOT_RANGES = (48, 225)

    BEAM_SUPPORT = {"BeamTip", "StandOnBeam"}

    def __init__(self):
        self.scope = None
        self.attempt = None
        self.tried = set()

    def cancel(self):
        self.attempt = None

    @staticmethod
    def tile(state, x, y):
        habitat = state["habitat"]
        if habitat.get("tileX") is None or habitat.get("tileY") is None:
            return "?"
        return local_tile(habitat, int(x // 20), int(y // 20))

    @staticmethod
    def friendly_clear(state, x, launch_y, fruit):
        if state.get("slot") == 1 and state.get("soloAvailable") is True:
            return True
        dx, dy = state.get("partnerDx"), state.get("partnerDy")
        if state.get("partnerOnScreen") is not True or dx is None or dy is None:
            return False
        partner_x, partner_y = state["x"] + dx, state["y"] + dy
        direction = 1 if fruit["x"] > x else -1
        # Leave room for both body chunks and a missed rock continuing past the fruit.
        forward = (partner_x - x) * direction >= -25
        in_band = min(launch_y, fruit["y"]) - 47 <= partner_y <= max(launch_y, fruit["y"]) + 47
        return not (forward and in_band)

    @classmethod
    def shot(cls, state, x, y, fruit):
        dx, rise = fruit["x"] - x, fruit["y"] - y
        if not cls.SHOT_RANGES[0] <= abs(dx) <= cls.SHOT_RANGES[1]:
            return None
        if -8 <= rise <= 10:
            launch_y = y
        elif 19 <= rise <= 47 and cls.tile(state, x, y + 40) in ".|-":
            launch_y = fruit["y"] - 8
        else:
            return None
        if not cls.friendly_clear(state, x, launch_y, fruit):
            return None
        if cls.clear_lane(state, x, launch_y, fruit, stride=10, open_tiles=".|-="):
            return launch_y

    @classmethod
    def clear_lane(cls, state, x, launch_y, target, *, stride, open_tiles):
        dx, dy = target["x"] - x, target["y"] - launch_y
        steps = max(1, int(abs(dx) // stride))
        return all(cls.tile(state, x + dx * step / steps, launch_y + dy * step / steps) in open_tiles
                   for step in range(steps + 1))

    @staticmethod
    def held_rock(state):
        hand = state.get("nextThrowHand")
        if hand is None:
            return None
        return next((item["itemId"] for item in state.get("heldItems") or []
                     if item["hand"] == hand and item["itemType"] == "Rock" and item.get("throwable")), None)

    @classmethod
    def candidate(cls, state, fruits, tried, blocked, *, native_only=False):
        held = cls.held_rock(state)
        hand_items = state.get("heldItems") or []
        if not held and (len(hand_items) >= 2 or any(item.get("throwable") for item in hand_items)):
            return None
        x, y = state["x"], state["y"]
        rocks = [(held, x, y)] if held else [
            (mark["itemId"], mark["x"], mark["y"]) for mark in state["habitat"]["visible"]
            if mark["kind"] == "item" and mark.get("itemType") == "Rock" and mark.get("itemId")
            and mark.get("weaponMode") == "Free" and mark.get("x") is not None and mark.get("y") is not None
            and (state.get("itemPickupCandidate") == mark["itemId"]
                 or not native_only and abs(x - mark["x"]) <= 85 and -29 <= mark["y"] - y <= 23
                 and cls.tile(state, (x + mark["x"]) / 2, y) in ".|-=")
        ]
        options = []
        for fruit in fruits.values():
            fruit_id = fruit["itemId"]
            if (fruit.get("attached") is not True or (state["room"], fruit_id) in blocked
                    or any(prior_fruit == fruit_id for _, prior_fruit in tried)):
                continue
            for rock_id, rock_x, rock_y in rocks:
                stands = (x,) if native_only else (x, rock_x, rock_x - 24, rock_x + 24, rock_x - 48, rock_x + 48)
                for stand_x in stands:
                    if abs(stand_x - x) > 100:
                        continue
                    if stand_x != x and (cls.tile(state, stand_x, y) not in ".|-"
                                         or cls.tile(state, stand_x, y - 28) not in "#|=-"
                                         or cls.tile(state, (x + stand_x) / 2, y) not in ".|-"):
                        continue
                    if cls.shot(state, stand_x, y, fruit) is not None:
                        cost = abs(rock_x - x) + abs(rock_y - y) + abs(stand_x - rock_x) + abs(stand_x - x) / 2
                        options.append((cost, abs(fruit["x"] - stand_x), fruit_id, rock_id, stand_x))
        return min(options, default=None)

    @classmethod
    def preview(cls, state, fruit):
        """Conservatively describe this exact fruit's shot from the current native stance."""
        habitat = state["habitat"]
        if state.get("status") != "ready" or state["room"] != state.get("viewRoom"):
            return {"throwReason": "actor_view_unavailable"}
        if state.get("slot") != 1 or state.get("soloAvailable") is not True:
            return {"throwReason": "solo_throw_context_unavailable"}
        if (not state.get("grounded") or state.get("bodyMode") not in ("Stand", "Default")
                or (state.get("submersion") or 0) > .2 or state.get("carried") or state.get("breathSurfacing")):
            return {"throwReason": "native_launch_pose_unavailable"}
        if danger_level(state) is not None or state.get("defenseActive"):
            return {"throwReason": "danger_requires_local_control"}
        if habitat.get("region") != "SU" or habitat.get("shelter") or habitat.get("rainTicks", 0) < cls.RAIN_RESERVE:
            return {"throwReason": "throw_budget_unavailable"}
        if fruit.get("attached") is not True or not all(fruit.get(axis) is not None for axis in ("x", "y")):
            return {"throwReason": "attached_fruit_not_observed"}
        if state.get("foodPickupCandidate") == fruit.get("itemId"):
            return {"throwReason": "native_food_pickup_available"}
        if state.get("heldEdibleIds"):
            return {"throwReason": "held_food_takes_priority"}
        if not state.get("itemPickupCandidateKnown") or not isinstance(state.get("heldItems"), list):
            return {"throwReason": "native_item_observation_unavailable"}
        held = cls.held_rock(state)
        if not held and (len(state["heldItems"]) >= 2 or any(item.get("throwable") for item in state["heldItems"])):
            return {"throwReason": "native_throw_hand_unavailable"}
        if not held and not any(mark.get("kind") == "item" and mark.get("itemType") == "Rock"
                               and mark.get("weaponMode") == "Free" and mark.get("itemId")
                               and mark["itemId"] == state.get("itemPickupCandidate")
                               for mark in habitat["visible"]):
            return {"throwReason": "no_native_rock_pickup"}
        if option := cls.candidate(state, {fruit["itemId"]: fruit}, (), (), native_only=True):
            return {"throwStatus": "geometry_prediction", "throwRock": option[3],
                    "throwSource": "held" if held else "native_pickup"}
        return {"throwReason": "current_throw_lane_unverified"}
