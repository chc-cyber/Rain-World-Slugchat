"""Persistent single-player intent commands, scoped to a bound story."""

import asyncio
import json
import os
import sys
import traceback
from collections import deque
from contextlib import AsyncExitStack, asynccontextmanager, suppress
from pathlib import Path
from secrets import randbits
from motion_lease import release_motion
from time import monotonic, monotonic_ns, time_ns
from uuid import uuid4
from actor_session import ActorSessionIdentity, actor_goal_profile, actor_scope
from action_script_revisions import ActionScriptRevisions
from companion_context import (actor_goal_scene, frontier_visible_exits, load_goal_map, preview_exit_arrival,
                               room_frontier_candidates, solo_goal_profile, witnessed_frontier_exits)
from context.coop_rain import rain_advice, shelter_routes
from context.coop_wait import CoopWaitHistory
from context.executor_feedback import ExecutorFeedback
from context.incident_timeline import IncidentTimeline, TERMINAL_STATUSES, incident_actor
from context.actor_payload import fields
from exploration import Exploration
from equipment import reconcile_equipment_attempts
from goal_execution import (
    companion_exit_profile,
    native_shelter_settlement,
    nearby_food_interruption,
)
from route_planning import shelter_door_opening
from navigation_feedback import usable_exit_route
from food_source_memory import FoodSourceMemory
from companion_support import CompanionSupport
from support_graph import pair, staged_support_route
from forage_strategy import ForageStrategy
from gameplay_experience import GameplayExperience
from input_receipt import scoped_input
from forager import Forager, is_bat_mark
from journey_memory import (
    MapMemory,
    RoomTransferWitness,
    RouteNode,
    portal_key,
    route_node,
    shelter_food_shortfall,
)
from memory import player_data_directory
from navigation_feedback import portal_reachability
from opportunity import execute_opportunity_route
from route_assessment import RouteAssessments
from solo_intent import (
    execute_committed_target,
    execute_food_priority_travel,
    execute_solo_intent,
    ready_food_scene,
    visible_food,
)
from tactical_preferences import ActorProfileStore
from threat_state import emergency_danger, route_danger, post_counter_blocked
from intent_choices import IntentChoices
from intent_lifecycle import IntentLifecycle
from intent_survival import IntentSurvival


HIBERNATION_TRANSITIONS = {"scene_changed", "scope_or_control_changed", "sleep_screen", "dream_screen", "tip_screen"}
TRAVEL_TICKS_PER_TILE = {"Walk": 6, "ClimbBeam": 7, "CrawlCorridor": 9}


def portal_travel_seconds(mark):
    if (mark.get("portalRoute") or {}).get("via"):
        return 30
    plan = mark.get("primitivePlan")
    if not isinstance(plan, dict) or plan.get("status") != "complete":
        return 12
    steps = plan.get("steps")
    if not isinstance(steps, list):
        return 12

    # As for known routes, allow six seconds for approach and settling per leg.
    ticks = 6 * 40
    for index, step in enumerate(steps):
        if not isinstance(step, dict):
            return 12
        kind = step.get("kind")
        if kind == "EnterPipe":
            ticks += 40  # A53 suction to egress took 31–32 ticks.
            if index < len(steps) - 1:
                ticks += 6 * 40
        elif kind in ("JumpTo", "DropFromBeam", "PounceTo"):
            flight = step.get("flightTicks")
            ticks += 8 + (flight if type(flight) is int and flight > 0 else 20)
            if kind == "PounceTo":
                charge = step.get("holdFrames")
                ticks += charge if type(charge) is int and charge > 0 else 20
        elif kind in TRAVEL_TICKS_PER_TILE:
            start, end = pair(step.get("takeoffTile")), pair(step.get("landingTile"))
            tiles = max(1, abs(end[0] - start[0]), abs(end[1] - start[1])) if start and end else 1
            # Merged native runs can cover many tiles in one step.
            ticks += 8 + tiles * TRAVEL_TICKS_PER_TILE[kind]
    return min(30, max(12, ticks / 40))


class GoalSession(IntentChoices, IntentLifecycle, IntentSurvival):
    OFFER_SECONDS = 20

    OFFER_TICKS = 800

    RECHECK_SECONDS = 60

    RECHECK_TICKS = 2400

    def __init__(self, backend):
        self.backend = backend
        self.offers = {}
        self.choice_offers = {}
        self.visited_frontiers = {}
        self.offer_generations = {}
        self.actor_profile = ActorProfileStore()
        self.route_assessments = RouteAssessments()
        # Keep numbered choices local to this connection, including across process restarts.
        self.next_choice_offer = (randbits(32) << 16) + 1
        self.decision_session = uuid4().hex
        self.executor_feedback = ExecutorFeedback()
        self.coop_wait_history = CoopWaitHistory()
        self.event = None
        self.hibernate_terminal = None
        self.incidents = IncidentTimeline()
        self.goal_lifecycle = deque(maxlen=16)
        self.goal_lifecycle_revision = 0
        self.goal_lifecycle_changed = asyncio.Event()
        self.reported_terminal_lifecycle = deque(maxlen=64)
        self.goal_hazard = self.goal_retreat = None
        self.goal_recovery = None
        self.goal_continuation = None
        self.goal_recovery_changed = asyncio.Event()
        self.goal_recovery_revision = 0
        self.reported_recovery_revision = 0
        self.reported_continuation_revision = 0
        self.unknown_junction_handoff = None
        self.task = None
        self.worker = None
        self.pending = asyncio.Queue(maxsize=1)
        self.resident_command = None
        self.motion_replacing = False
        self.manual_motion = None
        self.solo_pause = None
        self.survival_enabled = False
        self.goal_driven = False
        self.shelter_hint_sent = None
        self.survival_revision = 0
        self.survival_changed = asyncio.Event()
        self.idle_equipment_active = False
        self.idle_forage_task = None
        self.reset_cycle_state()
        self.food_sources = None
        self.companion_planner = None
        self.companion_planner_scope = None
        self.binding = None
        self.follow_menu_p1 = False
        self.menu_p1_retry_at = 0
        self.menu_p1_attach_scope = None
        self.menu_p1_release_scopes = ()
        self.menu_p1_game_pid = None
        self.settlement_lock = asyncio.Lock()
        self.resume_stack, self.resume_game, self.resume_task = None, None, None
        self.cycle_lifecycle = None
        self.revision = 0
        self.journal = None
        self.room_transfers = RoomTransferWitness()
        self.support_lease_seen = False
        self.executor_observation = None
        self.companion_support = CompanionSupport()
        self.action_script_revisions = ActionScriptRevisions()

    @property
    def busy(self):
        return (self.solo_paused or self.motion_replacing or self.manual_motion is not None or self.local_active
                or self.task is not None and not self.task.done()
                or self.menu_p1_attach_scope is not None or bool(self.menu_p1_release_scopes)
                or (self.cycle_lifecycle or {}).get("status") == "continuing")

    def annotate_actor_observation(self, state, pid):
        self.executor_observation = state
        self.route_assessments.observe(state, pid)
        scope = actor_scope(state)
        self.actor_profile.discard_ephemeral(keep=scope[0] if scope else None)
        if not self.owns_actor(state):
            return
        # Follow/wait are driven by the native controller, so there may be
        # no Python movement worker to record the actor's own crossing.
        habitat = state.get("habitat") or {}
        if (state.get("status") == "ready" and state.get("room") and state.get("viewRoom") == state["room"]
                and companion_exit_profile(state) is not None and {"visible", "shelter", "gate"} <= habitat.keys()):
            self.planner_for(state).memory.observe(state)
        for goal in (self.event, self.local_forage_goal):
            if goal:
                reconcile_equipment_attempts(state, goal, (goal.get("evidence") or {}).get("opportunityAttempts", ()))
        self.actor_profile.annotate(state, self.binding[0])
        active = self.local_forage_goal or self.event or {}
        if active.get("status") == "accepted":
            state.update(fields(active, ("opportunityWeight", "stability"), keep_none=True))

    def executor_presence(self):
        """Report goal activity; native defense remains the only input authority."""
        state = self.executor_observation
        if not state or not self.owns_actor(state):
            return {}
        active = (self.motion_replacing or self.manual_motion is not None or self.local_active
                  or self.task is not None and not self.task.done() or not self.pending.empty()
                  or self.support_lease_seen)
        phase = "paused" if self.solo_paused else "active" if active else "waiting"
        presence = {"target": state["slot"], "actorExecutorState": phase,
                "actorExecutorStorySession": state["storySession"],
                "actorExecutorEpoch": state["epoch"], "actorExecutorTick": state["tick"]}
        # Read-only HUD projection of the existing goal/pause, never a native input lease.
        goals = [goal for goal in (self.local_forage_goal, self.event)
                 if goal and (goal.get("actor"), goal.get("storySession")) == self.binding]
        goal = next((goal for goal in goals if goal.get("status") == "accepted"), goals[0] if goals else None)
        if self.solo_pause:
            presence["actorExecutorIntent"] = {
                "intentKind": "pause", "target": None,
                "goalStatus": self.solo_pause["status"], "reason": self.solo_pause.get("reason")}
        elif goal:
            presence["actorExecutorIntent"] = {
                "intentKind": goal.get("intentKind") or goal.get("kind"), "target": goal.get("target"),
                "goalStatus": goal.get("status"), "reason": goal.get("reason")}
        return presence

    @property
    def solo_paused(self):
        return self.solo_pause is not None and self.solo_pause["status"] == "paused"

    @property
    def menu_p1_attach_story(self):
        return self.menu_p1_attach_scope[1] if self.menu_p1_attach_scope else None

    @asynccontextmanager
    async def direct_motion(self):
        if self.solo_pause is not None:
            raise ValueError("solo_paused" if self.solo_paused else "solo_goal_reselection_required")
        if self.busy:
            raise ValueError("goal_in_progress")
        self.manual_motion = asyncio.current_task()
        try:
            if idle := self.cancel_idle_forage():
                await asyncio.gather(idle, return_exceptions=True)
            yield
        except asyncio.CancelledError:
            if self.solo_paused:
                raise ValueError("solo_paused") from None
            raise
        finally:
            self.manual_motion = None

    @staticmethod
    def scene_key(state):
        return actor_goal_profile(state), state.get("storySession"), state.get("room"), state["epoch"], state["slot"]

    def owns_actor(self, state):
        scope = actor_scope(state)
        if scope is None and state.get("sessionMode") is None:
            return self.owns_solo_story(state)
        return scope is not None and self.binding == scope

    def owns_solo_story(self, state):
        return self.binding == (solo_goal_profile(state), state.get("storySession"))

    def role_planner(self, profile, memory, *, food_sources=None):
        identity = ActorSessionIdentity.from_actor(profile)
        directory = player_data_directory() if identity is not None and identity.persistent else None
        outcomes = GameplayExperience.for_actor(directory, profile) if directory is not None else None
        return Exploration(memory, experience=outcomes if os.environ.get("SLUGCHAT_LEARN_FROM_PLAY") == "1" else None,
                           food_sources=food_sources or FoodSourceMemory(profile, data_directory=directory), outcome_memory=outcomes)

    def planner_for(self, state):
        scope = actor_scope(state)
        if scope is None:
            raise ValueError("actor_identity_unavailable")
        if scope != self.planner_scope:
            self.planner_scope = scope
            if self.food_sources is None or self.food_sources.identity != tuple(scope[0]):
                identity = ActorSessionIdentity.from_actor(scope[0])
                directory = player_data_directory() if identity.persistent else None
                self.food_sources = FoodSourceMemory(scope[0], data_directory=directory)
            self.visited_frontiers = {}
            self.planner = self.role_planner(scope[0], load_goal_map(state), food_sources=self.food_sources)
            self.planner.visited_frontiers = self.visited_frontiers
        return self.planner

    def companion_planner_for(self, state):
        profile = companion_exit_profile(state)
        if not profile:
            return None
        # Advice, candidate validation and the live worker must see the same
        # crossings. Keep the diagnostic, unbound planner out of that cache.
        if self.binding is not None:
            return self.planner_for(state) if self.owns_actor(state) else None
        scope = tuple(profile), state.get("storySession")
        if scope != self.companion_planner_scope:
            directory = player_data_directory()
            path = directory / f"map-{profile[0]}-{profile[1]}-{profile[2]}-{profile[3]}.json"
            try:
                memory = MapMemory(path, profile)
            except (OSError, ValueError, AttributeError, TypeError):
                memory = MapMemory(None, profile)
            self.companion_planner = self.role_planner(profile, memory)
            self.companion_planner_scope = scope
        planner = self.companion_planner
        habitat = state.get("habitat") or {}
        if state.get("status") == "ready" and state.get("room") and {"visible", "shelter", "gate"} <= habitat.keys():
            planner.memory.observe(state)
        return planner

    def with_coop_rain(self, packet, state):
        planner = self.companion_planner_for(state)
        if not planner or not (advice := rain_advice(state, planner, usable_exit=usable_exit_route)):
            return packet
        packet["coopRain"] = advice
        if advice["follow"]["status"] == "blocked" and "decisionTriggers" in packet:
            packet["decisionTriggers"].append("rain_follow_blocked")
        if ("availableActions" in packet and not self.busy
                and any(option["canAttempt"] for option in advice["shelters"])):
            packet["availableActions"].append("start_companion_shelter")
        return packet

    def follow_rain_rejection(self, state, epoch, message_id):
        last = state.get("lastAgreement") or {}
        if state.get("epoch") != epoch or (last.get("messageId") == message_id and last.get("intent") == "follow"):
            return None
        packet = self.with_coop_rain({}, state)
        if (advice := packet.get("coopRain")) and advice["follow"]["status"] == "blocked":
            return {"status": "rejected", "reason": "rain_critical", **packet}
        return None

    def trace(self, event, state=None, **details):
        if event == "navigation_detour":
            for goal in (self.local_forage_goal, self.event):
                if goal and goal.get("goalId") == details.get("goalId"):
                    goal["detourNotice"] = {"priority": "low", "room": state["room"], "epoch": state["epoch"],
                                            "tick": state["tick"], **details}
                    break
        path = os.environ.get("SLUGCHAT_RESIDENT_TRACE")
        if event in {"choice_offer_ready", "goal_action_issued"}:
            path = os.environ.get("SLUGCHAT_DECISION_TRACE")
        scene = state if state and state.get("sessionMode") else self.executor_observation or {}
        if not path or scene.get("sessionMode") == "sandbox":
            return
        state = state or {}
        row = {"event": event, "wallNs": time_ns(),
               **{key: state.get(key) for key in ("room", "epoch", "tick", "dangerGeneration", "slot", "storySession")},
               **details}
        try:
            with Path(path).open("a", encoding="utf-8") as log:
                log.write(json.dumps(row, ensure_ascii=False, separators=(",", ":")) + "\n")
        except OSError as error:
            print(f"Slugchat resident trace could not be written: {error}", file=sys.stderr)

    @staticmethod
    def goal_frame(goal, state=None):
        if (state is not None and incident_actor(state) == tuple(goal["actor"])
                and state.get("storySession") == goal.get("storySession")):
            return state
        return {"room": goal.get("room"), "epoch": goal.get("epoch"), "storySession": goal.get("storySession"),
                "slot": goal["actor"][3]}

    @staticmethod
    def goal_scope(state, actor):
        return {"actor": actor, "storySession": state["storySession"], "room": state["room"],
                "epoch": state["epoch"], "acceptedTick": state["tick"], **fields(state, ("dangerGeneration",), keep_none=True)}

    def record_goal_accepted(self, state, goal, **details):
        self.incidents.record(goal["actor"], "goal_accepted", state, goalId=goal["goalId"],
                              kind=goal["kind"], target=goal["target"], **details)

    def lifecycle_event(self, goal, phase, status, state=None, reason=None, *, continuation=None, forage_strategy=None,
                        forage=None):
        frame = self.goal_frame(goal, state)
        self.goal_lifecycle_revision += 1
        update = {"goalId": goal["goalId"], "phase": phase, "status": status,
                  "revision": self.goal_lifecycle_revision, "storySession": frame["storySession"],
                  "acceptedTick": goal["acceptedTick"], "monotonicNs": monotonic_ns()}
        update.update({key: frame[key] for key in ("room", "tick", "epoch", "dangerGeneration") if frame.get(key) is not None})
        if reason is not None:
            update["reason"] = reason
        if continuation is not None:
            update["goalContinuation"] = continuation
        if forage_strategy is not None:
            update["forageStrategy"] = forage_strategy
        if forage is not None:
            update["forage"] = forage
        self.incidents.record(goal["actor"], "goal_lifecycle", frame, goalId=goal["goalId"], lifecycle=update)
        if phase != "terminal":
            self.goal_lifecycle.append(update)
            self.goal_lifecycle_changed.set()
            self.goal_lifecycle_changed = asyncio.Event()
        return update

    def observe_incident(self, state, *, game_pid=None):
        self.incidents.observe(state, game_pid=game_pid)
        goal = self.local_forage_goal or self.event
        if (not goal or goal.get("status") != "accepted" or incident_actor(state) != tuple(goal["actor"])
                or state.get("storySession") != goal.get("storySession") or state["tick"] < goal["acceptedTick"]):
            return
        danger = state.get("danger") or {}
        if not emergency_danger(state):
            return
        key = goal["goalId"], state.get("dangerGeneration"), danger.get("episode")
        if key != self.goal_hazard:
            self.goal_hazard = key
            self.lifecycle_event(goal, "hazard", "observed", state, danger.get("reason") or "emergency")
        receipt = scoped_input(state)
        if (key != self.goal_retreat and receipt and state.get("appliedInputFinal") is not False
                and receipt.get("source") == "defense"
                and any(receipt.get(axis) for axis in ("x", "y", "jump"))):
            self.goal_retreat = key
            self.lifecycle_event(goal, "retreat", "applied", state, receipt.get("reason") or "native_defense_input")

    def record_command(self, state, op, request, action, requested_ns, *, rejected=None, local_goal=None):
        identity = incident_actor(state)
        if identity is None:
            return
        if rejected is None and (type(action) is not int or action <= 0
                                 or request.get("epoch", state.get("epoch")) != state.get("epoch")):
            return
        goal = local_goal if local_goal is not None else self.event
        active = (goal and goal.get("status") == "accepted" and tuple(goal["actor"]) == identity
                  and goal.get("storySession") == state.get("storySession"))
        intended = {key: request[key] for key in ("x", "y", "jump", "pickup", "toss", "frames", "technique", "boost")
                    if key in request}
        status = "command_rejected" if rejected is not None else "command_accepted"
        receipt = {"reason": rejected} if rejected is not None else {"action": action}
        self.incidents.record(identity, status, state, op=op, issuedTick=request.get("tick"),
                              issuedEpoch=request.get("epoch"), requestedMonotonicNs=requested_ns,
                              intendedInput=intended, **receipt,
                              **({"goalId": goal["goalId"]} if active else {}))

    def remember_terminal(self, goal, state=None):
        if not goal or goal.get("status") not in TERMINAL_STATUSES:
            return
        settled = goal.get("intentKind") == "hibernate" and goal.get("reason") == "native_shelter_closure"
        previous = self.incidents.terminal(goal.get("actor"), goal["goalId"])
        if previous and (not settled or previous[0].get("status") == "succeeded"):
            return
        if settled:
            self.hibernate_terminal = goal
        elif (goal.get("intentKind") == "hibernate" and goal.get("status") == "interrupted"
              and goal.get("reason") in HIBERNATION_TRANSITIONS):
            self.hibernate_terminal = {**goal, "status": "accepted"}
        lifecycle = self.lifecycle_event(goal, "terminal", goal["status"], state, goal.get("reason"))
        self.incidents.retain_terminal(goal, lifecycle)

    def retire_goal(self, state=None, *, reason="story_session_changed"):
        if (reason == "story_session_changed" and self.event and self.event.get("intentKind") == "hibernate"
                and self.event.get("status") == "accepted"):
            self.hibernate_terminal = self.event
            if state is not None and (evidence := native_shelter_settlement(state, self.event)):
                self.event = self.completed_hibernation(self.event, evidence)
        if self.event and self.event.get("status") == "accepted":
            self.event = {**self.event, "status": "interrupted", "reason": reason}
        self.remember_terminal(self.event, state)

    @staticmethod
    def completed_hibernation(goal, evidence):
        scope = {key: value for key, value in goal.items() if key not in ("pathFailure", "diagnostic", "blocker", "_terminalScope")}
        return {**scope, "status": "succeeded", "reason": "native_shelter_closure", "evidence": evidence}

    def hibernation_for_event(self, state, previous_scope):
        """Retain a native win when the old motion worker retires before the event poll."""
        for goal in (self.event, self.hibernate_terminal):
            if (not goal or goal.get("intentKind") != "hibernate"
                    or (tuple(goal["actor"]), goal["storySession"]) != previous_scope):
                continue
            if goal.get("reason") == "native_shelter_closure":
                return goal
            if goal.get("status") == "accepted" and (state.get("status") != "ready"
                    or state.get("storySession") != goal["storySession"]):
                if evidence := native_shelter_settlement(state, goal):
                    result = self.completed_hibernation(goal, evidence)
                    if self.event and self.event["goalId"] == goal["goalId"] and self.event["status"] != "accepted":
                        self.event = result
                    self.remember_terminal(result, state)
                    return result
        return None

    def deliver_terminal_lifecycle(self, update, terminal):
        if terminal["goalId"] not in self.reported_terminal_lifecycle:
            self.reported_terminal_lifecycle.append(terminal["goalId"])
            update["goalLifecycle"] = terminal

    @staticmethod
    def companion_stamp(state):
        return tuple(state.get(key) for key in ("epoch", "storySession", "dangerGeneration", "actionRevision"))

    def current_companion_ticket(self, state, tick, stamp):
        return self.companion_stamp(state) == stamp and 0 <= state["tick"] - tick <= self.OFFER_TICKS

    def start_companion_navigation(self, state, kind, target, observed_tick, epoch, story_session, danger_generation,
                                   action_revision, seconds, *, via_support=None):
        if self.busy:
            return {"status": "rejected", "reason": "goal_in_progress"}
        if state.get("parallelDialogue") is not True:
            return {"status": "rejected", "reason": "native_companion_exit_unsupported"}
        profile = companion_exit_profile(state)
        habitat = state.get("habitat") or {}
        if (not profile or state.get("status") != "ready" or state.get("intent") != "manual"
                or state.get("carried") or habitat.get("gate") or type(habitat.get("rainTicks")) is not int):
            return {"status": "rejected", "reason": "companion_exit_unavailable"}
        if not self.current_companion_ticket(state, observed_tick, (epoch, story_session, danger_generation, action_revision)):
            return {"status": "rejected", "reason": "stale_companion_observation"}
        if route_danger(state):
            return {"status": "rejected", "reason": "danger_active"}
        mark = next((mark for mark in habitat.get("visible", ()) if mark["kind"] == kind
                     and (mark.get("itemId") if kind == "food" else portal_key(mark)) == target), None
                    ) if state.get("viewRoom") == state["room"] else None
        if not mark:
            return {"status": "rejected", "reason": f"{kind}_not_visible"}
        self.executor_feedback.observe(state)
        if self.executor_feedback.cooling(state, kind, target, via_support):
            return {"status": "rejected", "reason": "retry_cooldown"}
        if via_support is not None:
            if kind not in ("exit", "tunnel"):
                return {"status": "rejected", "reason": "waypoint_requires_portal_goal"}
            reason, _ = staged_support_route(state, via_support)
            if reason not in ("planned", "at_support"):
                self.executor_feedback.failed(state, kind, target, reason, via_support)
                return {"status": "rejected", "reason": reason}
        planner = self.companion_planner_for(state)
        if kind == "food":
            if (Forager.hands_full(state) and is_bat_mark(mark)
                    and not planner.food_approach_evidence(state, mark).can_approach):
                self.executor_feedback.failed(state, kind, target, "hands_full", via_support)
                return {"status": "rejected", "reason": "hands_full"}
        elif via_support is None and not usable_exit_route(state, mark):
            self.executor_feedback.failed(state, kind, target, f"{kind}_not_currently_usable")
            return {"status": "rejected", "reason": f"{kind}_not_currently_usable"}
        return self.backend.role_goal_ack(self.start_goal(state, planner.memory, {"kind": kind, "target": target}, observed_tick,
                                             seconds, None, paired_planner=planner, via_support=via_support))

    async def start_companion_shelter(self, game, state, target, observed_tick, epoch, story_session, danger_generation,
                                     action_revision, seconds=None):
        at = (epoch, story_session, danger_generation, action_revision)
        if not self.current_companion_ticket(state, observed_tick, at):
            return {"status": "rejected", "reason": "stale_companion_observation"}
        if self.busy:
            return {"status": "rejected", "reason": "goal_in_progress"}
        planner = self.companion_planner_for(state)
        if not planner or state.get("status") != "ready":
            return {"status": "rejected", "reason": "companion_shelter_unavailable"}
        routes = shelter_routes(state, planner, usable_exit=usable_exit_route, target=target)
        if not routes or not routes[0].can_attempt:
            return self.with_coop_rain({"status": "rejected", "reason": "rain_critical" if routes
                                        else "no_confirmed_shelter_route"}, state)
        route = routes[0]
        if state.get("intent") != "manual" or (state.get("rendezvous") or {}).get("status") == "active":
            try:
                async with self.direct_motion():
                    released = await game.request("companion_shelter_release", epoch=epoch, target=state["slot"],
                                                  actionRevision=action_revision, dangerGeneration=danger_generation)
                    async with asyncio.timeout(.5):
                        while True:
                            state = await game.observe()
                            if self.companion_stamp(state)[:3] != at[:3] or state.get("status") != "ready":
                                return {"status": "rejected", "reason": "stale_companion_observation"}
                            if state.get("intent") == "manual" and state.get("actionRevision") == released["id"]:
                                break
                            await asyncio.sleep(.025)
            except (ValueError, TimeoutError) as error:
                return {"status": "rejected", "reason": str(error) or "companion_agreement_release_unconfirmed"}
            routes = shelter_routes(state, planner, usable_exit=usable_exit_route, target=target)
            if not routes or not routes[0].can_attempt:
                return self.with_coop_rain({"status": "rejected", "reason": "shelter_route_changed"}, state)
            route = routes[0]
        seconds = seconds if seconds is not None else min(120, max(18, route.travel_ticks / 40 + 6))
        accepted = self.start_goal(state, planner.memory, {"kind": "shelter", "target": route.room}, observed_tick,
                                   seconds, None, paired_planner=planner)
        return {**self.backend.role_goal_ack(accepted), "shelter": route.packet()}

    def start_goal(self, state, memory, candidate, observed_tick, seconds, summary, *, solo_legs=None, offer=None,
                   via_support=None, hibernate=False, paired_planner=None, prepare_only=False, refreshed=False):
        feedback = self.executor_feedback
        kind, target = candidate["kind"], candidate["target"]
        actor = companion_exit_profile(state) if paired_planner is not None else actor_goal_profile(state)
        if not actor:
            return {"status": "rejected", "reason": "actor_identity_unavailable"}
        solo_story = solo_goal_profile(state) == actor
        if hibernate and not solo_story:
            return {"status": "rejected", "reason": "hibernate_requires_solo_story"}
        companion = (not solo_story and state.get("sessionMode") != "sandbox"
                     and paired_planner is None and candidate.get("intentKind") in ("travel", "forage"))
        if companion:
            if not self.owns_actor(state) or companion_exit_profile(state) != actor:
                return {"status": "rejected", "reason": "story_not_bound"}
            if (state.get("status") != "ready" or state.get("intent") != "manual" or state.get("carried")
                    or not actor_goal_scene(state) or state.get("viewRoom") != state.get("room")
                    or type(state.get("actionRevision")) is not int
                    or (state.get("rendezvous") or {}).get("status") == "active"):
                return {"status": "rejected", "reason": "body_not_ready"}
            if emergency_danger(state):
                return {"status": "rejected", "reason": "danger_active"}
        if kind == "forage_room" and not solo_story and candidate.get("forageThen") not in ("wait", "explore"):
            candidate = {**candidate, "forageThen": "wait"}
        feedback.observe(state)
        if "forageThen" not in candidate and feedback.cooling(state, kind, target, via_support):
            return {"status": "rejected", "reason": "retry_cooldown"}

        def reject(reason, **details):
            if not prepare_only:
                feedback.failed(state, kind, target, reason, via_support)
            return {"status": "rejected", "reason": reason, **details}

        if hibernate and (deficit := shelter_food_shortfall(state)):
            return reject("food_below_hibernation_requirement", shelterFood=deficit)
        held_food = tuple(candidate.get("heldFoodIds", ())) if kind == "eat_held" else ()
        if kind == "eat_held" and (target not in held_food or set(state.get("heldEdibleIds") or ()) != set(held_food)):
            return reject("held_food_changed")
        if candidate.get("blockedReason") == "hands_full":
            return reject("hands_full")
        if kind == "gate" and not candidate["canAttempt"]:
            return reject("karma_requirement_unmet")
        if kind != "shelter":
            budget = (paired_planner.return_budget(state, kind, target) if paired_planner is not None
                      else self.goal_budget(state, candidate))
            if kind == "known_route" and budget.outbound is None:
                return reject("target_no_longer_usable")
            if kind == "forage_room" and budget.route is None and candidate.get("forageThen") not in ("wait", "explore"):
                return reject("no_confirmed_home_route")
            if budget.urgent:
                rejected = reject("rain_critical")
                return self.with_coop_rain(rejected, state) if paired_planner is not None else rejected
        personal_return = kind == "shelter" and companion and seconds is None
        if seconds is None:
            seconds = {"gate": 45, "shelter": 30, "known_route": 30, "forage_room": 30, "room_frontier": 30}.get(kind, 12)
            if kind == "shelter" and (hibernate or personal_return) and paired_planner is None:
                home = self.planner_for(state).return_budget(state, home_target=target)
                seconds = home.execution_seconds(limit=1200)
            elif kind == "forage_room":
                if "forageThen" in candidate and state.get("sessionMode") != "sandbox":
                    seconds = max(30, min(1200, state["habitat"]["rainTicks"] / 40))
                elif "forageThen" not in candidate:
                    meals_and_return = self.planner_for(state).food_budget(state, home_target=candidate["returnShelter"])
                    seconds = meals_and_return.execution_seconds(limit=1200)
            if kind == "exit" and shelter_door_opening(state):
                seconds = 30
            if kind == "known_route" and len(candidate["legs"]) > 4:
                seconds = min(120, max(seconds, budget.work / 40 + 6))
            if kind in ("exit", "tunnel"):
                for mark in state["habitat"]["visible"]:
                    if mark["kind"] == kind and portal_key(mark) == target:
                        seconds = max(seconds, portal_travel_seconds(mark))
        if (kind not in ("gate", "known_route") and seconds > 30 and solo_legs is None
                and (kind != "shelter" or paired_planner is None and not (hibernate or personal_return))):
            return reject("invalid_time_limit")
        accepted = {**self.goal_scope(state, actor), "goalId": uuid4().hex, "status": "accepted", "source": "model",
                    "kind": "food" if held_food else kind, "target": target, "observedTick": observed_tick, "seconds": seconds,
                    "decisionSummary": self.backend.clean_decision_summary(summary)}
        accepted.update(fields(candidate, ("opportunityWeight", "stability", "intentKind"), keep_none=True))
        if solo_story and self.survival_enabled and self.binding == (accepted["actor"], accepted["storySession"]):
            accepted["survivalAuthorized"] = True
        if held_food:
            accepted["eatHeldFood"] = held_food
        if via_support is not None:
            accepted["viaSupport"] = via_support
        if hibernate:
            accepted.update(closeShelter=True, cycle=state["habitat"]["cycle"], foodNeeded=state["habitat"]["foodNeeded"])
        if type(state.get("actionRevision")) is int:
            accepted["actionRevision"] = state["actionRevision"]
        if type(state["habitat"].get("cycle")) is int:
            accepted["cycle"] = state["habitat"]["cycle"]
        if paired_planner is not None or companion:
            accepted.update(companionExit=True, actionRevision=state["actionRevision"])
        if kind == "room_frontier":
            accepted.update(point=list(candidate["point"]), support=candidate["support"],
                            frontierVisible=frontier_visible_exits(state))
        if kind == "spear_ledge":
            accepted.update(supportItemId=candidate["supportItemId"], placementId=candidate["placementId"])
        # Retain the personal return route validated by the offer. Rebuilding
        # it from the unfiltered map could select a shorter reported link.
        if kind == "known_route" or companion and kind == "shelter" and candidate.get("legs"):
            accepted["legs"] = candidate["legs"]
        if kind == "gate":
            accepted.update({key: candidate[key] for key in ("fromRegion", "direction", "requirement", "karmaIndex")})
            accepted["cycle"] = state["habitat"]["cycle"]
        if kind in ("exit", "known_route") and solo_legs is None and paired_planner is None:
            legs = candidate.get("legs") or ()
            source = RouteNode(legs[-1]["from"], legs[-2].get("arrivalMouth")) if len(legs) > 1 else route_node(state)
            mouth = legs[-1]["exit"] if legs else target
            preview = preview_exit_arrival(memory, source, mouth)
            if preview:
                accepted["arrivalPreview"] = preview
            accepted["travelPreview"] = {"fromRoom": source.room, "via": mouth,
                                         "policies": ["forage", "return", "explore"]}
            destination = legs[-1]["to"] if legs else (preview or {}).get("room")
            if destination:
                accepted["travelPreview"]["room"] = destination
            if (accepted.get("survivalAuthorized") and not self.goal_driven
                    and memory.rooms.get(destination, {}).get("shelter")):
                accepted["travelPreview"]["closeShelter"] = True
        if solo_legs is not None:
            accepted.update(kind="solo_intent", target=solo_legs[-1]["to"] if solo_legs else state["room"],
                            legs=solo_legs, cycle=state["habitat"]["cycle"])
        if kind == "forage_room":
            accepted["returnShelter"] = candidate.get("returnShelter")
            if "forageThen" in candidate:
                accepted["intentKind"] = "forage"
        planner = paired_planner if paired_planner is not None else self.planner_for(state)
        strategy = None
        if self.travel_forage_allowed(accepted, planner) or accepted.get("intentKind") == "forage":
            needed = state["habitat"]["foodNeeded"]
            maximum = state["habitat"].get("foodMax", needed)
            minimum = needed if solo_story else min(state.get("food", 0) + 1, maximum)
            strategy = ForageStrategy(accepted["goalId"], candidate.get("foodTarget", minimum), minimum,
                                      maximum, candidate.get("forageThen"))
            accepted["forageStrategy"] = strategy.snapshot()
        if refreshed:
            accepted["refreshed"] = True

        def accept(*, replace=False):
            if companion and self.binding != (accepted["actor"], accepted["storySession"]):
                return {"status": "rejected", "reason": "story_not_bound"}
            pending = asyncio.Queue(maxsize=1) if replace else self.pending
            if pending.full():
                return {"status": "rejected", "reason": "goal_in_progress"}
            task = asyncio.get_running_loop().create_future()
            command = accepted, planner, monotonic() + seconds, task
            pending.put_nowait(command)
            if replace:
                self.forget_motion(state, "intent_replaced", pending=pending)
            if not self.idle_equipment_active:
                self.cancel_idle_forage()
            self.clear_offers()
            self.forage_strategy = strategy
            self.queued_exit = None
            self.accepting_next_exit = bool(accepted.get("travelPreview"))
            self.goal_recovery = self.goal_continuation = None
            self.event, self.task, self.resident_command = accepted, task, command
            self.local_forage_terminal = None
            self.solo_pause = None
            self.goal_lifecycle.clear()
            self.goal_hazard = self.goal_retreat = None
            if solo_legs is not None:
                phase = "travel" if solo_legs else "forage"
                self.change_solo_intent_phase(state, phase, accepted["target"])
            self.record_goal_accepted(state, accepted, observedTick=observed_tick, decisionSession=self.decision_session,
                                      **({"offer": offer} if offer is not None else {}),
                                      **({"decisionSummary": accepted["decisionSummary"]} if accepted["decisionSummary"] else {}))
            self.trace("goal_started", state, goalId=accepted["goalId"], kind=accepted["kind"], target=accepted["target"],
                       offer=offer, legs=accepted.get("legs", []))
            if self.journal:
                self.journal.accepted(state, accepted)
            self.ensure_worker()
            self.executor_feedback.started(state, kind, target, via_support)
            return accepted

        return {"status": "validated", "accept": accept} if prepare_only else accept()

    def ensure_worker(self):
        if self.motion_replacing:
            return
        if (self.goal_driven and not (self.binding and self.survival_enabled)
                and self.pending.empty()):
            return
        if self.solo_pause is None and (not self.worker or self.worker.done()):
            self.worker = asyncio.create_task(self.run_resident())

    def queue_next_exit(self, parent_goal_id, target=None, seconds=None, summary=None, *, policy=None):
        if not self.accepting_next_exit or not self.event or self.event["goalId"] != parent_goal_id:
            return {"status": "rejected", "reason": "arrival_preview_inactive"}
        preview = self.event.get("arrivalPreview") or {}
        if policy is None and not any(exit["target"] == target for exit in preview.get("exits", ())):
            return {"status": "rejected", "reason": "exit_not_in_preview"}
        key, value = ("target", target) if policy is None else ("policy", policy)
        if self.queued_exit and self.queued_exit.get(key) != value:
            return {"status": "rejected", "reason": "next_exit_already_queued"}
        if self.queued_exit is None:
            if policy is not None:
                self.queued_exit = {"policy": policy, "room": self.event["travelPreview"].get("room"),
                                    "arrivalMouth": preview.get("arrivalMouth"), "seconds": 150 if policy == "return" else 12}
            else:
                self.queued_exit = {"room": preview["room"], "target": target, "seconds": seconds,
                                    "decisionSummary": self.backend.clean_decision_summary(summary)}
                if "arrivalMouth" in preview:
                    self.queued_exit["arrivalMouth"] = preview["arrivalMouth"]
        return {"status": "queued", "parentGoalId": parent_goal_id, **self.queued_exit}

    def arrival_policy_goal(self, policy, state, planner):
        if policy == "return":
            home = planner.return_budget(state, witnessed=True)
            if home.route is not None and home.shelter:
                return {"kind": "shelter", "target": home.shelter, "seconds": home.execution_seconds()}
            return None
        _, candidates, _, _ = self.view(state)
        candidates = [item for item in candidates or () if not self.goal_budget(state, item).urgent]
        if policy == "forage":
            food = [item for item in candidates if item["kind"] == "food" and item.get("canAttempt")]
            return min(food, key=lambda item: (not item.get("pickupCandidate"), item["distance"]), default=None)
        arrival_mouth = portal_key(state["ownArrival"])
        blocked = planner.local_exit_blocks(state)
        for item in candidates:
            target = item["target"]
            if (item["kind"] != "exit" or item.get("traversedDestination") or target == arrival_mouth
                    or (state["room"], target) in blocked):
                continue
            reach = item.get("reachability") or {}
            if (reach.get("status") == "complete" or
                    reach.get("status") == "frontier" and reach.get("source") in ("portal_route", "support_graph")):
                return item
        return None

    async def execute_queued_exit(self, game, parent, result, planner, *, shelter_arrival=False, recover=None):
        queued = self.queued_exit
        if shelter_arrival:
            queued = {"policy": "return", "room": (parent.get("travelPreview") or {}).get("room"),
                      "arrivalMouth": (parent.get("arrivalPreview") or {}).get("arrivalMouth")}

        def skip(reason):
            return {"status": "skipped", "reason": reason}

        if result["reason"] not in ("exit_arrival", "known_route_arrival"):
            return skip("parent_did_not_arrive")
        state = await game.observe()
        evidence = result["evidence"]
        arrival = evidence.get("arrival")
        if not isinstance(arrival, dict):
            return skip("parent_arrival_unconfirmed")
        room = queued["room"] or arrival["room"]
        habitat = state.get("habitat") or {}
        if shelter_arrival and (state.get("room") != room or not habitat.get("shelter")):
            return None
        if (not ready_food_scene(state, parent, room=room)
                or state.get("epoch") != evidence["arrivalEpoch"] or state.get("ownArrival") != arrival
                or arrival.get("carried")):
            return skip("arrival_changed")
        if queued.get("arrivalMouth") is not None and portal_key(arrival) != queued["arrivalMouth"]:
            return skip("arrival_mouth_changed")
        if emergency_danger(state):
            return skip("danger")
        if "dangerGeneration" in parent and state.get("dangerGeneration") != parent["dangerGeneration"]:
            return skip("stale_danger_generation")
        if policy := queued.get("policy"):
            if policy != "return" and planner.return_budget(state).urgent:
                return skip("rain_critical")
            if policy == "return":
                planner.observe(state)
            candidate = self.arrival_policy_goal(policy, state, planner)
            if not candidate:
                return skip("no_supported_arrival_goal")
        else:
            candidate = {"kind": "exit", "target": queued["target"]}
        if policy != "return" and self.goal_budget(state, candidate).urgent:
            return skip("rain_critical")
        if candidate["kind"] == "exit":
            mouth = next((mark for mark in habitat["visible"] if mark["kind"] == "exit"
                          and portal_key(mark) == candidate["target"]), None)
            if mouth is None:
                return skip("target_no_longer_visible")
            if (planner.memory.transfer_evidence(route_node(state), candidate["target"]) == "other_ingress"
                    and portal_reachability(state, mouth).status != "complete"):
                return skip("unconfirmed_transfer_from_arrival")
        selection = {**queued, **self.goal_scope(state, parent["actor"]), "goalId": parent["goalId"],
                     "kind": candidate["kind"], "target": candidate["target"]}
        if parent.get("companionExit"):
            selection.update(companionExit=True, actionRevision=parent["actionRevision"])
        seconds = queued.get("seconds")
        if policy == "return":
            selection.update(closeShelter=not parent.get("companionExit"), cycle=habitat["cycle"])
            seconds = candidate["seconds"]
            await release_motion(game)
        planner.clear_action_state()
        self.trace("arrival_plan_started", state, goalId=parent["goalId"], policy=queued.get("policy"),
                   target=selection["target"], kind=selection["kind"], arrival=arrival)
        deadline = monotonic() + seconds
        priority = (self.forage_controller if policy == "return" and parent.get("survivalAuthorized")
                    and not self.goal_driven else None)
        result, _ = await execute_committed_target(game, selection, planner, deadline, priority=priority, trace=self.trace,
                                                   recover=recover if policy == "return" else None)
        return {"room": room, "target": selection["target"], "kind": selection["kind"], **result}

    async def run_resident(self):
        """Own the model's goals and, when authorized, emergency return on one bridge."""
        game = None
        try:
            async with AsyncExitStack() as bridge:
                while True:
                    try:
                        interval = .045 if self.support_lease_seen else .15 if self.survival_enabled else .25
                        async with asyncio.timeout(interval):
                            command = await self.pending.get()
                    except TimeoutError:
                        if not (self.survival_enabled or self.support_lease_seen):
                            continue
                        command = None
                    state = None
                    if command is not None:
                        accepted, planner, deadline, done = command
                    try:
                        if command is not None:
                            self.lifecycle_event(accepted, "running", "running")
                        for attempt in range(2):
                            try:
                                if game is None or not getattr(game, "usable", True):
                                    await bridge.aclose()
                                    game = await bridge.enter_async_context(self.backend.connected())
                                if command is None:
                                    if self.support_lease_seen:
                                        await self.serve_companion_support(game)
                                    await self.serve_idle_survival(game)
                                    break
                                await self.run(game, accepted, planner, deadline)
                                break
                            except (OSError, TimeoutError):
                                if command is None or attempt or self.event["status"] != "accepted":
                                    raise
                                game = None
                                with suppress(OSError, RuntimeError):
                                    await bridge.aclose()
                        if command is None:
                            continue
                        # Closing the old per-goal connection used to revoke its input.
                        await release_motion(game)
                        state = await game.observe()
                        exits = planner.memory.rooms.get(state.get("room"), {}).get("exits", {})
                        unknown = (state["status"] == "ready" and state.get("viewRoom") == state.get("room")
                                   and any(mark["kind"] == "exit"
                                           and exits.get(portal_key(mark), {}).get("source") != "traversed"
                                           for mark in (state.get("habitat") or {}).get("visible", ())))
                        if accepted["kind"] == "solo_intent":
                            if self.event.get("reason") == "unknown_junction":
                                self.unknown_junction_handoff = (accepted["goalId"], self.scene_key(state),
                                                                 state.get("dangerGeneration"))
                            if self.event.get("reason") != "native_shelter_closure":
                                self.trace("intent_needs_model", state, goalId=accepted["goalId"], reason=self.event.get("reason"))
                                self.trace("waiting_for_intent", state, goalId=accepted["goalId"], reason=self.event.get("reason"))
                        else:
                            self.trace("waiting_for_intent", state, reason="unknown_junction" if unknown else "authorization_ended")
                    except (OSError, ValueError, TimeoutError) as exc:
                        if command is None:
                            self.support_lease_seen = False
                        else:
                            if self.event["status"] == "accepted":
                                self.event = {**accepted, "status": "interrupted", "reason": "bridge_or_control_error",
                                              "evidence": {"errorType": type(exc).__name__, "error": str(exc),
                                                           "stage": "pre_motion" if state is None else "running"}}
                            self.clear_offers()
                            self.revision += 1
                        game = None
                        with suppress(OSError, RuntimeError):
                            await bridge.aclose()
                        if command is None:
                            continue
                    finally:
                        if command is not None:
                            planner.clear_action_state()
                            self.accepting_next_exit = False
                    if self.goal_driven and game is not None:
                        # Native shelter hints and other input leases also belong to this socket.
                        with suppress(OSError, RuntimeError):
                            await bridge.aclose()
                        game = None
                    self.remember_terminal(self.event, state)
                    path = {key: self.event[key] for key in ("pathFailure", "diagnostic") if key in self.event}
                    if state is not None:
                        self.executor_feedback.finished(state, self.event)
                    evidence = self.event.get("evidence") or {}
                    diagnostics = {key: evidence[key] for key in ("errorType", "error", "stage") if key in evidence}
                    self.trace("goal_finished", state, goalId=accepted["goalId"], status=self.event["status"],
                               reason=self.event.get("reason"), **diagnostics, **path)
                    if self.journal:
                        self.journal.result(state, accepted, self.event, source="model_goal")
                    if accepted["kind"] == "solo_intent":
                        for request_id, (request, outcome) in self.intent_requests.items():
                            if outcome["goalId"] == accepted["goalId"]:
                                self.intent_requests[request_id] = (request, {**outcome, "status": self.event["status"],
                                                                            "reason": self.event.get("reason"), **path})
                                break
                    if not done.done():
                        done.set_result(None)
                    if self.resident_command is command:
                        self.resident_command = None
        finally:
            if not self.motion_replacing and self.task is not None and not self.task.done():
                self.task.cancel()

    async def serve_companion_support(self, game):
        if self.busy or not self.pending.empty():
            return
        state = await game.observe()
        self.support_lease_seen = (state.get("supportNavigation") or {}).get("kind") in ("follow", "rendezvous", "wait")
        if not self.busy and self.pending.empty():
            if not self.support_lease_seen:
                state = {**state, "supportNavigation": None}
            await self.companion_support.send(game, state, trace=self.trace)

    def recovery_update(self, goal, state, status, *, retreat_passage=None):
        if not goal.get("goalId"):
            self.trace(f"local_goal_{status}", state, kind=goal["kind"], target=goal["target"])
            return
        original = self.local_forage_goal or self.event
        if not original or original["goalId"] != goal["goalId"] or original["status"] != "accepted":
            return
        self.goal_recovery_revision += 1
        self.goal_recovery = {"goalId": goal["goalId"], "status": status, "room": state["room"],
                              "tick": state["tick"], "dangerGeneration": state["dangerGeneration"],
                              "revision": self.goal_recovery_revision}
        if retreat_passage is not None:
            self.goal_recovery["retreatPassage"] = retreat_passage
        continuation = None
        if status == "continued" and self.goal_frame(original, state) is state:
            continuation = {**self.goal_recovery, "kind": "goal_continued", "evidence": "executor_revalidated",
                            "goalKind": original["kind"], "goalTarget": original["target"],
                            "slot": state["slot"], "storySession": state["storySession"], "epoch": state["epoch"],
                            "actionRevision": state["actionRevision"], "reason": "original_goal_revalidated"}
        self.goal_continuation = continuation
        self.backend._p1_events.changed.set()
        original["recovery"] = self.goal_recovery
        if original is self.local_forage_goal:
            self.notify_local_forage(original, state, status, "native_danger_recovery", goal["target"])
        self.goal_recovery_changed.set()
        self.goal_recovery_changed = asyncio.Event()
        self.lifecycle_event(goal, "recovery", status, state, continuation=continuation)
        self.trace(f"goal_{status}", state, goalId=goal["goalId"], kind=goal["kind"], target=goal["target"])

    def recovery_for(self, game, planner, binding, *, update=None):
        async def recover(goal, limit, interruption, observed):
            state, reason = await self.recover_goal(game, goal, planner, limit, interruption, binding, observed)
            if update is not None and state is not None:
                update["dangerGeneration"] = state["dangerGeneration"]
            return state, reason

        return recover

    async def recover_goal(self, game, goal, planner, deadline, interruption, binding, observed=None):
        generation, revision = goal.get("dangerGeneration"), goal.get("actionRevision")
        if type(generation) is not int or type(revision) is not int:
            return None, interruption
        await release_motion(game)
        emergency_tick = None
        blocked_mouth = goal.get("blockedMouth") if interruption == "route_hazard_blocked" else None
        sample = observed if observed and (blocked_mouth or observed.get("defenseActive") and emergency_danger(observed)) else None
        retreat_passage = None
        while monotonic() < deadline:
            from_dispatch = sample is not None
            state = sample if from_dispatch else await game.observe()
            sample = None
            habitat = state.get("habitat") or {}
            paired = goal.get("companionExit") is True
            actor = companion_exit_profile(state) if paired else actor_goal_profile(state)
            if (actor != goal["actor"] or self.binding != binding or state.get("slot") != goal["actor"][3]
                    or state.get("storySession") != goal["storySession"]):
                return None, "scope_or_control_changed"
            if post_counter_blocked(state):
                return None, "counter_unarmed_threat"
            if state.get("carried"):
                return None, "carried"
            if (state.get("status") == "transition" and goal["kind"] == "shelter"
                    and state.get("actionRevision") == revision):
                # The poll can miss the last ready frame before defense enters a pipe.
                # Only a matching native escape and passage will authorize recovery on arrival.
                await asyncio.sleep(.05)
                continue
            if (state.get("status") != "ready" or habitat.get("cycle") != goal.get("cycle")
                    or (state.get("rendezvous") or {}).get("status") == "active"
                    or state.get("intent") != "manual" or not paired and not actor_goal_scene(state)):
                return None, "scope_or_control_changed"
            if state.get("actionRevision") != revision:
                return None, "stale_action_revision"
            escape = state.get("escape") or {}
            if (state["room"], state["epoch"]) != (goal["room"], goal["epoch"]):
                passage = state.get("roomTransfer") or {}
                entry = state.get("ownEntry") or {}
                route_key = f"exit:{entry.get('tileX')},{entry.get('tileY')}"
                passage_id = passage.get("passageId")
                witnessed_escape = (escape.get("routeState") == "crossed"
                                    and escape.get("routeReason") == "native_room_passage"
                                    and escape.get("routeKey") == route_key)
                verified_escape = retreat_passage is not None and retreat_passage["passageId"] == passage_id
                if not (goal["kind"] == "shelter" and passage.get("mode") == "active"
                        and passage.get("evidence") == "native_passage" and passage.get("from") == goal["room"]
                        and passage.get("to") == state["room"] and entry.get("room") == goal["room"]
                        and type(passage_id) is int and passage_id == entry.get("id")
                        and entry.get("action") in (0, None)
                        and goal["acceptedTick"] < entry.get("tick", -1) < passage.get("tick", -1) <= state["tick"]
                        and (witnessed_escape or verified_escape)):
                    return None, "scene_changed"
                if retreat_passage is None:
                    retreat_passage = {**passage, "routeKey": route_key, "entryTick": entry["tick"],
                                       "x": entry.get("inputX", 0), "y": entry.get("inputY", 0)}
            if state["tick"] < goal["acceptedTick"]:
                return None, "scene_changed"
            current = state.get("dangerGeneration")
            if type(current) is not int or current < generation:
                return None, "stale_danger_generation"
            active_escape = emergency_danger(state)
            initial_obstruction = blocked_mouth and emergency_tick is None
            if active_escape or initial_obstruction or escape.get("routeState") == "committed":
                if active_escape and (not state.get("defenseActive")
                                      or not blocked_mouth and emergency_tick is None and current <= generation
                                      and escape.get("authorityReason") != "passive_guard"):
                    return None, interruption
                if emergency_tick is None:
                    planner.pause_for_threat(state)
                    planner.clear_action_state()
                    self.accepting_next_exit = False
                    self.clear_offers()
                    self.revision += 1
                    self.recovery_update(goal, state, "paused")
                if active_escape:
                    generation = current
                emergency_tick = state["tick"]
                if not from_dispatch:
                    if active_escape and not paired and self.survival_enabled and state.get("shelterReturnSupported") is True:
                        await self.offer_shelter_return(game, state)
                    await asyncio.sleep(.05)
                continue
            if emergency_tick is None or not blocked_mouth and current <= generation:
                return None, interruption
            if state["tick"] <= emergency_tick or state.get("defenseActive"):
                await asyncio.sleep(.05)
                continue
            if retreat_passage is not None:
                planner.observe(state)
            if reason := self.resume_goal_route(goal, state, planner):
                if (blocked_mouth and (state["room"], blocked_mouth) in planner.route_obstructions.blocked_exits(state)
                        and reason in ("no_confirmed_shelter_route", "route_authorization_changed", "route_unavailable_after_emergency")):
                    await asyncio.sleep(.05)
                    continue
                return None, reason
            if monotonic() >= deadline:
                break
            self.recovery_update(goal, state, "continued", retreat_passage=retreat_passage)
            return state, None
        return None, "time_limit"

    @staticmethod
    def resume_goal_route(goal, state, planner):
        room, habitat = state["room"], state["habitat"]
        if state.get("viewRoom") != room or route_danger(state):
            return "route_unavailable_after_emergency"
        if type(habitat.get("rainTicks")) is not int:
            return "rain_budget_unavailable"
        kind, target = goal["kind"], goal["target"]
        if kind == "shelter":
            if goal.get("closeShelter") and not goal.get("companionExit"):
                budget = planner.return_budget(state, witnessed=True, home_target=target)
                return ("no_confirmed_shelter_route" if budget.route is None else
                        "rain_critical" if budget.route and budget.remaining <= budget.travel else None)
            routes = shelter_routes(state, planner, usable_exit=usable_exit_route, target=target)
            return ("no_confirmed_shelter_route" if not routes else "rain_critical" if not routes[0].can_attempt else None)
        legs = goal.get("legs") if kind == "known_route" else None
        if kind == "known_route" and (not legs or legs[0]["from"] != room):
            return "route_authorization_changed"
        budget = planner.return_budget(state, kind, target, planned_legs=legs,
                                       witnessed=goal.get("witnessedReturn", False),
                                       forage_estimate=goal.get("nearbyFoodTicks"), home_target=goal.get("returnShelter"))
        if budget.urgent:
            return "rain_critical"
        if kind == "known_route" and budget.outbound is None:
            return "route_authorization_changed"
        local_forage = goal.get("localRoomFood") or kind == "solo_intent" and goal.get("source") == "local_survival"
        if goal.get("witnessedReturn") and budget.route is None and not (goal.get("nearbyFood") or local_forage):
            return "no_confirmed_home_route"
        marks = habitat.get("visible", ())
        if kind == "room_frontier":
            if route_danger(state, caution="any", room_wide=True):
                return "route_unavailable_after_emergency"
            return None if room_frontier_candidates(state, getattr(planner, "visited_frontiers", {}),
                                                     direction=target) else "route_unavailable_after_emergency"
        if kind in ("exit", "tunnel", "known_route"):
            portal_kind = "tunnel" if kind == "tunnel" else "exit"
            mouth = legs[0]["exit"] if legs else target
            mark = next((item for item in marks if item["kind"] == portal_kind and portal_key(item) == mouth), None)
            if (kind == "known_route" and mark is None and (room, mouth) not in planner.local_exit_blocks(state)
                    and mouth in witnessed_frontier_exits(state, planner.memory, getattr(planner, "visited_frontiers", {}))):
                return None
            if mark is None or (room, mouth) in planner.local_exit_blocks(state):
                return "target_no_longer_visible" if mark is None else "route_authorization_changed"
            if (waypoint := goal.get("viaSupport")) is not None:
                reason, _ = staged_support_route(state, waypoint)
                return reason if reason not in ("planned", "at_support") else None
            if not usable_exit_route(state, mark) and not (legs and planner.memory.transfer_evidence(route_node(state), mouth)
                                                           in ("confirmed", "same_ingress")):
                return "route_unavailable_after_emergency"
        elif kind == "food":
            if goal.get("roomForage"):
                if state.get("heldEdibleIds") or visible_food(state, goal.get("attemptedFoodIds", ()), planner):
                    return None
                return "target_unavailable"
            if (origin := goal.get("nearbyFood")) is not None and (reason := nearby_food_interruption(state, origin)):
                return reason
            held = set(state.get("heldEdibleIds") or ())
            expected = set(goal.get("eatHeldFood") or ())
            if expected:
                return None if held == expected else "held_food_changed"
            if target in held or state.get("itemPickupCandidateKnown") and state.get("foodPickupCandidate") == target:
                return None
            if held:
                return "holding_other_food"
            if goal.get("localPickup"):
                return "pickup_window_ended"
            mark = next((item for item in marks if item["kind"] == "food" and item.get("itemId") == target), None)
            if mark is None:
                return "target_unavailable"
            evidence = planner.food_approach_evidence(state, mark)
            if not evidence.can_approach and evidence.status != "waiting":
                return "target_unavailable"
        return None

    async def run(self, game, accepted, planner, deadline):
        if (accepted.get("companionExit") and accepted.get("intentKind")
                and self.binding != (accepted["actor"], accepted["storySession"])):
            self.event = {**accepted, "status": "interrupted", "reason": "story_not_bound", "evidence": {}}
            return
        progress = getattr(game, "request_progress", None)
        result, continuation, error = None, None, None
        planner.clear_action_state()
        active, binding = dict(accepted), self.binding
        survival = (accepted.get("survivalAuthorized") and self.survival_enabled
                    and binding == (accepted["actor"], accepted["storySession"]))
        strategy = self.forage_strategy if accepted.get("forageStrategy") else None
        priority = self.forage_controller
        opportunity_route = survival and accepted.get("intentKind") in ("travel", "hibernate") and "opportunityWeight" in accepted

        def notify_forage(state, status, reason, target, receipt=None):
            detail = {"target": target}
            if receipt:
                detail["lastFoodEaten"] = receipt
            self.lifecycle_event(accepted, "forage", status, state, reason, forage=detail)

        recover = self.recovery_for(game, planner, binding, update=active)

        try:
            if opportunity_route or (survival and accepted["kind"] in ("solo_intent", "exit", "known_route")
                                     and not accepted.get("closeShelter")):
                state = await self.actor_profile.restore_actor_profile(game, await game.observe(), binding)
                if (not opportunity_route and
                        (actor_goal_profile(state), state.get("storySession"), state.get("room"), state.get("epoch")) ==
                        (binding[0], binding[1], accepted["room"], accepted["epoch"])
                        and all(state.get(key) == accepted[key] for key in ("actionRevision", "dangerGeneration") if key in accepted)
                        and not self.rain_urgent(state)):
                    await priority.equipment.acquire(game, state, planner, deadline - 1, trace=self.trace,
                                                     strategy=strategy, return_shelter=accepted.get("returnShelter"))
            if opportunity_route:
                result = await execute_opportunity_route(game, active, planner, deadline, priority=priority,
                    trace=self.trace, recover=recover, strategy=strategy, notify_forage=notify_forage)
            elif accepted["kind"] == "solo_intent":
                result = await execute_solo_intent(game, active, planner, deadline, trace=self.trace, recover=recover,
                                                   phase_changed=self.change_solo_intent_phase, priority=priority,
                                                   strategy=strategy, notify_forage=notify_forage)
            elif survival and accepted["kind"] in ("exit", "known_route") and (
                    not self.goal_driven or self.travel_forage_allowed(accepted, planner)):
                result = await execute_food_priority_travel(game, active, planner, deadline, priority=priority,
                                                            trace=self.trace, recover=recover, strategy=strategy,
                                                            notify_forage=notify_forage, room_scope=self.goal_driven)
            else:
                use_priority = accepted["kind"] == "food" or (
                    survival and accepted.get("closeShelter") and (accepted.get("intentKind") or not self.goal_driven))
                result, _ = await execute_committed_target(game, active, planner, deadline,
                                                           priority=priority if use_priority else None,
                                                           trace=self.trace, recover=recover)
            self.accepting_next_exit = False
            if self.queued_exit and not result["evidence"].get("forageReturn"):
                continuation = await self.execute_queued_exit(game, accepted, result, planner, recover=recover)
            elif survival and not self.goal_driven and result["reason"] in ("exit_arrival", "known_route_arrival"):
                continuation = await self.execute_queued_exit(game, active, result, planner, shelter_arrival=True,
                                                              recover=recover)
            if accepted["kind"] == "shelter" and not accepted.get("companionExit"):
                if accepted.get("closeShelter"):
                    self.visit_only_shelter = None
                elif result["reason"] == "shelter_arrival":
                    # Background rain return must respect this explicit visit-only choice.
                    arrival = result["evidence"]
                    self.visit_only_shelter = (accepted["actor"], accepted["storySession"], arrival["room"],
                                               arrival["arrivalEpoch"], accepted["actor"][3])
        except (OSError, ValueError, TimeoutError) as exc:
            pre_motion = progress is not None and game.request_progress == progress
            if pre_motion and isinstance(exc, (OSError, TimeoutError)):
                raise
            error = {"status": "interrupted", "reason": "bridge_or_control_error",
                     "evidence": {"errorType": type(exc).__name__, "error": str(exc),
                                  "stage": "pre_motion" if pre_motion else "running"}}
        except Exception:
            traceback.print_exc()
            error = {"status": "interrupted", "reason": "driver_error", "evidence": {}}
        finally:
            self.accepting_next_exit = False
        if result is None:
            result = error
        elif continuation is None:
            continuation = error
        if self.queued_exit:
            continuation = continuation or {"status": "skipped", "reason": "parent_did_not_arrive"}
            result["continuation"] = {**self.queued_exit, **continuation}
        elif continuation:
            result["continuation"] = continuation
        closure = self.hibernate_terminal
        if (closure and closure["goalId"] == accepted["goalId"] and closure.get("status") == "succeeded"
                and result.get("reason") != "native_shelter_closure"):
            result = {key: closure[key] for key in ("status", "reason", "evidence")}
        last_frame = getattr(game, "incident_state", None)
        self.event = {**accepted, **result, **({"recovery": self.goal_recovery} if self.goal_recovery else {}),
                      **({"_terminalScope": self.blocker_scope(last_frame)} if last_frame else {})}

    @staticmethod
    def blocker_scope(state):
        return {key: state.get(key) for key in ("room", "epoch", "storySession", "dangerGeneration")}

    def change_solo_intent_phase(self, state, phase, target):
        self.intent_phase = {"phase": phase, "room": state["room"], "target": target,
                             "epoch": state["epoch"], "tick": state["tick"], "storySession": state["storySession"]}
        self.backend._p1_events.changed.set()

    async def wait_goal(self, goal_id, seconds, *, notify_recovery=False, notify_lifecycle=False):
        await self.await_goal_change(goal_id, seconds, notify_recovery=notify_recovery, notify_lifecycle=notify_lifecycle)
        return self.collect_goal_update(goal_id, notify_recovery=notify_recovery, notify_lifecycle=notify_lifecycle)

    async def await_goal_change(self, goal_id, seconds, *, notify_recovery, notify_lifecycle):
        if self.event and self.event["goalId"] == goal_id and self.task is not None and not self.task.done():
            listening = notify_recovery or notify_lifecycle
            ready = ((notify_lifecycle and bool(self.goal_lifecycle)) or
                     (not notify_lifecycle and notify_recovery and self.goal_recovery and
                      self.goal_recovery["revision"] > self.reported_recovery_revision))
            if not listening or self.event["status"] in TERMINAL_STATUSES:
                await asyncio.wait((self.task,), timeout=seconds)
            elif not ready:
                changed = self.goal_lifecycle_changed if notify_lifecycle else self.goal_recovery_changed
                signal = asyncio.create_task(changed.wait())
                try:
                    await asyncio.wait((self.task, signal), timeout=seconds, return_when=asyncio.FIRST_COMPLETED)
                finally:
                    signal.cancel()

    def collect_goal_update(self, goal_id, *, notify_recovery, notify_lifecycle):
        if not self.event or self.event["goalId"] != goal_id:
            return {"changed": True, "reason": "goal_no_longer_current"}
        update = {"changed": self.task is None or self.task.done()}
        if notify_lifecycle and not update["changed"] and self.event["status"] == "accepted" and self.goal_lifecycle:
            update["goalLifecycle"] = self.goal_lifecycle.popleft()
        if (not notify_lifecycle and notify_recovery and self.goal_recovery
                and self.goal_recovery["revision"] > self.reported_recovery_revision):
            self.reported_recovery_revision = self.goal_recovery["revision"]
            update["goalRecovery"] = self.goal_recovery
        return update
