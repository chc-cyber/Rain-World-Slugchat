"""Scope actor events, decision snapshots and chat to one menu assignment."""

import asyncio
from contextlib import suppress
from uuid import uuid4

from actor_session import ActorSessionIdentity, actor_goal_profile
from companion_context import solo_goal_profile
from coop_intents import COOP_INTENTS, coop_choices, incoming_speech, role_history
from context.dialogue_audience import delivered, heard_by
from intent_choices import numbered_choice_source
from intent_commands import intent_motion_ready, intent_selection_ready
from context.actor_payload import project_failure, short_observation
from context.actor_decision import classify_decision
from context.incident_timeline import TERMINAL_STATUSES, encounter_actor, encounter_cursor, fields
from p1_event_wait import (GOAL_FIELDS, POLL_SECONDS, READY_EVENTS, P1EventWait, WAITING_FOR_BRIDGE,
                           WaitReadiness, motion_choices, owns_plan, spectator_history, spectator_messages)
from planner_wait import decision_read
from input_receipt import scoped_input


CHAT_READ_ERRORS = {"solo_chat_unavailable", "spectator_story_changed"}
CHAT_RETRY_ERRORS = {"solo_chat_unavailable", "spectator_transition", "spectator_chat_cooldown", "room_not_ready", *WAITING_FOR_BRIDGE}
BLOCKER_FIELDS = {"category", "summary", "where", "whatTried", "localContext", "suggestedNext"}
TERMINAL_FAILURES = {"blocked", "failed", "interrupted"}
DECISION_FIELDS = (
    "decisionReason", "recalled", "localForage", "forageStrategy", "tacticalPlan",
)
INTENT_CHOICES = {"room_frontier": "travel", "exit": "travel", "tunnel": "travel", "known_route": "travel", "gate": "travel",
                  "shelter": "hibernate", "forage_room": "forage", **{kind: kind for kind in COOP_INTENTS}}


def binding_scope(session):
    return (tuple(session.binding[0]), session.binding[1]) if session.binding else None


def actor_scope(state):
    profile = actor_goal_profile(state) or solo_goal_profile(state)
    return (tuple(profile), state.get("storySession")) if profile else None


def matches_assignment(state, seat):
    if seat is None:
        return False
    mode = state.get("sessionMode")
    if mode is None and getattr(seat, "solo", False):
        return state.get("menuSoloAuthorized") is True
    identity = ActorSessionIdentity.from_observation(state)
    return (mode in (None, getattr(seat, "mode", "story")) and state.get("slot") == seat.slot
            and (identity is not None and identity.slot == seat.slot or mode == "story" and
                 getattr(seat, "solo", False) and state.get("menuSoloAuthorized") is True))


def spectator_available(state):
    return state.get("slot") == 1 and state.get("soloAvailable") and state.get("soloSpectatorChatSupported") is True


def chat_available(state):
    return spectator_available(state) or (not state.get("soloAvailable") and state.get("slot") in (1, 2, 3, 4)
                                         and bool(state.get("room")))


def requires_model(result, session):
    decision = classify_decision(result)
    if decision in ("reply", "reconsider"):
        return True
    if decision != "choose":
        return False
    if result.get("event") == "cycle_settlement":
        return True
    return (intent_selection_ready(result.get("state") or {})
            and (session is None or session.solo_paused or not session.busy and not session.local_forage_goal))


def intent_progress(state, goal=None):
    """Classify witnessed results only. A primitive timeout need not end its parent intent."""
    if goal and goal.get("status") in TERMINAL_STATUSES:
        return "terminal"
    if not intent_motion_ready(state):
        return None
    applied = scoped_input(state) or {}
    if (not applied or applied.get("dangerGeneration") != state.get("dangerGeneration")
            or state.get("appliedInputFinal") is False):
        return None
    if (state.get("intent") == "wait" and state.get("grounded") and state.get("actionRevision")
            and state.get("appliedActionRevision") == state["actionRevision"]
            and not any(applied.get(k) for k in ("x", "y", "jump"))):
        return "waiting"
    if (state.get("intent") != "follow" or not state.get("room")
            or any(type(state.get(k)) is not int for k in
                   ("slot", "storySession", "epoch", "actionRevision", "dangerGeneration"))):
        return None
    nav = state.get("primitiveNavigation") or {}
    arrival = nav.get("arrival") or {}
    if (nav.get("source") != "follow" or nav.get("kind") != "CrawlCorridor"
            or not nav.get("id") or arrival.get("action") != nav["id"] or arrival.get("carried") is not False
            or arrival.get("room") != state.get("room") or arrival.get("kind") != "exit"
            or arrival != state.get("ownArrival")
            or nav.get("generation") != state.get("dangerGeneration")
            or any(nav.get(k) != state.get(k) for k in ("room", "epoch", "slot", "storySession", "actionRevision"))):
        return None
    tick, start, end = state.get("tick"), arrival.get("tick"), nav.get("completedTick")
    x, y = arrival.get("tileX"), arrival.get("tileY")
    if not all(type(v) is int for v in (tick, start, end, x, y)) or not start <= end <= tick:
        return None
    if nav.get("status") == "succeeded" and nav.get("reason") == "native_pipe_settled":
        return "advanced"
    if applied.get("source") == "primitive_navigation" and applied.get("reason") == "pipe_egress":
        return "recovering"
    if (nav.get("status") != "blocked" or nav.get("reason") != "primitive_timeout"
            or state.get("bodyMode") != "CorridorClimb" or state.get("grounded") is not False
            or applied.get("source") != "follow" or applied.get("reason") not in ("queue_partner", "follow_hold")
            or any(not isinstance(state.get(k), (float, int))
                or abs(state[k] - (tile * 20 + 10)) > 30 for k, tile in (("footX", x), ("footY", y)))):
        return None
    if tick - start >= 80:
        return "stalled"
    return "waiting"


def stalled_pipe_exit(state):
    if intent_progress(state) != "stalled":
        return None
    arrival = state["ownArrival"]
    return {"reason": "pipe_exit_stalled", "action": arrival["action"],
            "mouth": [arrival["tileX"], arrival["tileY"]],
            "ticksSinceArrival": state["tick"] - arrival["tick"], "nativeReason": "primitive_timeout"}


def blocker_for(state, goal):
    """Use the executor's witnessed explanation, or describe the observable legacy failure."""
    if not goal or goal["status"] not in TERMINAL_FAILURES:
        return None
    blocker = goal.get("blocker") or {}
    if BLOCKER_FIELDS <= blocker.keys():
        return blocker
    habitat, danger = state.get("habitat") or {}, state.get("danger") or {}
    reason, target = goal.get("reason"), goal.get("target")
    detail = goal.get("pathFailure") or {}
    evidence = goal.get("evidence") or {}
    room = detail.get("room") or evidence.get("room") or state.get("room") or goal.get("room")
    marks = (habitat.get("visible") or ()) if state.get("room") == state.get("viewRoom") else ()
    food = [mark for mark in marks if mark.get("kind") == "food"]
    exits = [f'{mark["tileX"]},{mark["tileY"]}' for mark in marks if mark.get("kind") == "exit"
             and "tileX" in mark and "tileY" in mark and mark.get("reachable")]
    hands = [item.get("type") or item.get("itemType") for item in state.get("heldItems") or () if isinstance(item, dict)]
    rain = habitat.get("rainTicks")
    if reason in ("rain_budget", "rain_budget_exhausted", "rain_safety", "rain_urgent"):
        category, summary = "rain_budget_exhausted", "当前余雨已触及执行器的避雨时限"
    elif state.get("carried") or danger.get("blocksRoute") or reason in ("danger", "route_hazard_blocked", "counter_unarmed_threat"):
        category, summary = "predator_blocking_path", "当前抓握或危险回执阻止继续原路线"
    elif reason in ("hands_full", "hands_occupied"):
        category, summary = "hands_full", "当前手槽无法再拿取目标食物"
    elif reason in ("room_food_exhausted", "prey_out_of_reach"):
        category, summary = "prey_out_of_reach", f"觅食回执未能取得目标，当前画面有 {len(food)} 个食物标记"
    elif reason in ("target_lost", "target_not_observed", "portal_not_observed"):
        category, summary = "target_out_of_view", "执行时失去目标的有效观察"
    elif reason in ("bridge_or_control_error", "driver_error"):
        category, summary = "executor_connection_lost", "执行器或游戏桥在返回动作回执前中断"
    elif reason == "time_limit":
        category, summary = "execution_budget_exhausted", "执行时间用尽，尚未收到目标达成的原生回执"
    else:
        category, summary = "local_recovery_exhausted", "本次执行没有得到足以确认进展的原生回执"
    tried = goal.get("whatTried") or detail.get("whatTried") or evidence.get("whatTried")
    if not tried:
        tried = [{"action": attempt.get("method") or "approach_food", "attempts": 1, "result": attempt.get("reason")}
                 for attempt in evidence.get("opportunityAttempts") or ()]
        tried.extend({"action": phase.get("phase") or phase.get("kind"), "attempts": 1, "result": phase.get("reason")}
                     for phase in evidence.get("phases") or () if phase.get("reason"))
        if recovery := goal.get("recovery"):
            tried.append({"action": "route_recovery", "attempts": 1,
                          "result": recovery.get("reason") or recovery.get("status")})
    return {
        "category": category, "summary": f"{room or '当前场景'}：{summary}。",
        "where": {"room": room, "target": target, **(
            {"tile": [habitat.get("tileX"), habitat.get("tileY")], "posture": state.get("animation"),
             "bodyMode": state.get("bodyMode"), "grounded": state.get("grounded")} if room == state.get("room") else {})},
        "whatTried": tried,
        "localContext": {"hands": [item for item in hands if item], "visibleFoodCount": len(food),
                         "reachableFoodCount": sum(mark.get("reachable") is True for mark in food),
                         "alternativeExits": exits, "rainSec": rain // 40 if type(rain) is int else None,
                         "blockingCreature": (danger.get("creatureId") or danger.get("creature"))
                         if state.get("carried") or danger.get("blocksRoute") else None},
        "suggestedNext": [f"switch_exit:{exit_}" for exit_ in exits if exit_ != target][:2]
        or (["set_tactics"] if category == "predator_blocking_path" else ["escape_hatch:inspect"]),
    }


async def read_decision_frame(session, read):
    # A goal can be replaced/finished while the native reply is in flight.
    def owner():
        return (session.local_forage_goal, session.event, session.intent_phase, session.goal_continuation,
                session.local_forage_status, session.solo_pause)

    while True:
        before, policy = owner(), session.forage_strategy
        revision = policy.revision if policy else None
        reply = await decision_read(read)
        if (all(a is b for a, b in zip(before, owner())) and policy is session.forage_strategy
                and (policy is None or revision == policy.revision)):
            return reply


async def observe_with_encounters(game, events, session):
    previous, after = encounter_cursor(events.encounter_after)
    request = {"incidentStream": previous, "incidentAfter": after} if previous is not None else {}
    packet = await read_decision_frame(session, lambda: game.request("observe", **request))
    return packet["state"], packet.get("nativeIncidentEvents"), previous, after


def goal_receipt(goal):
    evidence = goal.get("evidence") or {}
    return {**fields(goal, (*GOAL_FIELDS, "intentKind", "opportunityWeight", "stability")),
            **fields(evidence, ("lastClosure", "foodConsumed", "settled", "initialPassage", "shelterSettlement",
                                "opportunityAttempts", "opportunityBudget", "recoveryAttempts", "failedEdges",
                                "alternativeExits", "discoveredExits"))}


def danger_interrupted(session, goal):
    return goal and (goal.get("recovery") or session.goal_hazard and session.goal_hazard[0] == goal["goalId"] or goal.get("reason") in
                     {"danger", "carried", "route_hazard_blocked", "stale_danger_generation"})


def requires_numbered_handoff(session, goal):
    if goal and goal.get("reason") == "counter_unarmed_threat":
        return False  # Report the native block while defense still owns all movement.
    return goal and (danger_interrupted(session, goal) and goal["status"] in TERMINAL_FAILURES or
                     goal.get("reason") == "forage_target_reached" and (goal.get("evidence") or {}).get("then") == "explore")


def hibernation_event(events, session, state, binding, game_pid, messages):
    if not events.ready_owner:
        return None
    actor, story, previous_pid, executor = events.ready_owner
    if (state.get("slot") != 1 or executor != session.decision_session
            or game_pid is not None and previous_pid not in (None, game_pid)
            or encounter_actor(state) != actor or state.get("storySession") not in (story, story + 1)
            or not binding or binding[0] != actor or binding[1] not in (story, state["storySession"])):
        return None
    goal = session.hibernation_for_event(state, (actor, story))
    if not goal or goal["goalId"] == events.hibernation_terminal_id:
        return None
    result = events.snapshot(session, state, "intent_done", messages, goal=goal)
    events.terminal = events.hibernation_terminal_id = goal["goalId"]
    return result


def witness_wait(events, session, pid, state, role_wait):
    """Revalidate each read. A different view may retire a need, never wake for it."""
    commitment = getattr(session, "follow_commitment", None)
    if role_wait is None and commitment is None and events.mind is None:
        return
    menu = events.backend._menu_agent
    binding = binding_scope(session)
    if (not binding or events.backend.goal_session is not session or not events.scope_matches(*binding)
            or events.executor != session.decision_session or events.game_pid != pid
            or not menu or menu.identity != events.registration or menu.assignment != events.assignment
            or not matches_assignment(state, events.assignment) or actor_scope(state) != binding):
        if role_wait is not None:
            role_wait.reset_history()
        if events.mind is not None:
            events.mind.gap()
        return
    scope = events.role_scope()
    if role_wait is not None:
        role_wait.experience.observe(state, scope)
    if state.get("status") in ("dead", "death_screen", "sleep_screen", "dream_screen", "tip_screen"):
        events.mind = None
        events.mind_closed = True
    elif not events.mind_closed and (role_wait is not None or events.mind is not None):
        events.ensure_mind().observe(state)
    if commitment is not None:
        commitment.observe(state, scope)
        if not commitment.active:
            session.follow_commitment = None


class RoleWait:
    """Per-actor experimental waiting state. Never retain choices or message bodies."""

    def __init__(self):
        from context.actor_since import ExperienceWindow, TransferEcho
        from context.actor_situation import SituationTracker
        self.experience = ExperienceWindow()
        self.echo = TransferEcho()
        self.tracker = SituationTracker()
        self.capture = None
        self.urgent = False
        self.scope = None
        self.commitment = None
        self.mind = None
        self.resynced = False

    def finish_mind(self, view):
        # The validated result has survived tool projection. Never consume a
        # speculative due check in the poll loop or an interrupted wait.
        mind, self.mind = self.mind, None
        if mind is None:
            return
        due = view.get("reflection")
        if due:
            mind.deliver(due)
        elif view.get("decision") in ("choose", "reply", "reconsider"):
            mind.decision()
        if (due or self.resynced) and (summary := mind.summary()):
            view["mind"] = summary

    def reset_history(self):
        self.experience.reset()
        self.echo.reset()

    def observe_capture(self, events, state):
        from context.actor_situation import capture_identity
        tick = state.get("tick")
        scope = events.role_scope(), state.get("room"), state.get("epoch")
        previous, self.capture = self.capture, None
        if not scope[1] or type(scope[2]) is not int or type(tick) is not int:
            return None
        if capture_identity(state) is not None:
            self.capture = scope, tick
        elif (previous is not None and previous[0] == scope and tick > previous[1]
              and state.get("status") == "ready" and state.get("carried") is False
              and not (state.get("capture") or {}).get("self")):
            return dict(kind="capture_ended", room=scope[1], epoch=scope[2], fromTick=previous[1], tick=tick)
        return None


async def collect_scene(backend, events, *, resync=False, role_wait=None):
    """Sample all wake sources and build decisions from the same native frame."""
    async with backend.connected() as game:
        session = backend.goal_session
        menu = backend._menu_agent
        seat = menu.assignment
        async def observe_sample():
            observed = await observe_with_encounters(game, events, session)
            if events.ready_tick is not None:
                witness_wait(events, session, game.game_pid, observed[0], role_wait)
            return observed

        state, native, previous, after = await observe_sample()
        if not matches_assignment(state, seat):
            events.clear_retry()
            return None
        if retry := events.retry_event(session, state, game.game_pid):
            return retry
        sample_scope = actor_scope(state)
        actor, story = sample_scope or (None, state.get("storySession"))
        binding = binding_scope(session)
        messages = []
        # The spectator inbox can close before the dead body leaves the room.
        if state.get("status") == "dead" and (cycle := events.cycle_event(session, state, game.game_pid, resync)):
            return cycle
        if binding == (actor, story):
            if not session.actor_profile.matches(state, list(actor)):
                updated = await session.actor_profile.restore_actor_profile(game, state, session.binding)
                if updated is not state:
                    state, native, previous, after = await observe_sample()
                    if actor_scope(state) != binding:
                        return None
            if state.get("unifiedChat") and chat_available(state):
                messages = await role_history(game, state)
            elif spectator_available(state):
                history = await spectator_history(game, ignored_errors=CHAT_READ_ERRORS, chatStorySession=story)
                if history is None:
                    return None
                messages = spectator_messages(history, 0, story)
            elif chat_available(state) and state.get("peers"):
                messages = await role_history(game, state)
            if chat_available(state):
                before_chat = state
                state, native, previous, after = await observe_sample()
                if (actor_scope(state) != binding or not matches_assignment(state, seat)
                        or any(state.get(key) != before_chat.get(key) for key in ("room", "epoch"))):
                    return None
        if (backend.goal_session is not session or menu.assignment != seat or binding_scope(session) != binding
                or not matches_assignment(state, seat)):
            return None
        if (completed := hibernation_event(events, session, state, binding, game.game_pid, messages)):
            return completed
        if cycle := events.cycle_event(session, state, game.game_pid, resync):
            return cycle
        event = events.scene_event(actor, state, binding, game.game_pid, session.decision_session)
        if event in READY_EVENTS:
            if getattr(seat, "solo", False) and getattr(menu, "first_p1_pending", False):
                return None
            restored = await session.actor_profile.restore_actor_profile(game, state, session.binding)
            if restored is not state:
                state, native, previous, after = await observe_with_encounters(game, events, session)
            if (backend.goal_session is not session or actor_scope(state) != binding or binding_scope(session) != binding
                    or state.get("status") != "ready" or state.get("carried") or menu.assignment != seat
                    or not session.actor_profile.matches(state, list(actor))):
                return None
            if role_wait is not None:
                role_wait.reset_history()
            events.mind_closed = False
            witness_wait(events, session, game.game_pid, state, role_wait)
            result = events.snapshot(session, state, event, messages)
            events.ready_owner = actor, story, game.game_pid, session.decision_session
            return result
        settlement = False
        if not events.scope_matches(actor, story):
            settled = backend.bound_solo_settlement(state)
            settlement = settled is not None and events.scope_matches(tuple(settled[0]), settled[1])
            if not settlement:
                return None
        elif binding_scope(session) != (actor, story):
            return None
        goal = session.local_forage_goal or session.event
        continuation = session.goal_continuation
        if (goal and goal["status"] == "accepted" and continuation and not session.solo_paused
                and goal["goalId"] == continuation["goalId"]
                and (session.decision_session, continuation["revision"]) != events.continuation
                and events.scope_matches(tuple(goal["actor"]), goal["storySession"])
                and all(state.get(key) == continuation[key] for key in ("slot", "storySession", "dangerGeneration", "actionRevision"))
                and state.get("tick", -1) >= continuation["tick"] and state.get("epoch", -1) >= continuation["epoch"]):
            receipt = goal_receipt(goal)
            receipt.update(status="resumed", reason=continuation["reason"], evidence=fields(continuation, (
                "room", "epoch", "tick", "dangerGeneration", "actionRevision", "retreatPassage")))
            if resumed := events.snapshot(session, state, "goal_continued", messages, goal_execution=receipt,
                                          require_motion=True):
                events.continuation = session.decision_session, continuation["revision"]
                return resumed
        terminal = session.event
        handoff = requires_numbered_handoff(session, terminal)
        if not (handoff and session.busy and not session.local_forage_goal) and events.goal_event(terminal):
            event = "intent_blocked" if terminal["status"] in TERMINAL_FAILURES else "intent_done"
            if result := events.snapshot(session, state, event, messages, goal=terminal, require_motion=handoff):
                events.terminal = terminal["goalId"]
                return result
        if not session.busy and not session.local_forage_goal:
            local = session.local_forage_terminal
            if local and events.scope_matches(tuple(local["actor"]), local["storySession"]):
                receipt = session.incidents.terminal(local["actor"], local["goalId"])
                place = state.get("room"), state.get("epoch")
                signature = (local["goalId"] if local.get("intentKind") == "forage" or local.get("reason") == "hands_full"
                             else (*place, local.get("reason")))
                locally_valid = receipt and (receipt[1].get("room"), receipt[1].get("epoch")) == place
                settled = settlement and local.get("reason") == "native_shelter_closure"
                handoff = requires_numbered_handoff(session, local)
                if signature != events.local_terminal_id and (locally_valid or settled or handoff):
                    event = "intent_blocked" if local["status"] in TERMINAL_FAILURES else "intent_done"
                    if result := events.snapshot(session, state, event, messages, goal=local, require_motion=handoff):
                        events.local_terminal_id = signature
                        return result
        incoming = (messages if spectator_available(state) and not state.get("unifiedChat")
                    else incoming_speech(messages, state))
        if any(message["id"] > events.dialogue_after for message in incoming):
            return events.snapshot(session, state, "chat", messages)
        if (events.scope_matches(actor, story) and events.ready_tick is not None and state.get("encounterEventsSupported")):
            previous_cursor, previous_notices = events.encounter_after, events.counter_notices.copy()
            page = (session.incidents.encounter_page(state, game.incident_event_scope, previous, after, 16,
                                                     watermark=native["latest"],
                                                     sampled_ticks=native.get("sampledMonotonicTicks"))
                    if native and game.incident_event_scope is not None else None)
            active = (goal if goal and goal["status"] == "accepted"
                      and events.scope_matches(tuple(goal["actor"]), goal.get("storySession")) else None)
            if page and (encounter := events.encounter_event(page, state, active, decision_only=True)):
                try:
                    return events.snapshot(session, state, "encounter", messages, encounter=encounter)
                except (OSError, ValueError):
                    events.encounter_after, events.counter_notices = previous_cursor, previous_notices
                    raise
        policy = session.forage_strategy
        if (goal and goal["status"] == "accepted" and policy and policy.goal_id == goal["goalId"] and policy.on_target == "explore"
                and state.get("status") == "ready" and state.get("room") == state.get("viewRoom") and state.get("room")
                and events.scope_matches(actor, story)):
            signature = (policy.goal_id, state["room"], state["epoch"], state["food"] >= policy.food_target)
            origin = (policy.goal_id, goal["room"], goal["epoch"], False)
            last = events.forage_decision
            if signature != (last if last and last[0] == policy.goal_id else origin):
                if update := events.snapshot(session, state, "forage_progress", messages, goal=goal, require_motion=True):
                    events.forage_decision = signature
                    return update
        if session.local_forage_goal and session.local_forage_status:
            local_id = session.local_forage_goal["goalId"]
            forage = session.local_forage_status
            if (events.local_forage_notice != (state.get("room"), state.get("epoch")) and forage["goalId"] == local_id and
                    (forage["room"], forage.get("epoch")) == (state.get("room"), state.get("epoch")) and forage["status"] == "foraging"):
                return events.snapshot(session, state, "local_forage", messages)
        if (goal and goal.get("status") == "accepted" and goal.get("detourNotice")
                and binding is not None and binding == actor_scope(state)):
            if update := events.snapshot(session, state, "navigation_detour", messages, goal=goal):
                update["detour"] = goal.pop("detourNotice")
                return update
        if not session.solo_paused and binding is not None and binding == actor_scope(state):
            if update := events.pipe_exit_event(session, state, binding, messages):
                return update
        if resync and binding == actor_scope(state) and binding is not None:
            return events.current_snapshot(session, state, messages=messages)
        # Only a confirmed change in this binding can interrupt a role wait.
        # Existing wakes and fresh playable choices take precedence.
        released = (role_wait is not None and not resync and events.ready_tick is not None
                    and binding is not None and binding == actor_scope(state)
                    and role_wait.observe_capture(events, state))
        # All normal wakes (including incoming chat) take priority. Only sign
        # a decision snapshot here if this role was waiting for usable choices.
        if (events.readiness.scope == binding and binding == actor_scope(state)
                and not session.solo_paused and not session.busy and not session.local_forage_goal
                and not owns_plan(state, goal or {})):
            if not intent_selection_ready(state):
                # Capture and recovery can both happen inside a single long poll.
                if state.get("carried") or state.get("defenseActive") or state.get("status") == "stunned":
                    events.readiness.pending = True
            elif events.readiness.pending:
                sample = events.current_snapshot(session, state, messages=messages)
                if released:
                    return {**sample, "situation_change": released}
                if motion_choices(sample):
                    return sample
        if released:
            return {**events.current_snapshot(session, state, messages=messages), "situation_change": released}
        # The mind may notice opportunities while busy, but only at the very end
        # of a safe sample. A review neither stops nor replaces the active plan.
        due = None
        if (role_wait is not None and not resync and events.ready_tick is not None and events.mind is not None
                and binding is not None and binding == actor_scope(state) and events.scope_matches(*binding)
                and events.game_pid == game.game_pid and session.decision_session == events.executor
                and state.get("room") and state.get("viewRoom") == state["room"]
                and not session.solo_paused and not session.motion_replacing and intent_selection_ready(state)
                and not any(state.get(k) for k in ("danger", "defenseActive", "carried", "capture",
                                                    "rainCritical", "breathSurfacing"))
                and not (state.get("habitat") or {}).get("doorClosing")
                and (candidate := events.mind.due(state)) and not session.rain_urgent(state)):
            due = candidate
        # No opportunity may preempt a normal wake, a recovered body or an ongoing handoff.
        if (role_wait is not None and not resync and events.ready_tick is not None
                and (commitment := getattr(session, "follow_commitment", None))
                and binding is not None and binding == actor_scope(state) and events.scope_matches(*binding)
                and not session.solo_paused and not session.busy and not session.local_forage_goal
                and not session.motion_replacing and intent_selection_ready(state)
                and commitment.review(state, events.role_scope()) and (due or not session.rain_urgent(state))):
            # New speech would already have won above. Never consume the old inbox again.
            sample = events.current_snapshot(session, state, messages=messages, require_motion=True)
            if sample is not None:
                return {**sample, "event": "food_in_hand", **({"reflection": due} if due else {})}
        if due:
            return {**events.current_snapshot(session, state, messages=messages),
                    "event": "reflection", "reflection": due}
    return None


class EventStream(P1EventWait):
    def reset_binding(self):
        super().reset_binding()
        self.readiness = WaitReadiness()
        self.role_generation = object()
        self.mind = None
        self.mind_closed = False

    def ensure_mind(self):
        if self.mind is None:
            from context.actor_mind import RoleMind
            self.mind = RoleMind()
        return self.mind

    def update_mind(self, menu, cursor, seconds, role_wait, patch):
        if role_wait is None:
            return "mind_requires_role"
        if not 0 <= seconds <= 60:
            return "invalid_wait_seconds"
        if self.lock.locked():
            return "p1_wait_already_running"
        if not cursor or cursor != self.cursor:
            return "mind_requires_current_cursor"
        session = self.backend.goal_session
        binding = binding_scope(session)
        if (not menu or not menu.identity or menu.identity != self.registration or not menu.assignment
                or menu.assignment != self.assignment or self.ready_tick is None or self.bridge_interrupted
                or not binding or not self.scope_matches(*binding) or session.decision_session != self.executor
                or self.mind_closed or self.cycle_scope is not None
                or getattr(menu.assignment, "solo", False) and getattr(menu, "first_p1_pending", False)):
            return "mind_requires_ready_actor"
        if self.mind is not None:
            return self.mind.update(patch)
        # A first rejected patch must not opt a full/compact session into tracking.
        from context.actor_mind import RoleMind
        proposed = RoleMind()
        if error := proposed.update(patch):
            return error
        self.mind = proposed

    def role_scope(self):
        return (self.generation, self.role_generation, self.game_pid, self.executor,
                self.assignment, self.actor, self.story)

    def __init__(self, backend):
        self.backend = backend
        # A bridge reconnect may reset registration but does not restart native time.
        self.pipe_notice = None
        self.chat_lock = asyncio.Lock()
        self.flush_task = None
        self.flush_owner = None
        super().__init__()

    def reset(self, registration):
        if self.flush_task is not None:
            self.flush_task.cancel()
            self.flush_task = None
            self.flush_owner = None
        super().reset(registration)
        self.chat_scope = None
        self.chat_session = self.chat_pid = None
        self.chat_messages = set()
        self.chat_requests = {}
        self.blocked_goal_id = None
        self.blocked_receipt = None
        self.forage_decision = self.hibernation_terminal_id = self.continuation = None
        self.ready_owner = None
        self.cycle_offer = self.cycle_scope = self.cycle_failure = None
        self.clear_retry(disconnected=True)
        self.bridge_interrupted = False
        self.local_terminal_id = self.local_forage_notice = None

    def clear_retry(self, *, disconnected=False):
        self.retry_offer = self.retry_scope = None
        if disconnected:
            self.retry_seen = None

    def solo_cycle_seat(self, session, state, pid):
        menu = self.backend._menu_agent
        seat = menu.assignment if menu else None
        if (not getattr(seat, "solo", False) or seat.slot != 1 or seat.mode != "story"
                or menu.identity != self.registration or seat != self.assignment
                or self.backend.goal_session is not session or not session.follow_menu_p1
                or state.get("sessionMode") != "story" or state.get("menuSoloAuthorized") is not True
                or state.get("coopSettlement") or state.get("parallelDialogue")
                or state.get("soloMenuContinuation") is not True or state.get("soloResumeSupported") is not True
                or state.get("soloContinueId") or type(state.get("soloSettledCycle")) is not int
                or type(state.get("epoch")) is not int or state["soloSettledCycle"] < 0
                or pid is not None and session.menu_p1_game_pid not in (None, pid)):
            return None
        return seat

    def restraint_scope(self, session, state, pid):
        if (state.get("soloCanAbandon") is not True or state.get("status") != "stunned"
                or state.get("carried") is not True or state.get("soloAvailable") is not True
                or state.get("slot") != 1 or state.get("soloSettlementWon")
                or type(state.get("soloRestrainedTicks")) is not int or state["soloRestrainedTicks"] < 60 * 40
                or type(state.get("soloRestrainedSince")) is not int or state["soloRestrainedSince"] <= 0
                or type(state.get("tick")) is not int or state["tick"] < state["soloRestrainedSince"]
                or type(state.get("storySession")) is not int
                or state.get("soloPreviousStorySession") != state["storySession"]):
            return None
        seat = self.solo_cycle_seat(session, state, pid)
        actor = solo_goal_profile(state)
        if (not seat or not actor or session.binding != (actor, state["storySession"])
                or actor_scope(state) != binding_scope(session)
                or (state.get("habitat") or {}).get("cycle") != state["soloSettledCycle"]
                or (session.cycle_lifecycle or {}).get("status") == "continuing"):
            return None
        return (session.decision_session, seat, pid, tuple(actor), state["storySession"],
                state["soloSettledCycle"], state["soloRestrainedSince"], state["epoch"])

    def retry_event(self, session, state, pid):
        scope = self.restraint_scope(session, state, pid)
        if not scope:
            self.clear_retry()
            return None
        # Epoch changes (including pause/resume) invalidate an offer, but do not
        # turn one continuous native restraint into another request for a decision.
        if scope[:-1] == self.retry_seen:
            if scope != self.retry_scope:
                self.clear_retry()
            return None
        self.retry_seen = scope[:-1]
        self.retry_scope, self.retry_offer = scope, uuid4().hex
        _, _, _, actor, story, cycle, _, epoch = scope
        return {"event": "cycle_retry_available", "cycle_offer": self.retry_offer, "slot": 1,
                "scene": {"actor": list(actor), "storySession": story, "epoch": epoch,
                          **fields(state, ("status", "tick", "room"))},
                "cycle": cycle, "expectedCycle": cycle, "choices": {}, "pending_chat": [],
                "state": fields(state, ("status", "carried", "soloCanAbandon", "soloRestrainedTicks",
                                        "soloRestrainedSince", "room", "food"))}

    def settlement_scope(self, session, state, pid):
        seat = self.solo_cycle_seat(session, state, pid)
        if not seat:
            return None
        bound = self.backend.bound_solo_settlement(state)
        if not bound:
            return None
        actor, story = bound
        if state.get("storySession") != story + int(state["status"] != "dead"):
            return None
        won = bool(state.get("soloSettlementWon") or state["status"] in ("sleep_screen", "dream_screen"))
        return (session.decision_session, seat, pid, tuple(actor), story, state["soloSettledCycle"],
                won, state["status"], state["epoch"])

    def cycle_event(self, session, state, pid, resync):
        if not getattr(self.assignment, "solo", False):
            self.cycle_scope = self.cycle_offer = None
            return None
        lifecycle = session.cycle_lifecycle or {}
        if lifecycle.get("status") == "interrupted" and lifecycle.get("settlementEpoch") is not None:
            if self.cycle_failure != lifecycle["id"] or resync and not lifecycle.get("sameBody"):
                self.cycle_failure = lifecycle["id"]
                return {"event": "cycle_interrupted", "cycleLifecycle": dict(lifecycle),
                        "reason": lifecycle["reason"], "choices": {}, "pending_chat": []}
            if not lifecycle.get("sameBody"):
                return None
        scope = self.settlement_scope(session, state, pid)
        if not scope or lifecycle.get("status") == "continuing":
            self.cycle_scope = self.cycle_offer = None
            return None
        if self.cycle_scope == scope and not resync:
            return None
        self.cycle_scope, self.cycle_offer = scope, uuid4().hex
        _, _, _, actor, story, cycle, won, screen, epoch = scope
        return {"event": "cycle_settlement", "cycle_offer": self.cycle_offer, "slot": 1,
                "scene": {"actor": list(actor), "storySession": story, "epoch": epoch,
                          "status": screen, "tick": state["tick"]},
                "cycle": cycle, "expectedCycle": cycle + int(won), "won": won,
                "choices": {}, "pending_chat": [], "state": {"status": screen}}

    def pipe_exit_event(self, session, state, binding, messages):
        notice = stalled_pipe_exit(state)
        if not notice:
            return None
        # A new owned arrival proves a new passage. Re-signing, losing sight or
        # temporarily yielding to defense cannot re-arm this same incident.
        owner = self.game_pid, binding
        start = state["ownArrival"]["tick"]
        if self.pipe_notice and self.pipe_notice[0] == owner and start <= self.pipe_notice[1]:
            return None
        if state.get("rainCritical") or session is not None and session.rain_urgent(state):
            return None
        if update := self.snapshot(session, state, "follow_blocked", messages):
            self.pipe_notice = owner, start
            notification = {"intent": "follow", "progress": "stalled", "handoff": False,
                            "reason": notice["reason"], "evidence": notice}
            return {**update, "notification": notification, "followBlocked": True, "followDetail": notice}

    async def clear_role_scope(self):
        flush = self.flush_task
        generation, cursor = self.generation, self.cursor
        self.reset(self.registration)
        self.generation, self.cursor = generation, cursor
        self.changed.set()
        if flush is not None:
            with suppress(asyncio.CancelledError):
                await flush

    async def close(self):
        flush = self.flush_task
        self.reset(None)
        self.changed.set()
        if flush is not None:
            with suppress(asyncio.CancelledError):
                await flush

    def set_chat_scope(self, session, scope, game_pid):
        if (scope != self.chat_scope or self.chat_session is not session or
                game_pid is not None and self.chat_pid not in (None, game_pid)):
            self.chat_scope, self.chat_session, self.chat_pid = scope, session, game_pid
            self.chat_requests = {}
            self.chat_messages = set()
            self.local_terminal_id = self.local_forage_notice = None
        elif game_pid is not None:
            self.chat_pid = game_pid

    def owns_chat(self, session, scope, generation):
        return (self.generation is generation and self.chat_scope == scope and self.chat_session is session
                and self.backend.goal_session is session and binding_scope(session) == scope)

    def current_snapshot(self, session, state, *, event=None, goal=None, goal_execution=None, require_motion=False, messages=()):
        """Sign choices and project execution synchronously from the supplied native observation."""
        active = session.local_forage_goal or session.event
        safe_motion = intent_selection_ready(state)
        if safe_motion and event not in ("goal_continued", "intent_blocked") and danger_interrupted(session, active):
            if active["status"] == "accepted":
                recovery = session.goal_continuation or {}
                safe_motion = (self.continuation == (session.decision_session, recovery.get("revision"))
                               and state.get("dangerGeneration") == recovery.get("dangerGeneration"))
            elif active["status"] in TERMINAL_FAILURES:
                safe_motion = self.terminal == active["goalId"]
        extra = coop_choices(state, messages) if safe_motion and not session.solo_paused else ()
        packet = session.choices(state, replacement=safe_motion and not session.solo_paused, allow_guard=True, extra_choices=extra)
        scope = actor_scope(state)
        if scope is None:
            choices = {"session": [{"action": "status"}]}
        elif session.solo_paused:
            kind = "resume" if safe_motion else "pause"
            choices = {kind: [{"kind": kind}]}
        else:
            choices = {"pause": [{"kind": "pause"}]}
            if safe_motion and (issued := session.choice_offers.get(packet.get("offer"))):
                for number, candidate in enumerate(issued[3], 1):
                    kind = INTENT_CHOICES.get(candidate["kind"])
                    if kind == "hibernate" and not session.owns_solo_story(state):
                        kind = "travel"
                    if kind and candidate.get("canAttempt", candidate.get("reachable", True)):
                        row = {"kind": kind, "target": candidate["target"], "offer": packet["offer"],
                               "choice": number, "source": numbered_choice_source(candidate)}
                        if candidate["kind"] in ("room_frontier", "rendezvous"):
                            row.update(fields(candidate, ("tileX", "tileY", "description")))
                        choices.setdefault(kind, []).append(row)
        if require_motion and not any(kind in choices for kind in INTENT_CHOICES.values()):
            return None
        if safe_motion and session.local_forage_goal and (strategy := packet.get("forageStrategy")):
            if strategy.get("goalId") == session.local_forage_goal["goalId"]:
                then = strategy["onTarget"] if strategy["onTarget"] != "default" else "wait"
                choices.setdefault("forage", []).insert(0, {"kind": "forage", "food_target": strategy["foodTarget"],
                                                            "then": then, "source": "observed"})
        blocker_scene = goal.get("_terminalScope") if goal and event == "intent_blocked" else None
        if (event == "intent_blocked" and scope is not None and safe_motion and not session.local_forage_goal
                and (not blocker_scene or all(state.get(key) == blocker_scene[key] for key in ("room", "epoch", "storySession")))):
            choices["escape_hatch"] = [{"action": "inspect", "goal_id": goal["goalId"]}]
        offer = packet.get("offer") if any(intent in choices for intent in INTENT_CHOICES.values()) else None
        if offer is None:
            offer = {"event": uuid4().hex, **fields(state, ("storySession", "epoch", "slot", "room", "dangerGeneration"))}
        observation = short_observation(state, decision_only=True)
        project_failure(observation, state, goal or active, scope)
        native_lifecycle = observation.pop("cycleLifecycle", None)
        lifecycle = packet.get("cycleLifecycle") or native_lifecycle
        if goal_execution is None:
            current = goal or (active if active and scope == (tuple(active["actor"]), active["storySession"])
                               and active.get("acceptedTick", 0) <= state.get("tick", -1) else None)
            goal_execution = goal_receipt(current) if current else {"status": "idle"}
            if current is not None and current is session.event and current["status"] == "accepted":
                goal_execution.update(session.phase_at(state) if current["kind"] == "solo_intent" else {})
        return {"scene": {"actor": list(scope[0]) if scope else list(self.actor or ()),
                          **fields(state, ("status", "room", "storySession", "epoch", "tick", "dangerGeneration"))},
                "state": observation, "offer": offer,
                **({"recent_chat": list(messages[-12:])} if state.get("unifiedChat") and messages else {}),
                **fields(state, ("sessionMode", "sandboxSessionId", "arenaName", "slot", "peers")),
                **({"cycleLifecycle": lifecycle} if lifecycle else {}),
                "goalExecution": goal_execution, "choices": choices,
                **({"reachability": packet["reachability"]} if offer == packet.get("offer") and packet.get("reachability") else {}),
                **({"_terminalScope": blocker_scene} if blocker_scene else {}), **fields(packet, DECISION_FIELDS)}

    def snapshot(self, session, state, event, messages, *, goal=None, **options):
        encounter = options.pop("encounter", None)
        sample = self.current_snapshot(session, state, event=event, goal=goal, messages=messages, **options)
        if sample is None:
            return None
        if state.get("unifiedChat"):
            messages = [row for row in incoming_speech(messages, state) if row["id"] > self.dialogue_after]
        elif not spectator_available(state):
            messages = incoming_speech(messages, state)
        self.set_chat_scope(session, actor_scope(state), self.game_pid)
        self.chat_messages.update(row["id"] for row in messages)
        pending = [row for row in messages
                   if self.chat_requests.get(row["id"], {}).get("result", {}).get("status") not in ("queued", "sent")]
        if messages:
            self.dialogue_after = max(self.dialogue_after, messages[-1]["id"])
        if pending:
            sample["choices"]["reply_chat"] = [{"message_id": row["id"]} for row in pending]
        if session.local_forage_goal and any("food_target" in row for row in sample["choices"].get("forage", ())):
            self.local_forage_notice = state.get("room"), state.get("epoch")
        return {**sample, "event": event, "pending_chat": pending, "blocker": blocker_for(state, goal),
                **({"encounter": encounter} if encounter else {})}

    async def read_bound_snapshot(self, menu, *, role_wait=None):
        session, generation, seat = self.backend.goal_session, self.generation, menu.assignment
        binding = binding_scope(session)
        if (not binding or not seat or menu.identity != self.registration
                or getattr(seat, "solo", False) and getattr(menu, "first_p1_pending", False)):
            return {}
        try:
            async with asyncio.timeout(.5), self.backend.connected() as game:
                state = await read_decision_frame(session, game.observe)
                if (generation is self.generation and self.backend.goal_session is session
                        and self.backend._menu_agent is menu and menu.identity == self.registration and menu.assignment == seat
                        and binding == binding_scope(session) == actor_scope(state) and matches_assignment(state, seat)
                        and (game.game_pid is None or self.game_pid in (None, game.game_pid))):
                    messages = await role_history(game, state) if (
                        state.get("unifiedChat") and chat_available(state) or
                        state.get("peers") and not spectator_available(state)) else ()
                    if generation is self.generation and menu.assignment == seat and binding == binding_scope(session):
                        if self.ready_tick is not None:
                            witness_wait(self, session, game.game_pid, state, role_wait)
                        result = self.current_snapshot(session, state, messages=messages)
                        if state.get("rainCritical") or session.rain_urgent(state):
                            result["_wait_urgent"] = True
                        return result
        except (OSError, TimeoutError):
            self.bridge_interrupted = True
        except ValueError as error:
            if str(error) not in WAITING_FOR_BRIDGE:
                raise
        return {}

    async def wait_event(self, cursor, seconds, *, role_wait=None, mind=None):
        menu = self.backend._menu_agent
        if self.lock.locked():
            return {"status": "unavailable", "changed": False, "reason": "p1_wait_already_running"}
        if mind and (error := self.update_mind(menu, cursor, seconds, role_wait, mind)):
            return {"status": "rejected", "reason": error}
        reconnect = cursor is None and self.cursor is not None
        resynced = reconnect
        if self.mind is not None and (reconnect or cursor != self.cursor):
            self.mind.gap()

        async def sample(events):
            nonlocal resynced
            resync = reconnect or self.bridge_interrupted
            if role_wait is not None and resync:
                role_wait.reset_history()
            try:
                result = await collect_scene(self.backend, events, resync=resync, role_wait=role_wait)
            except (OSError, TimeoutError):
                if self.mind is not None:
                    self.mind.gap()
                self.bridge_interrupted = True
                self.clear_retry(disconnected=True)
                raise
            except ValueError as error:
                if str(error) in WAITING_FOR_BRIDGE:
                    if self.mind is not None:
                        self.mind.gap()
                    self.bridge_interrupted = True
                    self.clear_retry(disconnected=True)
                raise
            if result is not None:
                if role_wait is not None and resync:
                    resynced = True
                    role_wait.experience.finish()  # Keep only the new baseline.
                self.bridge_interrupted = False
            return result

        async def idle_snapshot(current_menu):
            return await self.read_bound_snapshot(current_menu, role_wait=role_wait)

        try:
            result = await self.wait(menu, cursor, seconds, sample, include_assignment=False,
                                     idle_snapshot=idle_snapshot if role_wait is not None else self.read_bound_snapshot,
                                     stop_on_revocation=role_wait is not None)
        except asyncio.CancelledError:
            if self.mind is not None:
                self.mind.gap()
            raise
        if (result.get("event") in ("cycle_settlement", "cycle_interrupted", "assignment_lost", "control_lost")
                or result.get("reason") in ("assignment_lost", "menu_agent_not_registered")
                or (result.get("goalExecution") or {}).get("reason") == "native_shelter_closure"):
            self.mind = None
            self.mind_closed = True
        elif self.mind is not None and (self.bridge_interrupted or result.get("reason") == "current_frame_unavailable"):
            self.mind.gap()
        urgent = result.pop("_wait_urgent", False)
        if role_wait is not None:
            role_wait.commitment = None
            role_wait.mind = None
            role_wait.resynced = resynced
            role_wait.urgent = urgent or self.bridge_interrupted
            role_wait.scope = self.role_scope()
            # An encounter or a chat may itself be the only delivered capture frame.
            role_wait.capture = None
            if not self.bridge_interrupted and not result.get("reason"):
                role_wait.observe_capture(self, result.get("state") or {})
        if (menu is not None and menu is self.backend._menu_agent and menu.identity == self.registration
                and menu.assignment is not None and menu.assignment == self.assignment
                and result.get("reason") != "p1_wait_already_running"):
            session = self.backend.goal_session
            self.readiness.mark(result, occupied=bool(session.busy or session.local_forage_goal or session.solo_paused),
                                urgent=urgent, resync=reconnect or self.bridge_interrupted)
            # Keep replacements visible even on an uneventful poll, without
            # generating a wake or treating the choice as an instruction.
            if ((result.get("state") or {}).get("intent") in ("follow", "wait")
                    and any((result.get("choices") or {}).get(k) for k in ("travel", "forage"))):
                result.pop("quiet_eligible", None)
        # Commit only a wake that survived scene/assignment revalidation, never a speculative read.
        if result.get("pending_chat") and result.get("recent_chat"):
            scene = result["scene"]
            with suppress(OSError, TimeoutError, ValueError):
                async with asyncio.timeout(.5), self.backend.connected() as game:
                    if (menu.assignment and menu.assignment.slot == result.get("slot") and
                            self.backend.goal_session is self.chat_session and
                            game.game_pid in (None, self.chat_pid)):
                        await game.request("chat_ack", chatStorySession=scene["storySession"],
                                           after=max(row["id"] for row in result["pending_chat"]))
        if result.get("event") in READY_EVENTS | {"intent_done"}:
            self.blocked_goal_id = None
            self.blocked_receipt = None
        elif result.get("event") == "intent_blocked":
            self.blocked_goal_id = result["goalExecution"]["goalId"]
            scene = {**result["scene"], **result.pop("_terminalScope", {})}
            movement = self.backend.goal_session.event or {}
            self.blocked_receipt = scene, result["blocker"], movement.get("goalId")
        if role_wait is not None and (
                self.bridge_interrupted or result.get("reason") or result.get("cycle_offer")
                or role_wait.scope != self.role_scope() or not menu or menu is not self.backend._menu_agent
                or menu.identity != self.registration or not menu.assignment or menu.assignment != self.assignment
                or (result.get("scene") or {}).get("status") not in ("ready", "stunned", "paused", "transition")
                or (result.get("goalExecution") or {}).get("reason") == "native_shelter_closure"):
            role_wait.reset_history()
        elif role_wait is not None:
            role_wait.mind = self.mind
            commitment = getattr(self.backend.goal_session, "follow_commitment", None)
            if commitment and (resynced or classify_decision(result) in ("choose", "reconsider", "reply")):
                role_wait.commitment = commitment.view(result.get("state"), role_wait.scope)
                if role_wait.commitment and result.get("event") == "food_in_hand":
                    commitment.mark_reviewed()
        elif self.mind is not None and classify_decision(result) in ("choose", "reconsider", "reply"):
            self.mind.decision()
        return result

    def reply_result(self, status, story, message_id, **details):
        return {"status": status, "storySession": story, "message_id": message_id, **details}

    async def reply_chat(self, message_id, text):
        text = text.strip()
        if not text or not text.isprintable() or len(text.encode("utf-16-le")) > 320:
            return {"status": "rejected", "reason": "invalid_speech"}
        async with self.chat_lock:
            session = self.backend.goal_session
            scope = binding_scope(session)
            if scope is None:
                return {"status": "rejected", "reason": "spectator_story_unavailable"}
            if message_id is None and (self.chat_scope != scope or self.chat_session is not session):
                self.set_chat_scope(session, scope, None)
            if self.chat_scope != scope or self.chat_session is not session:
                return {"status": "rejected", "reason": "spectator_story_unavailable"}
            key = text if message_id is None else message_id
            if entry := self.chat_requests.get(key):
                if entry["text"] != text:
                    return {"status": "rejected", "reason": "spectator_message_already_replied"}
                return entry["result"]
            if message_id is not None and message_id not in self.chat_messages:
                return {"status": "rejected", "reason": "spectator_message_unavailable"}
            if message_id is None and any(row["message_id"] is None and row["result"]["status"] == "queued"
                                          for row in self.chat_requests.values()):
                return {"status": "rejected", "reason": "spectator_chat_busy"}
            owner = session, scope, self.generation
            queued = self.reply_result("queued", scope[1], message_id)
            try:
                async with self.backend.connected() as game:
                    state = await game.observe()
                    if (not self.owns_chat(*owner)
                            or type(state.get("storySession")) is int and state["storySession"] != scope[1]
                            or game.game_pid is not None and self.chat_pid not in (None, game.game_pid)):
                        result = self.reply_result("rejected", scope[1], message_id, reason="spectator_story_changed")
                    elif (actor_scope(state) == scope and chat_available(state)
                          and matches_assignment(state, self.backend._menu_agent.assignment)):
                        self.set_chat_scope(session, scope, game.game_pid)
                        result = await self.send_reply(game, state, scope[1], message_id, text)
                    else:
                        result = queued
            except (OSError, TimeoutError):
                result = queued
            except ValueError as error:
                result = queued if str(error) in CHAT_RETRY_ERRORS else self.reply_result(
                    "rejected", scope[1], message_id, reason=str(error))
            if self.owns_chat(*owner):
                self.chat_requests[key] = {"message_id": message_id, "text": text, "result": result}
                if result["status"] == "queued":
                    if self.flush_task is None or self.flush_task.done() or self.flush_owner != owner:
                        if self.flush_task is not None:
                            self.flush_task.cancel()
                        self.flush_owner = owner
                        self.flush_task = asyncio.create_task(self.flush_replies(*owner))
                return result
            return self.reply_result("rejected", scope[1], message_id, reason="spectator_story_changed")

    async def send_reply(self, game, state, story, message_id, text):
        queued = self.reply_result("queued", story, message_id)
        if state.get("status") == "transition":
            return queued
        spectator = spectator_available(state)
        try:
            if state.get("unifiedChat"):
                reply = await game.request("chat_send", chatStorySession=story, epoch=state["epoch"],
                                           replyTo=message_id or 0, text=text)
            elif spectator:
                reply = await game.request("solo_chat_reply", chatStorySession=story, after=message_id or 0, text=text)
            elif message_id is None:
                reply = await game.request("role_speak", epoch=state["epoch"], target=0, text=text)
            else:
                reply = await game.request("reply_message", epoch=state["epoch"], replyTo=message_id, text=text)
        except (OSError, TimeoutError):
            if (state.get("unifiedChat") or not spectator) and message_id is None:
                return self.reply_result("rejected", story, message_id, reason="speech_delivery_unconfirmed")
            return queued  # Native chat deduplicates the retry in the same story.
        except ValueError as error:
            reason = str(error)
            if reason in CHAT_RETRY_ERRORS:
                return queued
            if reason in ("stale_observation", "spectator_message_stale"):
                reason = "spectator_message_unavailable"
            return self.reply_result("rejected", story, message_id, reason=reason)
        speech = reply["speech"]
        if state.get("unifiedChat") or not spectator:
            if (speech.get("source"), speech.get("speaker"), speech.get("replyTo", 0)) != (
                    "agent", state["slot"], message_id or 0):
                return self.reply_result("rejected", story, message_id, reason="unexpected_role_reply")
            if state.get("unifiedChat"):
                if speech.get("storySession") != story:
                    return self.reply_result("rejected", story, message_id, reason="spectator_story_changed")
                return self.reply_result("sent", story, message_id, id=speech["id"], speech=speech)
            target = speech.get("target")
            if message_id is not None and not heard_by(speech, target):
                return queued
            status = "sent" if delivered(speech) else "local_only"
            return self.reply_result(status, story, message_id, id=speech["id"], speech=speech)
        if (speech.get("kind"), speech.get("source"), speech.get("speaker"), speech.get("target"),
                speech.get("replyTo", 0), speech.get("storySession", story)) != ("spectator", "agent", 1, 0, message_id or 0, story):
            return self.reply_result("rejected", story, message_id, reason="unexpected_spectator_reply")
        return self.reply_result("sent", story, message_id, id=speech["id"], speech=speech)

    async def flush_replies(self, session, scope, generation):
        owner = session, scope, generation
        while self.owns_chat(*owner):
            await asyncio.sleep(POLL_SECONDS)
            async with self.chat_lock:
                if not self.owns_chat(*owner):
                    return
                pending = [entry for entry in self.chat_requests.values() if entry["result"]["status"] == "queued"]
                if not pending:
                    return
                try:
                    async with self.backend.connected() as game:
                        state = await game.observe()
                        if not self.owns_chat(*owner):
                            return
                        if (type(state.get("storySession")) is int and state["storySession"] != scope[1]
                                or game.game_pid is not None and self.chat_pid not in (None, game.game_pid)):
                            self.set_chat_scope(session, None, game.game_pid)
                            return
                        if (actor_scope(state) != scope or not chat_available(state) or state["status"] == "transition"
                                or not matches_assignment(state, self.backend._menu_agent.assignment)):
                            continue
                        self.set_chat_scope(session, scope, game.game_pid)
                        for entry in pending:
                            if not self.owns_chat(*owner):
                                return
                            entry["result"] = await self.send_reply(game, state, scope[1], entry["message_id"], entry["text"])
                except (ValueError, OSError, TimeoutError):
                    continue
