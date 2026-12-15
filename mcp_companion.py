"""Cooperative role tools and message delivery."""

import asyncio
from contextlib import suppress
from time import monotonic, perf_counter
from typing import Annotated, Literal
from pydantic import Field
from companion_context import remember_heard_report, solo_goal_profile
from context.actor_payload import fields
from context.coop_wait import CoopWaitChanges, cooperative_wait_scene, coop_wait_context
from context.incident_timeline import encounter_cursor as parse_encounter_cursor, incident_actor
from context.dialogue_audience import delivered
from food_support_route import SupportRoute
from support_graph import staged_support_route
from input_receipt import applied_action
from p1_event_wait import spectator_history, spectator_incoming, spectator_messages
from route_debug import route_command_args
from mcp_diagnostics import NavigationWaypoint


RecallId = Annotated[str, Field(pattern=r"^[a-f0-9]{16}$")]
SeenRecall = Annotated[list[RecallId], Field(max_length=12)]
ContextView = Literal["context", "brief", "choices"]
Slot = Annotated[int, Field(ge=1, le=4)]


def follow_input(state, previous, side):
    dx = state.get("partnerDx")
    if dx is None:
        return 0, False, "separated" if state.get("partnerOnScreen") else "out_of_sight"
    # Aim for a point alongside P1. Aiming at P1's centre lets its body
    # push a neutral P2 indefinitely when the leader turns back.
    error = dx - side * 80
    direction = 1 if error > 0 else -1
    threshold = 8 if previous == direction else 22
    if abs(error) <= threshold:
        return 0, False, "nearby"
    blocked = state["solidRight"] if direction == 1 else state["solidLeft"]
    return direction, blocked, "right" if direction == 1 else "left"


def encounter_for_goal(page, goal, goal_id):
    return (page.get("status") == "observed" and page.get("changed") and goal
            and goal["goalId"] == goal_id and goal["status"] == "accepted"
            and tuple(page["actor"]) == tuple(goal["actor"]) and page["storySession"] == goal["storySession"])


class CompanionTools:
    HOST_TOOLS = (
        "agent_dialogue", "respond_to", "inbox", "set_companion_preferences", "companion_context",
        "coop_cycle_settlement", "start_companion_exit", "start_companion_navigation",
        "start_companion_shelter", "follow_partner", "remember_report", "wait_for_decision",
        "warn_danger", "speak", "accept_agreement", "propose_rendezvous", "accept_rendezvous",
        "cancel_rendezvous", "reply_message", "wait_for_dialogue",
    )

    def __init__(self, backend):
        self.backend = backend

    async def agent_dialogue(self, epoch: int, enabled: bool) -> dict:
        """Enable model replies for the latest heard P1 message, or release dialogue to silent movement shortcuts."""
        async with self.backend.connected() as game:
            return await game.request("agent_dialogue", epoch=epoch, enabled=enabled)

    async def respond_to(self, epoch: int, message_id: Annotated[int, Field(ge=1)],
                               intent: Literal["wait", "follow", "keep"],
                               text: Annotated[str, Field(min_length=1, max_length=160)]) -> dict:
        """Reply to a pending message while P1 can hear you. Keep text within 160 UTF-16 units and commit wait, follow, or keep."""
        async with self.backend.connected() as game:
            if intent == "follow" and (rejected := self.backend.goal_session.follow_rain_rejection(await game.observe(), epoch, message_id)):
                return {"ok": False, **rejected}
            return await game.request("respond", epoch=epoch, replyTo=message_id, decision=intent, text=text)

    async def inbox(self, slot: Slot, after: Annotated[int, Field(ge=0)] = 0) -> dict:
        """Read retained speech heard or spoken by this slot after a message ID."""
        async with self.backend.connected() as game:
            return await game.request("inbox", speaker=slot, after=after)

    async def set_companion_preferences(self,
            epoch: int, experience: Literal["novice", "veteran"] | None = None,
            story_hints: Literal["ask", "silent", "gentle"] | None = None,
            goal: Annotated[str | None, Field(max_length=160)] = None) -> dict:
        """Independently update P2 experience, story-hint policy, or this session's goal."""
        if experience is None and story_hints is None and goal is None:
            raise ValueError("provide at least one preference")
        async with self.backend.connected() as game:
            return await game.request("companion_preferences", epoch=epoch, experience=experience,
                                      storyHints=story_hints, goal=goal)

    async def companion_context(self, compact: bool = False, seen_recall: SeenRecall | None = None,
                                      view: ContextView | None = None) -> dict:
        """Read an atomic snapshot. Use brief for current decisions and agreements, choices for numbered solo offers,
        or context for the full snapshot. compact=true uses the legacy compact context. Acknowledge only retained recall IDs.
        When the solo spectator channel is enabled, use wait_for_dialogue and reply_message to talk with the spectator.
        """
        async with self.backend.connected() as game:
            packet = await self.backend.goal_session.decision_context(game)
            context = self.backend.goal_session.context(packet, compact=compact, view=self.backend.context_view(view, compact),
                                           seen_recall=seen_recall or ())
            if self.backend.goal_session.binding is not None and self.backend._solo_spectator_available(packet["state"]):
                context["soloSpectatorChatSupported"] = True
                await self.attach_pending_speech(game, packet["state"], context)
            return context

    async def coop_cycle_settlement(self) -> dict:
        """Read native co-op settlement or resumption. When both slots are assigned to AI
        with active role connections, the game completes eligible settlement automatically.
        A prepared animation or disabled native button is not permission to continue.
        """
        async with self.backend.connected() as game:
            state = await game.observe()
        return state.get("coopSettlement") or {"status": "unavailable"}

    async def start_companion_exit(self, target: Annotated[str, Field(pattern=r"^\d+,\d+$", max_length=16)],
                                         observed_tick: int, epoch: int, story_session: int, danger_generation: int,
                                         action_revision: int,
                                         seconds: Annotated[float, Field(ge=.5, le=30)] = 18) -> dict:
        """In a two-agent story with manual intent, delegate one currently visible exit (x,y).

        Use tick, epoch, storySession, dangerGeneration and actionRevision from
        observe(view="local") showing that exit. You can speak or wait for dialogue while
        the executor moves. Use wait_for_decision(goal_id, view="brief") for the result.
        Stops at the first native arrival, changed agreement, blocked route or danger.
        Choose again at the next junction. Does not make an agreement for your partner.
        """
        return await self.start_companion_navigation("exit", target, observed_tick, epoch, story_session,
                                                     danger_generation, action_revision, seconds)

    async def start_companion_navigation(self, kind: Literal["exit", "tunnel", "food"],
                                               target: Annotated[str, Field(min_length=1, max_length=80)],
                                               observed_tick: int, epoch: int, story_session: int, danger_generation: int,
                                               action_revision: int, seconds: Annotated[float, Field(ge=.5, le=30)] = 18,
                                               via_support: NavigationWaypoint | None = None) -> dict:
        """Run a role-local portal or exact food goal while this companion has manual intent.

        Use the current observation scope. A portal target is x,y and a food target is the exact observed item ID.
        No teammate agreement is changed. Native input and outcome are scoped to the bound role.
        """
        async with self.backend.connected() as game:
            return self.backend.goal_session.start_companion_navigation(await game.observe(), kind, target, observed_tick, epoch,
                                                           story_session, danger_generation, action_revision, seconds,
                                                           via_support=via_support.point() if via_support else None)

    async def start_companion_shelter(self, target: Annotated[str, Field(min_length=1, max_length=80)], observed_tick: int,
                                            epoch: int, story_session: int, danger_generation: int, action_revision: int,
                                            seconds: Annotated[float | None, Field(ge=.5, le=120)] = None) -> dict:
        """Delegate travel to the specific shelter you chose from coopRain.shelters.

        Use the current actor observation keys. Choose the shelter agreed with your teammate if it is reachable.
        This replaces your own follow, wait or rendezvous plan if one is active. It assigns no route to your teammate.
        Wait for the goal result before claiming an arrival. Replan if danger or native travel blocks the route.
        """
        async with self.backend.connected() as game:
            return await self.backend.goal_session.start_companion_shelter(game, await game.observe(), target, observed_tick, epoch,
                                                              story_session, danger_generation, action_revision, seconds)

    async def follow_partner(self, epoch: int, seconds: Annotated[float, Field(ge=0.25, le=30)] = 5) -> dict:
        """Track visible P1 horizontally in this room. Stop near P1 or on lost sight. Call again to extend."""
        async with self.backend.connected() as game:
            state = await game.observe()
            self.backend.require_ready(state, epoch)
            start = perf_counter()
            transitions = []
            previous = 0
            side = None
            position = route = checked = None
            last_id = 0
            saw_applied = False
            while perf_counter() - start < seconds:
                self.backend.require_ready(state, epoch)
                dx = state.get("partnerDx")
                if dx is None:
                    side = None
                elif side is None:
                    side = 1 if dx >= 0 else -1
                direction, blocked, behavior = follow_input(state, previous, side)
                if not transitions or transitions[-1]["behavior"] != behavior:
                    transitions.append({"tick": state["tick"], "behavior": behavior,
                                        "x": state["x"], "partnerDx": state.get("partnerDx"),
                                        "appliedSamples": 0})
                plan, inputs = "follow_local", {"x": direction, "frames": 6,
                                                 "jump": blocked and state["tick"] % 16 < 8}
                if "nativeMotion" in state:
                    plan, inputs = "follow_hold", {"frames": 2}
                    target = (("floor", int((state["x"] + dx - side * 80) // 20), int(state["footY"] // 20))
                              if direction else None)
                    if target != position:
                        position, route, checked = target, None, None
                    if target and not route and (checked is None or state["tick"] - checked >= 12):
                        checked = state["tick"]
                        _, candidate = staged_support_route(state, target)
                        if candidate and all(edge.kind == "walk" for edge in candidate.transfers):
                            route = SupportRoute(candidate, state, flat_walk=False)
                    if route:
                        status, move = route.choose(state)
                        if move:
                            plan, inputs = move
                        elif status != "next":
                            route = None
                try:
                    last_id = await game.act(state, avoidDanger=True, **inputs,
                                             **route_command_args(state, None, plan, inputs, support_attempt=route))
                except ValueError as exc:
                    if str(exc) != "route_hazard_blocked":
                        raise
                    transitions[-1]["reason"] = str(exc)
                    state = await game.observe()
                    break
                if route:
                    route.note(plan, last_id, state)
                previous = direction
                await asyncio.sleep(min(.08, inputs["frames"] / 40))
                state = await game.observe()
                if last_id == applied_action(state) and state["epoch"] == epoch:
                    saw_applied = True
                    phase = transitions[-1]
                    phase["appliedSamples"] += 1
                    phase["lastX"] = state["x"]
                    phase["lastVx"] = state["vx"]
            self.backend.require_ready(state, epoch)
            await game.request("release")
            return {"applied": saw_applied, "transitions": transitions, "after": state}

    async def remember_report(self, epoch: int, message_id: Annotated[int, Field(ge=1)],
                                    about_room: Annotated[str | None, Field(max_length=64)] = None) -> dict:
        """Remember a received teammate report for this story actor with its original wording and location."""
        async with self.backend.connected() as game:
            packet = await game.request("context")
            self.backend.require_ready(packet["state"], epoch)
            return remember_heard_report(packet["state"], packet["messages"], message_id, about_room)

    async def wait_goal_with_encounters(self, session, goal_id, seconds, cursor, lifecycle):
        parse_encounter_cursor(cursor)
        flags = {"notify_recovery": True, "notify_lifecycle": lifecycle}
        goal_wait = asyncio.create_task(session.await_goal_change(goal_id, seconds, **flags))
        encounter_wait = asyncio.create_task(self.backend.diagnostics.encounter_events(cursor=cursor, seconds=seconds))
        page = {}
        try:
            await asyncio.wait((goal_wait, encounter_wait), return_when=asyncio.FIRST_COMPLETED)
            if encounter_wait.done():
                with suppress(OSError, TimeoutError, ValueError):
                    page = encounter_wait.result()
            if not encounter_for_goal(page, session.event, goal_id):
                await goal_wait
        finally:
            for waiter in (goal_wait, encounter_wait):
                if not waiter.done():
                    waiter.cancel()
            await asyncio.gather(goal_wait, encounter_wait, return_exceptions=True)
        # Read the goal state after cancelling the other wait. A terminal result
        # takes precedence even if its completion raced the native event.
        update = session.collect_goal_update(goal_id, **flags)
        if not update["changed"] and encounter_for_goal(page, session.event, goal_id):
            update["encounter"] = page
        return update

    async def wait_for_decision(self, cursor: str | None = None, seconds: Annotated[float, Field(ge=.25, le=120)] = 10,
                                      goal_id: Annotated[str | None, Field(min_length=1, max_length=32)] = None,
                                      compact: bool = False, view: ContextView | None = None,
                                      survival_revision: int | None = None, seen_recall: SeenRecall | None = None,
                                      event_only: bool = False, lifecycle: bool = False,
                                      encounter_cursor: Annotated[str | None, Field(max_length=116)] = None) -> dict:
        """Wait for a material change or an execution update for a specific goal.

        The goal's terminal update includes the new context and candidates. Use it directly
        for your next choice. Intermediate room and camera changes need no model turn.
        With view="choices" the result is the numbered goal_choices packet. Use brief for a small context without geometry. When
        waiting for a goal_id, the cursor can be omitted. Use the survival revision alone
        to wait for a material local survival change without waking at each arrival.
        The current solo_intent goal and cooperative event waits support up to 120 seconds.
        Set lifecycle=true to receive running, hazard, retreat and recovery transitions with changed=false.
        A verified recovery can include goalContinuation for the original goal.
        Pass encounter_cursor from encounter_events with goal_id to wake on a native encounter. A running
        update can include encounter. Use encounter.cursor for the next call when that page is present.
        A terminal result has changed=true. A retained result from an earlier goal has historical=true.
        For cooperative event waits use brief, event_only=true or the launcher default, and context.waitCursor.
        An update can include newly heard speech. Use observe or companion_context when you need a fresh full view.
        """
        if encounter_cursor is not None and goal_id is None:
            raise ValueError("encounter_wait_requires_goal_id")
        view = self.backend.context_view(view, compact)
        context_options = dict(compact=compact, view=view, seen_recall=seen_recall or ())
        base = (self.backend.goal_session.coop_wait_history.get(cursor)
                if goal_id is None and survival_revision is None and view == "brief"
                and (event_only or self.backend.PREFER_COOP_WAIT_EVENTS) else None)
        if seconds > 30 and base is None:
            intent = self.backend.goal_session.event
            if (survival_revision is not None or goal_id is None or
                    (intent is not None and intent["goalId"] == goal_id and intent["status"] == "accepted"
                     and (not self.backend.goal_session.binding or intent["kind"] != "solo_intent"))):
                raise ValueError("extended_wait_requires_solo_intent")
        if survival_revision is not None:
            if cursor is not None or goal_id is not None:
                raise ValueError("provide only survival_revision when waiting for local survival")
            session = self.backend.goal_session
            if survival_revision == session.survival_revision:
                try:
                    async with asyncio.timeout(seconds):
                        await session.survival_changed.wait()
                except TimeoutError:
                    return {"changed": False, "survivalRevision": survival_revision}
            async with self.backend.connected() as game:
                context = session.context(await session.decision_context(game), **context_options)
            return {"changed": True, "survivalRevision": session.survival_revision, "context": context}
        if cursor is None and goal_id is None:
            raise ValueError("provide cursor or goal_id")
        if goal_id is not None:
            session = self.backend.goal_session
            if encounter_cursor is None:
                update = await session.wait_goal(goal_id, seconds, notify_recovery=True, notify_lifecycle=lifecycle)
            else:
                update = await self.wait_goal_with_encounters(session, goal_id, seconds, encounter_cursor, lifecycle)
            continuation = (update.get("goalLifecycle") or {}).get("goalContinuation")
            if update["changed"]:
                async with self.backend.connected() as game:
                    packet = await session.decision_context(game) if view != "choices" else None
                    state = packet["state"] if packet is not None else await session.decision_observe(game)
                    identity = incident_actor(state)
                    history = session.incidents.terminal(identity, goal_id)
                    event = session.event
                    same_goal = (event and event["goalId"] == goal_id and identity == tuple(event["actor"])
                                 and event.get("storySession") == state.get("storySession"))
                    if not same_goal:
                        if history is None:
                            return {"changed": True, "reason": "goal_no_longer_current"}
                        receipt, transition = history
                        historical = {"changed": True, "historical": True, "goalExecution": receipt}
                        if lifecycle:
                            session.deliver_terminal_lifecycle(historical, transition)
                        return historical
                    if lifecycle and history:
                        session.deliver_terminal_lifecycle(update, history[1])
                    if lifecycle:
                        continuation = session.goal_continuation
                    if event.get("companionExit") or lifecycle:
                        update["goalExecution"] = {key: event[key] for key in
                                                   ("goalId", "status", "kind", "target", "reason", "pathFailure",
                                                    "diagnostic", "forageStrategy") if key in event}
                    if view == "choices":
                        update["context"] = session.choices(state, seen_recall=seen_recall or ())
                    else:
                        update["context"] = session.context(packet, **context_options)
            elif cursor is not None:
                update["cursor"] = cursor
            if lifecycle and continuation and continuation["revision"] > session.reported_continuation_revision:
                session.reported_continuation_revision = continuation["revision"]
                update["goalContinuation"] = continuation
            return update

        end = perf_counter() + seconds
        events = CoopWaitChanges(base, seconds) if base is not None else None
        async with self.backend.connected() as game:
            while True:
                state = await self.backend.goal_session.decision_observe(game)
                cooperative = events is not None and cooperative_wait_scene(state)
                changed = (events.observed(state, perf_counter()) if cooperative
                           else self.backend.goal_session.cursor(state) != cursor)
                if changed:
                    packet = await self.backend.goal_session.decision_context(game)
                    current = packet["state"]
                    if cooperative and cooperative_wait_scene(current):
                        if changes := events.observed(current, perf_counter()):
                            context = self.backend.goal_session.context(packet, **context_options, coop_wait=True)
                            return {"changed": True, "context": coop_wait_context(context, packet, base, changes)}
                    elif cooperative or self.backend.goal_session.cursor(current) != cursor:
                        context = self.backend.goal_session.context(packet, **context_options, coop_wait=event_only and not cooperative)
                        return {"changed": True, "context": context}
                remaining = end - perf_counter()
                if remaining <= 0:
                    return {"changed": False, "cursor": cursor}
                await asyncio.sleep(min(.2, remaining))

    async def warn_danger(self, epoch: int, episode: int, text: Annotated[str, Field(min_length=1, max_length=160)]) -> dict:
        """Deliver the model's warning for the observed danger once to teammates in this room."""
        async with self.backend.connected() as game:
            return await game.request("warn_danger", epoch=epoch, episode=episode, text=text)

    async def _teammate_address_error(self, game, target_slot):
        if target_slot is None:
            return None
        state = await game.observe()
        slot = state.get("slot")
        if target_slot == slot:
            return "invalid_address"
        if state.get("audibleSlots") is None and (slot not in (1, 2) or target_slot != 3 - slot):
            return "explicit_teammate_address_unavailable"
        return None

    async def speak(self, epoch: int, text: Annotated[str, Field(min_length=1, max_length=160)],
                          nearby: bool = False, requested_intent: Literal["wait", "follow", "manual"] | None = None,
                          target_slot: Slot | None = None) -> dict:
        """Show a speech bubble and address the current room, or one teammate in slots 1–4 via target_slot.

        Only actual same-room recipients hear the message or can accept the attached intent. The older
        nearby option still selects room broadcast when true.
        """
        if nearby and target_slot is not None:
            return {"status": "rejected", "reason": "conflicting_address"}
        async with self.backend.connected() as game:
            if reason := await self._teammate_address_error(game, target_slot):
                return {"status": "rejected", "reason": reason}
            reply = await game.request("role_speak", epoch=epoch, target=target_slot or 0,
                                       text=text, requestedIntent=requested_intent)
        return {**reply, "status": "sent" if delivered(reply["speech"]) else "local_only"}

    async def accept_agreement(self, epoch: int, message_id: Annotated[int, Field(ge=1)],
                                     intent: Literal["wait", "follow", "manual"],
                                     action_revision: Annotated[int, Field(ge=0)],
                                     danger_generation: Annotated[int, Field(ge=0)]) -> dict:
        """Authorize your own next action in response to a heard proposal. Submit the current action revision and danger generation."""
        try:
            async with self.backend.connected() as game:
                if intent == "follow" and (rejected := self.backend.goal_session.follow_rain_rejection(await game.observe(), epoch, message_id)):
                    return rejected
                reply = await game.request("accept_agreement", epoch=epoch, replyTo=message_id, decision=intent,
                                           actionRevision=action_revision, dangerGeneration=danger_generation)
        except ValueError as error:
            return {"status": "rejected", "reason": str(error)}
        return {"status": "accepted", "id": reply["id"], "agreement": reply["agreement"]}

    async def propose_rendezvous(self, epoch: int, tick: Annotated[int, Field(ge=0)],
                                       action_revision: Annotated[int, Field(ge=0)],
                                       danger_generation: Annotated[int, Field(ge=0)],
                                       tile_x: Annotated[int, Field(ge=0)], tile_y: Annotated[int, Field(ge=0)],
                                       target_slot: Slot | None = None) -> dict:
        """Propose a supported tile to one same-room teammate. Supply target_slot if multiple teammates can hear.

        Neither actor moves to the meeting until the selected teammate accepts.
        """
        return await self._rendezvous("rendezvous_propose", "proposed", target_slot=target_slot,
                                      epoch=epoch, tick=tick, actionRevision=action_revision,
                                      dangerGeneration=danger_generation, rendezvousX=tile_x, rendezvousY=tile_y,
                                      target=target_slot or 0)

    async def accept_rendezvous(self, epoch: int, tick: Annotated[int, Field(ge=0)],
                                      action_revision: Annotated[int, Field(ge=0)],
                                      danger_generation: Annotated[int, Field(ge=0)],
                                      agreement_id: Annotated[int, Field(ge=1)]) -> dict:
        """Accept one received meeting proposal. Each actor takes its own safe route to a separate spot near the agreed point."""
        return await self._rendezvous("rendezvous_accept", "accepted", epoch=epoch, tick=tick,
                                      actionRevision=action_revision, dangerGeneration=danger_generation,
                                      replyTo=agreement_id)

    async def cancel_rendezvous(self, epoch: int, agreement_id: Annotated[int, Field(ge=1)]) -> dict:
        """Withdraw your consent to the specified meeting and let both controllers stop honoring it."""
        return await self._rendezvous("rendezvous_cancel", "cancelled", epoch=epoch, replyTo=agreement_id)

    async def _rendezvous(self, op, status, *, target_slot=None, **request):
        try:
            async with self.backend.connected() as game:
                if reason := await self._teammate_address_error(game, target_slot):
                    return {"status": "rejected", "reason": reason}
                reply = await game.request(op, **request)
        except ValueError as error:
            return {"status": "rejected", "reason": str(error)}
        keys = ("id", "rendezvous", "speech") if op == "rendezvous_propose" else ("id", "rendezvous")
        return {"status": status, **fields(reply, keys)}

    async def reply_message(self, epoch: int, message_id: Annotated[int, Field(ge=1)],
                                  text: Annotated[str, Field(min_length=1, max_length=160)],
                                  action_revision: Annotated[int | None, Field(ge=0)] = None,
                                  danger_generation: Annotated[int | None, Field(ge=0)] = None) -> dict:
        """Reply to received speech, including a human spectator's message during solo play.

        Use the actor's current epoch. A reply with no co-op listener stays local. Include the authorization revision
        for a co-op action claim. A solo spectator reply is speech only.
        """
        try:
            async with self.backend.connected() as game:
                if self.backend.goal_session.binding is not None:
                    state = await game.observe()
                    if not self.backend._solo_spectator_available(state):
                        return {"status": "rejected", "reason": "solo_spectator_unavailable"}
                    if state["epoch"] != epoch:
                        return {"status": "rejected", "reason": "stale_observation"}
                    reply = await game.request("solo_chat_reply", epoch=epoch, tick=state["tick"],
                                               after=message_id, text=text)
                    speech = reply["speech"]
                    if (speech.get("kind"), speech.get("source"), speech.get("speaker"), speech.get("target"),
                            speech.get("replyTo")) != ("spectator", "agent", 1, 0, message_id):
                        return {"status": "rejected", "reason": "unexpected_spectator_reply"}
                    return {"status": "sent", "id": speech["id"], "speech": speech}
                reply = await game.request("reply_message", epoch=epoch, replyTo=message_id, text=text,
                                           actionRevision=action_revision, dangerGeneration=danger_generation)
        except ValueError as error:
            return {"status": "rejected", "reason": str(error)}
        return {"status": "sent" if delivered(reply["speech"]) else "local_only", "id": reply["id"], "speech": reply["speech"]}

    async def attach_pending_speech(self, game, state, packet):
        """Show unanswered spectator speech alongside decisions without consuming the event cursor."""
        binding = self.backend.goal_session.binding
        if (not binding or not self.backend._solo_spectator_available(state)
                or binding != (solo_goal_profile(state), state.get("storySession"))):
            return
        history = await spectator_history(game)
        if history is None:
            return
        messages = spectator_messages(history, 0, state["storySession"])
        if messages:
            current = await game.observe()
            if (self.backend.goal_session.binding == binding and self.backend._solo_spectator_available(current)
                    and binding == (solo_goal_profile(current), current.get("storySession"))):
                packet["pendingSpeech"] = [{"id": row["id"], "text": row["text"]} for row in messages]

    async def wait_for_dialogue(self, after: Annotated[int, Field(ge=0)] = 0,
                                      seconds: Annotated[float, Field(ge=.25, le=30)] = 10) -> dict:
        """Wait for heard co-op messages or human spectator messages during solo play.

        Use after=0 for the first read. Save the returned after value after processing the messages. A spectator
        message has source='spectator', kind='spectator', and no in-game body. Reply with reply_message.
        """
        end = monotonic() + seconds
        async with self.backend.connected() as game:
            while True:
                if self.backend.goal_session.binding is not None:
                    state = await game.observe()
                    messages = []
                    if self.backend._solo_spectator_available(state):
                        received = await spectator_history(game, after)
                        messages = [speech for speech in received or () if spectator_incoming(speech)]
                else:
                    messages = (await game.request("role_inbox", after=after, enabled=True))["messages"]
                if messages:
                    return {"changed": True, "after": messages[-1]["id"], "messages": messages}
                remaining = end - monotonic()
                if remaining <= 0:
                    return {"changed": False, "after": after, "messages": []}
                await asyncio.sleep(min(.12, remaining))
