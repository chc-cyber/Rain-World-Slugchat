"""Play a Slugchat role through a model API and a single local MCP session."""

import argparse
import asyncio
from collections import deque
import json
import os
from pathlib import Path
import re
import sys
from time import monotonic

from companion_context import solo_actor_facts
from context.actor_payload import applied_input, creature_emergences
from context.api_decision import MAX_OBJECTIVE, is_food_navigation_target, direct_targets, parse_choice, waypoint_support
from actor_client import ActorError, FATAL_API_ERRORS, ResidentProvider, decision_kind, role_stdio, safe_code
from menu_agent import DEFAULT_PORT, ROLE_SLOTS
from model_api import ModelAPI, ModelAPIError
from resident_encounters import EncounterMonitor
from context.incident_timeline import encounter_actor
from navigation_repair import REPAIR_KIND, repair_messages, repair_navigation


ROOT = Path(__file__).resolve().parent
DEFAULT_OBJECTIVE = "自主生存，雨前补齐食物并安全回到避难所。有余裕时探索已知区域的周边。"
SETTLEMENTS = {"dead", "sleep_screen", "death_screen", "starve_screen", "dream_screen", "tip_screen"}
MCP_ENV = {"PYTHONPATH", "XDG_DATA_HOME", "SLUGCHAT_DATA_DIR", "SLUGCHAT_LEGACY_DATA_DIR", "SLUGCHAT_LEARN_FROM_PLAY",
           "SLUGCHAT_ACTOR_STATUS", "SLUGCHAT_ACTOR_TRACE", "SLUGCHAT_RESIDENT_TRACE", "SLUGCHAT_DECISION_TRACE"}
_FAILED = object()
DECISION_SCOPE = ("epoch", "storySession", "slot", "dangerGeneration")
MAX_INSPECTIONS = 2
ROLE_RETRY_DELAY = 2


def audit(event, **fields):
    print(json.dumps({"event": event, **fields}, ensure_ascii=True), flush=True)


def role_environment(port, key_env):
    return {**{name: os.environ[name] for name in MCP_ENV if name.casefold() != key_env.casefold() and name in os.environ},
            "SLUGCHAT_PORT": str(port), "PYTHONDONTWRITEBYTECODE": "1"}


def actor_error_code(error):
    if isinstance(error, ActorError):
        return safe_code(str(error), "mcp_error")
    if isinstance(error, BaseExceptionGroup):
        for nested in error.exceptions:
            if code := actor_error_code(nested):
                return code
    return None


def role_transport_lost(error):
    from anyio import BrokenResourceError, ClosedResourceError, EndOfStream
    from mcp.shared.exceptions import McpError
    from mcp.types import CONNECTION_CLOSED

    if isinstance(error, BaseExceptionGroup):
        return all(role_transport_lost(child) for child in error.exceptions)
    if isinstance(error, McpError):
        return error.error.code == CONNECTION_CLOSED and error.error.message == "Connection closed"
    return isinstance(error, (ConnectionError, TimeoutError, EOFError, BrokenResourceError, ClosedResourceError,
                              EndOfStream))


async def maintain_role_connection(open_role, play, emit=audit, *, retry_event="role_mcp_retry", delay=ROLE_RETRY_DELAY):
    while True:
        try:
            async with open_role() as call:
                return await play(call)
        except Exception as error:
            if not role_transport_lost(error):
                raise
            emit(retry_event, reason=type(error).__name__)
            await asyncio.sleep(delay)


def same_decision_scene(packet, state):
    return (isinstance(state, dict) and state.get("status") == "ready" and state.get("room") == packet.get("room")
            and all(state.get(key) == value for key, value in (packet.get("scene") or {}).items()))


def same_repair_scope(state, packet):
    return (state.get("status") == "ready" and state.get("room") == packet.get("room")
            and not (state.get("carried") or state.get("defenseActive"))
            and all(state.get(key) == packet[key] for key in (*DECISION_SCOPE, "actionRevision")
                    if packet.get(key) is not None))


def inspect_actor_state(state, view):
    detail = {"view": view, "status": "observed", "room": state.get("room"), **solo_actor_facts(state)}
    if state.get("viewSource"):
        detail["source"] = state["viewSource"]
    for key in ("tick", "foodPickupCandidate", "itemPickupCandidateKnown", "itemPickupCandidate", "danger"):
        if key in state:
            detail[key] = state[key]
    if receipt := applied_input(state):
        detail["appliedInput"] = receipt
    if emergences := creature_emergences(state, limit=8):
        detail["slot"] = state.get("slot")
        detail["creatureEmergences"] = emergences
    habitat = state.get("habitat") or {}
    if type(state.get("food")) is int and type(habitat.get("foodNeeded")) is int:
        detail["food"] = [state["food"], habitat["foodNeeded"]]
    if type(habitat.get("foodMax")) is int:
        detail["foodMax"] = habitat["foodMax"]
    if type(habitat.get("rainTicks")) is int:
        detail["rainSec"] = habitat["rainTicks"] // 40
    return detail


class APIActor:
    def __init__(self, call, provider, objective, *, timeout=15.0, emit=audit):
        self.call = call
        self.provider = provider
        self.objective = objective
        self.timeout = timeout
        self.emit = emit
        self.api_failures = 0
        self.retry_after = 0.0
        self.repair_visited = deque(maxlen=24)
        self.model_turn = asyncio.Lock()
        self.encounters = None

    def start_encounters(self, state):
        if self.encounters is None and state.get("encounterEventsSupported"):
            identity = state.get("encounterActor") or encounter_actor(state)
            if identity is None:
                return
            self.encounters = EncounterMonitor(self, identity, (ActorError, OSError, TimeoutError))
            self.encounters.start()

    def note_continuation(self, update):
        if self.encounters and (receipt := update.get("goalContinuation")):
            self.encounters.record(receipt)

    async def stop_encounters(self, *, flush=False):
        if self.encounters is not None:
            try:
                await self.encounters.stop(flush=flush)
            finally:
                self.encounters = None

    def model_messages(self, packet, kind):
        if kind == REPAIR_KIND:
            return repair_messages(packet)
        raise ValueError(f"Unsupported companion decision: {kind}")

    async def complete_turn(self, packet, messages, max_tokens):
        return await self.provider.complete(messages, max_tokens=max_tokens)

    async def ask(self, packet, parser, *, kind, max_tokens=160, deadline=None):
        if monotonic() < self.retry_after:
            return _FAILED
        started = monotonic()
        try:
            messages = self.model_messages(packet, kind)
            if kind == "companion" and self.encounters and self.encounters.recent:
                # API models can be stateless; include the last verified observations with the next strategic turn.
                payload = json.loads(messages[-1]["content"])
                payload["recentEncounter"] = list(self.encounters.recent)
                messages[-1] = {**messages[-1], "content": json.dumps(payload, ensure_ascii=False, separators=(",", ":"))}
            timeout = self.timeout if deadline is None else max(0.0, deadline - monotonic())
            async with asyncio.timeout(timeout):
                async with self.model_turn:
                    token = decision_kind.set(kind)
                    try:
                        answer = await self.complete_turn(packet, messages, max_tokens)
                        if answer is _FAILED:
                            return _FAILED
                    finally:
                        decision_kind.reset(token)
                value = parser(answer)
        except (ModelAPIError, TimeoutError, ValueError) as error:
            if isinstance(error, ModelAPIError):
                reason = safe_code(error.code, "api_error")
            else:
                reason = "deadline" if isinstance(error, TimeoutError) else "invalid_model_output"
            self.emit("model_result", kind=kind, reason=reason, elapsed_ms=round((monotonic() - started) * 1000))
            if reason in FATAL_API_ERRORS:
                raise ActorError(reason) from None
            self.api_failures = min(self.api_failures + 1, 5)
            self.retry_after = monotonic() + 2 ** (self.api_failures - 1)
            return _FAILED
        self.api_failures = 0
        self.retry_after = 0.0
        self.emit("model_result", kind=kind, reason="received", elapsed_ms=round((monotonic() - started) * 1000))
        return value


    async def update_tactical_preference(self, packet, preference):
        plan = packet.get("tacticalPlan")
        if plan and preference is not None and plan["preference"] != preference:
            result = await self.call("set_tactical_preference", epoch=plan["epoch"],
                                     danger_generation=plan["dangerGeneration"], preference=preference)
            self.emit("tactical_preference", preference=preference, status=safe_code(result.get("status")),
                      reason=safe_code(result.get("reason"), ""))

    async def inspect_decision(self, packet, requested, deadline):
        async def read(tool, **fields):
            try:
                async with asyncio.timeout_at(deadline):
                    return await self.call(tool, **fields)
            except (ActorError, OSError, TimeoutError):
                return None

        if isinstance(requested, tuple):
            view, mouth = requested[:2]
            support = requested[2] if len(requested) == 3 else None
        else:
            view, mouth, support = requested, None, None
        context = await read("companion_context", view="brief")
        missing = {"view": view, "status": "unavailable", "reason": "observation_unavailable"}
        if not isinstance(context, dict):
            return missing, None, []
        state = (context.get("observation") or {}).get("value")
        if not same_decision_scene(packet, state):
            return None, None, []
        detail = inspect_actor_state(state, view)
        cursor, epoch = context.get("cursor"), state.get("epoch")
        scope = {key: state[key] for key in DECISION_SCOPE if type(state.get(key)) is int}
        permitted = len(scope) == len(DECISION_SCOPE) and isinstance(cursor, str) and 0 < len(cursor) <= 200
        authority = {"cursor": cursor, "epoch": epoch} if permitted else None
        targets = direct_targets({"directTargets": context.get("goalCandidates")}) if authority else []

        if view == "local":
            local = await read("observe", view="local")
            if isinstance(local, dict) and not same_decision_scene({**packet, "scene": scope}, local):
                return None, None, []
            habitat = (local or {}).get("habitat") or {}
            if local and local.get("viewRoom") == state["room"] and habitat.get("tiles"):
                detail = inspect_actor_state(local, view)
                detail.update(source=local.get("viewSource") or "local_observation",
                              origin=[habitat.get("tileX"), habitat.get("tileY")], tiles=habitat["tiles"],
                              beamFloors=habitat.get("beamFloors"), landmarks=habitat.get("visible"))
            else:
                detail.update(status="unavailable", reason="local_geometry_unavailable")
        elif view == "failure":
            execution = context.get("goalExecution") or {}
            if diagnostic := execution.get("diagnostic"):
                detail["failure"] = diagnostic
            elif path_failure := execution.get("pathFailure") or packet.get("pathFailure"):
                detail["pathFailure"] = path_failure
            else:
                detail.update(status="unavailable", reason="no_recorded_path_failure")
        elif view == "navigation":
            request = {"target": mouth}
            if is_food_navigation_target(packet, mouth):
                request["target_kind"] = "food"
            if support is not None:
                request["via_support"] = dict(zip(("kind", "x", "y"), support))
            result = await read("inspect_navigation", **request)
            if not result or result.get("status") != "observed":
                detail.update(status="unavailable", reason=(result or {}).get("reason", "navigation_unavailable"),
                              target=mouth)
            elif (result.get("room") != state["room"] or result.get("target") != mouth
                  or any(key in result and result[key] != value for key, value in scope.items())
                  or (support is not None and (len(scope) != len(DECISION_SCOPE)
                      or any(type(result.get(key)) is not int for key in scope)
                      or type(result.get("tick")) is not int or type(state.get("tick")) is not int
                      or result["tick"] < state["tick"]))):
                return None, None, []
            else:
                detail.update({key: result[key] for key in ("target", "tick", "facts", "search", "route", "nativeHint", "reachability")
                               if key in result})
                if support is not None and waypoint_support(waypoint := result.get("waypoint")) == support:
                    detail["waypoint"] = waypoint
        if len(scope) == len(DECISION_SCOPE):
            detail["scene"] = scope
        return detail, authority, targets

    async def try_navigation_repair(self, accepted, packet):
        try:
            return await repair_navigation(self, accepted, packet)
        except (ActorError, OSError, TimeoutError) as error:
            self.emit("navigation_repair_stopped", reason=safe_code(str(error), "observation_unavailable"))
            return None


async def run_role(args, provider):
    from mcp.client.stdio import get_default_environment

    if any(name.casefold() == args.api_key_env.casefold() for name in get_default_environment()):
        raise ActorError("invalid_key_environment")

    env = role_environment(args.actor_port, args.api_key_env)
    if args.role == "companion":
        env.update(SLUGCHAT_COOP_WAIT_EVENTS="1", SLUGCHAT_MODEL_LIFECYCLE="1")
    name = args.menu_agent_name or (f"API P{args.slot}" if args.slot else "API")

    def open_role():
        return role_stdio(env, args.role == "companion", name=name, slot=args.slot)

    companion = None

    async def play(call):
        nonlocal companion
        if args.role == "solo":
            from resident_solo import play_resident
            return await play_resident(call, ResidentProvider(call, provider), args.objective, name=name, timeout=args.timeout,
                                       continue_cycles=args.continue_cycles, emit=audit, slot=args.slot)
        from codex_companion import CompanionActor
        if companion is None:
            companion = CompanionActor(call, provider, args.objective, timeout=args.timeout,
                                       slot=getattr(args, "slot", None), save_thread=None)
        else:
            companion.reconnect(call)
        return await companion.play()

    await maintain_role_connection(open_role, play)


async def check_connection(provider, timeout):
    packet = {"room": "connection_check", "choices": {"exit": [[1, "0,0", None, 1]]}}
    messages = [{"role": "system", "content": '连接测试。返回 {"choice":1}。'},
                {"role": "user", "content": json.dumps(packet)}]
    async with asyncio.timeout(timeout):
        answer = parse_choice(await provider.complete(messages, max_tokens=64), packet)
    if answer != 1:
        raise ActorError("connection_choice_invalid")
    audit("connection_check", status="ready")


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--base-url", default=os.environ.get("SLUGCHAT_API_BASE_URL"))
    parser.add_argument("--model", default=os.environ.get("SLUGCHAT_API_MODEL"))
    parser.add_argument("--api-key-env", default="SLUGCHAT_API_KEY", metavar="NAME")
    parser.add_argument("--reasoning-effort", choices=("none", "low", "high", "max"))
    parser.add_argument("--objective", default=DEFAULT_OBJECTIVE)
    parser.add_argument("--actor-port", type=int, default=os.environ.get("SLUGCHAT_PORT", DEFAULT_PORT))
    parser.add_argument("--timeout", type=float, default=15.0)
    parser.add_argument("--role", choices=("solo", "companion"), default="solo")
    parser.add_argument("--slot", type=int, choices=ROLE_SLOTS, help="Require the player to assign this seat")
    parser.add_argument("--menu-agent-name", help="Registration name in the in-game roster")
    parser.add_argument("--continue-cycles", action="store_true")
    parser.add_argument("--check", action="store_true", help="Validate provider output without starting the game client")
    args = parser.parse_args(argv)
    if not args.base_url or not args.model:
        parser.error("provide --base-url and --model or their environment variables")
    if not re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]*", args.api_key_env):
        parser.error("pass the name of a key environment variable")
    if not 1 <= args.actor_port <= 65535 or not .25 <= args.timeout <= 60:
        parser.error("actor port must be 1-65535 and timeout must be 0.25-60 seconds")
    if not args.objective.strip() or len(args.objective.strip()) > MAX_OBJECTIVE:
        parser.error(f"an objective must have 1-{MAX_OBJECTIVE} characters")
    args.objective = args.objective.strip()
    if args.continue_cycles and args.role != "solo":
        parser.error("--continue-cycles requires --role solo")
    if args.menu_agent_name is not None and not 1 <= len(args.menu_agent_name.strip()) <= 48:
        parser.error("--menu-agent-name requires a name of 1 to 48 characters")
    try:
        provider = ModelAPI(args.base_url, args.model, os.environ.get(args.api_key_env, ""), timeout=args.timeout,
                            reasoning_effort=args.reasoning_effort)
        asyncio.run(check_connection(provider, args.timeout) if args.check else run_role(args, provider))
    except ModelAPIError as error:
        audit("error", reason=safe_code(error.code, "api_error"))
        return 1
    except ActorError as error:
        audit("error", reason=safe_code(str(error), "mcp_error"))
        return 1
    except ExceptionGroup as error:
        # The MCP stdio task group wraps the public runner error when the child closes.
        audit("error", reason=actor_error_code(error) or "mcp_error")
        return 1
    except (OSError, ValueError, TimeoutError, ImportError):
        audit("error", reason="invalid_connection_result" if args.check else "mcp_unavailable")
        return 1
    except KeyboardInterrupt:
        return 130
    return 0


if __name__ == "__main__":
    # The companion runtime imports api_actor. Share its error and state types with the CLI runner.
    sys.modules.setdefault("api_actor", sys.modules[__name__])
    raise SystemExit(main())
