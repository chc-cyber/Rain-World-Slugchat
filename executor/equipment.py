"""Bounded acquisition of camera-visible defensive equipment."""

import asyncio
from dataclasses import replace
from input_receipt import input_keys
from motion_lease import release_motion
from time import monotonic

from food_relay import food_route_safe
from support_graph import SupportSearch, native_plan
from food_support_route import SupportRoute, issue_guarded_support_move
from item_values import DEFENSIVE_WEAPONS, item_value, loadout_wants_item, survival_food_needed
from journey_memory import RETRYABLE_INPUT, story_identity
from threat_state import creature_emergences, danger_level, interrupted_by_danger, route_hazard


MAX_ROUTE_TICKS = 200
PICKUP_TICKS = 28
RETRY_TICKS = 120
PLACEMENT_CATEGORIES = frozenset(("expendable", "defense", "utility", "treasure"))


def safe_equipment(state):
    h = state.get("habitat") or {}
    return (state.get("equipmentControlSupported") is True and state.get("slot") == 1
            and state.get("soloAvailable") and state.get("intent") == "manual"
            and food_route_safe(state) and danger_level(state) is None and route_hazard(state) is None
            and not state.get("breathControl") and not state.get("supportNavigation")
            and not (h.get("gate") or h.get("doorClosing")) and isinstance(state.get("heldItems"), list))


def stable_floor(state):
    return (state.get("grounded") and state.get("animation") == "None" and state.get("bodyMode") in ("Stand", "Crawl", "Default")
            and abs(state.get("vx", 0)) <= 2.5 and abs(state.get("vy", 0)) <= 2.5)


def equipment_ready(state):
    return (safe_equipment(state) and state.get("itemPickupCandidateKnown") and stable_floor(state)
            and not state.get("heldEdibleIds"))


def placement_ready(state):
    applied = input_keys(state)
    return (safe_equipment(state) and stable_floor(state)
        and not any(applied.get(key) for key in ("x", "y", "jump", "pickup", "toss"))
        and ((state.get("inputLease") or {}).get("remaining") or 0) <= 0)


def carry_value(state, item):
    if state.get("equipmentPlacementSupported") is True:
        return item.get("carryValue")
    if item.get("itemType") == "Rock":
        return "expendable"
    return None


def item_can_be_placed(state, item):
    return (carry_value(state, item) in PLACEMENT_CATEGORIES and
            (state.get("equipmentPlacementSupported") is not True or item.get("placementAllowed") is True))


def placement_permitted(state, item, food_target=None):
    if not item_can_be_placed(state, item) or item.get("itemId") in (state.get("heldEdibleIds") or ()):
        return False
    profile = item_value(state, item)
    if not profile.protect_from_auto_drop:
        return True
    return (carry_value(state, item) != "defense" and profile.category in ("treasure", "weapon", "light")
            and not (profile.category == "light" and (state.get("environment") or {}).get("protectLight"))
            and state.get("itemPickupCandidateKnown") is True and bool(food_target)
            and food_target == state.get("foodPickupCandidate") and survival_food_needed(state))


def food_hand_budget(state, *, food_target=None):
    """Reserve a grasp for food, keeping unknown, story and defensive items protected."""
    hands = state.get("heldItems") or ()
    if len({item.get("hand") for item in hands if item.get("hand") in (0, 1)}) < 2:
        return "available", None
    held_food = set(state.get("heldEdibleIds") or ())
    food_target = food_target or state.get("foodPickupCandidate")
    disposable = [item for item in hands if item.get("hand") in (0, 1) and item.get("itemId")
                  and item["itemId"] not in held_food and carry_value(state, item) in PLACEMENT_CATEGORIES
                  and (not item_value(state, item).protect_from_auto_drop or
                       placement_permitted(state, item, food_target))]
    if not disposable:
        return "protected_inventory", None
    candidates = [item for item in disposable if item_can_be_placed(state, item)]
    if not candidates or not placement_ready(state):
        return "unsafe_placement", None
    # For equal values retain the ready throwing hand.
    selected = min(candidates, key=lambda item: (item_value(state, item).protect_from_auto_drop,
                   item_value(state, item).base_value,
                   item["hand"] == state.get("nextThrowHand"), -item["hand"]))
    return "place", selected["itemId"]


def scope(state):
    return (story_identity(state), *(state.get(key) for key in
            ("room", "slot", "epoch", "storySession", "dangerGeneration", "actionRevision")))


async def release_equipment_motion(game, state, original, action):
    """Retire this acquisition's input without clearing a newer native owner."""
    if not game.has_input:
        return
    native = state.get("primitiveNavigation") or {}
    foreign = (native.get("id") is not None and native.get("id") != action and
               all(native.get(key) == state.get(key) for key in ("room", "slot", "epoch", "storySession")))
    if action is None or scope(state) != original or state.get("defenseActive") or state.get("breathControl") or foreign:
        # This flag describes the connection's old request, not L0 input authority.
        game.has_input = False
        return
    await game.request("release")


def loose_equipment(state, recover_from=None):
    """Use native pickup eligibility, including the legacy free weapon observation."""
    return (mark for mark in state["habitat"].get("visible", ()) if mark.get("kind") == "item"
            and mark.get("itemId") and (recover_from is not None and mark.get("forageEmbeddedIn") == recover_from
                 or mark.get("equipmentPickable") is True
                 or mark.get("equipmentPickable") is None and mark.get("weaponMode") == "Free"
                 and mark.get("itemType") in ("Spear", "Rock"))
            and all(isinstance(mark.get(key), (int, float)) for key in ("x", "y", "tileX", "tileY")))


def equipment_route(state, mark, search):
    plan = native_plan(state, mark)
    if plan is not None and plan.cost <= MAX_ROUTE_TICKS:
        return plan, int(plan.cost) + PICKUP_TICKS
    if state.get("itemPickupCandidateKnown") and state.get("itemPickupCandidate") == mark["itemId"]:
        return None, PICKUP_TICKS
    return None


def interaction(state, action, item, kind, since):
    return next((receipt for receipt in state.get("itemInteractions") or ()
                 if receipt.get("action") == action and receipt.get("itemId") == item and receipt.get("kind") == kind
                 and since < receipt.get("tick", -1) <= state["tick"]
                 and all(receipt.get(key) == state.get(key) for key in ("room", "slot", "epoch", "storySession"))), None)


def input_revision(state):
    return {"actionRevision": state["actionRevision"]} if "actionRevision" in state else {}


def held_equipment(state, mark, *, exact=False):
    """Read the actor's actual grasps. A full inventory can already meet a weapon need."""
    hands = {row["hand"]: row for row in state.get("heldItems") or ()
             if row.get("hand") in (0, 1) and row.get("itemId")}
    for row in hands.values():
        if row["itemId"] == mark["itemId"]:
            return row
    if not exact and len(hands) == 2 and mark.get("itemType") in ("Spear", "Rock"):
        return next((row for row in hands.values() if row.get("throwable") is True
                     and row.get("itemType") == mark["itemType"]), None)


def inventory_receipt(state, mark, *, exact=False):
    if hand := held_equipment(state, mark, exact=exact):
        return {"itemId": hand["itemId"], "heldItem": hand, "tick": state["tick"]}


def reconcile_equipment_attempts(state, goal, attempts):
    """Late grasps correct the outcome, never extend or refund actual detour time."""
    identity = story_identity(state)
    if not identity or (identity, state.get("storySession")) != (goal.get("actor"), goal.get("storySession")):
        return
    for row in attempts:
        if (row.get("method") == "pickup_item" and row.get("status") == "blocked"
                and type(row.get("observedTick")) is int and state["tick"] >= row["observedTick"]
                and (receipt := inventory_receipt(state, {"itemId": row["target"]}, exact=True))):
            row.update(status="succeeded", reason="observed_held", receipt=receipt)


async def place_equipment(game, state, item_id, deadline, *, food_target=None):
    """Place the currently observed object and verify its scoped native receipt."""
    if not placement_ready(state) or monotonic() >= deadline:
        return state, None
    item = next((held for held in state["heldItems"] if held.get("itemId") == item_id), None)
    if not item or item.get("hand") not in (0, 1) or not placement_permitted(state, item, food_target):
        return state, None
    original = scope(state)
    start_tick = state["tick"]
    request = {"equipmentDropItem": item_id, "equipmentDropKind": carry_value(state, item),
               "equipmentDropHand": item["hand"]}
    try:
        action = await game.act(state, frames=1, avoidDanger=True, **request, **input_revision(state))
    except ValueError as error:
        if str(error) not in RETRYABLE_INPUT | {"equipment_unavailable", "slot_busy", "unknown_operation"} and not interrupted_by_danger(error):
            raise
        return state, None
    while monotonic() < deadline:
        state = await game.observe()
        if scope(state) != original or not safe_equipment(state):
            break
        if (receipt := interaction(state, action, item_id, "placed", start_tick)) and receipt.get("hand") == item["hand"] and all(
                held.get("itemId") != item_id for held in state["heldItems"]):
            return state, receipt
        if state["tick"] - start_tick > 12:
            break
        await asyncio.sleep(.025)
    return state, None


class Equipment:
    def __init__(self):
        self.scene = None
        self.attempted = {}
        self.check_tick = None
        self.forage_rocks = {}

    def plan(self, state, planner, *, return_shelter=None, strategy=None):
        loadout = state.get("loadout")
        if not equipment_ready(state) or loadout == "light":
            return None
        if (current := scope(state)) != self.scene:
            self.scene, self.attempted, self.check_tick = current, {}, None
        tick = state["tick"]
        if self.check_tick is not None and tick - self.check_tick < 12:
            return None
        self.check_tick = tick
        if state.get("foodPickupCandidate"):
            return None
        held = state["heldItems"]
        preference = state.get("tacticalPreference")
        configured = loadout in ("deter", "armed")
        upgrade = reclaim = False
        if configured:
            if len(held) >= 2:
                return None
        else:
            high_risk = creature_emergences(state, predators=True, limit=1)
            inventory = tuple(hand.get("itemType") for hand in held)
            upgrade = inventory == ("Rock",) and (preference in ("spear_counter", "prioritize_rescue") or high_risk)
            reclaim = inventory == ("Spear",) and preference != "spear_counter"
            if held and not (upgrade or reclaim):
                return None
        if not self.time_available(state, planner, PICKUP_TICKS, return_shelter, strategy):
            return None
        prefer_spear = loadout == "armed" or not configured and preference != "deter_with_rock"
        marks = []
        for mark in loose_equipment(state):
            kind = mark.get("itemType")
            if kind not in (DEFENSIVE_WEAPONS if configured else ("Spear", "Rock")) or mark.get("weaponMode") != "Free":
                continue
            rest = self.forage_rocks.get((tuple(current[0] or ()), state["room"], mark["itemId"]))
            wanted = (loadout_wants_item(state, mark) if configured else
                      not held or upgrade and kind == "Spear" or reclaim and rest is not None)
            if wanted and tick >= self.attempted.get(mark["itemId"], 0) and (rest is None or tick >= rest):
                marks.append(mark)
        if not marks:
            return None
        marks.sort(key=lambda mark: ((mark["itemType"] == "Spear") != prefer_spear,
                                   -item_value(state, mark).base_value if configured else 0,
                                   mark["itemId"] != state.get("itemPickupCandidate"),
                                   abs(mark["x"] - state["x"]) + abs(mark["y"] - state["y"])))
        search = SupportSearch(state)
        for mark in marks:
            drop = (held[0]["itemId"] if upgrade and preference == "spear_counter" and
                    held[0].get("hand") == state.get("nextThrowHand") and placement_permitted(state, held[0]) else None)
            if route := equipment_route(state, mark, search):
                plan, work = route
                if self.time_available(state, planner, work, return_shelter, strategy):
                    return mark, plan, work, drop
        return None

    @staticmethod
    def time_available(state, planner, work, shelter, strategy):
        if type((state.get("habitat") or {}).get("rainTicks")) is not int:
            return False
        budget = planner.return_budget(state, home_target=shelter, witnessed=True)
        if strategy is not None:
            budget = strategy.reserve(budget)
        return budget.remaining >= budget.required + work

    async def acquire(self, game, start, planner, deadline, *, trace=None, strategy=None, return_shelter=None,
                      choice=None, interrupt=None, recover_from=None, outcome=None):
        if outcome is not None:
            outcome.update(reason="equipment_choice_unavailable")
        route_opportunity = choice is not None
        if not (choice := choice or self.plan(start, planner, return_shelter=return_shelter, strategy=strategy)):
            return None
        mark, plan, work, drop = choice
        if not route_opportunity and deadline - monotonic() < work / 40 + .6:
            if outcome is not None:
                outcome.update(reason="equipment_budget_unavailable")
            return None
        item = mark["itemId"]
        if recover_from is None:
            self.attempted[item] = start["tick"] + RETRY_TICKS + work
        original = scope(start)
        if plan is not None and drop:
            # Reach the same planned stance before an explicitly authorized hand
            # placement; item navigation would otherwise grasp into the free hand
            # before the placement has been performed.
            endpoint = plan.transfers[-1].target if plan.transfers else None
            navigation = {key: value for key, value in plan.navigation.items() if key != "id"}
            navigation.update(kind="point", x=endpoint.x if endpoint else navigation["x"],
                              y=endpoint.y if endpoint else navigation["y"])
            plan = replace(plan, navigation=navigation)
        route = SupportRoute(plan, start) if plan else None
        deadline = min(deadline, monotonic() + work / 40 + 1)
        state, next_input, pickup_action, pickup_tick, placement = start, 0.0, None, None, None
        pickup = None
        pickup_input = None
        stopped, reason = False, "equipment_time_limit"
        if trace:
            trace("equipment_started", start, itemId=item, itemType=mark["itemType"],
                  route=[edge.kind for edge in plan.transfers] if plan else [])
        try:
            while True:
                if not getattr(game, "usable", True):
                    reason = "equipment_bridge_unusable"
                    break
                if interrupt and interrupt(state):
                    reason = "equipment_opportunity_ended"
                    break
                tick = state["tick"]
                # Native transition snapshots can temporarily omit the room
                # and habitat identity; the held action still has its old scope.
                if state.get("status") == "transition" and route is not None and route.owns_tunnel_entry(state):
                    if monotonic() >= deadline:
                        break
                    await asyncio.sleep(.025)
                    state = await game.observe()
                    continue
                if (story_identity(state), state.get("slot"), state.get("storySession")) != (
                        story_identity(start), start.get("slot"), start.get("storySession")):
                    reason = "equipment_scope_changed"
                    break
                if pickup := inventory_receipt(state, mark, exact=True):
                    reason = "native_equipment_picked_up"
                    if recover_from is not None and pickup_action is not None:
                        pickup = {**pickup, **(interaction(state, pickup_action, item, "picked_up", pickup_tick) or {})}
                    break
                if monotonic() >= deadline:
                    break
                if (scope(state) != original and route is not None and pickup_action is None
                        and route.reconcile_passage(state)):
                    original = scope(state)
                if scope(state) != original or not safe_equipment(state):
                    reason = "equipment_scope_changed" if scope(state) != original else (
                        "danger" if danger_level(state) is not None or state.get("defenseActive") else "equipment_body_unavailable")
                    break
                if recover_from is None and not self.time_available(
                        state, planner, max(PICKUP_TICKS, work - (tick - start["tick"])), return_shelter, strategy):
                    reason = "equipment_rain_reserve"
                    break
                visible = next((m for m in loose_equipment(state, recover_from) if m["itemId"] == item and (
                    route is not None or recover_from is not None or
                    (m["tileX"], m["tileY"]) == (mark["tileX"], mark["tileY"]))), None)
                if visible is None:
                    if route is None and (pickup_action is None or tick - pickup_tick >= 6):
                        reason = "equipment_target_moved"
                        break
                if pickup_action is not None:
                    applied = input_keys(state)
                    if applied.get("action") == pickup_action and applied.get("pickupBySource"):
                        pickup_input = applied
                    if tick - pickup_tick > 12:
                        # A bounded legacy pulse is not a positioning controller. If
                        # native navigation is now available, hand this same ID to it.
                        fallback = native_plan(state, visible) if visible is not None and recover_from is None and not drop else None
                        if fallback is not None:
                            route = SupportRoute(fallback, state, item_id=item)
                            pickup_action = pickup_tick = None
                            stopped, next_input = False, 0
                            continue
                        reason = "native_equipment_grasp_unconfirmed" if pickup_input else "equipment_pickup_input_receipt_missing"
                        break
                elif monotonic() >= next_input:
                    move = None
                    if route is not None and recover_from is None and not drop:
                        status, move = route.choose(state)
                        if status == "arrived":
                            reason = "native_equipment_inventory_unconfirmed"
                            # Only actual same-ID hands complete acquisition. Retain
                            # the native receipt while its hand observation catches up.
                            stopped = True
                        elif status in ("blocked", "interrupted"):
                            reason = route.failure
                            if route.receipt and not route.receipt.get("reason"):
                                reason = "native_navigation_reason_missing"
                            break
                    elif state.get("itemPickupCandidate") == item:
                        if not stopped:
                            await release_motion(game)
                            stopped = True
                        if drop and placement is None:
                            if placement_ready(state):
                                state, placement = await place_equipment(game, state, drop, min(deadline, monotonic() + .6))
                                if placement is None:
                                    reason = "equipment_placement_unconfirmed"
                                    break
                                continue
                        elif input_keys(state).get("pickup"):
                            await release_motion(game)
                        else:
                            inputs = {"frames": 3, "pickup": True, "equipmentPickup": item}
                            if recover_from is not None and visible.get("forageEmbeddedIn") == recover_from:
                                inputs["equipmentRecoverFrom"] = recover_from
                            pickup_action = await game.act(state, avoidDanger=True, **input_revision(state), **inputs)
                            pickup_tick = tick
                    elif route is not None and not stopped:
                        status, move = route.choose(state)
                        if status == "arrived":
                            await release_motion(game)
                            stopped = True
                            reason = "native_equipment_inventory_unconfirmed"
                        elif status in ("blocked", "interrupted"):
                            reason = route.failure
                            break
                    if move and move[0] != "native_floor_wait":
                        name, inputs = move
                        issued, _ = await issue_guarded_support_move(game, state, planner, route if not stopped else None,
                                                                     name, inputs)
                        if not issued:
                            continue
                        next_input = monotonic() + planner.brain.feedback_frames(name, inputs) / 40
                await asyncio.sleep(.025)
                state = await game.observe()
        except ValueError as error:
            if str(error) not in RETRYABLE_INPUT | {"equipment_unavailable", "slot_busy", "route_hazard_blocked",
                  "support_shortcut_guard", "unknown_operation", "stale_action_revision"} and not interrupted_by_danger(error):
                raise
            reason = "equipment_shortcut_guard" if str(error) == "support_shortcut_guard" else str(error)
        finally:
            if reason == "equipment_time_limit":
                if route is not None and route.action is not None:
                    reason = "equipment_navigation_receipt_missing" if route.receipt is None else "equipment_navigation_time_limit"
                elif pickup_action is not None:
                    reason = "native_equipment_grasp_unconfirmed" if pickup_input else "equipment_pickup_input_receipt_missing"
            if game.has_input and getattr(game, "usable", True) and not asyncio.current_task().cancelling():
                await release_equipment_motion(game, state, original,
                    pickup_action if pickup_action is not None else route.action if route is not None else None)
                if (reason != "equipment_opportunity_ended" and pickup is None
                        and (pickup_action is not None or route is not None and route.action is not None)):
                    state = await game.observe()
                    if (story_identity(state), state.get("slot"), state.get("storySession")) == (
                            story_identity(start), start.get("slot"), start.get("storySession")):
                        pickup = inventory_receipt(state, mark, exact=True)
                        if pickup:
                            reason = "native_equipment_picked_up"
            if outcome is not None:
                outcome.update(reason=reason, pickup=pickup, placement=placement)
                outcome["action"] = pickup_action if pickup_action is not None else route.action if route is not None else None
                if route is not None and route.receipt is not None:
                    outcome["nativeNavigation"] = route.receipt
                if pickup_action is not None:
                    outcome["pickupAction"] = pickup_action
                    outcome["pickupInput"] = pickup_input
            if trace:
                trace("equipment_finished", state, itemId=item, reason=reason, pickup=pickup, placement=placement,
                      nativeNavigation=route.receipt if route is not None else None,
                      pickupAction=pickup_action, pickupInput=pickup_input)
        return {**pickup, **({"placement": placement} if placement else {})} if pickup else None

    async def free_for_food(self, game, state, target, deadline, *, trace=None):
        reason, item_id = food_hand_budget(state, food_target=target)
        if item_id is None:
            return state, reason, None
        scene = scope(state)
        try:
            observed, receipt = await place_equipment(game, state, item_id, min(deadline, monotonic() + .6), food_target=target)
        finally:
            if game.has_input and not asyncio.current_task().cancelling():
                await game.request("release")
        if receipt and any(item.get("itemId") == item_id and item.get("itemType") == "Rock" for item in state["heldItems"]):
            self.forage_rocks = {key: until for key, until in self.forage_rocks.items() if state["tick"] < until}
            self.forage_rocks[(tuple(scene[0] or ()), state["room"], item_id)] = observed["tick"] + 2 * RETRY_TICKS
        if receipt:
            if trace:
                trace("equipment_forage_hand_freed", observed, itemId=item_id, target=target, placement=receipt)
            return observed, "available", receipt
        return observed, "native_placement_unconfirmed", None
