"""Wait for material changes in one registered menu actor session."""

import asyncio
from time import monotonic
from uuid import uuid4

from context.coop_rain import RAIN_NEAR_TICKS
from context.incident_timeline import TERMINAL_STATUSES, encounter_summary, fields


POLL_SECONDS = .25
MENU_SECONDS = 1
ENCOUNTER_KINDS = {"blocked", "emergency", "grabbed", "released", "opportunity", "clear", "counter_decision", "counter_attempt"}
GOAL_FIELDS = ("goalId", "status", "kind", "target", "reason", "storySession")
SCENE_FIELDS = ("status", "room", "storySession", "epoch", "tick")
WAITING_FOR_BRIDGE = {
    "actor_binding_required", "actor_in_use", "menu_actor_assignment_changed", "menu_actor_not_assigned",
    "actor_slot_unavailable", "menu_actor_mode_changed",
}

READY_EVENTS = {"story_ready", "sandbox_ready"}


def motion_choices(packet):
    return any(rows for kind, rows in (packet.get("choices") or {}).items()
               if kind not in ("pause", "resume", "reply_chat", "session", "escape_hatch"))


def owns_plan(state, goal):
    return (goal.get("status") in ("accepted", "resumed")
            or state.get("intent") in ("follow", "wait", "rendezvous")
            or (state.get("rendezvous") or {}).get("status") == "active")


class WaitReadiness:
    """One actor's last delivered decision boundary. Never retain offers or chat bodies."""
    def __init__(self):
        self.scope = self.tick = self.previous = None
        self.pending = False

    def mark(self, packet, *, occupied=False, urgent=False, resync=False):
        scene = packet.get("scene") or {}
        state = packet.get("state") or {}
        actor, story, tick = scene.get("actor"), scene.get("storySession"), scene.get("tick")
        if (not actor or type(story) is not int or type(tick) is not int or not state
                or state.get("slot", actor[-1]) != actor[-1] or state.get("storySession", story) != story
                or state.get("status") != scene.get("status")
                or packet.get("status") not in ("event", "snapshot", "timeout") or packet.get("reason")):
            self.previous = None
            return
        scope = tuple(actor), story
        if scope != self.scope or tick < self.tick:
            self.scope, self.pending, self.previous = scope, False, None
        self.tick = tick
        goal = packet.get("goalExecution") or {}
        choices = packet.get("choices") or {}
        active = occupied or owns_plan(state, goal)
        playable = scene.get("status") == "ready" and not state.get("carried") and motion_choices(packet)
        if active or goal.get("reason") == "native_shelter_closure" or packet.get("cycle_offer"):
            self.pending = False
        elif playable:
            if self.pending:
                packet["first_playable"] = True
            self.pending = False
        elif choices.get("pause") and not choices.get("resume"):
            self.pending = True

        # Tick, remaining rain and freshly issued numbers advance even during an unchanged wait.
        # Compare what the actor can do and who owns the body, not the credentials themselves.
        habitat = state.get("habitat") or {}
        rain = habitat.get("rainTicks")
        nav = state.get("primitiveNavigation") or {}
        applied = state.get("appliedInput") or {}
        signature = (
            tuple(scene.get(k) for k in ("room", "epoch", "status", "dangerGeneration")),
            tuple(state.get(k) for k in ("actionRevision", "intent", "behavior", "viewRoom", "food",
                                         "lastHeardMessage", "partnerOnScreen", "carried", "defenseActive",
                                         "followTargetSlot", "canHearPartner", "foodPickupCandidate")),
            tuple((row.get("hand"), row.get("itemId")) for row in state.get("heldItems") or ()),
            habitat.get("cycle"), habitat.get("foodNeeded"), tuple(state.get("heldEdibleIds") or ()),
            tuple(goal.get(k) for k in ("goalId", "kind", "target", "status", "reason", "phase")),
            tuple(nav.get(k) for k in ("id", "status", "phase", "reason")),
            applied.get("source"), applied.get("reason"),
            tuple((key, tuple((row.get("target"), row.get("source"), row.get("tileX"), row.get("tileY"),
                               row.get("food_target"), row.get("then")) for row in rows))
                  for key, rows in choices.items() if rows),
            tuple(row.get("id") for row in packet.get("recent_chat") or ()), active,
        )
        previous = self.previous
        self.previous = None if resync or urgent else signature
        if (packet["status"] != "timeout" or packet.get("changed") is not False
                or previous != signature or resync or urgent or packet.get("first_playable")
                or scene.get("status") != "ready" or not choices or not scene.get("room")
                or rain is not None and rain <= RAIN_NEAR_TICKS
                or (state.get("escape") or {}).get("routeState") == "committed"
                or any(packet.get(k) for k in ("event", "pending_chat", "blocker", "notification", "encounter",
                                               "cycle_offer", "decisionReason", "detour"))
                or any(choices.get(k) for k in ("resume", "reply_chat", "escape_hatch", "session"))
                or any(state.get(k) for k in ("pendingMessage", "danger", "defenseActive", "carried",
                                              "rainCritical", "soloCanAbandon", "soloCanContinue", "coopSettlement"))
                or goal.get("status") not in ("idle", "accepted", "resumed")
                or (packet.get("cycleLifecycle") or {}).get("status") in ("continuing", "interrupted")):
            return
        packet["quiet_eligible"] = True


def spectator_incoming(speech):
    return (speech.get("kind"), speech.get("source"), speech.get("speaker"), speech.get("target")) == (
        "spectator", "spectator", 0, 1)


async def spectator_history(game, after=0, *, ignored_errors=("solo_chat_unavailable",), **scope):
    try:
        return (await game.request("solo_chat_read", after=after, **scope))["messages"]
    except ValueError as error:
        if str(error) not in ignored_errors:
            raise
        return None


def spectator_messages(received, after, story=None):
    replies = {speech.get("replyTo") for speech in received
               if (speech.get("kind"), speech.get("source"), speech.get("speaker"), speech.get("target"))
               == ("spectator", "agent", 1, 0) and (story is None or speech.get("storySession", story) == story)}
    return sorted(
        (speech for speech in received if spectator_incoming(speech)
         and type(speech.get("id")) is int and speech["id"] > after and speech["id"] not in replies
         and (story is None or speech.get("storySession", story) == story)),
        key=lambda speech: speech["id"],
    )


class P1EventWait:
    def __init__(self):
        self.lock = asyncio.Lock()
        self.changed = asyncio.Event()
        self.reset(None)

    def reset(self, registration):
        self.registration = registration
        self.generation = object()
        self.cursor = None
        self.assignment = None
        self.actor = None
        self.story = None
        self.game_pid = None
        self.dialogue_after = 0
        self.terminal = None
        self.forage_revision = 0
        self.encounter_after = None
        self.executor = None
        self.reset_binding()

    def reset_binding(self):
        self.ready_tick = None
        self.counter_notices = {}

    def announce_assignment(self, assignment):
        return assignment is not None

    def result(self, status, **data):
        if status == "event" or self.cursor is None:
            self.cursor = uuid4().hex
        return {"status": status, "changed": status == "event", "cursor": self.cursor, **data}

    async def wait(self, menu, cursor, seconds, read_scene, *, include_assignment=True, idle_snapshot=None,
                   stop_on_revocation=False):
        if self.lock.locked():
            return {"status": "unavailable", "changed": False, "reason": "p1_wait_already_running"}
        async with self.lock:
            if menu is None or menu.identity is None:
                return {"status": "unavailable", "changed": False, "reason": "menu_agent_not_registered"}
            if self.registration != menu.identity:
                self.reset(menu.identity)
            if cursor is not None and cursor != self.cursor:
                result = {"status": "unavailable", "changed": False, "reason": "p1_cursor_not_current"}
            else:
                result = await self.poll(menu, seconds, read_scene, include_assignment, stop_on_revocation)
            if idle_snapshot and (result["status"] == "timeout" or result.get("reason") == "p1_cursor_not_current"):
                if snapshot := await idle_snapshot(menu):
                    result.update(snapshot, cursor=self.cursor)
                elif result["status"] == "timeout":
                    result["reason"] = "current_frame_unavailable"
            return result

    async def poll(self, menu, seconds, read_scene, include_assignment, stop_on_revocation=False):
        end = monotonic() + seconds
        generation = self.generation
        seen_seat = False
        while generation is self.generation and menu.identity == self.registration:
            self.changed.clear()
            assignment = menu.assignment
            if stop_on_revocation:
                if assignment is not None or getattr(menu, "suspended_assignment", None) is not None:
                    seen_seat = True
                elif seen_seat:
                    return {"status": "unavailable", "changed": False, "reason": "assignment_lost"}
            if assignment != self.assignment:
                self.assignment = assignment
                self.reset_binding()
                if include_assignment and self.announce_assignment(assignment):
                    return self.result("event", event="assignment", assignment={"slot": assignment.slot})
            if assignment is not None:
                try:
                    async with asyncio.timeout(max(.25, end - monotonic())):
                        event = await read_scene(self)
                except (OSError, TimeoutError):
                    event = None
                except ValueError as error:
                    if str(error) not in WAITING_FOR_BRIDGE:
                        raise
                    event = None
                if event is not None and menu.identity == self.registration and menu.assignment == assignment:
                    if "event" not in event:
                        return self.result("snapshot", **event)
                    if event["event"] in READY_EVENTS:
                        self.ready_tick = event["scene"]["tick"]
                    return self.result("event", **event)
                delay = POLL_SECONDS
            else:
                # The existing roster heartbeat maintains the registration even in menus.
                self.reset_binding()
                delay = MENU_SECONDS
            remaining = end - monotonic()
            if remaining <= 0:
                return self.result("timeout")
            try:
                async with asyncio.timeout(min(delay, remaining)):
                    await self.changed.wait()
            except TimeoutError:
                pass
        return {"status": "unavailable", "changed": False, "reason": "menu_agent_not_registered"}

    def scene_event(self, actor, state, binding, game_pid, executor):
        story = state.get("storySession")
        if actor is None or type(story) is not int:
            return None
        if self.actor not in (None, actor) and binding != (actor, story):
            return None
        restarted = game_pid is not None and self.game_pid is not None and game_pid != self.game_pid
        if self.actor != actor or self.story != story or restarted:
            self.actor, self.story = actor, story
            self.game_pid = game_pid
            self.dialogue_after = 0
            self.terminal = None
            self.forage_revision = 0
            self.encounter_after = None
            self.reset_binding()
        if game_pid is not None:
            self.game_pid = game_pid
        if self.executor != executor:
            self.executor = executor
            self.reset_binding()

        ready = (state.get("status") == "ready" and state.get("slot") == actor[-1] and not state.get("carried")
                 and bool(state.get("room")) and type(state.get("tick")) is int)
        return self.binding_event(state, ready, binding, (actor, story))

    def binding_event(self, state, ready, binding, scope):
        if ready and binding == scope and self.ready_tick is None:
            return "sandbox_ready" if state.get("sessionMode") == "sandbox" else "story_ready"
        if state.get("status") == "no_p2":
            self.ready_tick = None
        return None

    def scope_matches(self, actor, story):
        return self.story is not None and (actor, story) == (self.actor, self.story)

    def goal_event(self, goal):
        if (goal and self.scope_matches(tuple(goal["actor"]), goal.get("storySession"))
                and goal["status"] in TERMINAL_STATUSES and goal["goalId"] != self.terminal):
            return fields(goal, GOAL_FIELDS)
        return None

    def encounter_event(self, page, state, goal, *, decision_only=False):
        if page.get("status") != "observed" or not self.scope_matches(tuple(page["actor"]), page["storySession"]):
            return None
        self.encounter_after = page["cursor"]
        earliest = max(self.ready_tick, goal.get("acceptedTick", 0)) if goal else self.ready_tick
        rows = [row for row in page["events"]
                if row["storySession"] == self.story and self.actor is not None and row["slot"] == self.actor[-1]
                and row["kind"] in ENCOUNTER_KINDS and row["tick"] >= earliest
                and row.get("room") == state.get("room")
                and row.get("epoch", state.get("epoch")) == state.get("epoch")]
        events = self.summarize_encounters(rows) if decision_only else rows
        return {**page, "events": events} if events else None

    def summarize_encounters(self, rows):
        events, rejections = [], {}
        for row in rows:
            event = encounter_summary(row)
            if event is None:
                continue
            if event["kind"] == "counter_decision":
                decision = event["counterDecision"]
                key = (event["room"], event["epoch"], event.get("episode", event.get("dangerGeneration")),
                       decision.get("targetId"), decision["status"])
                if key not in self.counter_notices:
                    rejections[key] = event
            else:
                events.append(event)
        for key, event in rejections.items():
            if len(self.counter_notices) >= 64:
                self.counter_notices.pop(next(iter(self.counter_notices)))
            self.counter_notices[key] = None
            events.append(event)
        events.sort(key=lambda event: event["seq"])
        return events

    def scene(self, state):
        return {"actor": list(self.actor), **fields(state, SCENE_FIELDS)}
