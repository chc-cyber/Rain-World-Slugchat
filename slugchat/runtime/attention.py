"""Unified wake scheduler, WatchRule registry defaults, modern chat routing, and reflection timer."""

from __future__ import annotations

import asyncio
from contextlib import suppress
import re
from time import monotonic
from typing import Any

from coop_intents import incoming_speech, scoped_speech
from slugchat.registries import WatchRuleRegistry
from slugchat.runtime.handoff import intent_selection_ready
from slugchat.skills.pickup import item_combat_role
from slugchat.types import ActorScope, FrameSnapshot, PlanOutcome, WatchHit, WitnessedFact


_HZ = 40
_QUIET_INTERVALS = {"normal": 120 * _HZ, "curious": 60 * _HZ}
_EXPERIENCE_INTERVALS = {"normal": 60 * _HZ, "curious": 30 * _HZ}
_CHAT_RETRY_ERRORS = frozenset(("solo_chat_unavailable", "spectator_transition", "room_not_ready"))
_SEE_WATCH_PATTERN = r"^see:[A-Za-z0-9_.\-]{1,32}$"
_COMBAT_ROLES_WATCH = frozenset(("hunt", "deter"))


class FoodSufficientRule:
    name = "food_sufficient"

    def check(self, prev: FrameSnapshot | None, curr: FrameSnapshot, facts: list[WitnessedFact]) -> WatchHit | None:
        if prev is None or prev.scope != curr.scope or not curr.is_ready or not prev.is_ready:
            return None
        if prev.food_needed is None or curr.food_needed is None:
            return None
        if prev.food < prev.food_needed and curr.food >= curr.food_needed:
            if curr.food_max is not None and curr.food_max > curr.food_needed:
                summary = f"食量已达到冬眠要求（{curr.food}/{curr.food_needed}，饱食上限 {curr.food_max}）"
            else:
                summary = f"食量已达到冬眠要求（{curr.food}/{curr.food_needed}）"
            return WatchHit(
                name=self.name,
                room=curr.room,
                epoch=curr.epoch,
                tick=curr.tick,
                summary=summary,
            )
        return None


class AteWatchRule:
    name = "ate"

    def check(self, prev: FrameSnapshot | None, curr: FrameSnapshot, facts: list[WitnessedFact]) -> WatchHit | None:
        for f in facts:
            if f.kind == "ate":
                return WatchHit(name=self.name, room=f.room, epoch=f.epoch, tick=f.tick, summary=f.summary)
        return None


class FoodInHandRule:
    name = "food_in_hand"

    def check(self, prev: FrameSnapshot | None, curr: FrameSnapshot, facts: list[WitnessedFact]) -> WatchHit | None:
        if prev is None or prev.scope != curr.scope or not curr.is_ready or not prev.is_ready:
            return None
        prev_edible = prev.raw.get("heldEdibleIds") or []
        curr_edible = curr.raw.get("heldEdibleIds") or []
        if not prev_edible and curr_edible:
            return WatchHit(
                name=self.name,
                room=curr.room,
                epoch=curr.epoch,
                tick=curr.tick,
                summary="手中拿到了可食用的食物",
            )
        return None


class PartnerSeenRule:
    name = "partner_seen"

    def check(self, prev: FrameSnapshot | None, curr: FrameSnapshot, facts: list[WitnessedFact]) -> WatchHit | None:
        for f in facts:
            if f.kind == "partner_seen":
                return WatchHit(name=self.name, room=f.room, epoch=f.epoch, tick=f.tick, summary=f.summary)
        return None


class EnteredRoomRule:
    name = "entered_room"

    def check(self, prev: FrameSnapshot | None, curr: FrameSnapshot, facts: list[WitnessedFact]) -> WatchHit | None:
        for f in facts:
            if f.kind == "room_transfer":
                return WatchHit(name=self.name, room=f.room, epoch=f.epoch, tick=f.tick, summary=f.summary)
        return None


class SeeWatchRule:
    """Generalized prefix watch rule matching until=['see:<target>'] against visible entities, items, and facts."""

    name = "see"
    prefix = "see:"

    def accepts(self, watch_name: str) -> bool:
        return bool(re.fullmatch(_SEE_WATCH_PATTERN, watch_name))

    def check_named(
        self,
        watch_name: str,
        prev: FrameSnapshot | None,
        curr: FrameSnapshot,
        facts: list[WitnessedFact],
    ) -> WatchHit | None:
        if curr.scope is None or not curr.is_ready or not curr.in_camera:
            return None
        query = watch_name[len(self.prefix) :].strip().lower()
        if not query:
            return None
        matched = _match_see_query(query, curr, facts)
        if matched is None:
            return None
        return WatchHit(
            name=watch_name,
            room=curr.room,
            epoch=curr.epoch,
            tick=curr.tick,
            summary=f"视野内发现 {matched}（{watch_name}）",
        )


def _match_see_query(query: str, curr: FrameSnapshot, facts: list[WitnessedFact]) -> str | None:
    raw = curr.raw
    habitat = raw.get("habitat") or {}
    partner_id = (raw.get("combat") or {}).get("partnerId")

    for mark in habitat.get("visible") or ():
        if not isinstance(mark, dict):
            continue
        kind = mark.get("kind")
        item_type = str(mark.get("itemType") or "")
        food_type = str(mark.get("foodCreatureType") or "")
        role = item_combat_role(mark, held=False)
        if query == "weapon":
            if kind == "item" and role in _COMBAT_ROLES_WATCH and (
                mark.get("reachable") is True or raw.get("itemPickupCandidate") == mark.get("itemId")
            ):
                return item_type or role
        elif query in _COMBAT_ROLES_WATCH:
            if kind == "item" and role == query and (
                mark.get("reachable") is True or raw.get("itemPickupCandidate") == mark.get("itemId")
            ):
                return item_type or role
        elif query == "food":
            if kind == "food":
                return food_type or item_type or "Food"
        else:
            if (
                (item_type and item_type.lower() == query)
                or (food_type and food_type.lower() == query)
                or (role and role.lower() == query)
            ):
                return food_type or item_type or role

    for entity in habitat.get("entities") or ():
        if not isinstance(entity, dict) or entity.get("alive") is False:
            continue
        eid = entity.get("id")
        creature = str(entity.get("creature") or "")
        if not creature or (partner_id and eid == partner_id) or creature == "Slugcat" or entity.get("type") == "Player":
            continue
        if query == "creature":
            return creature
        if query == "predator" and entity.get("predator") is True:
            return creature
        if query == "food" and creature == "Fly":
            return creature
        if creature.lower() == query:
            return creature

    danger = raw.get("danger") if isinstance(raw.get("danger"), dict) else None
    if danger and danger.get("visible") is True:
        dname = str(danger.get("creature") or "")
        if dname and (query in ("predator", "creature") or dname.lower() == query):
            return dname

    for fact in facts:
        if fact.kind == "creature_emergence":
            cname = str(fact.data.get("creature") or "")
            if cname and (
                query == "creature"
                or (query == "predator" and fact.data.get("predator"))
                or (query == "food" and cname == "Fly")
                or cname.lower() == query
            ):
                return cname
        elif fact.kind == "sight_appeared":
            for c in fact.data.get("creatures") or ():
                cname = str(c.get("creature") or "")
                if cname and (
                    query == "creature"
                    or (query == "predator" and c.get("predator"))
                    or (query == "food" and cname == "Fly")
                    or cname.lower() == query
                ):
                    return cname
            for it in fact.data.get("items") or ():
                ilabel = str(it.get("label") or "")
                irole = str(it.get("combatRole") or "")
                if (
                    (query == "weapon" and irole in _COMBAT_ROLES_WATCH)
                    or (query in _COMBAT_ROLES_WATCH and irole == query)
                    or (query == "food" and it.get("kind") == "food")
                    or (ilabel and ilabel.lower() == query)
                ):
                    return ilabel
    return None


def default_watch_registry() -> WatchRuleRegistry:
    registry = WatchRuleRegistry()
    registry.register(FoodSufficientRule())
    registry.register(AteWatchRule())
    registry.register(FoodInHandRule())
    registry.register(PartnerSeenRule())
    registry.register(EnteredRoomRule())
    registry.register_prefix(SeeWatchRule.prefix, SeeWatchRule())
    return registry


def _danger_rank(level: str | None) -> int:
    return {"emergency": 3, "caution": 2, "watch": 1}.get(level or "", 1 if level else 0)


class AttentionScheduler:
    """Owns wake prioritization, chat deduplication, watch triggers, and two-phase delivery."""

    POLL_INTERVAL = 0.25

    def __init__(
        self,
        *,
        bridge: Any,
        observer: Any,
        engine: Any,
        watch_registry: WatchRuleRegistry | None = None,
    ) -> None:
        self.bridge = bridge
        self.observer = observer
        self.engine = engine
        self.watch_registry = watch_registry or default_watch_registry()

        self._wait_lock = asyncio.Lock()
        self._chat_lock = asyncio.Lock()
        self._scope_key: tuple[Any, ...] | None = None
        self._ready_announced: bool = False
        self._first_playable_pending: bool = False
        self._prev_frame: FrameSnapshot | None = None
        self._last_pipe_notice_tick: int | None = None
        self._follow_blocked_since: tuple[str | None, int, int] | None = None
        self._follow_blocked_announced: tuple[str | None, int, int] | None = None
        self._announced_danger: tuple[tuple[Any, Any], int] | None = None
        self._announced_cleared_blocker: tuple[Any, ...] | None = None

        # Chat state (P6.5: deduplicate by message_id, never re-send old 12-line history).
        self._chat_history: list[dict[str, Any]] = []
        self._own_chat_history: list[dict[str, Any]] = []
        self._delivered_chat_ids: set[int] = set()
        self._queued_speeches: list[dict[str, Any]] = []
        self._flush_task: asyncio.Task[None] | None = None

        # Reflection / watch state (no manual review_id GC required).
        self.note: str | None = None
        self.watch_names: set[str] = set()
        self.pace: str = "normal"
        self._reflect_ticks_left: int | None = None
        self._elapsed_ready_ticks: int = 0
        self._fresh_experience: bool = False
        self._pending_hits: dict[str, WatchHit] = {}

    def reset_for_scope(self, scope: ActorScope | None = None) -> None:
        if self._flush_task is not None and not self._flush_task.done():
            self._flush_task.cancel()
        self._flush_task = None
        self._scope_key = scope.key if scope else None
        self._ready_announced = False
        self._first_playable_pending = False
        self._prev_frame = None
        self._last_pipe_notice_tick = None
        self._follow_blocked_since = None
        self._follow_blocked_announced = None
        self._announced_danger = None
        self._announced_cleared_blocker = None
        self._chat_history.clear()
        self._own_chat_history.clear()
        self._delivered_chat_ids.clear()
        self._queued_speeches.clear()
        self.note = None
        self.watch_names.clear()
        if scope is None:
            self.pace = "normal"
        self._reflect_ticks_left = None
        self._elapsed_ready_ticks = 0
        self._fresh_experience = False
        self._pending_hits.clear()

    def _merge_chat_history(self, server_messages: list[dict[str, Any]]) -> list[dict[str, Any]]:
        seen_ids = {
            row["id"]
            for row in server_messages
            if isinstance(row, dict) and type(row.get("id")) is int and row["id"] > 0
        }
        merged = list(server_messages)
        for own in self._own_chat_history:
            oid = own.get("id")
            if type(oid) is int and oid > 0 and oid in seen_ids:
                continue
            merged.append(own)
        return merged[-32:]

    def _record_own_speech(
        self,
        scope: ActorScope | None,
        room: str | None,
        text: str,
        speech: dict[str, Any] | None,
    ) -> None:
        info = speech if isinstance(speech, dict) else {}
        msg_id = info.get("id") if (type(info.get("id")) is int and info["id"] > 0) else None
        entry: dict[str, Any] = {
            "id": msg_id,
            "speaker": info.get("speaker") if info.get("speaker") is not None else (scope.slot if scope else None),
            "speakerName": info.get("speakerName") or (f"P{scope.slot}" if scope else "Self"),
            "room": info.get("room") or room,
            "storySession": info.get("storySession") if info.get("storySession") is not None else (scope.story_session if scope else None),
            "text": info.get("text") or text,
            "self": True,
        }
        if msg_id is not None:
            self._own_chat_history = [row for row in self._own_chat_history if row.get("id") != msg_id]
        self._own_chat_history.append(entry)
        self._own_chat_history = self._own_chat_history[-32:]
        server_rows = [row for row in self._chat_history if not row.get("self")]
        self._chat_history = self._merge_chat_history(server_rows)

    @property
    def chat_history(self) -> list[dict[str, Any]]:
        return list(self._chat_history)

    def validate_mind(
        self,
        *,
        note: str | None = None,
        clear_note: bool = False,
        until: list[str] | tuple[str, ...] | None = None,
        reflect_after_sec: int | None = None,
        pace: str | None = None,
    ) -> tuple[dict[str, Any] | None, str | None]:
        updates: dict[str, Any] = {}
        if clear_note or note == "":
            updates["note"] = None
        elif note is not None:
            cleaned = " ".join(note.split())
            if not cleaned or len(cleaned) > 120 or not cleaned.isprintable():
                return None, "invalid_note"
            updates["note"] = cleaned

        if until is not None:
            if len(until) > 4:
                return None, "too_many_watch_conditions"
            unknown = [name for name in until if not self.watch_registry.has(name)]
            if unknown:
                return None, f"unknown_watch_condition:{unknown[0]}"
            updates["until"] = set(until)

        if reflect_after_sec is not None:
            if not 0 <= reflect_after_sec <= 600:
                return None, "invalid_reflect_after"
            updates["reflect_ticks_left"] = reflect_after_sec * _HZ if reflect_after_sec > 0 else None

        if pace is not None:
            if pace not in ("quiet", "normal", "curious"):
                return None, "invalid_pace"
            updates["pace"] = pace
        return updates, None

    def apply_mind(self, updates: dict[str, Any]) -> None:
        if "note" in updates:
            self.note = updates["note"]
        if "until" in updates:
            self.watch_names = set(updates["until"])
            for key in list(self._pending_hits):
                if key not in self.watch_names:
                    del self._pending_hits[key]
        if "reflect_ticks_left" in updates:
            self._reflect_ticks_left = updates["reflect_ticks_left"]
        if "pace" in updates:
            self.pace = updates["pace"]

    def configure_mind(
        self,
        *,
        note: str | None = None,
        clear_note: bool = False,
        until: list[str] | tuple[str, ...] | None = None,
        reflect_after_sec: int | None = None,
        pace: str | None = None,
    ) -> str | None:
        updates, err = self.validate_mind(
            note=note,
            clear_note=clear_note,
            until=until,
            reflect_after_sec=reflect_after_sec,
            pace=pace,
        )
        if err is not None:
            return err
        if updates:
            self.apply_mind(updates)
        return None

    def note_interaction(self) -> None:
        """Reset ambient reflection counters after a real wake or active L2 turn without touching explicit watches/timers."""
        self._elapsed_ready_ticks = 0
        self._fresh_experience = False

    def mind_summary(self) -> dict[str, Any] | None:
        out: dict[str, Any] = {}
        if self.note:
            out["note"] = self.note
        if self.watch_names:
            out["until"] = sorted(self.watch_names)
        if self._reflect_ticks_left is not None:
            out["reflect_in_sec"] = (self._reflect_ticks_left + _HZ - 1) // _HZ
        if self.pace != "normal":
            out["pace"] = self.pace
        return out or None

    async def send_chat(self, text: str) -> dict[str, Any]:
        cleaned = " ".join(text.split())
        if not cleaned:
            return {"status": "rejected", "reason": "empty_speech"}
        if not cleaned.isprintable():
            return {"status": "rejected", "reason": "speech_contains_control_char"}
        if len(cleaned.encode("utf-16-le")) > 320:
            return {"status": "rejected", "reason": "speech_too_long_max_160_chars"}
        async with self._chat_lock:
            frame = self.observer.latest
            if frame is None or frame.scope is None:
                return {"status": "rejected", "reason": "story_not_bound"}
            try:
                async with self.bridge.connect() as conn:
                    raw = await conn.observe()
                    curr, _ = self.observer.ingest(
                        raw,
                        game_pid=conn.game_pid,
                        menu_solo_authorized=bool(raw.get("menuSoloAuthorized")),
                    )
                    if curr.status == "transition":
                        return self._enqueue_speech(frame.scope, cleaned)
                    if curr.scope is None or curr.scope.key != frame.scope.key:
                        return {"status": "rejected", "reason": "story_changed"}
                    reply = await conn.request(
                        "chat_send",
                        chatStorySession=curr.scope.story_session,
                        epoch=curr.epoch,
                        replyTo=0,
                        text=cleaned,
                    )
                    speech = reply.get("speech") or {}
                    self._record_own_speech(curr.scope, curr.room, cleaned, speech)
                    return {
                        "status": "sent",
                        "id": speech.get("id"),
                        "speech": speech,
                        "storySession": curr.scope.story_session,
                    }
            except (OSError, TimeoutError):
                return self._enqueue_speech(frame.scope, cleaned)
            except ValueError as err:
                reason = str(err)
                if reason in _CHAT_RETRY_ERRORS:
                    return self._enqueue_speech(frame.scope, cleaned)
                return {"status": "rejected", "reason": reason}

    def _enqueue_speech(self, scope: ActorScope, text: str) -> dict[str, Any]:
        item = {"scopeKey": scope.key, "storySession": scope.story_session, "text": text}
        self._queued_speeches.append(item)
        if self._flush_task is None or self._flush_task.done():
            self._flush_task = asyncio.create_task(self._flush_queued_speeches())
        return {"status": "queued", "storySession": scope.story_session}

    async def _flush_queued_speeches(self) -> None:
        while self._queued_speeches:
            await asyncio.sleep(self.POLL_INTERVAL)
            async with self._chat_lock:
                if not self._queued_speeches:
                    return
                item = self._queued_speeches[0]
                try:
                    async with self.bridge.connect() as conn:
                        raw = await conn.observe()
                        curr, _ = self.observer.ingest(
                            raw,
                            game_pid=conn.game_pid,
                            menu_solo_authorized=bool(raw.get("menuSoloAuthorized")),
                        )
                        if curr.scope is None or curr.scope.key != item["scopeKey"]:
                            self._queued_speeches.pop(0)
                            continue
                        if curr.status == "transition":
                            continue
                        reply = await conn.request(
                            "chat_send",
                            chatStorySession=curr.scope.story_session,
                            epoch=curr.epoch,
                            replyTo=0,
                            text=item["text"],
                        )
                        self._record_own_speech(curr.scope, curr.room, item["text"], reply.get("speech") or {})
                        self._queued_speeches.pop(0)
                except (OSError, TimeoutError, ValueError):
                    continue

    async def wait_for_turn(self, *, wait_sec: float = 25.0) -> dict[str, Any]:
        """Single-connection serialized wait returning the next decision-worthy event or timeout."""
        if self._wait_lock.locked():
            return {"wake": "unavailable", "why": "wait_already_running", "handoff": False}

        async with self._wait_lock:
            deadline = monotonic() + max(0.0, min(60.0, float(wait_sec)))
            last_frame: FrameSnapshot | None = self.observer.latest

            while True:
                self.engine.changed.clear()
                sample = await self._sample_once()
                if sample is not None:
                    kind = sample["wake"]
                    if kind != "timeout":
                        if kind != "unavailable":
                            self.note_interaction()
                        return sample
                    last_frame = sample.get("frame")

                if monotonic() >= deadline:
                    return await self._build_timeout_result(last_frame)

                remaining = deadline - monotonic()
                try:
                    async with asyncio.timeout(min(self.POLL_INTERVAL, remaining)):
                        await self.engine.changed.wait()
                except TimeoutError:
                    pass

    async def _sample_once(self) -> dict[str, Any] | None:
        try:
            async with self.bridge.connect() as conn:
                raw = await conn.observe()
                active_id = self.engine.active_plan.plan_id if self.engine.active_plan else None
                frame, facts = self.observer.ingest(
                    raw,
                    game_pid=conn.game_pid,
                    menu_solo_authorized=bool(raw.get("menuSoloAuthorized")),
                    active_plan_id=active_id,
                )
                prev = self._prev_frame
                if frame.scope is not None and self._scope_key != frame.scope.key:
                    if self._scope_key is None:
                        self._scope_key = frame.scope.key
                    else:
                        self.reset_for_scope(frame.scope)
                        prev = None

                self.engine.observe_frame(frame)
                self._update_timers_and_watches(prev, frame, facts)
                self._prev_frame = frame

                # Autonomous idle survival runs independently of whether L2 read prior outcomes.
                await self.engine.maybe_run_autonomous_forage(frame)

                # Read incoming chat via modern chat_read.
                unread_chat = await self._read_unread_chat(conn, frame)

                # 1. Cycle settlement / 60s restraint prompt (highest priority for solo).
                if cycle_prompt := self.engine.check_cycle_offers(frame):
                    return {
                        "wake": cycle_prompt["kind"],
                        "why": "周期结算或受制等待确认" if cycle_prompt["kind"] == "cycle_settlement" else "已被生物持续控制满 60 秒，可继续等待或放弃本局",
                        "handoff": True,
                        "frame": frame,
                        "cycle_prompt": cycle_prompt,
                        "unread_chat": unread_chat,
                    }

                # 2. First ready body in this scope.
                if not self._ready_announced and frame.scope is not None and frame.is_ready and not frame.carried:
                    self._ready_announced = True
                    return {
                        "wake": "sandbox_ready" if frame.scope.mode == "sandbox" else "story_ready",
                        "why": "角色已就绪，可以开始行动",
                        "handoff": True,
                        "frame": frame,
                        "unread_chat": unread_chat,
                    }

                # 3. Completed or blocked plan outcome.
                if self.engine.pending_outcomes:
                    outcome: PlanOutcome = self.engine.pending_outcomes.popleft()
                    handoff = outcome.status in ("blocked", "interrupted", "succeeded") and not self.engine.busy
                    if outcome.status == "blocked":
                        where = f"（当前在 {outcome.room}）" if outcome.room else ""
                        wake, why = "plan_blocked", f"目标 {outcome.target or outcome.action} 受阻：{outcome.reason}{where}"
                    elif outcome.status == "interrupted":
                        where = f"（当前在 {outcome.room}）" if outcome.room else ""
                        wake, why = "plan_interrupted", f"目标 {outcome.target or outcome.action} 中断：{outcome.reason}{where}"
                    elif outcome.status == "cancelled":
                        wake, why = "plan_cancelled", f"目标 {outcome.target or outcome.action} 已取消"
                    else:
                        wake, why = "plan_done", f"目标 {outcome.target or outcome.action} 已完成（{outcome.reason}）"
                    return {
                        "wake": wake,
                        "why": why,
                        "handoff": handoff,
                        "frame": frame,
                        "outcome": outcome,
                        "unread_chat": unread_chat,
                    }

                # 4. Unread chat message from partner or spectator.
                if unread_chat:
                    await self._ack_chat(conn, frame, unread_chat)
                    return {
                        "wake": "chat",
                        "why": f"收到来自 {unread_chat[-1].get('speakerName') or '同伴'} 的新消息",
                        "handoff": False,
                        "frame": frame,
                        "unread_chat": unread_chat,
                    }

                # 5. First playable frame after stun/carry/defense recovery (never while defenseActive is still true).
                if frame.scope is not None and not self.engine.busy and not self.engine.is_paused and self.engine.state == "idle":
                    playable = (not frame.defense_active) and intent_selection_ready(frame.raw)
                    if not playable:
                        if frame.carried or frame.defense_active or frame.status == "stunned":
                            self._first_playable_pending = True
                    elif self._first_playable_pending:
                        self._first_playable_pending = False
                        return {
                            "wake": "first_playable",
                            "why": "身体已恢复可行动状态",
                            "handoff": True,
                            "frame": frame,
                            "unread_chat": (),
                        }

                # 6. Capture ended while ready.
                for fact in facts:
                    if fact.kind == "capture_ended":
                        return {
                            "wake": "capture_ended",
                            "why": fact.summary,
                            "handoff": not self.engine.busy and self.engine.state == "idle",
                            "frame": frame,
                            "unread_chat": (),
                        }

                # 7. Native follow pipe exit stall (80 ticks) or sustained follow_blocked (120 ticks).
                if notice := self._check_follow_pipe_stall(frame):
                    why = (
                        "跟随时在出口管道口阻塞超过 2 秒（仍保持跟随协议）"
                        if notice.get("reason") == "pipe_exit_stalled"
                        else "跟随时持续受阻超过 3 秒（仍保持跟随协议）"
                    )
                    return {
                        "wake": "follow_blocked",
                        "why": why,
                        "handoff": False,
                        "frame": frame,
                        "unread_chat": (),
                        "extra": {"followDetail": notice},
                    }

                # 7b. Newly visible danger or threat level escalation (deduplicated per creature/episode/rank).
                danger = frame.raw.get("danger")
                if not danger:
                    self._announced_danger = None
                elif danger.get("visible") is True and not frame.defense_active:
                    dkey = (danger.get("creatureId") or danger.get("creature"), danger.get("episode"))
                    drank = _danger_rank(danger.get("level"))
                    active_attack_target = (
                        self.engine.active_plan.payload.get("targetId")
                        if (
                            self.engine.active_plan is not None
                            and self.engine.active_plan.action == "attack"
                            and self.engine.state == "running"
                        )
                        else None
                    )
                    if active_attack_target is not None and danger.get("creatureId") == active_attack_target:
                        self._announced_danger = (dkey, drank)
                    elif (
                        self._announced_danger is None
                        or self._announced_danger[0] != dkey
                        or drank > self._announced_danger[1]
                    ):
                        self._announced_danger = (dkey, drank)
                        return {
                            "wake": "danger",
                            "why": f"视野内出现威胁：{danger.get('creature') or '捕食者'}（{danger.get('level') or 'watch'}）",
                            "handoff": not self.engine.busy and not self.engine.is_paused,
                            "frame": frame,
                            "unread_chat": (),
                        }

                # 7c. Blocker threat cleared from current view (may reopen a previously blocked route or fight).
                if cleared := self._check_blocker_cleared(frame, facts):
                    return cleared

                # 8. Watch triggers & reflection timer (only when safe and in camera).
                if hit_wake := self._check_due_reflection(frame):
                    return {
                        **hit_wake,
                        "frame": frame,
                        "unread_chat": (),
                    }

                return {"wake": "timeout", "frame": frame, "unread_chat": ()}
        except ValueError as err:
            reason = str(err)
            if reason in ("menu_actor_not_assigned", "menu_actor_assignment_changed"):
                return {"wake": "assignment_lost", "why": reason, "handoff": False, "frame": self.observer.latest}
            return {"wake": "unavailable", "why": reason, "handoff": False, "frame": self.observer.latest}
        except (OSError, TimeoutError):
            return None

    async def _build_timeout_result(self, last_frame: FrameSnapshot | None) -> dict[str, Any]:
        frame = last_frame or self.observer.latest
        if frame is None:
            return {
                "wake": "unavailable",
                "why": "current_frame_unavailable",
                "handoff": False,
                "frame": None,
                "unread_chat": (),
            }
        return {
            "wake": "timeout",
            "why": "等待期间无重要变化",
            "handoff": False,
            "frame": frame,
            "unread_chat": (),
        }

    async def _read_unread_chat(self, conn: Any, frame: FrameSnapshot) -> list[dict[str, Any]]:
        if frame.scope is None:
            return []
        raw = frame.raw
        if not (raw.get("unifiedChat") or raw.get("peers")):
            return []
        try:
            reply = await conn.request("chat_read", chatStorySession=frame.scope.story_session, after=0)
        except (OSError, TimeoutError, ValueError):
            return []
        messages = scoped_speech(reply.get("messages") or (), raw)
        self._chat_history = self._merge_chat_history(messages)
        incoming = incoming_speech(messages, raw)
        unread = [row for row in incoming if row["id"] not in self._delivered_chat_ids]
        for row in unread:
            self._delivered_chat_ids.add(row["id"])
        return unread

    async def _ack_chat(self, conn: Any, frame: FrameSnapshot, delivered_rows: list[dict[str, Any]]) -> None:
        if frame.scope is None or not delivered_rows:
            return
        max_id = max(row["id"] for row in delivered_rows if type(row.get("id")) is int)
        with suppress(OSError, TimeoutError, ValueError):
            await conn.request("chat_ack", chatStorySession=frame.scope.story_session, after=max_id)

    def _update_timers_and_watches(
        self,
        prev: FrameSnapshot | None,
        curr: FrameSnapshot,
        facts: list[WitnessedFact],
    ) -> None:
        if curr.scope is None:
            return
        if facts:
            self._fresh_experience = True
        if prev is not None and prev.scope == curr.scope and prev.is_ready and curr.is_ready and curr.tick > prev.tick:
            dt = curr.tick - prev.tick
            self._elapsed_ready_ticks += dt
            if self._reflect_ticks_left is not None:
                self._reflect_ticks_left = max(0, self._reflect_ticks_left - dt)

        if self.watch_names:
            for hit in self.watch_registry.check_all(self.watch_names, prev, curr, facts):
                self._pending_hits.setdefault(hit.name, hit)

    def _check_due_reflection(self, frame: FrameSnapshot) -> dict[str, Any] | None:
        if (
            frame.scope is None
            or not frame.is_ready
            or not frame.in_camera
            or not frame.selection_ready
            or any(frame.raw.get(k) for k in ("danger", "defenseActive", "carried", "capture", "rainCritical", "breathSurfacing"))
        ):
            return None

        reasons: list[str] = []
        triggered: list[dict[str, Any]] = []
        if self._pending_hits:
            for key, hit in list(self._pending_hits.items()):
                reasons.append(key)
                triggered.append(hit.to_dict())
                self.watch_names.discard(key)
            self._pending_hits.clear()

        if self._reflect_ticks_left == 0:
            reasons.append("reflect_after")
            self._reflect_ticks_left = None

        if self.pace in _QUIET_INTERVALS:
            threshold = _EXPERIENCE_INTERVALS[self.pace] if self._fresh_experience else _QUIET_INTERVALS[self.pace]
            if self._elapsed_ready_ticks >= threshold:
                reasons.append("reflect_on_experience" if self._fresh_experience else "free_reflection")

        if not reasons:
            return None
        self._elapsed_ready_ticks = 0
        self._fresh_experience = False
        why = "；".join(t["summary"] for t in triggered) if triggered else "到了预约思考或主动反思的时间"
        return {
            "wake": "reflection",
            "why": why,
            "handoff": False,
            "extra": {"reflection": {"reasons": reasons, **({"triggered": triggered} if triggered else {})}},
        }

    def _check_blocker_cleared(self, frame: FrameSnapshot, facts: list[WitnessedFact]) -> dict[str, Any] | None:
        blocker = self.engine.last_blocker
        if (
            blocker is None
            or self.engine.busy
            or self.engine.is_paused
            or not frame.is_ready
            or not frame.in_camera
            or blocker.get("room") != frame.room
        ):
            return None
        sig = (blocker.get("planId"), frame.room, frame.epoch)
        if sig == self._announced_cleared_blocker:
            return None
        target_id = blocker.get("targetId")
        target_name = str(blocker.get("target") or "").strip().lower()
        for fact in facts:
            if fact.kind != "sight_vanished":
                continue
            gone_ids = set(fact.data.get("creatureIds") or ())
            gone_names = {str(c.get("creature") or "").lower() for c in fact.data.get("creatures") or ()}
            id_hit = bool(target_id and target_id in gone_ids)
            name_hit = bool(blocker.get("action") == "attack" and target_name and target_name in gone_names)
            if id_hit or name_hit:
                self._announced_cleared_blocker = sig
                return {
                    "wake": "situation_changed",
                    "why": f"原受阻目标已离开视野：{fact.summary}",
                    "handoff": True,
                    "frame": frame,
                    "unread_chat": (),
                }
        return None

    def matches_active_see_watch(self, prev: FrameSnapshot | None, curr: FrameSnapshot, facts: list[WitnessedFact]) -> bool:
        see_names = [n for n in self.watch_names if n.startswith("see:")]
        if not see_names:
            return False
        return bool(self.watch_registry.check_all(see_names, prev, curr, facts))

    def _check_follow_pipe_stall(self, frame: FrameSnapshot) -> dict[str, Any] | None:
        raw = frame.raw
        if frame.intent != "follow" or not frame.room:
            self._follow_blocked_since = None
            self._follow_blocked_announced = None
            return None
        if frame.is_ready and not frame.defense_active and raw.get("navigation") == "follow_blocked":
            if (
                self._follow_blocked_since is None
                or self._follow_blocked_since[:2] != (frame.room, frame.epoch)
            ):
                self._follow_blocked_since = (frame.room, frame.epoch, frame.tick)
            start_tick = self._follow_blocked_since[2]
            if (
                type(frame.tick) is int
                and frame.tick - start_tick >= 120
                and self._follow_blocked_announced != self._follow_blocked_since
            ):
                self._follow_blocked_announced = self._follow_blocked_since
                return {
                    "reason": "follow_blocked",
                    "room": frame.room,
                    "ticksBlocked": frame.tick - start_tick,
                }
        else:
            self._follow_blocked_since = None
            self._follow_blocked_announced = None

        if not frame.selection_ready:
            return None
        nav = raw.get("primitiveNavigation") or {}
        arrival = nav.get("arrival") or {}
        if (
            nav.get("source") != "follow"
            or nav.get("kind") != "CrawlCorridor"
            or nav.get("status") != "blocked"
            or nav.get("reason") != "primitive_timeout"
            or arrival != raw.get("ownArrival")
        ):
            return None
        start = arrival.get("tick")
        if type(start) is not int or frame.tick - start < 80:
            return None
        if self._last_pipe_notice_tick is not None and start <= self._last_pipe_notice_tick:
            return None
        self._last_pipe_notice_tick = start
        return {
            "reason": "pipe_exit_stalled",
            "mouth": [arrival.get("tileX"), arrival.get("tileY")],
            "ticksSinceArrival": frame.tick - start,
        }

    async def close(self) -> None:
        if self._flush_task is not None and not self._flush_task.done():
            self._flush_task.cancel()
            with suppress(asyncio.CancelledError):
                await self._flush_task
            self._flush_task = None
