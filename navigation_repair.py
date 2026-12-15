"""Bounded model-authored repair of an observed navigation gap."""

import asyncio
import json
import re
from contextvars import ContextVar
from dataclasses import dataclass
from math import isfinite
from time import monotonic

from action_script import ActionScriptStep, MAX_SCRIPT_STEPS, MAX_SCRIPT_TICKS
from context.coop_rain import RAIN_NEAR_TICKS
from threat_state import danger_level, route_danger


REPAIR_KIND = "navigation_repair"
repair_response = ContextVar("navigation_repair_response", default=False)
REPAIR_ATTEMPTS = 3
REPAIR_MODEL_SECONDS = 32
REPAIR_TOTAL_SECONDS = 48
REPAIR_COOLDOWN_TICKS = 240
_TICKS_PER_SECOND = 40
_ACTION_RESERVE_SECONDS = (MAX_SCRIPT_TICKS / _TICKS_PER_SECOND) + 2
_NAV_SNAPSHOT_TICKS = 48
_REPLAN_SCOPE = ("slot", "epoch", "storySession", "dangerGeneration")
_AXES = ("x", "y", "footX", "footY")
_SCOPE = ("room", "slot", "epoch", "storySession", "dangerGeneration", "actionRevision")
_POSTURE = ("bodyMode", "animation", "standing", "grounded", "jumpStun")
_PORTAL = re.compile(r"\d{1,4},\d{1,4}\Z")
_REPAIRABLE = {"no_progress", "target_unavailable", "time_limit", "no_known_route", "target_ledge_unconfirmed",
               "no_path_in_current_graph", "search_budget_exhausted", "route_unresolved"}
_CONDITIONS = ("launch", "beam", "floor", "settled", "grounded", "position")
REPAIRABLE_PREFLIGHT = {"no_path_in_current_graph", "search_budget_exhausted", "route_unresolved"}


@dataclass(frozen=True)
class RepairAlternative:
    kind: str
    target: str
    mouth: str

    def packet(self):
        return {"kind": self.kind, "target": self.target, "firstExit": self.mouth}


@dataclass(frozen=True)
class RepairStop:
    reason: str
    room: str
    scope: tuple
    cycle: int | None
    kind: str
    target: str
    mouth: str
    alternative: RepairAlternative | None = None
    repeated: bool = False
    action_revision: int | None = None

    def applies(self, state):
        cycle = (state.get("habitat") or {}).get("cycle", state.get("cycle"))
        scope = state.get("scene") or state
        return (state.get("status") == "ready" and state.get("room") == self.room
                and tuple(scope.get(key) for key in _REPLAN_SCOPE) == self.scope
                and (cycle is None or cycle == self.cycle)
                and state.get("viewRoom", self.room) == self.room
                and state.get("actionRevision", self.action_revision) == self.action_revision
                and not (state.get("carried") or state.get("defenseActive") or state.get("dangerBlocksRoute"))
                and (state.get("dangerLevel") or danger_level(state)) not in ("caution", "emergency"))

    def packet(self):
        return {"reason": self.reason, "kind": self.kind, "target": self.target, "blockedMouth": self.mouth}


def _conditions_schema():
    def condition(kinds, coordinate):
        return {"type": "object", "properties": {"kind": {"type": "string", "enum": kinds},
                    "x": coordinate, "y": coordinate, "tolerance": coordinate},
                "required": ["kind", "x", "y", "tolerance"], "additionalProperties": False}

    return {"anyOf": [{"type": "null"}, condition(["launch", "settled", "grounded"], {"type": "null"}),
                      condition(["beam", "floor", "position"], {"type": ["number", "null"]})]}


REPAIR_SCHEMA = {"type": "object", "properties": {
    "landing": {"type": ["integer", "null"]},
    "steps": {"type": "array", "items": {"type": "object", "properties": {
        "frames": {"type": "integer"}, "x": {"type": "integer"}, "y": {"type": "integer"},
        "jump": {"type": "boolean"}, "until": _conditions_schema()},
        "required": ["frames", "x", "y", "jump", "until"], "additionalProperties": False}}},
    "required": ["landing", "steps"], "additionalProperties": False}

_PROMPT = (
    "Repair one missing move in Rain World using only observed geometry and native body feedback. "
    "Return JSON {\"landing\": number, \"steps\": [...]}, or {\"landing\": null, \"steps\": []} to decline. "
    "Landing is a numbered observed floor. When lockedLanding is present, use its number. "
    "The tested success is native landing plus both chunks settled at that floor. Choose only what you can reach "
    "with a safe fallback on failure. # is solid, = is floor, | vertical pole, - horizontal beam, . open, ? unknown. "
    "Rows go from maxY down. Each tile is 20 world units and its center is tile*20+10. Positive x right, positive y up. "
    "Inputs are held per native tick. Each step has frames 1–40, x and y -1/0/1, jump true/false, and until null "
    "or {kind: launch|beam|floor|settled|grounded|position, x, y, tolerance}. For launch, settled or grounded, "
    "all three coordinate fields MUST be null. Only beam, floor and position can use coordinates. "
    "At most 8 steps and 120 ticks total. For a higher platform, verify the starting stance and use up with "
    "steering toward an observed lip to enable the native ledge pull-up. Release jump after launch. "
    "An unmet until condition STOPS the whole script. Use a short timed step instead if you intend to follow it "
    "with another input, such as a fresh jump after approaching a wall. "
    "Up at a pole can grab/climb it. End with a timed neutral step of about 10 ticks (until null) after landing; "
    "a settled condition requires a NEW native settle in that step and can time out if you have already landed. "
    "If the previous script failed, use its actual consumed step and end pose to change the missing phase. "
    "The remainingRepairSec is shared by drafting, execution, and any revisions. "
    "If the only route needs a missing resource or permission, decline and let the next goal decision handle it. "
    "Do not simply repeat the same script. Previous success receipts are only examples with their saved setup conditions."
)


def repair_messages(packet):
    return [{"role": "system", "content": _PROMPT},
            {"role": "user", "content": json.dumps(packet, ensure_ascii=False, separators=(",", ":"))}]


def parse_repair(text, landings, locked=None):
    if not isinstance(text, str) or len(text) > 6000:
        raise ValueError("invalid_navigation_script")

    def unique(pairs):
        value = dict(pairs)
        if len(value) != len(pairs):
            raise ValueError("duplicate_navigation_script_field")
        return value

    try:
        decision = json.loads(text, object_pairs_hook=unique)
    except RecursionError as error:
        raise ValueError("invalid_navigation_script") from error
    if not isinstance(decision, dict) or decision.keys() != {"landing", "steps"}:
        raise ValueError("invalid_navigation_script")
    landing, raw = decision["landing"], decision["steps"]
    if landing is None and raw == []:
        return None
    if type(landing) is not int or landing not in landings or locked is not None and landing != locked:
        raise ValueError("unobserved_navigation_landing")
    if not isinstance(raw, list) or not 1 <= len(raw) <= MAX_SCRIPT_STEPS:
        raise ValueError("invalid_navigation_steps")
    for step in raw:
        if (not isinstance(step, dict) or step.keys() - {"frames", "x", "y", "jump", "until"}
                or "jump" in step and type(step["jump"]) is not bool
                or step.get("until") is not None and (not isinstance(step["until"], dict)
                    or step["until"].get("kind") not in _CONDITIONS)):
            raise ValueError("invalid_navigation_step")
    steps = [ActionScriptStep.model_validate(step).model_dump(exclude_none=True, exclude_defaults=True) for step in raw]
    if sum(step["frames"] for step in steps) > MAX_SCRIPT_TICKS:
        raise ValueError("navigation_script_tick_budget")
    return landing, steps


def repair_target(accepted, packet):
    if packet.get("status") != "ready" or packet.get("carried") or packet.get("dangerBlocksRoute"):
        return None
    execution = packet.get("goalExecution") or {}
    short = packet.get("goal") if isinstance(packet.get("goal"), (list, tuple)) else ()
    if not execution and (not isinstance(short, (list, tuple)) or not short):
        return None
    status = execution.get("status") or (short[0] if short else None)
    reason = execution.get("reason") or (short[1] if len(short) > 1 else None)
    path = execution.get("pathFailure") or packet.get("pathFailure") or {}
    failure = execution.get("diagnostic") or path.get("diagnostic") or {}
    if (execution.get("goalId", accepted.get("goalId")) != accepted.get("goalId")
            or execution.get("kind", accepted.get("kind")) != accepted.get("kind")
            or execution.get("target", accepted.get("target")) != accepted.get("target") or status != "blocked"
            or reason not in _REPAIRABLE and failure.get("category") not in {"route_unresolved", "execution_failed",
                "execution_budget_exhausted", "precondition_failed"}):
        return None
    kind, target = accepted.get("kind"), accepted.get("target")
    if kind in ("known_route", "solo_intent", "shelter"):
        leg = path.get("leg")
        if not isinstance(leg, (tuple, list)) or len(leg) != 2 or leg[0] != packet.get("room"):
            return None
        target = leg[1]
    elif kind not in ("exit", "tunnel", "food") or accepted.get("room") != packet.get("room"):
        return None
    if kind == "food":
        return ((target, failure or {"reason": reason}) if isinstance(target, str) and 0 < len(target) <= 80
                and not _PORTAL.fullmatch(target) else None)
    return (target, failure or {"reason": reason}) if isinstance(target, str) and _PORTAL.fullmatch(target) else None


def repair_ready(state):
    habitat = state.get("habitat") or {}
    return (state.get("status") == "ready" and state.get("room") and state.get("viewRoom") == state["room"]
            and state.get("intent") == "manual" and type(state.get("tick")) is int
            and "actionScript" in state and not state.get("carried")
            and not state.get("breathControl") and not state.get("breathSurfacing")
            and (state.get("submersion") or 0) <= .12 and not state.get("jumpStun")
            and not route_danger(state, caution="any", room_wide=True)
            and not habitat.get("doorClosing") and not habitat.get("shelter") and not habitat.get("gate")
            and type(habitat.get("rainTicks")) is int
            and all(type(state.get(key)) in (int, float) and isfinite(state[key]) for key in (*_AXES, "vx", "vy")))


def same_repair_scene(state, other):
    return all(state.get(key) == other.get(key) for key in _SCOPE)


def repair_rain_slack(state, context=None):
    """Seconds available to experiment after current return, closure and meal costs."""
    from exploration import Exploration

    habitat = state["habitat"]
    current_rain = habitat["rainTicks"]
    observed = ((context or {}).get("observation") or {}).get("value") or {}
    plan = (context or {}).get("foodPlan") or {}
    follow = ((context or {}).get("coopRain") or {}).get("follow") or {}
    observed_habitat = observed.get("habitat") or {}
    snapshot_rain = observed_habitat.get("rainTicks")
    if type(snapshot_rain) is int:
        current_rain = min(current_rain, snapshot_rain)
    needed, food = observed_habitat.get("foodNeeded", habitat.get("foodNeeded")), observed.get("food", state.get("food"))
    meals = max(0, needed - food) if type(needed) is int and type(food) is int else 0
    if type(plan.get("deficit")) is int:
        meals = max(0, plan["deficit"])
    follow_floor = follow.get("requiredTicks")
    reserve = max(RAIN_NEAR_TICKS, follow_floor) if type(follow_floor) is int else RAIN_NEAR_TICKS
    slack = (current_rain - reserve - meals * Exploration.DEFAULT_MEAL_TICKS) / _TICKS_PER_SECOND
    if type(snapshot_rain) is int:
        elapsed = max(0, snapshot_rain - current_rain) / _TICKS_PER_SECOND
        if type(plan.get("spareSec")) is int:
            slack = min(slack, plan["spareSec"] - elapsed - meals * Exploration.DEFAULT_MEAL_TICKS / _TICKS_PER_SECOND)
            if meals and type(plan.get("afterMealsSec")) is int:
                slack = min((current_rain - reserve) / _TICKS_PER_SECOND,
                            plan["spareSec"] - elapsed, plan["afterMealsSec"] - elapsed)
    return slack


def current_context(state, context):
    observed = (context.get("observation") or {}).get("value") or {}
    tick = observed.get("tick")
    return (observed.get("status") == "ready" and observed.get("viewRoom") == state["room"]
            and observed.get("intent") == "manual" and not observed.get("carried")
            and not route_danger(observed, caution="any", room_wide=True)
            and all(key in observed and observed[key] == state.get(key) for key in _SCOPE)
            and type(state.get("tick")) is int and type(tick) is int and 0 <= tick - state["tick"] <= _NAV_SNAPSHOT_TICKS)


def alternate_mouths(state, context, accepted, mouth):
    """Return differently routed edges granted for this destination or a running return goal."""
    from journey_memory import portal_key

    kind, target = accepted.get("kind"), accepted.get("target")
    cursor = context.get("cursor")
    candidates = (context.get("goalCandidates") or ()) if isinstance(cursor, str) and cursor else ()
    alternate = {}
    if kind in ("known_route", "solo_intent"):
        alternate.update((first, RepairAlternative("known_route", target, first)) for row in candidates
                         if row.get("kind") == "known_route" and row.get("target") == target
                         and (first := row.get("firstExit")))
    elif kind == "exit" and not accepted.get("viaSupport"):
        destination = next((row.get("traversedDestination") for row in candidates
                            if row.get("kind") == "exit" and row.get("target") == mouth), None)
        if destination:
            alternate.update((first, RepairAlternative("exit", first, first)) for row in candidates
                             if row.get("kind") == "exit" and row.get("traversedDestination") == destination
                             and (first := row.get("target")))
    returning = context.get("survival") or {}
    shelters = {target} if kind == "shelter" else set()
    if returning.get("room") == state["room"] and returning.get("status") == "returning" and (shelter := returning.get("target")):
        shelters.add(shelter)
    alternate.update((first, RepairAlternative("shelter", row["target"], first)) for row in candidates
                     if row.get("kind") == "shelter" and row.get("target") in shelters
                     and (first := row.get("firstExit")))
    if "start_companion_shelter" in (context.get("availableActions") or ()):
        alternate.update((first, RepairAlternative("shelter", row["room"], first))
                         for row in (context.get("coopRain") or {}).get("shelters", ()) if row.get("room") in shelters
                         and row.get("canAttempt") is True and row.get("feasible") is True and (first := row.get("firstExit")))
    return [alternate[key] for mark in (state["habitat"].get("visible") or ())
            if mark.get("kind") == "exit" and (key := portal_key(mark)) != mouth and key in alternate]


async def verified_alternative(actor, state, context, accepted, mouth):
    from journey_memory import portal_key

    before = context["observation"]["value"]["tick"]
    for alternative in alternate_mouths(state, context, accepted, mouth):
        target = alternative.mouth
        details = await actor.call("inspect_navigation", target=target)
        tick = details.get("tick")
        facts = details.get("facts") or {}
        if (details.get("status") != "observed" or details.get("target") != target
                or any(key not in details or details[key] != state.get(key) for key in _SCOPE)
                or type(tick) is not int or not before <= tick <= state["tick"] + _NAV_SNAPSHOT_TICKS
                or facts.get("kind") != "exit" or any(type(facts.get(key)) is not int for key in ("tileX", "tileY"))
                or portal_key(facts) != target):
            continue
        if ((details.get("nativeHint") or {}).get("complete") is True
                or (details.get("nativeSegment") or {}).get("status") == "direct"):
            return alternative
    return None


def breakpoint_key(state, target, inspected, waypoint):
    habitat = state["habitat"]
    source = inspected.get("fromSupport") or {}
    failure = inspected.get("breakpoint") or {}
    landing = waypoint or failure.get("toSupport")
    if not isinstance(landing, (list, tuple)):
        landing = tuple((point.get("tileX"), point.get("tileY")) for point in inspected.get("landingSupports") or ())
    departure = (tuple(source.get(key) for key in ("kind", "tileX", "tileY")) if source else
                 ("rear_tile", int(state["footX"] // 20), int(state["footY"] // 20)))
    terrain = inspected.get("terrain") or {}
    geometry = terrain.get("minX"), terrain.get("maxY"), tuple(terrain.get("rows") or ())
    return (tuple(state.get(key) for key in ("slot", "storySession", "epoch", "room", "dangerGeneration")),
            tuple(habitat.get(key) for key in ("campaign", "saveSlot", "seed", "cycle")), target,
            departure, tuple(landing), geometry)


def previously_repaired(visited, key, tick):
    return any(earlier == key and 0 <= tick - recorded < REPAIR_COOLDOWN_TICKS for earlier, recorded in visited)


def stop_for_replan(actor, state, accepted, mouth, repair_key, reason, alternative=None):
    key = (repair_key, reason, alternative)
    repeated = previously_repaired(actor.repair_visited, key, state["tick"])
    if not repeated:
        actor.repair_visited.append((key, state["tick"]))
    actor.emit("navigation_repair_stopped", target=mouth, reason=reason, repeated=repeated,
               **({"alternative": alternative.mouth} if alternative else {}))
    return RepairStop(reason, state["room"], tuple(state.get(key) for key in _REPLAN_SCOPE),
                      state["habitat"].get("cycle"), accepted["kind"], accepted["target"], mouth,
                      alternative=alternative, repeated=repeated, action_revision=state.get("actionRevision"))


def start_signature(state):
    return {key: state[key] for key in (*_SCOPE, *_AXES, *_POSTURE, "tick", "vx", "vy") if state.get(key) is not None}


def same_repair_start(before, after):
    return (same_repair_scene(before, after) and all(before.get(key) == after.get(key) for key in _POSTURE)
            and all(abs(before[key] - after[key]) <= 5 for key in _AXES)
            and all(abs(before[key] - after[key]) <= 1.5 for key in ("vx", "vy")))


def repair_feedback(result, steps, after):
    native = result.get("native") or {}
    return {key: result[key] for key in ("status", "reason", "revision", "comparable", "comparison", "progress") if key in result} | {
        "previousSteps": steps, "nativeSteps": (native.get("steps") or ())[-8:],
        "endPose": {key: after.get(key) for key in (*_AXES, *_POSTURE, "vx", "vy", "nativeMotion")}}


async def inspect_repair_start(actor, state, room_start, query, failure, waypoint, *, settling, read_only=False):
    from navigation_feedback import inspect_breakpoint

    deadline = monotonic() + 2.5
    while repair_ready(state) and same_repair_scene(room_start, state):
        if not read_only and (abs(state["vx"]) > 1.5 or abs(state["vy"]) > 2.5):
            if monotonic() >= deadline:
                return state, {"status": "unavailable", "reason": "no_stable_departure_support"}
            await asyncio.sleep(.12)
            state = await actor.call("observe", view="full")
            continue
        details = await actor.call("inspect_navigation", **query)
        inspected = inspect_breakpoint(state, query["target"], details, failure=failure, waypoint=waypoint)
        if (not settling or inspected.get("reason") != "no_stable_departure_support" or monotonic() >= deadline):
            return state, inspected
        await asyncio.sleep(.12)
        state = await actor.call("observe", view="full")
    return state, {"status": "unavailable", "reason": "no_safe_native_start"}


async def remember_landing(actor, memory, departure, state, result, steps, source, target):
    prior = None
    deadline = monotonic() + 1.1
    while repair_ready(state) and same_repair_scene(departure, state):
        saved = memory.record(departure, state, result, steps, source_support=source,
                              target_support=target, settled_prior=prior)
        if saved or monotonic() >= deadline:
            return saved
        prior = state
        await asyncio.sleep(.10)
        state = await actor.call("observe", view="full")
    return None


def tighten_repair_deadline(clock, state, context):
    slack = repair_rain_slack(state, context)
    if slack <= _ACTION_RESERVE_SECONDS:
        return False
    clock.reschedule(min(clock.when(), monotonic() + slack))
    return True


async def repair_context(actor, mouth, state):
    context = await actor.call("companion_context", view="brief")
    if not current_context(state, context):
        actor.emit("navigation_repair_stopped", target=mouth, reason="scene_changed")
        return None
    return context


def capture_breakpoint(actor, directory, state, inspected, waypoint, key, failure):
    from navigation_breakpoint_evidence import NavigationBreakpointLog

    observation_key = (key, "snapshot")
    if inspected.get("status") != "observed" or previously_repaired(actor.repair_visited, observation_key, state["tick"]):
        return
    evidence_id = NavigationBreakpointLog(directory).record(state, inspected, waypoint=waypoint)
    actor.repair_visited.append((observation_key, state["tick"]))
    actor.emit("navigation_repair_inspected", room=state["room"], target=key[2], failure=failure, pose=inspected.get("pose"),
               count=len(inspected.get("landingSupports") or ()), evidence=evidence_id)


async def repair_replan(actor, accepted, mouth, state, context, clock, key):
    if tighten_repair_deadline(clock, state, context):
        alternative = await verified_alternative(actor, state, context, accepted, mouth)
    else:
        alternative = None
        try:
            async with asyncio.timeout(_NAV_SNAPSHOT_TICKS / _TICKS_PER_SECOND):
                alternative = await verified_alternative(actor, state, context, accepted, mouth)
        except TimeoutError:
            pass
        if alternative is None:
            return stop_for_replan(actor, state, accepted, mouth, key, "rain_slack")
    if alternative:
        return stop_for_replan(actor, state, accepted, mouth, key, "verified_alternative", alternative)
    return None


async def repair_navigation(actor, accepted, packet):
    selected = repair_target(accepted, packet)
    if not selected:
        return None
    mouth, failure = selected
    try:
        async with asyncio.timeout_at(monotonic() + REPAIR_TOTAL_SECONDS) as clock:
            return await repair_breakpoint(actor, accepted, packet, mouth, failure, clock)
    except TimeoutError:
        actor.emit("navigation_repair_stopped", target=mouth, reason="repair_deadline")
        return None


async def repair_breakpoint(actor, accepted, packet, mouth, failure, clock):
    from navigation_feedback import inspect_breakpoint
    from rsi_navigation_memory import RSINavigationMemory
    from memory import player_data_directory

    waypoint = tuple(accepted.get("viaSupport") or ())
    if waypoint and waypoint[0] != "floor":
        return None
    first = await actor.call("observe", view="full")
    packet_scope = {key: packet[key] for key in _SCOPE if key in packet} | (packet.get("scene") or {})
    if (first.get("room") != packet["room"] or not repair_ready(first)
            or any(first.get(key) != value for key, value in packet_scope.items())):
        actor.emit("navigation_repair_stopped", target=mouth, reason="no_safe_native_start")
        return None
    raw_slack = (first["habitat"]["rainTicks"] - RAIN_NEAR_TICKS) / _TICKS_PER_SECOND

    query = {"target": mouth}
    if accepted.get("kind") == "food":
        query["target_kind"] = "food"
    if waypoint:
        query["via_support"] = dict(zip(("kind", "x", "y"), waypoint))
    directory = player_data_directory()
    if raw_slack <= _ACTION_RESERVE_SECONDS:
        key = breakpoint_key(first, mouth, {}, waypoint)
        try:
            async with asyncio.timeout(_NAV_SNAPSHOT_TICKS / _TICKS_PER_SECOND):
                state, inspected = await inspect_repair_start(actor, first, first, query, failure, waypoint or None,
                                                              settling=False, read_only=True)
                key = breakpoint_key(state, mouth, inspected, waypoint)
                capture_breakpoint(actor, directory, state, inspected, waypoint, key, failure)
                if context := await repair_context(actor, mouth, state):
                    if stop := await repair_replan(actor, accepted, mouth, state, context, clock, key):
                        return stop
        except TimeoutError:
            pass
        return stop_for_replan(actor, first, accepted, mouth, key, "rain_slack")
    clock.reschedule(min(clock.when(), monotonic() + raw_slack))
    memory = RSINavigationMemory(directory)
    locked = parent = feedback = None
    choices, old_steps = {}, None
    state = first
    for revision in range(REPAIR_ATTEMPTS):
        state, inspected = await inspect_repair_start(actor, state, first, query, failure, waypoint or None, settling=revision > 0)
        if inspected.get("status") != "observed":
            actor.emit("navigation_repair_stopped", target=mouth, reason=inspected.get("reason"))
            return None
        if locked is None:
            choices = dict(enumerate(inspected.get("landingSupports") or (), 1))
            if not choices:
                return None
        else:
            wanted = choices[locked]
            if not any((point["tileX"], point["tileY"]) == (wanted["tileX"], wanted["tileY"])
                       for point in inspected.get("landingSupports") or ()):
                return None
        if revision == 0:
            repair_key = breakpoint_key(state, mouth, inspected, waypoint)
            capture_breakpoint(actor, directory, state, inspected, waypoint, repair_key, failure)
        if not (context := await repair_context(actor, mouth, state)):
            return None
        if stop := await repair_replan(actor, accepted, mouth, state, context, clock, repair_key):
            return stop
        if revision == 0 and previously_repaired(actor.repair_visited, repair_key, state["tick"]):
            actor.emit("navigation_repair_stopped", target=mouth, reason="breakpoint_cooldown")
            return None
        model_deadline = min(clock.when() - _ACTION_RESERVE_SECONDS, monotonic() + REPAIR_MODEL_SECONDS)
        if model_deadline <= monotonic():
            actor.emit("navigation_repair_stopped", target=mouth, reason="repair_deadline")
            return None
        if revision == 0:
            actor.repair_visited.append((repair_key, state["tick"]))
        recent = memory.matching(state, target_support=waypoint or None)
        model_packet = {**inspected, "landingSupports": [{"number": number, **point} for number, point in choices.items()],
                        "lockedLanding": locked, "attempt": revision + 1,
                        "previousReceipt": feedback, "matchingExperience": recent,
                        "remainingRepairSec": max(0, int(clock.when() - monotonic()))}
        mode = repair_response.set(True)
        try:
            decision = await actor.ask(model_packet, lambda answer: parse_repair(answer, choices, locked),
                                       kind=REPAIR_KIND, max_tokens=1200, deadline=model_deadline)
        finally:
            repair_response.reset(mode)
        if monotonic() >= model_deadline:
            actor.emit("navigation_repair_stopped", target=mouth, reason="repair_deadline")
            return None
        if not isinstance(decision, tuple):
            actor.emit("navigation_repair_stopped", target=mouth, reason="no_script")
            return None
        landing, steps = decision
        if steps == old_steps and feedback:
            actor.emit("navigation_repair_stopped", target=mouth, reason="repeated_script")
            return None
        launch = await actor.call("observe", view="full")
        if not repair_ready(launch) or not same_repair_start(state, launch):
            actor.emit("navigation_repair_stopped", target=mouth, reason="start_changed")
            return None
        if not (context := await repair_context(actor, mouth, launch)):
            return None
        if stop := await repair_replan(actor, accepted, mouth, launch, context, clock, repair_key):
            return stop
        locked, old_steps = landing, steps
        point = choices[locked]
        live_details = await actor.call("inspect_navigation", **query)
        verified = inspect_breakpoint(launch, mouth, live_details, failure=failure, waypoint=waypoint or None)
        if not any((point["tileX"], point["tileY"]) == (other["tileX"], other["tileY"])
                   for other in verified.get("landingSupports") or ()):
            actor.emit("navigation_repair_stopped", target=mouth, reason="landing_changed")
            return None
        current = await actor.call("observe", view="full")
        if (not repair_ready(current) or not same_repair_start(launch, current)
                or not 0 <= current["tick"] - live_details["tick"] <= _NAV_SNAPSHOT_TICKS):
            actor.emit("navigation_repair_stopped", target=mouth, reason="start_changed")
            return None
        if not tighten_repair_deadline(clock, current, context):
            return stop_for_replan(actor, current, accepted, mouth, repair_key, "rain_slack")
        if clock.when() - monotonic() <= sum(step["frames"] for step in steps) / _TICKS_PER_SECOND + 2:
            actor.emit("navigation_repair_stopped", target=mouth, reason="repair_deadline")
            return None
        launch = current
        success = {"kind": "floor", "x": point["x"], "y": point["y"], "tolerance": point.get("tolerance", 20)}
        arguments = {"previous_attempt": parent} if parent else {"success": success}
        actor.emit("navigation_repair_script", target=mouth, landing=point, steps=steps, revision=revision + 1)
        result = await actor.call("run_action_script", epoch=launch["epoch"], steps=steps,
                                  expected_start=start_signature(launch), **arguments)
        state = await actor.call("observe", view="full")
        feedback = repair_feedback(result, steps, state)
        actor.emit("navigation_repair_receipt", target=mouth, revision=revision + 1, result=result)
        if result.get("status") == "succeeded" and same_repair_scene(first, state):
            source = verified.get("fromSupport")
            source = (source["kind"], source["tileX"], source["tileY"]) if source else None
            saved = await remember_landing(actor, memory, launch, state, result, steps, source,
                                           (point["kind"], point["tileX"], point["tileY"]))
            if not saved:
                actor.emit("navigation_repair_stopped", target=mouth, reason="native_landing_not_verified_for_reuse")
                return None
            actor.emit("navigation_repair_succeeded", room=state["room"], target=mouth, landing=point,
                       saved=bool(saved), attempt=result.get("attempt"))
            return mouth, (live_details.get("facts") or {}).get("kind")
        if result.get("status") != "failed" or not result.get("canRevise") or not result.get("attempt"):
            return None
        parent = result["attempt"]
    return None
