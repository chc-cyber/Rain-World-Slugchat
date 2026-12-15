"""Serve the actor over MCP stdio. Use --host for game administration and QA."""

import argparse
import asyncio
import json
import logging
import os
import sys
from contextlib import asynccontextmanager, suppress
from functools import wraps
from pathlib import Path
from time import monotonic, monotonic_ns, time_ns
from typing import Annotated
from uuid import uuid4

if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--host", action="store_true", help="Expose host and playtest tools")
    mode.add_argument("--actor", action="store_true", help="Expose actor tools (the default)")
    profiles = parser.add_mutually_exclusive_group()
    for name in ("coop", "debug"):
        profiles.add_argument("--" + name, dest="profile", action="store_const", const=name)
    profiles.add_argument("--profile", choices=("actor", "coop", "debug"), default="actor")
    parser.set_defaults(profile="actor")
    args = parser.parse_args()
    if args.host and args.profile != "actor":
        parser.error("--profile applies to the actor server")

from mcp.server.fastmcp import FastMCP
from pydantic import Field

from actor_status import ActorModelStatus, publish_model_status, record_scope
from actor_session import ActorSessionIdentity, actor_scope
from companion_context import solo_goal_profile
from intent_lifecycle import observe_solo_slot, ready_solo_body
from context.actor_payload import fields, short_observation
from context.coop_wait import cooperative_wait_scene
from corridor_climb import corridor_finished_after
from event_stream import EventStream
from gameplay_experience import GameplayExperience
from memory import player_data_directory
from memory.paths import _data_directory
from memory.exit_history import PROBE_INTERVAL, watch_connected_game
from memory.history_background import schedule_history_maintenance
from menu_agent import DEFAULT_PORT, MenuAgent, exchange
from role_control import RoleControl, control_actor_tool
from tactical_preferences import TacticalPreference, apply_courage, apply_preference
from runtime_status import SOURCE_ROOT, ExecutorRuntime, bridge_status, installed_plugin, role_scope
from threat_state import RouteHazardBlocked, emergency_danger

_mcp_session = None
_model_status = None
_role_control = None
_menu_agent = None
_role_bridges = set()
_menu_scope_tools = set()
_p1_events = EventStream(sys.modules[__name__])
_offer_guard = None
_executor_runtime = ExecutorRuntime(SOURCE_ROOT)
ExpectedSha256 = Annotated[str | None, Field(pattern=r"^[a-fA-F0-9]{64}$")]
SOLO_REVIEW_SCREENS = {"dead", "sleep_screen", "death_screen", "starve_screen", "dream_screen"}
UNKNOWN_JUNCTION_DECISION_REASON = (
    "The executor has reached an unfamiliar junction without a witnessed safe forward leg. Choose the next goal."
)


PREFER_SHORT_PAYLOAD = os.environ.get("SLUGCHAT_ACTOR_COMPACT") == "1"
PREFER_COOP_WAIT_EVENTS = os.environ.get("SLUGCHAT_COOP_WAIT_EVENTS") == "1"


def clean_decision_summary(summary):
    printable = "".join(char if char.isprintable() else " " for char in summary or "")
    return " ".join(printable.split()) or None


def context_view(view, compact):
    return view or ("brief" if PREFER_SHORT_PAYLOAD and not compact else "context")


class Bridge:
    def __init__(self, reader, writer, *, port=None, assignment=None):
        self.reader = reader
        self.writer = writer
        self._lock = asyncio.Lock()
        self._desynced = False
        self.request_progress = 0
        self.has_input = False
        self.port = port
        self.assignment = assignment
        self.next_exit_probe = 0
        self.incident_state = self.game_pid = None
        self.incident_event_scope = self.incident_read = None
        self.local_forage_goal = None

    @property
    def usable(self):
        return not self._desynced and not self.writer.is_closing()

    def check_assignment(self):
        if _menu_agent is not None and _menu_agent.enabled and (
                self.assignment is None or self.assignment != _menu_agent.assignment):
            raise ValueError("menu_actor_assignment_changed")

    def check_observed_role(self, state):
        seat = self.assignment
        if seat is None:
            return
        legacy_solo = seat.solo and state.get("slot") == 2 and state.get("status") == "no_p2"
        if (state.get("sessionMode", "story") != seat.mode or not (state.get("slot") == seat.slot or legacy_solo)
                or seat.mode == "sandbox" and (seat.sandbox_session_id is None
                                               or state.get("sandboxSessionId") != seat.sandbox_session_id)):
            raise ValueError("menu_actor_assignment_changed")

    async def request(self, op, *, _peek=False, **fields):
        if _peek and op != "observe":
            raise ValueError("invalid_peek_operation")
        if _mcp_session is not None:
            fields["debugSession"] = _mcp_session
        if not _peek and op in ("observe", "context") and self.incident_read and "incidentStream" not in fields:
            fields["incidentStream"], fields["incidentAfter"] = self.incident_read
        if self.port is not None and op in ("observe", "context", "debug_presence") and (now := monotonic()) >= self.next_exit_probe:
            self.next_exit_probe = now + PROBE_INTERVAL
            fields["gameProcess"] = True
        payload = json.dumps({"op": op, **fields}, ensure_ascii=False, separators=(",", ":")).encode()
        if "debugRoute" in fields and len(payload) > 16384:
            del fields["debugRoute"]
            payload = json.dumps({"op": op, **fields}, ensure_ascii=False, separators=(",", ":")).encode()
        motion_request = op in ("act", "navigate", "support_act", "maneuver", "action_script_start")
        requested_ns = monotonic_ns() if motion_request else None
        async with self._lock:
            if self._desynced:
                raise ConnectionError("bridge_stream_desynced")
            self.check_assignment()
            # A control request may take effect even when its reply is lost.
            if op != "observe":
                self.request_progress += 1
            try:
                self.writer.write(payload + b"\n")
                async with asyncio.timeout(2):
                    await self.writer.drain()
                    line = await self.reader.readline()
            except BaseException:
                self._desynced = True
                self.writer.close()
                raise
        if not line:
            self._desynced = True
            raise ConnectionError("Slugchat closed the connection")
        self.check_assignment()
        reply = json.loads(line)
        if not reply["ok"]:
            if motion_request and self.incident_state is not None:
                goal_session.record_command(self.incident_state, op, fields, None, requested_ns,
                                            rejected=reply["error"], local_goal=self.local_forage_goal)
            if reply["error"] == "route_hazard_blocked" and isinstance(reply.get("routeHazard"), dict):
                raise RouteHazardBlocked(reply["routeHazard"])
            raise ValueError(reply["error"])
        if type(reply.get("gamePid")) is int:
            self.game_pid = reply["gamePid"]
        if op in ("observe", "context"):
            self.incident_event_scope = None
        if op in ("observe", "context") and (state := reply.get("state")):
            self.check_observed_role(state)
            if self.assignment is not None and self.assignment.solo:
                state["menuSoloAuthorized"] = True
            if _peek:
                # Dedicated connection. Do not ingest incidents, start workers or learn a transfer.
                return reply
            identity = ActorSessionIdentity.from_observation(state)
            # On a multiplexed bridge this game process can later enter Sandbox.
            # Story maintenance there runs at confirmed settlement, not on process exit.
            if ("sessionMode" not in state and fields.get("gameProcess") and self.port is not None
                    and identity is not None and identity.persistent):
                watch_connected_game(self.port, reply.get("gamePid"))
            if "nativeIncidentEvents" in reply:
                state["encounterEventsSupported"] = True
            goal_session.annotate_actor_observation(state, self.game_pid)
            self.incident_state = state
            if page := goal_session.incidents.ingest_encounters(
                    state, reply.get("nativeIncidentEvents"), requested_stream=fields.get("incidentStream"),
                    requested_after=fields.get("incidentAfter")):
                self.incident_event_scope, sequence = page
                stream = self.incident_event_scope[1]
                if self.incident_read is None or self.incident_read[0] != stream:
                    self.incident_read = stream, sequence or 0
                elif sequence is not None and sequence > self.incident_read[1]:
                    self.incident_read = stream, sequence
            goal_session.observe_incident(state, game_pid=self.game_pid)
            if (state.get("supportNavigation") or {}).get("kind") in ("follow", "rendezvous", "wait"):
                goal_session.support_lease_seen = True
                goal_session.ensure_worker()
            if transfer := goal_session.room_transfers.observe(state, reply.get("gamePid")):
                state["roomTransfer"] = transfer
                if transfer["mode"] == "carried" and goal_session.journal:
                    goal_session.journal.carried_transfer(state, transfer)
            if goal_session.journal and (closure := state.get("lastClosure")):
                goal_session.journal.shelter_closure(state, closure)
        if motion_request and self.incident_state is not None:
            goal_session.record_command(self.incident_state, op, fields, reply.get("id"), requested_ns,
                                        local_goal=self.local_forage_goal)
        if _model_status is not None:
            record_scope(reply)
        if op in ("act", "navigate", "maneuver"):
            self.has_input = True
        elif op == "release":
            self.has_input = False
        return reply

    async def observe(self):
        state = (await self.request("observe")).get("state")
        if not isinstance(state, dict):
            raise ConnectionError("invalid_observe_state")
        self.request_progress += 1
        return state

    async def act(self, state, **inputs):
        if "dangerGeneration" in state:
            inputs.setdefault("dangerGeneration", state["dangerGeneration"])
        inputs.setdefault("actionRevision", state.get("actionRevision"))
        if "navigation" in inputs:
            allowed = {key: inputs[key] for key in ("navigation", "dangerGeneration", "actionRevision", "debugRoute") if key in inputs}
            return (await self.request("navigate", tick=state["tick"], epoch=state["epoch"], **allowed))["id"]
        return (await self.request("act", tick=state["tick"], epoch=state["epoch"], **inputs))["id"]


@asynccontextmanager
async def _bridge_connection():
    port = int(os.environ.get("SLUGCHAT_PORT", DEFAULT_PORT))
    assignment = None
    if _menu_agent is not None and _menu_agent.enabled:
        assignment = _menu_agent.assignment
        if assignment is None:
            raise ValueError("menu_actor_not_assigned")
        port = _menu_agent.port
    try:
        async with asyncio.timeout(2):
            reader, writer = await asyncio.open_connection("127.0.0.1", port, limit=512 * 1024)
    except (OSError, TimeoutError) as exc:
        raise ConnectionError(f"Game bridge unavailable on 127.0.0.1:{port}. Check Remix and start Rain World.") from exc
    bridge = Bridge(reader, writer, port=port, assignment=assignment)
    if assignment is not None:
        _role_bridges.add(bridge)
    try:
        bridge.check_assignment()
        if assignment is not None:
            await _menu_agent.bind(reader, writer, assignment, debug_session=_mcp_session)
            bridge.check_assignment()
        yield bridge
    finally:
        _role_bridges.discard(bridge)
        # The mod revokes this connection's inputs on EOF, including on cancellation.
        writer.close()
        with suppress(OSError):
            await writer.wait_closed()


connected = _bridge_connection


from mcp_companion import CompanionTools
from mcp_diagnostics import Diagnostics

backend = sys.modules[__name__]
companion_tools = CompanionTools(backend)
diagnostics = Diagnostics(backend)
profile_handlers = {
    name: getattr(provider, name)
    for provider in (companion_tools, diagnostics)
    for name in provider.HOST_TOOLS
}


def profile_handler(name):
    return profile_handlers[name] if name in profile_handlers else getattr(backend, name)


from intent_runtime import GoalSession as IntentRuntime


class GoalSession(IntentRuntime):
    def __init__(self):
        super().__init__(sys.modules[__name__])


goal_session = GoalSession()


async def _report_debug_presence():
    while True:
        try:
            async with _bridge_connection() as game:
                await game.request("debug_presence")
        except (OSError, TimeoutError, ValueError):
            await asyncio.sleep(5)
        else:
            await asyncio.sleep(2)


def notify_p1_bound():
    _p1_events.changed.set()
    if _model_status is not None:
        _model_status.changed.set()


async def _watch_menu_binding():
    delay = .25
    while True:
        await asyncio.sleep(delay)
        assignment = _menu_agent.assignment
        try:
            if assignment is not None:
                if assignment.solo:
                    await _maintain_p1_binding()
                else:
                    await _maintain_role_binding(assignment)
        except asyncio.CancelledError:
            raise
        except Exception as exc:
            if assignment != _menu_agent.assignment:
                delay = .25
                continue
            _menu_agent.last_bind_error = {"type": type(exc).__name__, "message": str(exc)[:240], "source": "role_binding"}
            if not isinstance(exc, (OSError, TimeoutError, ValueError)):
                logging.getLogger(__name__).exception("Could not maintain the role binding")
            delay = min(.75, delay * 2)
        else:
            delay = .25


async def _maintain_role_binding(assignment):
    session, control = goal_session, _role_control
    if control is None:
        return
    if error := control.claim():
        raise ValueError(error)
    try:
        async with connected() as game:
            while game.usable:
                # Read the native session before normal observations can update the previous scope.
                state = (await exchange(game.reader, game.writer, "observe", {})).get("state") or {}
                game.check_assignment()
                if (assignment.mode == "sandbox" and state.get("sessionMode") == "sandbox"
                        and state.get("sandboxSessionId") != assignment.sandbox_session_id):
                    await _menu_agent.confirm_sandbox_session(assignment, state.get("sandboxSessionId"))
                    return
                game.check_observed_role(state)
                scope = actor_scope(state)
                if scope and state.get("status") == "ready" and session.binding != scope:
                    async with session.settlement_lock:
                        game.check_assignment()
                        if session.binding is not None:
                            await session.stop_cycle_worker(state, reason="actor_session_changed")
                        game.check_assignment()
                        session.binding = scope
                        control.accepted = True
                        await session.actor_profile.restore_actor_profile(game, state, scope)
                        _menu_agent.last_bind_error = None
                        notify_p1_bound()
                await asyncio.sleep(.25)
    finally:
        if not control.accepted and not control.active_calls and not control.releasing:
            control.close()


async def _maintain_p1_binding():
    session = goal_session
    assignment = _menu_agent.assignment
    initial = _menu_agent.first_p1_pending and session.binding is None
    if (not (initial or session.follow_menu_p1 or session.menu_p1_release_scopes)
            or assignment is None or assignment.slot != 1 or not assignment.solo):
        return
    control = _role_control
    try:
        if control is None or control.claim() is not None:
            return
        if session.menu_p1_release_scopes:
            async with session.settlement_lock:
                if session.menu_p1_release_scopes:
                    await session.finish_solo_release()
            return
        if initial:
            result = await _bind_solo_actor(None, None, True, True, first_assignment=assignment)
            if result["status"] == "bound":
                control.accepted = True
                _menu_agent.last_bind_error = None
                notify_p1_bound()
            return
        async with connected() as game:
            previous_binding = session.binding
            await session.maintain_menu_solo(game)
            if session.follow_menu_p1 and session.binding and session.binding != previous_binding:
                control.accepted = True
                notify_p1_bound()
    finally:
        if control is not None and not session.follow_menu_p1 and not control.active_calls and not control.releasing:
            control.close()


async def _change_menu_assignment(assignment, previous, transient):
    global _role_control, goal_session, _offer_guard
    active = tuple(_menu_scope_tools)
    for task in active:
        task.cancel()
    for game in tuple(_role_bridges):
        game.writer.close()
    if active:
        await asyncio.gather(*active, return_exceptions=True)
    if _offer_guard is not None:
        _offer_guard.cancel()
        with suppress(asyncio.CancelledError):
            await _offer_guard
    held_p1 = (goal_session.follow_menu_p1 or goal_session.menu_p1_attach_scope or goal_session.menu_p1_release_scopes)
    same_p1_seat = (held_p1 and previous is not None and previous.solo
                    and (transient or assignment is not None and assignment.solo))
    if same_p1_seat:
        async with goal_session.settlement_lock:
            await goal_session.stop_cycle_worker(reason="menu_route_changed", keep_solo_pause=True)
    else:
        if previous is not None:
            await _p1_events.clear_role_scope()
        await goal_session.close()
        journal = goal_session.journal
        goal_session = GoalSession()
        goal_session.journal = journal
        if journal:
            journal.clear_scope()
        _menu_agent.first_p1_pending = bool(assignment and assignment.solo and _menu_agent.auto_bind_p1)
    _offer_guard = asyncio.create_task(goal_session.watch_offers())
    if _role_control is not None:
        _role_control.close()
    _role_control = RoleControl(_menu_agent.port, assignment.slot) if assignment else None
    if _model_status is not None:
        _model_status.change_seat(assignment, previous)
    _p1_events.changed.set()


@asynccontextmanager
async def debug_session(_server):
    global _mcp_session, _model_status, _role_control, _menu_agent, _offer_guard, _p1_events, goal_session
    _mcp_session = uuid4().hex
    goal_session = GoalSession()
    _p1_events = getattr(_server, "event_stream_type", EventStream)(sys.modules[__name__])
    if _server is not server:
        port = int(os.environ.get("SLUGCHAT_PORT", DEFAULT_PORT))
        _menu_agent = MenuAgent(port, _change_menu_assignment, enabled=getattr(_server, "menu_seats_required", False))
        if not _menu_agent.enabled:
            _role_control = RoleControl(port, 2)
        if path := os.environ.get("SLUGCHAT_PLAY_JOURNAL"):
            from play_journal import PlayJournal

            goal_session.journal = PlayJournal(path)
    heartbeat = asyncio.create_task(_report_debug_presence())
    p1_binding_watch = asyncio.create_task(_watch_menu_binding()) if _menu_agent is not None else None
    if _menu_agent is not None:
        _menu_agent.binding_watch = p1_binding_watch
    _offer_guard = asyncio.create_task(goal_session.watch_offers())
    role_heartbeat = None
    if _server is not server:
        _model_status = ActorModelStatus(explicit=os.environ.get("SLUGCHAT_MODEL_LIFECYCLE") == "1",
                                        thoughts_enabled=os.environ.get("SLUGCHAT_ACTOR_STATUS") != "off")
        role_heartbeat = asyncio.create_task(_model_status.report(_bridge_connection, lambda: goal_session.executor_presence()))
    try:
        yield
    finally:
        heartbeat.cancel()
        await _p1_events.close()
        if p1_binding_watch is not None:
            p1_binding_watch.cancel()
            with suppress(asyncio.CancelledError):
                await p1_binding_watch
        if role_heartbeat is not None:
            role_heartbeat.cancel()
            with suppress(asyncio.CancelledError, OSError):
                await role_heartbeat
        with suppress(asyncio.CancelledError):
            await heartbeat
        if _menu_agent is not None:
            await _menu_agent.leave()
        _offer_guard.cancel()
        with suppress(asyncio.CancelledError):
            await _offer_guard
        try:
            await goal_session.close()
            with suppress(OSError, TimeoutError, ValueError):
                async with _bridge_connection() as game:
                    await game.request("debug_leave")
        finally:
            if goal_session.journal:
                await goal_session.journal.close()
            if _role_control is not None:
                _role_control.close()
            _role_control = None
            _model_status = None
            _menu_agent = None
            _offer_guard = None
            _mcp_session = None


server = None
_host_handlers = []


def host_tool(handler):
    _host_handlers.append(handler)
    return handler


def host_server():
    global server
    if server is None:
        server = FastMCP("Rain World Slugchat", lifespan=debug_session)
        for handler in (*_host_handlers, *profile_handlers.values()):
            server.add_tool(handler)
    return server


def require_ready(state, epoch):
    if state["status"] != "ready":
        raise ValueError(state["status"])
    if state["epoch"] != epoch:
        raise ValueError("The actor or the room changed. Observe again.")


def role_goal_ack(result):
    return fields(result, ("status", "goalId", "kind", "target", "room", "epoch", "storySession", "dangerGeneration",
                           "actionRevision", "viaSupport", "closeShelter", "returnShelter", "reason", "coopRain",
                           "forageStrategy"))


def numbered_goal_ack(result):
    ack = role_goal_ack(result)
    if result.get("refreshed"):
        ack["refreshed"] = True
    preview = result.get("arrivalPreview")
    if preview and preview["exits"]:
        ack["arrivalPreview"] = {"room": preview["room"], "exits": [[item["target"], item["to"]] for item in preview["exits"]]}
    if travel := result.get("travelPreview"):
        ack["travelPreview"] = travel
    return ack


@host_tool
async def bind_solo_actor(epoch: int, seed: int, survival: bool = False, goal_driven: bool | None = None) -> dict:
    """Bind the authenticated Jolly P1 story or the opted-in Survivor QA slot.

    Bind with survival=true and goal_driven=true to execute model goals and opportunistically forage for safe visible food.
    A successful binding retains its survival policy through same-save continuation and binding retries.
    """
    if goal_driven is True and not survival:
        return {"status": "rejected", "reason": "goal_driven_requires_survival"}
    return await _bind_solo_actor(epoch, seed, survival, goal_driven)


async def _bind_solo_actor(epoch, seed, survival, goal_driven, *, first_assignment=None):
    async with goal_session.settlement_lock, connected() as game:
        if goal_session.menu_p1_release_scopes:
            return {"status": "rejected", "reason": "solo_release_pending"}
        if (goal_session.cycle_lifecycle or {}).get("status") == "continuing":
            return {"status": "rejected", "reason": "cycle_resume_in_progress"}
        state = await game.observe()
        identity = solo_goal_profile(state)
        pending = goal_session.menu_p1_attach_scope
        if first_assignment is not None:
            if (_menu_agent.first_p1_pending and _menu_agent.assignment == first_assignment
                    and state.get("menuSoloAuthorized") and pending is not None and state.get("slot") == 1
                    and pending == (identity, state.get("storySession"))
                    and (state.get("status") != "ready" or state.get("carried"))):
                await game.request("solo_control", epoch=state["epoch"], enabled=False)
                goal_session.menu_p1_attach_scope = None
                return {"status": "unavailable", "reason": "waiting_for_p1_story"}
            if (not _menu_agent.first_p1_pending or _menu_agent.assignment != first_assignment
                    or goal_session.binding is not None or not state.get("menuSoloAuthorized")
                    or identity is None or type(state.get("storySession")) is not int
                    or (state.get("slot"), state.get("status")) not in ((2, "no_p2"), (1, "ready"))):
                return {"status": "unavailable", "reason": "waiting_for_p1_story"}
            epoch, seed = state["epoch"], identity[2]
        if state["epoch"] != epoch or identity is None or identity[2] != seed:
            return {"status": "rejected", "reason": "solo_identity_or_epoch_mismatch"}
        scope = identity, state.get("storySession")
        if first_assignment is not None and pending is not None and pending != scope:
            _menu_agent.first_p1_pending = False
            await goal_session.release_actor_locked()
            return {"status": "rejected", "reason": "solo_identity_or_epoch_mismatch"}
        previous_scope = goal_session.binding
        same_save = previous_scope is not None and previous_scope[0] == identity
        slot_unbound = state["slot"] != 1 and state["status"] == "no_p2"
        if (same_save and goal_session.survival_enabled and goal_driven is not None
                and goal_driven != goal_session.goal_driven):
            return {"status": "rejected", "reason": "solo_survival_policy_already_bound"}
        if previous_scope is not None and previous_scope != scope and slot_unbound:
            await goal_session.stop_cycle_worker(state)
        if not same_save and (previous_scope is None or slot_unbound):
            goal_session.survival_enabled = goal_session.goal_driven = False
        already_bound = state["slot"] == 1
        if already_bound and goal_session.binding is not None and goal_session.binding != scope:
            return {"status": "rejected", "reason": "solo_binding_owned_elsewhere"}
        recovering_binding = already_bound and goal_session.binding is None and state.get("menuSoloAuthorized") is True
        if recovering_binding or not already_bound:
            if recovering_binding and not ready_solo_body(state):
                return {"status": "rejected", "reason": "solo_actor_not_ready"}
            if not recovering_binding and state["status"] != "no_p2":
                return {"status": "rejected", "reason": "solo_goal_unavailable"}
            # The native menu path checks the authenticated P1 seat. The explicit
            # White/2 fields select the separate, opt-in QA authorization path.
            qa_identity = {} if state.get("menuSoloAuthorized") else {
                "expectedCampaign": "White", "expectedSaveSlot": 2, "expectedSeed": seed,
            }
            if first_assignment is not None:
                goal_session.menu_p1_attach_scope = scope
                if game.game_pid is not None:
                    goal_session.menu_p1_game_pid = game.game_pid
            try:
                await game.request("solo_control", epoch=epoch, enabled=True, **qa_identity)
            except ValueError as error:
                if first_assignment is not None and pending is None:
                    goal_session.menu_p1_attach_scope = None
                return {"status": "rejected", "reason": str(error)}
            state = await observe_solo_slot(game, scope[1], identity=identity)
        observed_scope = solo_goal_profile(state), state.get("storySession")
        if first_assignment is not None and not _menu_agent.first_p1_pending:
            return {"status": "rejected", "reason": "solo_binding_authorization_cancelled"}
        if observed_scope != scope or not ready_solo_body(state):
            if (not already_bound or first_assignment is not None) and observed_scope == scope and state["slot"] == 1:
                await game.request("solo_control", epoch=state["epoch"], enabled=False)
                if first_assignment is not None:
                    goal_session.menu_p1_attach_scope = None
            if not already_bound:
                goal_session.binding = previous_scope if same_save else None
            return {"status": "rejected", "reason": "solo_actor_not_ready"}
        if recovering_binding or not already_bound:
            goal_session.binding = scope
        if goal_session.menu_p1_attach_scope == scope:
            goal_session.menu_p1_attach_scope = None
        if survival:
            if goal_session.binding != (identity, state.get("storySession")):
                return {"status": "rejected", "reason": "solo_binding_owned_elsewhere"}
            goal_session.survival_enabled = True
            if goal_driven is not None:
                goal_session.goal_driven = goal_driven
        if goal_session.survival_enabled:
            goal_session.ensure_worker()
        if goal_session.binding == (identity, state.get("storySession")):
            if state.get("menuSoloAuthorized") and getattr(_menu_agent, "enabled", False):
                goal_session.follow_menu_p1 = True
                if game.game_pid is not None:
                    goal_session.menu_p1_game_pid = game.game_pid
                _menu_agent.first_p1_pending = False
            await goal_session.actor_profile.restore_actor_profile(game, state, scope)
    return {"status": "bound", "slot": 1, "epoch": state["epoch"], "room": state["room"], "seed": seed,
            "goalDriven": goal_session.goal_driven,
            **({"encounterEventsSupported": True, "encounterActor": identity}
               if state.get("encounterEventsSupported") else {}),
            **({"soloSpectatorChatSupported": True} if goal_session.binding is not None and _solo_spectator_available(state) else {})}


@host_tool
async def actor_tactics() -> dict:
    """Read the role’s courage, advance tactical preference and current native encounter choice."""
    async with connected() as game:
        state = await game.observe()
        if state["status"] != "ready":
            return {"status": "unavailable"}
        courage = state.get("courage")
    result = {"status": "ready", "epoch": state["epoch"], "courage": courage}
    if state.get("tacticalPreference") is not None:
        result["preference"] = state["tacticalPreference"]
    if tactics := state.get("tactics"):
        result["activeCourage"] = tactics.get("activeCourage")
        result["localChoice"] = tactics["selected"]
        if tactics.get("activePreference"):
            result["activePreference"] = tactics["activePreference"]
    return goal_session.with_tactical_plan(state, result)


@host_tool
async def set_actor_courage(epoch: int, courage: Annotated[int, Field(ge=0, le=100)]) -> dict:
    """Set the bound actor's long-term preference. It takes effect at the next encounter. 0 cautious, 50 balanced, 100 bold."""
    async with goal_session.actor_profile.lock, connected() as game:
        state = await game.observe()
        require_ready(state, epoch)
        try:
            await apply_courage(game, state, courage)
        except ValueError as error:
            return {"status": "rejected", "reason": str(error), "nativeError": str(error)}
        identity = ActorSessionIdentity.from_observation(state)
        written = bool(identity and goal_session.actor_profile.write(identity, courage=courage))
    return {"status": "accepted", "courage": courage, "applies": "next_encounter",
            "saved": bool(written and identity.persistent),
            **({"ephemeral": True} if identity is not None and not identity.persistent else {})}


@host_tool
async def set_tactical_preference(epoch: int, danger_generation: int, preference: TacticalPreference) -> dict:
    """Set a native defense preference before danger becomes an emergency. Use the current tacticalPlan scope.

    The bound solo actor keeps the preference across sessions in the same save. The game selects an opportunity only after
    the game verifies the threat, stance, retreat, weapon and ally clearance. native_default uses existing
    courage and defense rules for an actor whose slot is already authorized.
    """
    async with goal_session.actor_profile.lock, connected() as game:
        state = await game.observe()
        if state["status"] != "ready" or state["epoch"] != epoch:
            return {"status": "rejected", "reason": "stale_observation"}
        if state.get("dangerGeneration") != danger_generation:
            return {"status": "rejected", "reason": "stale_danger_generation"}
        if emergency_danger(state):
            return {"status": "rejected", "reason": "danger_active"}
        if state.get("tacticalPreference") is None:
            return {"status": "rejected", "reason": "tactical_preference_unavailable"}
        try:
            await apply_preference(game, state, preference)
        except ValueError as error:
            return {"status": "rejected", "reason": str(error), "nativeError": str(error)}
        identity = ActorSessionIdentity.from_observation(state)
        if identity and goal_session.binding == actor_scope(state):
            saved = goal_session.actor_profile.write(identity, preference)
        else:
            saved = None
    return {"status": "accepted", "preference": preference, "applies": "next_encounter",
            **({"saved": False, "ephemeral": True} if identity is not None and not identity.persistent
               else {"saved": False} if saved is False else {})}


@host_tool
async def release_solo_actor() -> dict:
    """End the current goal and return the solo player bound by this MCP session to manual control."""
    goal_session.follow_menu_p1 = False
    if _menu_agent is not None:
        _menu_agent.auto_bind_p1 = _menu_agent.first_p1_pending = False
    return await goal_session.release_actor()


def bound_solo_settlement(state):
    identity = [state.get("soloCampaign"), state.get("soloSaveSlot"), state.get("soloSeed"), 1]
    previous = state.get("storySession") if state.get("status") == "dead" else state.get("soloPreviousStorySession")
    qa = state.get("soloTestAllowed") is True and identity[:2] == ["White", 2]
    menu = (state.get("menuSoloAuthorized") is True and state.get("soloMenuContinuation") is True
            and state.get("soloResumeSupported") is True and isinstance(identity[0], str) and identity[0]
            and type(identity[1]) is int and identity[1] >= 0)
    if (not (qa or menu) or type(identity[2]) is not int or type(previous) is not int or state.get("slot") != 1
            or goal_session.binding != (identity, previous)
            or state.get("status") not in SOLO_REVIEW_SCREENS | {"tip_screen"}):
        return None
    return identity, previous


@host_tool
async def solo_cycle_settlement() -> dict:
    """Check settlement and whether the actor can authorize resuming during the animation."""
    async with connected() as game:
        state = await goal_session.decision_observe(game)
    lifecycle = goal_session.cycle_lifecycle
    if not (settled := bound_solo_settlement(state)):
        if lifecycle:
            return dict(lifecycle)
        return {"status": "unavailable"}
    if goal_session.journal:
        goal_session.journal.settlement(state, *settled)
    return {"status": state["status"], "epoch": state["epoch"], "cycle": state.get("soloSettledCycle"),
            "canContinue": state["soloCanContinue"],
            **({"canAuthorize": True} if state.get("soloResumeSupported") is True
               and state["status"] in SOLO_REVIEW_SCREENS else {}),
            **({"cycleLifecycle": lifecycle} if lifecycle else {})}


@host_tool
async def continue_solo_cycle(epoch: int, summary: Annotated[str | None, Field(max_length=480)] = None) -> dict:
    """Authorize one native continuation and optionally save a brief role-authored summary.

    When the settlement reports canAuthorize, call even if canContinue is false.
    Native animations and any follow-up screen finish before the next playable body
    is rebound in this MCP session. Death can retry the same native cycle.
    """
    return await _continue_cycle(epoch, summary)


async def abandon_actor_cycle(cycle_offer):
    """Only a live, independently observed restraint offer may forfeit the current attempt."""
    events, session = _p1_events, goal_session
    if not cycle_offer or events.retry_offer != cycle_offer:
        return {"status": "rejected", "reason": "stale_cycle_offer"}
    try:
        async with session.settlement_lock, connected() as game:
            state = await game.observe()
            if (events.retry_offer != cycle_offer or events is not _p1_events
                    or events.restraint_scope(session, state, game.game_pid) != events.retry_scope
                    or session.resume_task and not session.resume_task.done()):
                return {"status": "rejected", "reason": "stale_cycle_offer"}
            # Keep this incident marked as seen while the native ticket is in flight.
            events.retry_offer = None
            identity, story = session.binding
            lifecycle = await session.request_cycle_resume(
                state, identity, story, abandon_since=state["soloRestrainedSince"])
            lifecycle.update(settlementEpoch=state["epoch"], memorySaved=False)
            return {"status": "requested", "cycleLifecycle": lifecycle}
    except (OSError, TimeoutError):
        events.clear_retry(disconnected=True)
        return {"status": "unavailable", "reason": "cycle_bridge_lost"}
    except ValueError as exc:
        return {"status": "rejected", "reason": str(exc)}
    finally:
        if events.retry_offer == cycle_offer:
            events.clear_retry()


async def authorize_actor_cycle(cycle_offer, summary):
    if not cycle_offer or cycle_offer != _p1_events.cycle_offer:
        return {"status": "rejected", "reason": "stale_cycle_offer"}
    try:
        return await _continue_cycle(_p1_events.cycle_scope[-1], summary, cycle_offer)
    except (OSError, TimeoutError):
        return {"status": "unavailable", "reason": "cycle_bridge_lost"}
    except ValueError as exc:
        return {"status": "rejected", "reason": str(exc)}
    finally:
        # A failed connect or lost reply must allow a fresh observation, never a blind retry.
        if _p1_events.cycle_offer == cycle_offer:
            _p1_events.cycle_scope = _p1_events.cycle_offer = None


async def _continue_cycle(epoch, summary, cycle_offer=None):
    async with goal_session.settlement_lock, connected() as game:
        if goal_session.resume_task and not goal_session.resume_task.done():
            if cycle_offer:
                return {"status": "rejected", "reason": "cycle_resume_in_progress"}
            lifecycle = dict(goal_session.cycle_lifecycle)
            if epoch != lifecycle.get("settlementEpoch"):
                return {"status": "rejected", "reason": "stale_or_unbound_settlement"}
            return {"status": "requested", "memorySaved": lifecycle["memorySaved"], "cycleLifecycle": lifecycle}
        state = await game.observe()
        if cycle_offer:
            if (cycle_offer != _p1_events.cycle_offer
                    or _p1_events.settlement_scope(goal_session, state, game.game_pid) != _p1_events.cycle_scope):
                return {"status": "rejected", "reason": "stale_cycle_offer"}
            _p1_events.cycle_scope = _p1_events.cycle_offer = None
        settlement = bound_solo_settlement(state)
        if not settlement or state["epoch"] != epoch:
            return {"status": "rejected", "reason": "stale_or_unbound_settlement"}
        identity, previous = settlement
        if goal_session.journal:
            goal_session.journal.settlement(state, identity, previous)
        status = state["status"]
        target = f"{_mcp_session}:{previous}"
        store = GameplayExperience.for_actor(player_data_directory(), identity)
        saved = bool(store.outcomes("cycle_reflection", target=target, limit=1))
        note = clean_decision_summary(summary)
        if not saved and note and (status in SOLO_REVIEW_SCREENS or cycle_offer and status == "tip_screen"):
            sample = {"identity": identity, "kind": "cycle_reflection", "room": "", "target": target,
                      "tick": state["tick"], "ended": state["tick"], "cycle": state.get("soloSettledCycle"),
                      "result": {"dead": "death_screen", "dream_screen": "sleep_screen"}.get(status, status),
                      "source": "actor_summary", "summary": note}
            saved = store.record_outcome(sample, _mcp_session)
            if saved and goal_session.journal:
                goal_session.journal.reflection(note)
        if state["soloCanContinue"] is False and not goal_session.busy:
            schedule_history_maintenance(store.path)
        native_resume = state.get("soloResumeSupported") is True
        if not native_resume and not state["soloCanContinue"]:
            return {"status": "waiting", "reason": "native_settlement_not_ready", "memorySaved": saved}
        try:
            if native_resume:
                lifecycle = await goal_session.request_cycle_resume(state, identity, previous)
                lifecycle.update(settlementEpoch=epoch, memorySaved=saved)
                return {"status": "requested", "screen": status, "memorySaved": saved, "cycleLifecycle": lifecycle}
            await game.request("solo_continue", epoch=epoch, text=status, expectedCampaign=identity[0],
                               expectedSaveSlot=identity[1], expectedSeed=identity[2])
        except ValueError as exc:
            if str(exc) not in ("solo_continue_unavailable", "solo_resume_scope_unavailable", "solo_continue_busy"):
                raise
            return {"status": "waiting", "reason": "native_settlement_changed", "memorySaved": saved}
        return {"status": "requested", "screen": status, "memorySaved": saved}


@host_tool
async def recent_solo_cycle_notes() -> dict:
    """Read this bound solo actor's three most recent saved cycle reflections."""
    async with connected() as game:
        state = await game.observe()
    identity = solo_goal_profile(state)
    if not identity or state["slot"] != 1 or goal_session.binding != (identity, state.get("storySession")):
        return {"status": "unavailable", "notes": []}
    store = GameplayExperience.for_actor(player_data_directory(), identity)
    notes = [{key: row[key] for key in ("cycle", "result", "source", "summary")}
             for row in store.outcomes("cycle_reflection", limit=3)]
    return {"status": "ready", "notes": notes}


async def actor_initialized(_notification):
    if _model_status is not None and not _model_status.explicit:
        _model_status.initialized.set()


def trace_actor_tool(tool):
    """Record the point where an actor result is ready to return over MCP."""
    trace = os.environ.get("SLUGCHAT_ACTOR_TRACE")
    if not trace:
        return tool

    @wraps(tool)
    async def traced(*args, **kwargs):
        started = time_ns()
        result = await tool(*args, **kwargs)
        if (_menu_agent is not None and _menu_agent.status.get("sessionMode") == "sandbox"
                or (goal_session.executor_observation or {}).get("sessionMode") == "sandbox"):
            return result
        ready = time_ns()
        packet = result.get("context") or result
        row = {"tool": tool.__name__, "startedNs": started, "readyNs": ready,
               "requestedOffer": kwargs.get("offer"), "requestedChoice": kwargs.get("choice"),
               "requestId": kwargs.get("request_id"),
               "returnedOffer": packet.get("offer"), "room": packet.get("room"),
               "goalId": result.get("goalId") or kwargs.get("goal_id"),
               "status": result.get("status"), "reason": result.get("reason")}
        if tool.__name__ == "wait_for_p1_event":
            row.update(p1Event=result.get("event"), scene=result.get("scene"),
                       goalId=(result.get("goalExecution") or {}).get("goalId"))
        observed = (packet.get("observation") or {}).get("value") or packet.get("after")
        if not isinstance(observed, dict):
            observed = packet
        for key in ("shelterFood", "roomTransfer", "carried"):
            if value := packet.get(key) or observed.get(key):
                row[key] = value
        try:
            with Path(trace).open("a", encoding="utf-8") as sink:
                sink.write(json.dumps(row, separators=(",", ":")) + "\n")
        except OSError as error:
            print(f"Slugchat actor trace could not be written: {error}", file=sys.stderr)
        return result

    return traced


def _solo_spectator_available(state):
    return state.get("slot") == 1 and state.get("soloAvailable") and state.get("soloSpectatorChatSupported") is True


async def runtime_status(probe_bridge: bool = False,
                         expected_executor_sha256: ExpectedSha256 = None,
                         expected_dll_sha256: ExpectedSha256 = None) -> dict:
    """Check the serving Python process, source snapshot and installed DLL fingerprint.

    The default is local only and works with no assigned character. Get the expected
    checkout fingerprint with `python -B -m runtime_status` from that checkout.
    With probe_bridge, read one native observation over the normal actor route.
    Capability flags describe that observation. Null means unknown. The bridge
    does not attest to its protocol version or the DLL bytes loaded in memory.
    """
    bridge = bridge_status()
    if probe_bridge:
        try:
            async with asyncio.timeout(3), connected() as game:
                # Keep diagnostics side-effect free, but authenticate the same solo seat as menu_actor_bind.
                probe = {"gameProcess": True}
                if game.assignment is not None and game.assignment.solo and _mcp_session is not None:
                    probe["debugSession"] = _mcp_session
                reply = await exchange(game.reader, game.writer, "observe", probe)
                game.check_assignment()
                if isinstance(reply.get("state"), dict):
                    game.check_observed_role(reply["state"])
            bridge = bridge_status(reply) if isinstance(reply.get("state"), dict) else bridge_status(reason="observation_missing")
        except ValueError as error:
            known = {"menu_actor_not_assigned", "menu_actor_assignment_changed", "actor_binding_required", "actor_in_use"}
            reason = str(error)
            bridge = bridge_status(reason=reason if reason in known else "bridge_rejected")
        except (OSError, TimeoutError):
            bridge = bridge_status(reason="bridge_unavailable")
    return {"executor": _executor_runtime.report(expected_executor_sha256),
            "installedDll": installed_plugin(expected_dll_sha256), "bridge": bridge,
            **role_scope(_menu_agent.status if _menu_agent is not None else {})}


async def join_game_menu(
    display_name: Annotated[str, Field(min_length=1, max_length=48)] = "Codex",
    profile: Annotated[str | None, Field(min_length=1, max_length=96)] = None,
    auto_bind_p1: bool | None = None,
) -> dict:
    """Connect this Codex conversation to the Rain World menu before selecting a character.

    Use when the player asks to connect to Rain World Slugchat. The player assigns this entry
    to P1–P4 through AI Access in the story or Sandbox menu. After joining, call menu_assignment
    to wait for a slot. An optional unique local profile preserves the same roster identity
    after a story registration and MCP client restart.
    The project menu launcher and actor-session enable automatic solo P1 binding by default.
    Other clients can set auto_bind_p1=true when first joining. False opts out.
    The assigned seat attaches when the character becomes available and awaits your goal.
    """
    thread = os.environ.get("CODEX_THREAD_ID")
    profile = profile or (f"codex:{thread}" if thread else None)
    try:
        result = await _menu_agent.join(display_name, profile, _data_directory() if profile else None,
                                        auto_bind_p1=auto_bind_p1 is True)
        if _menu_agent.first_p1_pending and result.get("status") != "rejected":
            return {**result, "p1AutoBind": "armed"}
        return result
    except (OSError, ValueError):
        return {"status": "rejected", "reason": "menu_agent_identity_unavailable"}


async def menu_assignment(seconds: Annotated[float, Field(ge=0, le=30)] = 0) -> dict:
    """Check or wait for this Codex entry's story or Sandbox seat."""
    return await _menu_agent.wait(seconds)


async def leave_game_menu() -> dict:
    """Disconnect this Codex entry and revoke its character connection."""
    result = await _menu_agent.leave()
    _p1_events.reset(None)
    _p1_events.changed.set()
    return result


def menu_scoped_actor_tool(tool, *, allow_unassigned=False):
    @wraps(tool)
    async def scoped(*args, **kwargs):
        if _menu_agent is None:
            return await tool(*args, **kwargs)
        if _menu_agent.enabled and _menu_agent.assignment is None and not allow_unassigned:
            return {"status": "unavailable", "reason": "menu_actor_not_assigned"}
        task = asyncio.current_task()
        original_scope = _menu_agent.enabled, _menu_agent.assignment
        _menu_scope_tools.add(task)
        try:
            return await tool(*args, **kwargs)
        except ValueError as error:
            if str(error) == "menu_actor_assignment_changed":
                return {"status": "unavailable", "reason": str(error)}
            raise
        except asyncio.CancelledError:
            if original_scope != (_menu_agent.enabled, _menu_agent.assignment):
                return {"status": "unavailable", "reason": "menu_actor_assignment_changed"}
            raise
        finally:
            _menu_scope_tools.discard(task)

    return scoped


async def model_output_completed(planning_goal_id: str | None = None,
                                 message_id: Annotated[int | None, Field(ge=1)] = None) -> dict:
    """Optional harness signal for a completed or cancelled model turn with no gameplay tool call."""
    if _model_status is not None:
        if planning_goal_id:
            _model_status.close("travel", planning_goal_id)
        elif message_id is not None:
            _model_status.close("dialogue", message_id)
        else:
            _model_status.close()
    return {"status": "acknowledged"}


@menu_scoped_actor_tool
async def model_activity(epoch: int, active: bool) -> dict:
    """Report a model turn start or finish for an explicitly owned cooperative role."""
    if _model_status is None or not _model_status.explicit or _role_control is None:
        return {"status": "unavailable"}

    async def report():
        if not active and _model_status.assigned:
            _model_status.turn = None
            _model_status.changed.set()
            return {"status": "acknowledged"}
        async with connected() as game:
            state = await game.observe()
        if (not cooperative_wait_scene(state) or epoch != state.get("epoch")
                or state.get("status") not in {"ready", "stunned", "paused", "dead"}):
            return {"status": "rejected", "reason": "stale_actor_activity"}
        _model_status.activity(active, state)
        return {"status": "acknowledged", "slot": state["slot"], "epoch": epoch}

    return await _role_control.write(report)


ROLE_CONTROL_TOOLS = {bind_solo_actor, companion_tools.start_companion_exit,
                      companion_tools.start_companion_navigation, companion_tools.start_companion_shelter,
                      release_solo_actor, continue_solo_cycle,
                      set_actor_courage, set_tactical_preference,
                      diagnostics.step, diagnostics.maneuver, diagnostics.run_action_script, companion_tools.respond_to, companion_tools.agent_dialogue,
                      diagnostics.survival_action, companion_tools.remember_report, companion_tools.warn_danger, companion_tools.speak, companion_tools.accept_agreement, companion_tools.reply_message,
                      companion_tools.propose_rendezvous, companion_tools.accept_rendezvous, companion_tools.cancel_rendezvous}


def journal_choice_tool(tool):
    @wraps(tool)
    async def wrapped(**request):
        result = await tool(**request)
        if goal_session.journal:
            goal_session.journal.rejection(tool.__name__, request, result)
        return result

    return wrapped


def registered_actor_tool(actor_tool, *, controls_motion=False, journal_choice=False):
    handler = (control_actor_tool(actor_tool, lambda: _role_control, release=actor_tool is release_solo_actor)
               if controls_motion or actor_tool in ROLE_CONTROL_TOOLS else actor_tool)
    if journal_choice and os.environ.get("SLUGCHAT_PLAY_JOURNAL"):
        handler = journal_choice_tool(handler)
    return menu_scoped_actor_tool(publish_model_status(
        trace_actor_tool(handler), lambda: _model_status,
        lambda cursor: cursor in goal_session.offers and not goal_session.busy),
        allow_unassigned=actor_tool is release_solo_actor)


from mcp_profiles import make_server

actor_server = make_server("actor", sys.modules[__name__])

if __name__ == "__main__":
    legacy_vars = [name for name in ("SLUGCHAT_MENU_ONLY", "SLUGCHAT_AUTO_BIND_P1", "SLUGCHAT_MENU_PORT")
                   if name in os.environ]
    if legacy_vars:
        print(f"Deprecated settings ignored: {', '.join(legacy_vars)}. Set SLUGCHAT_PORT for the game bridge.",
              file=sys.stderr)
    if args.profile == "coop":
        print("The coop profile is deprecated. The default actor profile supports cooperative seats.", file=sys.stderr)
    instance = host_server() if args.host else (actor_server if args.profile == "actor"
               else make_server(args.profile, sys.modules[__name__]))
    instance.run(transport="stdio")
