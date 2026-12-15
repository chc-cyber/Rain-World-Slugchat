"""Apply the food traits to the current visible stance, tool and native receipts."""

import asyncio
from input_receipt import input_keys
from dataclasses import dataclass
from motion_lease import release_motion
from time import monotonic

from equipment import Equipment, PICKUP_TICKS, input_revision, safe_equipment, scope, stable_floor
from support_graph import SupportPlan, SupportSearch, pickup_support, plan_support_options
from food_support_route import SupportRoute, issue_guarded_support_move
from journey_memory import RETRYABLE_INPUT
from threat_state import interrupted_by_danger
from throw_forage import ThrowEvidence, ThrowForage, fruit_effect


@dataclass(frozen=True)
class Shot:
    tool: str
    minimum: int
    maximum: int
    rise: int
    jump_rise: int = 0


@dataclass(frozen=True)
class FoodTrait:
    acquisition: str
    tools: tuple[Shot, ...] = ()
    risk: str = "low"
    check_guard: bool = False


ROCK_STUN = Shot("Rock", 42, 112, 10)
SPEAR_KILL = Shot("Spear", 48, 155, 11, 42)
DIRECT = FoodTrait("direct_grab")
TRAITS = {
    "DangleFruit": FoodTrait("knock_down", (Shot("Rock", 48, 225, 10, 47),)),
    "Fly": FoodTrait("stun_then_grab", (ROCK_STUN,)),
    "SmallNeedleWorm": FoodTrait("kill_then_eat", (SPEAR_KILL,), check_guard=True),
    "SmallCentipede": FoodTrait("stun_then_grab", (ROCK_STUN, SPEAR_KILL)),
    "Centipede": FoodTrait("kill_then_eat", (SPEAR_KILL,), "high"),
    "Centiwing": FoodTrait("kill_then_eat", (SPEAR_KILL,), "high"),
    "RedCentipede": FoodTrait("kill_then_eat", (SPEAR_KILL,), "high"),
    "AquaCenti": FoodTrait("kill_then_eat", (SPEAR_KILL,), "high"),
    "SeedCob": FoodTrait("pop_open", (Shot("Spear", 40, 155, 13, 45),)),
}
AGGRESSIVE_PREFERENCE = "spear_counter"
MAX_STANCE_TICKS = 130
MAX_WORK_TICKS = 280


@dataclass(frozen=True)
class Opportunity:
    target: str
    trait: FoodTrait
    weapon: str | None = None
    shot: Shot | None = None
    route: SupportPlan | None = None


def trait_for(mark):
    kind = mark.get("foodCreatureType") or mark.get("itemType")
    trait = TRAITS.get(kind, DIRECT)
    if trait.acquisition == "knock_down" and mark.get("attached") is not True:
        return DIRECT
    if mark.get("forageAlive") is False or (mark.get("forageStun") or 0) > 4:
        return DIRECT
    if trait.check_guard and mark.get("forageGuarded") is not False:
        return FoodTrait(trait.acquisition, trait.tools, "high")
    return trait


def visible_item(state, item):
    return next((mark for mark in state["habitat"].get("visible", ()) if mark.get("itemId") == item), None)


def allowed(state, trait):
    if trait.risk == "low":
        return True
    courage = state.get("courage")
    if courage is None:
        # Older bridges exposed only the owner's explicit preference.
        courage = 50 if state.get("localEncounterPolicySupported") else 60
    return state.get("tacticalPreference") == AGGRESSIVE_PREFERENCE and courage >= 60


def shot_lane(state, x, y, target, shot):
    dx, rise = target["x"] - x, target["y"] - y
    if not shot.minimum <= abs(dx) <= shot.maximum:
        return None
    if -10 <= rise <= shot.rise:
        launch_y = y
    elif 19 <= rise <= shot.jump_rise and ThrowForage.tile(state, x, y + 33) in ".|-":
        launch_y = target["y"] - 7
    else:
        return None
    if not ThrowForage.clear_lane(state, x, launch_y, target, stride=8, open_tiles=".|-"):
        return None
    for other in state["habitat"].get("visible", ()):
        if (other.get("itemId") == target["itemId"] or not (other.get("predator") or other.get("foodCreatureType"))
                or other.get("x") is None or other.get("y") is None):
            continue
        forward = (other["x"] - x) * (1 if dx > 0 else -1)
        if 0 <= forward <= abs(dx) + 24 and abs(other["y"] - launch_y) < 22:
            return None
    return launch_y


def affected(receipts, target, acquisition):
    if acquisition == "knock_down":
        return fruit_effect(receipts, target)[1]
    events = [receipt for receipt in receipts if receipt.get("targetId") == target]
    if acquisition == "pop_open":
        return next((event for event in events if event.get("kind") == "cob_opened" and event.get("targetOpened") is True), None)
    return next((event for event in events if event.get("kind") == "hit" and
                 (event.get("targetDead") is True or acquisition == "stun_then_grab" and
                  (event.get("stunAfter") or 0) > max(4, event.get("stunBefore") or 0))), None)


def tool_floor_route(state, search, eligible):
    choices = [(node, plan, int(plan.cost)) for node, plan in search.plans
               if node.kind == "floor" and eligible(node) and plan.cost <= MAX_STANCE_TICKS]
    return min(choices, key=lambda row: row[2]) if choices else None


class ToolForage:
    def __init__(self):
        self.attempts = set()
        self.scene = None

    def candidates(self, state, excluded, *, local_only=False):
        if (state.get("toolForageSupported") is not True or not safe_equipment(state)
                or not stable_floor(state) or state.get("heldEdibleIds")):
            return []
        current = scope(state)
        if current != self.scene:
            self.scene, self.attempts = current, set()
        if len(self.attempts) >= 4:
            return []
        habitat = state["habitat"]
        hands = {}
        for held in state["heldItems"]:
            if held.get("throwable"):
                hands.setdefault(held.get("itemType"), held)
        if len(state["heldItems"]) < 2 and state.get("itemPickupCandidateKnown"):
            for mark in habitat.get("visible", ()):
                if (mark.get("kind") == "item" and mark.get("weaponMode") == "Free"
                        and mark.get("itemId") == state.get("itemPickupCandidate")):
                    hands.setdefault(mark.get("itemType"), mark)
        search = SupportSearch(state)
        choices = []
        for target in habitat.get("visible", ()):
            item = target.get("itemId")
            if (not item or item in excluded or item in self.attempts or not all(target.get(axis) is not None for axis in ("x", "y"))
                    or target.get("kind") != "food" and target.get("forageEligible") is not True):
                continue
            trait = trait_for(target)
            if not allowed(state, trait):
                continue
            distance = abs(target["x"] - state["x"])
            if trait.acquisition == "pop_open" and target.get("forageOpen") is True:
                if not local_only or distance <= 65:
                    choices.append((0, distance, item, Opportunity(item, trait)))
                continue
            for shot in trait.tools:
                if held := hands.get(shot.tool):
                    route, cost = self.launch_route(state, target, shot, search, local_only)
                    if cost is not None:
                        choices.append((cost + 12, distance, item, Opportunity(item, trait, held["itemId"], shot, route)))
        choices.sort(key=lambda row: row[:3])
        ranked = {}
        for _, _, item, opportunity in choices:
            ranked.setdefault(item, opportunity)
        return list(ranked.values())

    @staticmethod
    def launch_route(state, target, shot, search, local_only):
        if shot_lane(state, state["x"], state["y"], target, shot) is not None:
            return None, 0
        if not local_only and (choice := tool_floor_route(
                state, search, lambda node: shot_lane(state, *node.head, target, shot) is not None)):
            return choice[1], choice[2]
        return None, None

    @staticmethod
    def in_scope(state, original):
        return scope(state) == original and safe_equipment(state)

    async def approach(self, game, state, planner, route, original, deadline, stop):
        support = SupportRoute(route, state)
        next_input = 0
        while (monotonic() < deadline and state["tick"] - support.started <= MAX_STANCE_TICKS
               and self.in_scope(state, original) and not stop(state)):
            status, move = support.choose(state)
            if status == "arrived":
                return state, True
            if status in ("blocked", "interrupted"):
                break
            if move and move[0] != "native_floor_wait" and monotonic() >= next_input:
                name, inputs = move
                try:
                    issued, _ = await issue_guarded_support_move(game, state, planner, support, name, inputs)
                except ValueError as error:
                    if str(error) in ("support_shortcut_guard", "route_hazard_blocked"):
                        break
                    raise
                if not issued:
                    continue
                next_input = monotonic() + planner.brain.feedback_frames(name, inputs) / 40
            await asyncio.sleep(.025)
            state = await game.observe()
        return state, False

    async def shoot(self, game, state, planner, option, original, deadline, stop):
        if option.route:
            state, accepted = await self.approach(game, state, planner, option.route, original, deadline, stop)
            if not accepted:
                return state, None
            await release_motion(game)
        start, jumped, action = state["tick"], False, None
        while monotonic() < deadline and state["tick"] - start <= 32 and self.in_scope(state, original) and not stop(state):
            mark = visible_item(state, option.target)
            if not mark or trait_for(mark).acquisition != option.trait.acquisition or not allowed(state, trait_for(mark)):
                break
            if not any(item.get("itemId") == option.weapon and item.get("throwable") for item in state["heldItems"]):
                break
            x, y = state["x"], state["y"]
            lane = shot_lane(state, x, y, mark, option.shot)
            if (lane is not None and lane <= y + 2 and not input_keys(state).get("toss")
                    and (stable_floor(state) or jumped and not state.get("grounded") and state.get("vy", 0) > 0)):
                shot_tick = state["tick"]
                action = await game.act(state, frames=2, x=1 if mark["x"] > x else -1, toss=True, avoidDanger=True,
                                        forageThrowItem=option.weapon, forageThrowTarget=option.target, **input_revision(state))
                break
            await asyncio.sleep(.025)
            state = await game.observe()
        if action is None:
            return state, None
        throw = ThrowEvidence(option.weapon, shot_tick, action)
        previous_hit = None
        while monotonic() < deadline and state["tick"] - shot_tick <= 100 and self.in_scope(state, original) and not stop(state):
            events = throw.observe(state)
            if option.trait.acquisition == "knock_down":
                hit, receipt = fruit_effect(events, option.target, previous_hit=previous_hit)
                if hit and previous_hit is None:
                    previous_hit = next(event["tick"] for event in events if event.get("kind") == "fruit_hit"
                                        and event.get("targetId") == option.target and event.get("targetAttached") is True)
            else:
                receipt = affected(events, option.target, option.trait.acquisition)
            if receipt:
                return state, receipt
            if ((throw.launch is None and state["tick"] - shot_tick > 12)
                    or option.trait.acquisition != "knock_down"
                    and any(event.get("kind") in ("flight_ended", "wall_stuck") for event in events)):
                break
            await asyncio.sleep(.025)
            state = await game.observe()
        return state, None

    async def run(self, game, state, planner, option, deadline, stop):
        self.attempts.add(option.target)
        original = scope(state)
        deadline = min(deadline, monotonic() + MAX_WORK_TICKS / 40)
        try:
            if option.weapon and not any(item.get("itemId") == option.weapon for item in state["heldItems"]):
                weapon = visible_item(state, option.weapon)
                if not weapon or state.get("itemPickupCandidate") != option.weapon:
                    return state, None, None
                acquired = await Equipment().acquire(game, state, planner, deadline,
                    choice=(weapon, None, PICKUP_TICKS, None), interrupt=stop)
                if not acquired:
                    return state, None, None
                state = await game.observe()
            state, hit = await self.shoot(game, state, planner, option, original, deadline, stop) if option.weapon else (state, None)
            if option.weapon and hit is None:
                return state, None, None
            if option.trait.acquisition == "pop_open":
                state, meal = await self.feed_cob(game, state, planner, option, original, deadline, stop)
                return state, hit, meal
            return state, hit, None
        except ValueError as error:
            if str(error) not in RETRYABLE_INPUT | {"forage_throw_unavailable", "slot_busy", "route_hazard_blocked",
                                                    "stale_action_revision"} and not interrupted_by_danger(error):
                raise
            return state, None, None
        finally:
            if game.has_input and not asyncio.current_task().cancelling():
                await game.request("release")

    def item_route(self, state, mark):
        search = SupportSearch(state)
        if choice := tool_floor_route(state, search, lambda node: pickup_support(search.terrain, node, mark)):
            return choice[1]

    async def feed_cob(self, game, state, planner, option, original, deadline, stop):
        start = state["tick"]
        target = visible_item(state, option.target)
        if target is None or not self.in_scope(state, original) or len(state["heldItems"]) >= 2:
            return state, None
        if target.get("forageFeedX") is not None and target.get("forageFeedY") is not None:
            x, y = target["forageFeedX"], target["forageFeedY"]
            target = {**target, "x": x, "y": y, "tileX": int(x // 20), "tileY": int(y // 20)}
        if abs(target["x"] - state["x"]) > 20 or abs(target["y"] - state["y"]) > 25:
            route = self.item_route(state, target)
            if route is None:
                return state, None
            state, arrived = await self.approach(game, state, planner, route, original, deadline, stop)
            if not arrived:
                return state, None
        await release_motion(game)
        while monotonic() < deadline and self.in_scope(state, original):
            meal = state.get("lastFoodEaten") or {}
            if (meal.get("itemId") == option.target and meal.get("attribution") == "native_external_food" and
                    start < meal["tick"] <= state["tick"] and meal["foodAfter"] > meal["foodBefore"] and
                    all(meal.get(key) == state.get(key) for key in ("room", "epoch", "slot", "storySession"))):
                return state, meal
            if stop(state) or not visible_item(state, option.target):
                break
            await asyncio.sleep(.025)
            state = await game.observe()
        return state, None

    async def recover_spear(self, equipment, game, state, planner, option, deadline, stop):
        if (not option.shot or option.shot.tool != "Spear" or not safe_equipment(state)
                or len(state["heldItems"]) >= 2 or stop(state)):
            return None
        mark = visible_item(state, option.weapon)
        if not mark or not (mark.get("weaponMode") == "Free" or mark.get("forageEmbeddedIn") == option.target):
            return None
        route = None
        if state.get("itemPickupCandidate") != option.weapon and not (route := self.item_route(state, mark)):
            return None
        work = PICKUP_TICKS + (MAX_STANCE_TICKS if route else 0)
        return await equipment.acquire(game, state, planner, deadline, choice=(mark, route, work, None),
                                       interrupt=stop, recover_from=option.target)
