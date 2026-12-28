"""ActorRuntime: explicit composition root for L1/L2 with zero module-level globals."""

from __future__ import annotations

from collections import Counter
from time import monotonic
import asyncio
from typing import Any
from uuid import uuid4

from equipment import loose_equipment
from slugchat.presenter.story_view import StoryPresenter, default_look_registry
from slugchat.registries import (
    FactExtractorRegistry,
    LookTopicRegistry,
    SkillRegistry,
    WatchRuleRegistry,
)
from slugchat.runtime.attention import AttentionScheduler, default_watch_registry
from slugchat.runtime.catalog import ChoiceCatalog
from slugchat.runtime.intent_engine import IntentEngine
from slugchat.skills import default_skill_registry
from slugchat.skills.manual_move import ManualMoveRunner
from slugchat.skills.pickup import has_free_hand, item_combat_role
from slugchat.state.facts import default_fact_registry
from slugchat.state.observer import WorldObserver
from slugchat.transport.bridge import BridgeClient
from slugchat.transport.hud import HudPublisher
from slugchat.transport.seat import SeatManager
from slugchat.types import ActionRequest, FrameSnapshot
from support_graph import native_plan
from tactical_preferences import (
    ADVANCED_TACTICS,
    TACTICAL_PREFERENCES,
    ActorProfileStore,
    StanceRegistry,
    UNCHANGED,
    effective_tactics,
    encounter_active,
    profile_identity,
    setting_error,
)
from threat_state import emergency_danger


class ActorRuntime:
    """Single-instance runtime assembling transport, observer, intent engine, attention, and presenter."""

    def __init__(
        self,
        *,
        port: int | None = None,
        menu_required: bool = True,
        autonomous_survival: bool = True,
        skill_registry: SkillRegistry | None = None,
        fact_registry: FactExtractorRegistry | None = None,
        watch_registry: WatchRuleRegistry | None = None,
        look_registry: LookTopicRegistry | None = None,
        journeys_dir: Any = None,
        enable_hud: bool = False,
    ) -> None:
        self.debug_session = uuid4().hex
        self.skills = skill_registry or default_skill_registry()
        self.facts = fact_registry or default_fact_registry()
        self.watches = watch_registry or default_watch_registry()
        self.looks = look_registry or default_look_registry()

        self.observer = WorldObserver(fact_registry=self.facts, journeys_dir=journeys_dir)
        self.catalog = ChoiceCatalog(self.skills)
        self.profiles = ActorProfileStore()
        self.hud = HudPublisher() if enable_hud else None

        self.seat = SeatManager(
            port=port,
            menu_required=menu_required,
            on_seat_change=self._on_seat_change,
            on_bound=self._on_bound,
        )
        self.bridge = BridgeClient(
            port=port,
            debug_session=self.debug_session,
            seat_provider=self.seat,
            on_motion_command=self._on_motion_command,
        )
        self.seat.attach_bridge(self.bridge, self.debug_session)

        self.engine = IntentEngine(
            bridge=self.bridge,
            observer=self.observer,
            skills=self.skills,
            catalog=self.catalog,
            autonomous_survival=autonomous_survival,
        )
        self.attention = AttentionScheduler(
            bridge=self.bridge,
            observer=self.observer,
            engine=self.engine,
            watch_registry=self.watches,
        )
        self.engine.check_see_watch = self.attention.matches_active_see_watch
        self.presenter = StoryPresenter()
        self.manual_runner = ManualMoveRunner(
            bridge=self.bridge,
            observer=self.observer,
            engine=self.engine,
        )
        self._last_delivered_fingerprint: tuple[Any, ...] | None = None
        self._last_scene_id: str | None = None
        self._last_saw_room_key: tuple[Any, ...] | None = None
        self._last_tactics_restore_at: float = 0.0
        self._last_tactics_scope: tuple[Any, ...] | None = None

    def _reset_delivery_cache(self) -> None:
        self._last_delivered_fingerprint = None
        self._last_scene_id = None
        self._last_saw_room_key = None
        self._last_tactics_restore_at = 0.0
        self._last_tactics_scope = None

    def _room_saw_summary(self, frame: FrameSnapshot | None) -> list[str] | None:
        if frame is None or frame.scope is None or not frame.is_ready or not frame.in_camera:
            return None
        key = (frame.scope.key, frame.room, frame.epoch)
        if key == self._last_saw_room_key:
            return None
        counts: Counter[str] = Counter()
        for mark in (frame.raw.get("habitat") or {}).get("visible") or ():
            if not isinstance(mark, dict):
                continue
            kind = mark.get("kind")
            if kind == "food":
                label = str(mark.get("foodCreatureType") or mark.get("itemType") or "Food")
                counts[label] += 1
            elif kind == "item" and (
                mark.get("equipmentPickable") is True or mark.get("itemType") in ("Spear", "Rock")
            ):
                label = str(mark.get("itemType") or "Item")
                counts[label] += 1
        if not counts:
            return None
        return [f"{name} x{n}" for name, n in counts.most_common(6)]

    def _blocked_affordance_hints(self, frame: FrameSnapshot | None) -> list[str] | None:
        if (
            frame is None
            or frame.scope is None
            or not frame.is_ready
            or not frame.in_camera
            or frame.carried
            or frame.defense_active
            or has_free_hand(frame)
        ):
            return None
        raw = frame.raw
        labels: list[str] = []
        seen: set[str] = set()
        for mark in loose_equipment(raw):
            role = item_combat_role(mark, held=False)
            item_type = str(mark.get("itemType") or "")
            if role not in ("hunt", "deter") and item_type not in ("DataPearl", "Lantern"):
                continue
            reachable = (
                mark.get("reachable") is True
                or raw.get("itemPickupCandidate") == mark.get("itemId")
                or native_plan(raw, mark) is not None
            )
            if not reachable:
                continue
            label = item_type or str(role)
            if label and label not in seen:
                seen.add(label)
                labels.append(label)
        if frame.food_needed is not None and frame.food < frame.food_needed:
            for mark in (raw.get("habitat") or {}).get("visible") or ():
                if not isinstance(mark, dict) or mark.get("kind") != "food":
                    continue
                if mark.get("reachable") is True or raw.get("foodPickupCandidate") == mark.get("itemId"):
                    label = str(mark.get("foodCreatureType") or mark.get("itemType") or "Food")
                    if label not in seen:
                        seen.add(label)
                        labels.append(label)
        if not labels:
            return None
        return [f"附近有 {'、'.join(labels[:3])}，但双手已满（可用 drop 腾手）"]

    def _is_rain_urgent(self, frame: FrameSnapshot | None) -> bool:
        if frame is None or not frame.is_ready:
            return False
        planner = self.observer.ensure_planner(frame)
        if planner is None:
            return False
        return bool(planner.return_budget(frame.raw).urgent)

    async def _maybe_restore_saved_tactics(self, frame: FrameSnapshot | None) -> FrameSnapshot | None:
        if (
            frame is None
            or frame.scope is None
            or not frame.is_ready
            or frame.carried
            or emergency_danger(frame.raw)
            or encounter_active(frame.raw)
        ):
            return frame
        if frame.scope.key != self._last_tactics_scope:
            self._last_tactics_restore_at = 0.0
            self._last_tactics_scope = frame.scope.key
        identity = profile_identity(frame.scope.actor)
        if not identity.persistent or self.profiles.matches(frame.raw, identity):
            return frame
        now = monotonic()
        if self._last_tactics_restore_at and now - self._last_tactics_restore_at < 5.0:
            return frame
        self._last_tactics_restore_at = now
        try:
            async with self.profiles.lock, self.bridge.connect() as conn:
                fresh_raw = await self.profiles.apply_saved_profile(conn, frame.raw, identity)
                if isinstance(fresh_raw, dict) and fresh_raw is not frame.raw:
                    refreshed, _ = self.observer.ingest(
                        fresh_raw,
                        game_pid=conn.game_pid,
                        menu_solo_authorized=bool(fresh_raw.get("menuSoloAuthorized")),
                        active_plan_id=self.engine.active_plan.plan_id if self.engine.active_plan else None,
                    )
                    return refreshed
        except (OSError, TimeoutError, ValueError):
            return frame
        return frame

    def _view_fingerprint(
        self,
        frame: FrameSnapshot | None,
        *,
        plan_progress: list[str],
        mind: dict[str, Any] | None,
    ) -> tuple[Any, ...] | None:
        if frame is None or frame.scope is None:
            return None
        rain_bucket = (
            None
            if frame.rain_sec is None
            else (int(frame.rain_sec // 15) if frame.rain_sec <= 60 else int(frame.rain_sec // 60))
        )
        danger = frame.raw.get("danger") or {}
        danger_sig = (danger.get("creature"), danger.get("level"), danger.get("blocksRoute")) if danger else None
        ap = self.engine.active_plan
        plan_sig = (ap.plan_id, ap.action, ap.target, ap.status, ap.phase) if ap is not None else None
        mind_sig = tuple(
            (k, tuple(v) if isinstance(v, list) else v)
            for k, v in sorted((mind or {}).items())
        )
        return (
            frame.scope.key,
            frame.stamp,
            frame.food,
            frame.food_needed,
            frame.food_max,
            tuple((h.get("itemId"), h.get("creatureType") or h.get("itemType")) for h in frame.hands),
            frame.controller,
            frame.intent,
            frame.partner_visible,
            frame.carried,
            frame.in_camera,
            danger_sig,
            bool(frame.raw.get("rainCritical")),
            rain_bucket,
            self.engine.state,
            self.engine.busy,
            self.engine.is_paused,
            plan_sig,
            tuple(plan_progress),
            mind_sig,
            tuple(self._blocked_affordance_hints(frame) or ()),
        )

    def _record_delivery(
        self,
        frame: FrameSnapshot | None,
        scene_id: str,
        *,
        plan_progress: list[str],
        mind: dict[str, Any] | None,
    ) -> None:
        fp = self._view_fingerprint(frame, plan_progress=plan_progress, mind=mind)
        self._last_delivered_fingerprint = fp
        self._last_scene_id = scene_id if fp is not None else None
        if frame is not None and frame.scope is not None and frame.is_ready and frame.in_camera:
            self._last_saw_room_key = (frame.scope.key, frame.room, frame.epoch)

    def start(self) -> None:
        if self.hud is not None:
            self.hud.start(self.bridge, self.engine.presence_payload)

    def _on_motion_command(
        self,
        raw: dict[str, Any],
        op: str,
        fields: dict[str, Any],
        action_id: int | None,
        rejected: str | None,
    ) -> None:
        plan_id = self.engine.active_plan.plan_id if self.engine.active_plan else None
        self.observer.record_command(raw, op, fields, action_id, rejected=rejected, plan_id=plan_id)

    async def _on_seat_change(self, assignment: Any, previous: Any, transient: bool) -> None:
        if self.hud is not None:
            self.hud.on_seat_change(assignment, previous)
            self.hud.end_thinking()
        if not transient or assignment is None:
            await self.engine.close()
            self.observer.reset()
            self.attention.reset_for_scope(None)
            self.manual_runner.reset()
            self._reset_delivery_cache()

    def _on_bound(self) -> None:
        self.engine.changed.set()

    async def session_action(
        self,
        *,
        action: str,
        display_name: str = "Slugchat",
        profile: str | None = None,
    ) -> dict[str, Any]:
        if action == "join":
            return await self.seat.join(display_name, profile, auto_bind_p1=True)
        if action == "leave":
            if self.hud is not None:
                self.hud.end_thinking()
            await self.engine.close()
            self.observer.reset()
            self.attention.reset_for_scope(None)
            self.manual_runner.reset()
            self._reset_delivery_cache()
            await self.bridge.close_anchor()
            return await self.seat.leave()
        if action == "status":
            menu = self.seat.menu_status
            return await self.seat.status(probe_bridge=menu.get("status") == "assigned")
        return {"status": "rejected", "reason": f"unknown_session_action:{action}"}

    async def play(
        self,
        *,
        do: str | dict[str, Any] | None = None,
        say: str | None = None,
        wait_sec: float = 25.0,
        until: list[str] | None = None,
        note: str | None = None,
        reflect_after: int | None = None,
        pace: str | None = None,
        confirm: str | None = None,
        summary: str | None = None,
    ) -> dict[str, Any]:
        """Single Galgame turn: 1) validate mind & `do` -> 2) commit mind & `say` -> 3) optionally wait."""
        if self.hud is not None:
            self.hud.end_thinking()
        parsed_mind, mind_err = self.attention.validate_mind(
            note=note,
            clear_note=(note == ""),
            until=until,
            reflect_after_sec=reflect_after,
            pace=pace,
        )
        if mind_err is not None:
            return {"status": "rejected", "reason": mind_err}

        receipt: dict[str, Any] = {}
        if do is not None:
            req = self._parse_action(do, confirm=confirm, summary=summary)
            if isinstance(req, str):
                return {"status": "rejected", "reason": req}
            action_res = await self.engine.submit(req, messages=tuple(self.attention.chat_history))
            receipt["action"] = action_res
            if action_res.get("status") == "rejected":
                # Atomic short-circuit on rejection: do NOT mutate mind, speak, or wait.
                frame = self.observer.latest
                scene_id, options = self._build_options(frame)
                since, omitted = self.attention.observer.ledger.peek_since()
                plan_id = self.engine.active_plan.plan_id if self.engine.active_plan else None
                plan_progress = self.observer.ledger.plan_progress(plan_id)
                mind_summary = self.attention.mind_summary()
                envelope = self.presenter.present(
                    wake="action_rejected",
                    why=f"行动请求被拒绝：{action_res.get('reason')}",
                    handoff=True,
                    frame=frame,
                    scene_id=scene_id,
                    options=options,
                    active_plan=self.engine.active_plan,
                    outcome=None,
                    since=since,
                    since_omitted=omitted,
                    unread_chat=[],
                    plan_progress=plan_progress,
                    receipt=receipt,
                    mind=mind_summary,
                    rain_urgent=self._is_rain_urgent(frame),
                    hints=self._blocked_affordance_hints(frame),
                )
                self._record_delivery(frame, scene_id, plan_progress=plan_progress, mind=mind_summary)
                if self.hud is not None:
                    self.hud.begin_thinking(frame, dialogue=False)
                return envelope.to_dict()

        if parsed_mind:
            self.attention.apply_mind(parsed_mind)

        if say is not None:
            receipt["speech"] = await self.attention.send_chat(say)

        if receipt:
            self.attention.note_interaction()

        if wait_sec <= 0:
            frame = self.observer.latest
            if frame is None and self.seat.enabled and self.seat.assignment is not None:
                try:
                    raw, pid = await self.bridge.observe_raw()
                    frame, _ = self.observer.ingest(
                        raw,
                        game_pid=pid,
                        menu_solo_authorized=bool(raw.get("menuSoloAuthorized")),
                    )
                except (OSError, TimeoutError, ValueError):
                    frame = self.observer.latest
            frame = await self._maybe_restore_saved_tactics(frame)
            scene_id, options = self._build_options(frame)
            since, omitted = self.observer.ledger.peek_since()
            plan_id = self.engine.active_plan.plan_id if self.engine.active_plan else None
            plan_progress = self.observer.ledger.plan_progress(plan_id)
            mind_summary = self.attention.mind_summary()
            envelope = self.presenter.present(
                wake="turn_applied",
                why="已暂停；发送 resume 恢复原计划，或发送 cancel 清空旧计划" if self.engine.is_paused else "已执行本回合操作",
                handoff=not self.engine.busy and not self.engine.is_paused,
                frame=frame,
                scene_id=scene_id,
                options=options,
                active_plan=self.engine.active_plan,
                outcome=None,
                since=since,
                since_omitted=omitted,
                unread_chat=[],
                plan_progress=plan_progress,
                receipt=receipt or None,
                mind=mind_summary,
                rain_urgent=self._is_rain_urgent(frame),
                saw=self._room_saw_summary(frame),
                hints=self._blocked_affordance_hints(frame),
            )
            self._record_delivery(frame, scene_id, plan_progress=plan_progress, mind=mind_summary)
            return envelope.to_dict()

        turn = await self.attention.wait_for_turn(wait_sec=wait_sec)
        frame = turn.get("frame")
        frame = await self._maybe_restore_saved_tactics(frame)
        outcome = turn.get("outcome")
        unread_chat = list(turn.get("unread_chat") or ())
        progress_id = outcome.plan_id if outcome is not None else (
            self.engine.active_plan.plan_id if self.engine.active_plan else None
        )
        plan_progress = self.observer.ledger.plan_progress(progress_id)
        mind_summary = self.attention.mind_summary()
        fp = self._view_fingerprint(frame, plan_progress=plan_progress, mind=mind_summary)
        peek_since, peek_omitted = self.observer.ledger.peek_since()

        if (
            turn["wake"] == "timeout"
            and not receipt
            and outcome is None
            and not peek_since
            and not peek_omitted
            and not unread_chat
            and turn.get("cycle_prompt") is None
            and not turn.get("extra")
            and frame is not None
            and fp is not None
            and fp == self._last_delivered_fingerprint
            and self._last_scene_id is not None
            and self.catalog.refresh(self._last_scene_id, frame)
        ):
            return self.presenter.present_unchanged_timeout(
                handoff=bool(turn.get("handoff")),
                scene_id=self._last_scene_id,
                active_plan=self.engine.active_plan,
                plan_progress=plan_progress,
            )

        scene_id, options = self._build_options(frame)

        # Two-phase commit: consume `since` only when building the final delivered envelope.
        since, omitted = self.observer.ledger.consume_since()
        envelope = self.presenter.present(
            wake=turn["wake"],
            why=turn["why"],
            handoff=bool(turn.get("handoff")),
            frame=frame,
            scene_id=scene_id,
            options=options,
            active_plan=self.engine.active_plan,
            outcome=outcome,
            since=since,
            since_omitted=omitted,
            unread_chat=unread_chat,
            plan_progress=plan_progress,
            receipt=receipt or None,
            cycle_prompt=turn.get("cycle_prompt"),
            mind=mind_summary,
            extra=turn.get("extra"),
            rain_urgent=self._is_rain_urgent(frame),
            saw=self._room_saw_summary(frame),
            hints=self._blocked_affordance_hints(frame),
        )
        self._record_delivery(frame, scene_id, plan_progress=plan_progress, mind=mind_summary)
        if self.hud is not None and frame is not None and (turn["wake"] not in ("timeout", "unavailable") or turn.get("handoff")):
            self.hud.begin_thinking(frame, dialogue=(turn["wake"] == "chat"))
        return envelope.to_dict()

    def _parse_action(
        self,
        do: str | dict[str, Any],
        *,
        confirm: str | None = None,
        summary: str | None = None,
    ) -> ActionRequest | str:
        if isinstance(do, str):
            text = do.strip()
            if not text:
                return "empty_action"
            if ":" in text and " " not in text:
                return ActionRequest(option_id=text, confirm=confirm, summary=summary)
            if " " in text:
                head, tail = text.split(None, 1)
                if self.skills.for_action(head) is not None:
                    return ActionRequest(action=head, target=tail.strip() or None, confirm=confirm, summary=summary)
            return ActionRequest(action=text, confirm=confirm, summary=summary)
        if isinstance(do, dict):
            option_id = do.get("id") or do.get("option_id")
            action = do.get("action")
            target = do.get("target")
            params = {
                k: v
                for k, v in do.items()
                if k not in ("id", "option_id", "action", "target", "confirm", "summary")
            }
            return ActionRequest(
                option_id=option_id,
                action=action,
                target=target,
                params=params,
                confirm=do.get("confirm") or confirm,
                summary=do.get("summary") or summary,
            )
        return "invalid_do_argument"

    def _build_options(self, frame: FrameSnapshot | None) -> tuple[str, list[Any]]:
        if frame is None:
            return "s0", []
        allow = not self.engine.busy and not self.engine.is_paused
        ctx = self.engine.make_context(frame, messages=tuple(self.attention.chat_history))
        return self.catalog.build(
            ctx,
            allow_options=allow,
            prioritize_shelter=self._is_rain_urgent(frame),
        )

    async def look(self, what: str = "self") -> dict[str, Any]:
        """Strictly read-only inspection via LookTopicRegistry; zero side effects."""
        frame = self.observer.latest
        if self.seat.enabled and self.seat.assignment is not None:
            try:
                raw, pid = await self.bridge.observe_raw(peek=True)
                frame = self.observer.normalize(
                    raw,
                    game_pid=pid,
                    menu_solo_authorized=bool(raw.get("menuSoloAuthorized")),
                )
            except (OSError, TimeoutError, ValueError):
                pass
        return self.looks.read(what, self, frame)

    async def set_tactics(
        self,
        *,
        stance: str | None = None,
        rescue: bool | None = None,
        preference: str | None = None,
        courage: int | None = None,
        retreat_bias: str | None = None,
        loadout: str | None = None,
        item_values: Any = UNCHANGED,
    ) -> dict[str, Any]:
        edits = {
            k: v
            for k, v in (
                ("stance", stance),
                ("preference", preference),
                ("courage", courage),
                ("retreat_bias", retreat_bias),
                ("loadout", loadout),
                ("rescue", rescue),
            )
            if v is not None
        }
        if not edits and item_values is UNCHANGED:
            return {"status": "rejected", "reason": "no_tactical_change"}
        for key, value in edits.items():
            if reason := setting_error(key, value):
                return {"status": "rejected", "reason": reason}
        if stance is not None:
            edits = {**StanceRegistry[stance].settings(), **edits}

        async with self.engine.settlement_lock, self.profiles.lock, self.bridge.connect() as conn:
            raw = await conn.observe()
            frame, _ = self.observer.ingest(
                raw,
                game_pid=conn.game_pid,
                menu_solo_authorized=bool(raw.get("menuSoloAuthorized")),
            )
            if frame.scope is None:
                return {"status": "rejected", "reason": "story_not_bound"}
            identity = profile_identity(frame.scope.actor)
            if edits and not frame.is_ready:
                return {"status": "rejected", "reason": "stale_observation"}
            configurable = frame.raw.get("tacticalConfigSupported") is True
            advanced = bool(ADVANCED_TACTICS.intersection(edits))
            if advanced and not configurable:
                return {"status": "rejected", "reason": "tactical_config_unavailable"}
            in_danger = encounter_active(frame.raw) if configurable else emergency_danger(frame.raw)
            hot_rescue = in_danger and edits.get("rescue") is True
            if in_danger and (advanced or preference is not None) and not hot_rescue:
                return {"status": "rejected", "reason": "danger_active"}
            if "preference" in edits and frame.raw.get("tacticalPreference") not in TACTICAL_PREFERENCES:
                return {"status": "rejected", "reason": "tactical_preference_unavailable"}
            try:
                saved = self.profiles.write(identity, item_values=item_values, **edits)
            except (ValueError, OverflowError):
                return {"status": "rejected", "reason": "invalid_item_values"}
            if not saved:
                return {"status": "rejected", "reason": "actor_profile_write_failed"}

            result: dict[str, Any] = {"status": "accepted", "saved": identity.persistent}
            if not identity.persistent:
                result.update(ephemeral=True, nativeApplied=True)
            if item_values is not UNCHANGED:
                result["itemValueOverrides"] = self.profiles.profile(identity).get("item_value_overrides")
            fresh = frame.raw
            if edits:
                native_errors: list[str] = []
                try:
                    observed = await self.profiles.apply_saved_profile(
                        conn,
                        frame.raw,
                        identity,
                        courage_during_encounter=(edits.keys() == {"courage"}),
                        native_errors=native_errors,
                    )
                except (ValueError, OSError, TimeoutError) as err:
                    result["nativeApplied"] = False
                    result["nativeError"] = native_errors[0] if native_errors else str(err)
                else:
                    fresh = observed
                    result["nativeApplied"] = self.profiles.matches(observed, identity)
                    if native_errors:
                        result["nativeError"] = native_errors[0]
            if configurable:
                result["effective"] = effective_tactics(fresh)
            return result

    async def manual_move(
        self,
        *,
        plan_id: str,
        steps: list[Any],
        success: Any = None,
        previous_attempt: str | None = None,
        expected_start: Any = None,
    ) -> dict[str, Any]:
        return await self.manual_runner.run(
            plan_id=plan_id,
            steps=steps,
            success=success,
            previous_attempt=previous_attempt,
            expected_start=expected_start,
        )

    async def close(self) -> None:
        await self.attention.close()
        await self.engine.close()
        await self.bridge.close_anchor()
        self.bridge.close_open_connections()
        await self.seat.close()
        if self.hud is not None:
            await self.hud.close()
