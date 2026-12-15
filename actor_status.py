"""Publish role presence and pending model work without blocking MCP tools."""

import asyncio
from contextvars import ContextVar
from functools import wraps
from time import monotonic
from context.dialogue_audience import heard_by


scope = ContextVar("actor_status_scope", default=None)
TURN_TTL = 60.0


def record_scope(reply):
    state = reply.get("state") or {}
    scene = reply.get("scene") or {}
    if state or scene:
        slot = scene.get("slot", state.get("slot", reply.get("slot")))
        epoch = scene.get("epoch", state.get("epoch"))
        danger = scene.get("dangerGeneration", state.get("dangerGeneration"))
        if danger is None and scope.get() and scope.get()[:2] == (slot, epoch):
            danger = scope.get()[2]
    else:
        slot, epoch, danger = reply.get("actorSlot"), reply.get("actorEpoch"), reply.get("actorDanger")
    if slot in (1, 2, 3, 4) and epoch is not None and danger is not None:
        scope.set((slot, epoch, danger))


class ActorModelStatus:
    def __init__(self, *, explicit=False, thoughts_enabled=True):
        self.initialized = asyncio.Event()
        self.changed = asyncio.Event()
        self.explicit = explicit
        self.thoughts_enabled = thoughts_enabled
        self.assigned = False
        self.slot = None
        self.sandbox_round = None
        self.turn = None
        self.event_scope = None
        self.generation = 0
        self.dialogue = False
        self.pending = {}
        self.last_message = 0
        self.last_rescue_message = 0

    def open(self, channel, key):
        if self.explicit or not self.thoughts_enabled:
            return
        where = scope.get()
        if where is None:
            return
        previous = self.pending.get(channel)
        if previous and previous[1] == where and previous[0] == key:
            return
        started = previous[2] if previous and previous[1] == where else monotonic()
        self.pending[channel] = (key, where, started)
        self.changed.set()

    def activity(self, active, state):
        self.assigned = True
        self.slot = state["slot"]
        self.dialogue = True
        self.turn = ((state["slot"], state["epoch"], state.get("dangerGeneration", 0), monotonic())
                     if active and self.thoughts_enabled else None)
        self.initialized.set()
        self.changed.set()

    def presence(self, now):
        if self.explicit:
            thoughts = []
            if self.turn and now - self.turn[3] >= TURN_TTL:
                self.turn = None
            if self.turn:
                slot, epoch, danger, started = self.turn
                thoughts.append({"dialogue": self.dialogue, "slot": slot, "epoch": epoch,
                                 "danger": danger, "age": max(0., now - started)})
            return {"actorAssigned": self.assigned, "target": self.slot, "actorPending": thoughts}
        event = self.pending.get("actor_event")
        if event and now - event[2] >= TURN_TTL:
            self.pending.pop("actor_event")
        thoughts = [{"dialogue": channel in ("dialogue", "rescue_dialogue") or (channel == "actor_event" and self.dialogue),
                     "slot": slot,
                     "epoch": epoch, "danger": danger, "age": now - started}
                    for channel, (_, (slot, epoch, danger), started) in self.pending.items()]
        if self.assigned:
            return {"actorPending": thoughts, "actorAssigned": True, "target": self.slot}
        return {"actorPending": thoughts}

    def change_seat(self, assignment, previous):
        # confirm_sandbox_session can replace the assignment inside wait_event.
        # Keep only the live poll, never its old cursor or turn.
        new_round = assignment.sandbox_session_id if assignment and assignment.mode == "sandbox" else None
        same_seat = (new_round is not None and previous is not None and previous.mode == "sandbox"
                     and previous.slot == assignment.slot and previous.generation == assignment.generation
                     and previous.sandbox_session_id != new_round)
        initial = assignment is not None and previous is None and not self.assigned
        self.close(keep_wait=initial or same_seat)
        self.sandbox_round = new_round
        self.assigned = assignment is not None
        self.slot = assignment.slot if assignment else None
        self.last_message = self.last_rescue_message = 0
        if assignment:
            self.initialized.set()

    def close(self, channel=None, key=None, *, keep_wait=False):
        if channel is None:
            self.pending.clear()
            self.turn = self.event_scope = None
            if not keep_wait:
                self.generation += 1
        elif channel in self.pending and (key is None or key == self.pending[channel][0]):
            del self.pending[channel]
        else:
            return
        self.changed.set()

    async def report(self, connect, executor_presence=None):
        await self.initialized.wait()
        while True:
            self.changed.clear()
            try:
                async with connect() as bridge:
                    while True:
                        self.changed.clear()
                        presence = self.presence(monotonic())
                        if executor_presence is not None:
                            presence.update(executor_presence())
                        await bridge.request("actor_presence", **presence)
                        try:
                            async with asyncio.timeout(1):
                                await self.changed.wait()
                        except TimeoutError:
                            pass
            except (OSError, TimeoutError, ValueError, KeyError):
                # Presence can start before a menu seat is bound. A failed
                # pre-bind heartbeat must not discard the first ready event.
                if self.pending or self.turn or self.event_scope:
                    self.close()
                self.changed.clear()
                try:
                    async with asyncio.timeout(.5):
                        await self.changed.wait()
                except TimeoutError:
                    pass

    def submitted(self, tool, arguments):
        if tool in {"set_intent", "reply_chat", "set_tactics", "escape_hatch", "wait_event"}:
            self.close("actor_event")
            self.generation += 1
            if tool == "wait_event":
                self.event_scope = None
            if self.turn:
                self.turn = None
                self.changed.set()
        elif tool == "session" and arguments.get("action") in {"leave", "continue_cycle", "abandon_cycle"}:
            self.close()
        elif tool in {"choose_goal", "act_on_choice", "submit_solo_intent"}:
            self.close("action", arguments.get("offer"))
        elif tool == "select_goal":
            self.close("action", arguments.get("cursor"))
        elif tool in {"reply_message", "respond_to"}:
            self.close("dialogue", arguments.get("message_id"))
            self.close("rescue_dialogue", arguments.get("message_id"))
        elif tool in {"accept_rendezvous", "cancel_rendezvous"}:
            self.close("dialogue", arguments.get("agreement_id"))
        elif tool == "propose_rendezvous":
            self.close("action")
        elif tool == "wait_for_dialogue":
            current = self.pending.get("dialogue")
            if current and arguments.get("after", 0) >= current[0]:
                self.close("dialogue", current[0])
        elif tool in {"queue_next_exit", "queue_arrival_policy"}:
            self.close("travel", arguments.get("parent_goal_id"))
        elif tool in {"step", "maneuver", "run_action_script", "survival_action", "continue_solo_cycle"}:
            self.close("action")
        elif tool == "release_solo_actor":
            self.close()
        if tool in {"speak", "step", "maneuver", "run_action_script", "wait_for_decision", "wait_for_dialogue"}:
            self.close("rescue_dialogue")

    def delivered(self, tool, result):
        if tool == "travel_preview" and result.get("status") == "ready":
            self.open("travel", result["parentGoalId"])
            return
        if tool == "wait_for_dialogue" and result.get("changed"):
            self.deliver_dialogue(result["after"])
            return

        if tool not in {"goal_choices", "act_on_choice", "submit_solo_intent", "companion_context",
                        "wait_for_decision", "actor_tactics"}:
            return
        packet = result.get("context") or result
        if "received_message" in packet.get("dialogueTriggers", ()):
            current = (packet.get("observation") or {}).get("value") or {}
            if key := current.get("pendingMessage"):
                self.deliver_dialogue(key)
        if where := scope.get():
            urgent = max((message["id"] for message in packet.get("recentSpeech", ())
                          if message.get("kind") == "capture_help" and heard_by(message, where[0])
                          and message.get("speaker") != where[0]), default=0)
            if urgent > self.last_rescue_message:
                self.last_rescue_message = urgent
                self.open("rescue_dialogue", urgent)
        offer = packet.get("offer")
        if offer is not None and packet.get("choices"):
            self.open("action", offer)

    def deliver_dialogue(self, key):
        if scope.get() and key > self.last_message:
            self.last_message = key
            self.open("dialogue", key)

    def event_delivered(self, result, actionable_event):
        if self.sandbox_round is not None:
            actor = (result.get("scene") or {}).get("actor") or ()
            if (len(actor) != 4 or actor[0] != "sandbox" or actor[2] != self.sandbox_round
                    or actor[3] != self.slot):
                return
        record_scope(result)
        where = scope.get()
        cursor = result.get("cursor")
        if not self.thoughts_enabled or not where or not cursor or self.slot not in (None, where[0]):
            return
        self.dialogue = bool(result.get("pending_chat"))
        if self.explicit:
            # The resident decides whether it actually needs a provider call.
            # Do not light up while it filters events or waits between retries.
            self.event_scope = cursor, where
        elif actionable_event(result):
            self.open("actor_event", cursor)

    def resident_activity(self, notice):
        if not self.assigned or not self.event_scope or not isinstance(notice, dict):
            return False
        cursor, where = self.event_scope
        if notice.get("cursor") != cursor or where[0] != self.slot or type(notice.get("active")) is not bool:
            return False
        self.turn = (*where, monotonic()) if notice["active"] else None
        self.changed.set()
        return True


def publish_model_status(tool, current_status, actionable_cursor=None, *, actionable_event=None):
    @wraps(tool)
    async def published(*args, **kwargs):
        status = current_status()
        if status is None:
            return await tool(*args, **kwargs)
        if not status.explicit:
            status.initialized.set()
        token = scope.set(None)
        name = tool.__name__
        try:
            if name == "session" and status.explicit and kwargs.get("action") == "status":
                # The bundled resident sends lifecycle metadata over its own
                # MCP session. No extra tool or model-supplied scene identity.
                from mcp.server.lowlevel.server import request_ctx
                meta = getattr(request_ctx.get(None), "meta", None)
                notice = getattr(meta, "slugchat/modelTurn", None)
                if notice is not None:
                    return {"status": "acknowledged" if status.resident_activity(notice) else "stale"}
            status.submitted(name, kwargs)
            generation = status.generation
            result = await tool(*args, **kwargs)
            status.delivered(name, result)
            if name == "wait_event" and actionable_event and generation == status.generation:
                status.event_delivered(result, actionable_event)
            if actionable_cursor and (name == "companion_context" or name == "wait_for_decision" and result.get("changed")):
                packet = result.get("context") or result
                if (cursor := packet.get("cursor")) and actionable_cursor(cursor):
                    status.open("action", cursor)
            return result
        finally:
            scope.reset(token)

    return published
