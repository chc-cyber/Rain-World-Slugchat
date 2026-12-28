"""Single-owner IntentEngine state machine with non-blocking autonomous continuation."""

from __future__ import annotations

import asyncio
from collections import deque
from contextlib import suppress
from dataclasses import dataclass, field, replace
from time import monotonic
from typing import Any
from uuid import uuid4

from companion_context import solo_goal_profile
from context.actor_commitment import FollowCommitment, food_gap
from context.executor_feedback import ExecutorFeedback
from coop_intents import COOP_INTENTS, release_agreement
from equipment import food_hand_budget
from forage_controller import ForageController
from forage_strategy import ForageStrategy
from journey_memory import story_identity
from motion_lease import release_motion
from slugchat.registries import SkillRegistry
from slugchat.runtime.catalog import ChoiceCatalog
from slugchat.runtime.handoff import (
    intent_selection_ready,
    manual_frame,
    native_owns_motion,
    recover_after_defense,
    sandbox_pause_baseline,
    witness_stop,
)
from slugchat.state.observer import WorldObserver
from slugchat.types import (
    ActionOption,
    ActionRequest,
    ActorScope,
    FrameSnapshot,
    PlanOutcome,
    ValidatedPlan,
)
from threat_state import emergency_danger


@dataclass
class SkillContext:
    """Explicit execution/validation context passed to registered skills."""

    observer: WorldObserver
    frame: FrameSnapshot
    conn: Any | None = None
    engine: IntentEngine | None = None
    forage_controller: ForageController = field(default_factory=ForageController)
    feedback: ExecutorFeedback = field(default_factory=ExecutorFeedback)
    visited_frontiers: dict[Any, Any] = field(default_factory=dict)
    messages: tuple[dict[str, Any], ...] = ()
    autonomous_survival: bool = True
    check_see_watch: Any = None

    def with_frame(self, frame: FrameSnapshot) -> SkillContext:
        return replace(self, frame=frame)


def _matches_native_resume(
    raw: dict[str, Any],
    identity: list[Any],
    request: dict[str, Any],
    receipt: dict[str, Any],
) -> bool:
    previous = request["previousStorySession"]
    return (
        receipt.get("status") == "resumed"
        and receipt.get("id") == request["id"]
        and receipt.get("previousStorySession") == previous
        and receipt.get("storySession") == previous + 1
        and raw.get("storySession") == previous + 1
        and raw.get("slot") == 1
        and receipt.get("previousCycle") == request["previousCycle"]
        and receipt.get("cycle") == request["expectedCycle"]
        and solo_goal_profile(raw) == identity
        and (
            raw.get("status") != "ready"
            or (
                story_identity(raw) == identity
                and (raw.get("habitat") or {}).get("cycle") == receipt["cycle"]
            )
        )
    )


class IntentEngine:
    """Single owner of active plans, pauses, local continuation, and solo cycle tickets."""

    def __init__(
        self,
        *,
        bridge: Any,
        observer: WorldObserver,
        skills: SkillRegistry,
        catalog: ChoiceCatalog,
        autonomous_survival: bool = True,
    ) -> None:
        self.bridge = bridge
        self.observer = observer
        self.skills = skills
        self.catalog = catalog
        self.autonomous_survival = autonomous_survival
        self.check_see_watch: Any = None

        self.forage_controller = ForageController()
        self.feedback = ExecutorFeedback()
        self.visited_frontiers: dict[Any, Any] = {}
        self.settlement_lock = asyncio.Lock()
        self.changed = asyncio.Event()

        self.state: str = "idle"  # idle | running | native_coop | defense_paused | paused | settling
        self.active_plan: ValidatedPlan | None = None
        self.pause_state: dict[str, Any] | None = None
        self.resume_snapshot: ActionRequest | None = None
        self.forage_strategy: ForageStrategy | None = None
        self.follow_commitment: FollowCommitment | None = None

        self.last_outcome: PlanOutcome | None = None
        self.last_blocker: dict[str, Any] | None = None
        self.pending_outcomes: deque[PlanOutcome] = deque(maxlen=16)
        self.pending_continuations: deque[dict[str, Any]] = deque(maxlen=8)
        self.pending_detours: deque[dict[str, Any]] = deque(maxlen=8)

        self._worker_task: asyncio.Task[None] | None = None
        self._idle_retry_at: float = 0.0
        self._idle_hands_exhausted_key: tuple[Any, ...] | None = None
        self._last_autonomous_failure_sig: tuple[Any, ...] | None = None

        # Solo cycle continuation / 60s restraint abandon tokens.
        self._cycle_token: tuple[str, tuple[Any, ...]] | None = None
        self._restraint_token: tuple[str, tuple[Any, ...]] | None = None
        self._restraint_seen_key: tuple[Any, ...] | None = None
        self.cycle_lifecycle: dict[str, Any] | None = None
        self._resume_task: asyncio.Task[None] | None = None
        self._resume_conn_stack: Any = None
        self._resume_conn: Any = None

    @property
    def busy(self) -> bool:
        return (
            self.state in ("running", "defense_paused", "settling")
            or (self._worker_task is not None and not self._worker_task.done())
            or (self.cycle_lifecycle or {}).get("status") == "continuing"
        )

    @property
    def is_paused(self) -> bool:
        return self.state == "paused" and self.pause_state is not None

    def make_context(
        self,
        frame: FrameSnapshot,
        *,
        conn: Any = None,
        messages: tuple[dict[str, Any], ...] = (),
    ) -> SkillContext:
        return SkillContext(
            observer=self.observer,
            frame=frame,
            conn=conn,
            engine=self,
            forage_controller=self.forage_controller,
            feedback=self.feedback,
            visited_frontiers=self.visited_frontiers,
            messages=messages,
            autonomous_survival=self.autonomous_survival,
            check_see_watch=self.check_see_watch,
        )

    def _signal(self) -> None:
        self.changed.set()

    def observe_frame(self, frame: FrameSnapshot, role_scope: Any = None) -> None:
        """Keep native coop, commitment, and cycle token states consistent with current frame."""
        self.feedback.observe(frame.raw)
        if self.follow_commitment is not None:
            self.follow_commitment.observe(frame.raw, role_scope)
            if not self.follow_commitment.active:
                self.follow_commitment = None

        if self.state == "native_coop":
            intent = frame.intent
            meeting = (frame.raw.get("rendezvous") or {}).get("status")
            if intent not in COOP_INTENTS and meeting not in ("proposed", "active"):
                self.state = "idle"
                self.active_plan = None

        if (
            self.active_plan is not None
            and self.active_plan.control_mode == "l1_worker"
            and self._worker_task is None
            and self.state == "idle"
        ):
            self.active_plan = None

        if frame.status in ("dead", "death_screen", "sleep_screen", "dream_screen", "tip_screen"):
            if self.state == "native_coop":
                self.state = "idle"
                self.active_plan = None

    def presence_payload(self) -> dict[str, Any]:
        frame = self.observer.latest
        if frame is None or frame.scope is None:
            return {}
        phase = "paused" if self.is_paused else "active" if (self.busy or self.state == "native_coop") else "waiting"
        payload: dict[str, Any] = {
            "target": frame.scope.slot,
            "actorExecutorState": phase,
            "actorExecutorStorySession": frame.scope.story_session,
            "actorExecutorEpoch": frame.epoch,
            "actorExecutorTick": frame.tick,
        }
        if self.is_paused and self.pause_state is not None:
            payload["actorExecutorIntent"] = {
                "intentKind": "pause",
                "target": None,
                "goalStatus": self.pause_state["status"],
                "reason": self.pause_state.get("reason"),
            }
        elif self.active_plan is not None:
            payload["actorExecutorIntent"] = {
                "intentKind": self.active_plan.action,
                "target": self.active_plan.target,
                "goalStatus": self.active_plan.status,
                "reason": None,
            }
        return payload

    def check_cycle_offers(self, frame: FrameSnapshot, *, resync: bool = False) -> dict[str, Any] | None:
        """Issue or surface explicit one-shot cycle settlement or 60s restraint prompts."""
        raw = frame.raw
        # Interrupted cycle notice.
        lifecycle = self.cycle_lifecycle or {}
        if lifecycle.get("status") == "interrupted" and lifecycle.get("settlementEpoch") is not None:
            if resync or not lifecycle.get("_reported"):
                lifecycle["_reported"] = True
                return {
                    "kind": "cycle_interrupted",
                    "reason": lifecycle.get("reason"),
                    "cycleLifecycle": {k: v for k, v in lifecycle.items() if not k.startswith("_")},
                }

        if frame.scope is None or not frame.scope.is_solo_story:
            self._cycle_token = None
            self._restraint_token = None
            return None

        # 60s live restraint abandon offer.
        if (
            raw.get("soloCanAbandon") is True
            and raw.get("status") == "stunned"
            and raw.get("carried") is True
            and raw.get("soloAvailable") is True
            and raw.get("soloMenuContinuation") is True
            and raw.get("soloResumeSupported") is True
            and not raw.get("soloSettlementWon")
            and type(raw.get("soloRestrainedTicks")) is int
            and raw["soloRestrainedTicks"] >= 60 * 40
            and type(raw.get("soloRestrainedSince")) is int
            and raw["soloRestrainedSince"] > 0
            and (self.cycle_lifecycle or {}).get("status") != "continuing"
        ):
            seen_key = (frame.scope.key, raw.get("soloSettledCycle"), raw["soloRestrainedSince"])
            if seen_key != self._restraint_seen_key or resync:
                self._restraint_seen_key = seen_key
                token = uuid4().hex
                scope_stamp = (*seen_key, frame.epoch)
                self._restraint_token = (token, scope_stamp)
                return {
                    "kind": "cycle_retry_available",
                    "confirm": token,
                    "cycle": raw.get("soloSettledCycle"),
                    "expectedCycle": raw.get("soloSettledCycle"),
                    "restrainedTicks": raw["soloRestrainedTicks"],
                }
        else:
            self._restraint_token = None

        # Settlement screen (sleep / death / dream / starve).
        if (
            raw.get("menuSoloAuthorized") is True
            and raw.get("soloMenuContinuation") is True
            and raw.get("soloResumeSupported") is True
            and raw.get("status") in ("dead", "sleep_screen", "death_screen", "starve_screen", "dream_screen")
            and type(raw.get("soloSettledCycle")) is int
            and (self.cycle_lifecycle or {}).get("status") != "continuing"
        ):
            won = bool(raw.get("soloSettlementWon") or raw["status"] in ("sleep_screen", "dream_screen"))
            scope_stamp = (frame.scope.key, raw["soloSettledCycle"], won, raw["status"], frame.epoch)
            if self._cycle_token is None or self._cycle_token[1] != scope_stamp or resync:
                token = uuid4().hex
                self._cycle_token = (token, scope_stamp)
            return {
                "kind": "cycle_settlement",
                "confirm": self._cycle_token[0],
                "cycle": raw["soloSettledCycle"],
                "expectedCycle": raw["soloSettledCycle"] + int(won),
                "won": won,
                "screen": raw["status"],
            }
        return None

    async def submit(
        self,
        request: ActionRequest,
        *,
        messages: tuple[dict[str, Any], ...] = (),
        role_scope: Any = None,
    ) -> dict[str, Any]:
        """Validate and start or update an intention under settlement_lock."""
        async with self.settlement_lock, self.bridge.connect() as conn:
            raw = await conn.observe()
            frame, _ = self.observer.ingest(
                raw,
                game_pid=conn.game_pid,
                menu_solo_authorized=bool(raw.get("menuSoloAuthorized")),
                active_plan_id=self.active_plan.plan_id if self.active_plan else None,
            )
            self.observe_frame(frame, role_scope=role_scope)

            if frame.scope is None:
                return {"status": "rejected", "reason": "story_not_bound"}

            option: ActionOption | None = None
            if request.option_id is not None:
                option, err = self.catalog.resolve(request.option_id, frame)
                if err is not None:
                    return {"status": "rejected", "reason": err}
                action = option.action
                target = request.target if request.target is not None else option.target
                merged_req = replace(request, action=action, target=target)
            else:
                action = request.action
                merged_req = request

            if not action:
                return {"status": "rejected", "reason": "missing_action_or_option"}

            skill = self.skills.for_action(action)
            if skill is None:
                return {"status": "rejected", "reason": f"unsupported_action:{action}"}

            # Instant control actions (pause, resume, continue_cycle, abandon_cycle).
            if skill.control_mode == "instant":
                return await self._handle_instant(skill, merged_req, option, frame, conn, messages)

            if self.is_paused:
                return {"status": "rejected", "reason": "paused"}
            if not frame.selection_ready:
                return {"status": "rejected", "reason": "body_not_ready"}

            # Pre-validate before tearing down active motion unless switching coop->l1 or l1->coop.
            switching_to_l1 = (
                skill.control_mode == "l1_worker"
                and (frame.intent in COOP_INTENTS or (frame.raw.get("rendezvous") or {}).get("status") == "active")
            )
            switching_to_coop = skill.control_mode == "l0_native" and (
                self.state in ("running", "defense_paused") or (self._worker_task and not self._worker_task.done())
            )
            replacing_l1 = skill.control_mode == "l1_worker" and (
                self.state in ("running", "defense_paused") or (self._worker_task and not self._worker_task.done())
            )

            if switching_to_l1:
                replaced_plan_id = None
                agreement, err = await release_agreement(conn, frame.raw)
                if err is not None:
                    return {"status": "rejected", "reason": err}
                self.follow_commitment = None
                fresh_raw, err = await manual_frame(conn, frame.scope, frame.raw, agreement=agreement)
                if err is not None:
                    return {"status": "rejected", "reason": err}
                frame, _ = self.observer.ingest(
                    fresh_raw,
                    game_pid=conn.game_pid,
                    menu_solo_authorized=bool(fresh_raw.get("menuSoloAuthorized")),
                )
                if option is not None:
                    # Re-check matching option by action/target on fresh frame when crossing out of coop.
                    _, fresh_opts = self.catalog.build(self.make_context(frame, conn=conn, messages=messages))
                    option = next(
                        (
                            o
                            for o in fresh_opts
                            if o.action == option.action and o.target == option.target
                        ),
                        None,
                    )
                    if option is None:
                        return {"status": "rejected", "reason": "target_changed"}

            elif switching_to_coop or replacing_l1:
                replaced_plan_id = self.active_plan.plan_id if self.active_plan is not None else None
                await self._stop_worker(reason="intent_replaced")
                fresh_raw, err = await manual_frame(conn, frame.scope, frame.raw)
                if err is not None:
                    return {"status": "rejected", "reason": err}
                frame, _ = self.observer.ingest(
                    fresh_raw,
                    game_pid=conn.game_pid,
                    menu_solo_authorized=bool(fresh_raw.get("menuSoloAuthorized")),
                )
            else:
                replaced_plan_id = None

            ctx = self.make_context(frame, conn=conn, messages=messages)
            validated = skill.validate(ctx, merged_req, option)
            if isinstance(validated, str):
                self.feedback.failed(frame.raw, action, merged_req.target, validated)
                return {"status": "rejected", "reason": validated}

            result = await self._activate_plan(skill, validated, ctx, conn, role_scope=role_scope)
            if result.get("status") == "accepted" and replaced_plan_id is not None:
                self.pending_outcomes = deque(
                    o
                    for o in self.pending_outcomes
                    if not (o.plan_id == replaced_plan_id and o.status == "cancelled")
                )
            return result

    async def _handle_instant(
        self,
        skill: Any,
        req: ActionRequest,
        option: ActionOption | None,
        frame: FrameSnapshot,
        conn: Any,
        messages: tuple[dict[str, Any], ...],
    ) -> dict[str, Any]:
        ctx = self.make_context(frame, conn=conn, messages=messages)
        validated = skill.validate(ctx, req, option)
        if isinstance(validated, str):
            return {"status": "rejected", "reason": validated}

        action = validated.action
        if action == "pause":
            return await self._pause(frame, conn)
        if action == "resume":
            return await self._resume(frame, conn, messages, discard=bool(req.params.get("discard")))
        if action == "cancel":
            return await self._cancel(frame, conn)
        if action in ("continue_cycle", "abandon_cycle"):
            return await self._execute_cycle_action(validated, frame, conn)
        return {"status": "rejected", "reason": f"unsupported_instant:{action}"}

    async def _pause(self, frame: FrameSnapshot, conn: Any) -> dict[str, Any]:
        raw = frame.raw
        if raw.get("intent") in COOP_INTENTS or (raw.get("rendezvous") or {}).get("status") in ("proposed", "active"):
            agreement, err = await release_agreement(conn, raw)
            if err is not None:
                return {"status": "rejected", "reason": err}
            self.follow_commitment = None
            raw, err = await manual_frame(conn, frame.scope, raw, agreement=agreement)
            if err is not None:
                return {"status": "rejected", "reason": err}
        elif raw.get("sessionMode") == "sandbox" and raw.get("intent") == "manual" and not self.busy and not self.is_paused:
            try:
                raw = await sandbox_pause_baseline(conn, frame.scope, raw)
            except ValueError as err:
                return {"status": "rejected", "reason": str(err)}

        if self.active_plan is not None and self.active_plan.control_mode == "l1_worker":
            self.resume_snapshot = ActionRequest(
                action=self.active_plan.action,
                target=self.active_plan.target,
                params=dict(self.active_plan.policy),
                summary=self.active_plan.summary,
            )
        await self._stop_worker(reason="player_paused")
        pause = {
            "status": "paused",
            "pauseId": uuid4().hex,
            "storySession": frame.scope.story_session,
            "epoch": frame.epoch,
            "tick": raw["tick"],
        }
        self.pause_state = pause
        self.state = "paused"
        self.catalog.clear()
        self._signal()
        return await witness_stop(
            conn,
            frame.scope,
            raw,
            pause,
            lambda pid: self.pause_state is not None and self.pause_state.get("pauseId") == pid,
        )

    async def _cancel(self, frame: FrameSnapshot, conn: Any) -> dict[str, Any]:
        raw = frame.raw
        if raw.get("intent") in COOP_INTENTS or (raw.get("rendezvous") or {}).get("status") in ("proposed", "active"):
            agreement, err = await release_agreement(conn, raw)
            if err is not None:
                return {"status": "rejected", "reason": err}
            self.follow_commitment = None
            await manual_frame(conn, frame.scope, raw, agreement=agreement)
        await self._stop_worker(reason="cancelled")
        self.active_plan = None
        self.pause_state = None
        self.resume_snapshot = None
        self.state = "idle"
        self.catalog.clear()
        self._signal()
        return {"status": "cancelled"}

    async def _resume(
        self,
        frame: FrameSnapshot,
        conn: Any,
        messages: tuple[dict[str, Any], ...],
        *,
        discard: bool = False,
    ) -> dict[str, Any]:
        if not self.is_paused:
            return {"status": "rejected", "reason": "not_paused"}
        self.pause_state = None
        self.state = "idle"
        snap_req, self.resume_snapshot = self.resume_snapshot, None
        self._signal()
        if discard or snap_req is None:
            return {"status": "resumed", "intentRestored": False}
        skill = self.skills.for_action(snap_req.action)
        if skill is None:
            return {"status": "resumed", "intentRestored": False}
        ctx = self.make_context(frame, conn=conn, messages=messages)
        validated = skill.validate(ctx, snap_req, None)
        if isinstance(validated, str):
            return {"status": "resumed", "intentRestored": False, "reason": validated}
        accepted = await self._activate_plan(skill, validated, ctx, conn)
        if accepted.get("status") != "accepted":
            return {"status": "resumed", "intentRestored": False, "reason": accepted.get("reason")}
        return {"status": "resumed", "intentRestored": True, "plan": accepted}

    async def _execute_cycle_action(
        self,
        plan: ValidatedPlan,
        frame: FrameSnapshot,
        conn: Any,
    ) -> dict[str, Any]:
        confirm = plan.payload.get("confirm")
        is_abandon = plan.action == "abandon_cycle"
        raw = frame.raw
        if not frame.scope.is_solo_story:
            return {"status": "rejected", "reason": "cycle_requires_solo_story"}

        if is_abandon:
            if not self._restraint_token or self._restraint_token[0] != confirm:
                return {"status": "rejected", "reason": "stale_cycle_offer"}
            token, scope_stamp = self._restraint_token
            current_stamp = (frame.scope.key, raw.get("soloSettledCycle"), raw.get("soloRestrainedSince"), frame.epoch)
            if scope_stamp != current_stamp or raw.get("soloCanAbandon") is not True:
                return {"status": "rejected", "reason": "stale_cycle_offer"}
            self._restraint_token = None
            return await self._start_cycle_resume(
                frame,
                abandon_since=raw["soloRestrainedSince"],
                summary=None,
            )

        if not self._cycle_token or self._cycle_token[0] != confirm:
            return {"status": "rejected", "reason": "stale_cycle_offer"}
        won = bool(raw.get("soloSettlementWon") or raw.get("status") in ("sleep_screen", "dream_screen"))
        expected_stamp = (frame.scope.key, raw.get("soloSettledCycle"), won, raw.get("status"), frame.epoch)
        if self._cycle_token[1] != expected_stamp:
            return {"status": "rejected", "reason": "stale_cycle_offer"}
        self._cycle_token = None
        return await self._start_cycle_resume(frame, abandon_since=None, summary=plan.summary)

    async def _start_cycle_resume(
        self,
        frame: FrameSnapshot,
        *,
        abandon_since: int | None,
        summary: str | None,
    ) -> dict[str, Any]:
        from contextlib import AsyncExitStack

        raw = frame.raw
        identity = frame.scope.actor
        previous_story = frame.scope.story_session
        cycle = raw["soloSettledCycle"]
        won = bool(raw.get("soloSettlementWon") or raw.get("status") in ("sleep_screen", "dream_screen"))

        await self._close_resume_bridge()
        self._resume_conn_stack = AsyncExitStack()
        try:
            self._resume_conn = await self._resume_conn_stack.enter_async_context(self.bridge.connect())
            reply = await self._resume_conn.request(
                "solo_continue",
                epoch=frame.epoch,
                text=frame.status,
                enabled=True,
                expectedCampaign=identity[0],
                expectedSaveSlot=identity[1],
                expectedSeed=identity[2],
                **({"abandonCycle": True, "expectedRestrainedSince": abandon_since} if abandon_since is not None else {}),
            )
        except Exception:
            await self._close_resume_bridge()
            raise

        if not reply.get("id"):
            await self._close_resume_bridge()
            return {"status": "rejected", "reason": "solo_resume_scope_unavailable"}

        request = {
            "status": "continuing",
            "id": reply["id"],
            "previousStorySession": previous_story,
            "previousCycle": cycle,
            "expectedCycle": cycle + (0 if abandon_since is not None else int(won)),
            "settlementEpoch": frame.epoch,
            **({"abandonCycle": True} if abandon_since is not None else {}),
            **({"summary": summary} if summary else {}),
        }
        self.cycle_lifecycle = request
        self.state = "settling"
        await self._stop_worker(reason="cycle_resuming")
        self._resume_task = asyncio.create_task(self._watch_cycle_resume(identity, request))
        return {"status": "requested", "cycleLifecycle": dict(request)}

    async def _watch_cycle_resume(self, identity: list[Any], request: dict[str, Any]) -> None:
        reason = "native_resume_timeout"
        try:
            async with asyncio.timeout(120):
                while True:
                    raw = await self._resume_conn.observe()
                    receipt = raw.get("cycleLifecycle") or {}
                    if receipt.get("id") == request["id"]:
                        if receipt.get("status") == "rejected":
                            reason = receipt.get("reason") or "native_resume_rejected"
                            previous = request["previousStorySession"]
                            if (
                                request.get("abandonCycle")
                                and reason in ("solo_restraint_ended", "solo_abandon_unavailable")
                                and receipt.get("previousStorySession") == receipt.get("storySession") == previous
                                and raw.get("storySession") == previous
                                and raw.get("menuSoloAuthorized")
                                and solo_goal_profile(raw) == identity
                                and story_identity(raw) == identity
                                and (raw.get("habitat") or {}).get("cycle") == request["previousCycle"]
                            ):
                                self.cycle_lifecycle = {
                                    **request,
                                    "status": "interrupted",
                                    "reason": reason,
                                    "sameBody": True,
                                }
                                self.state = "idle"
                                self._signal()
                                return
                            break
                        if not _matches_native_resume(raw, identity, request, receipt):
                            reason = "native_resume_receipt_mismatch"
                            break
                        if raw.get("status") == "ready":
                            self.cycle_lifecycle = {
                                **receipt,
                                "room": raw.get("room"),
                                "epoch": raw.get("epoch"),
                            }
                            self.state = "idle"
                            self.catalog.clear()
                            self.observer.ingest(
                                raw,
                                game_pid=self._resume_conn.game_pid,
                                menu_solo_authorized=True,
                            )
                            self._signal()
                            return
                    await asyncio.sleep(0.05)
        except TimeoutError:
            pass
        except (OSError, ValueError):
            reason = "native_resume_bridge_lost"
        self.cycle_lifecycle = {**request, "status": "interrupted", "reason": reason}
        self.state = "idle"
        self.catalog.clear()
        self._signal()
        await self._close_resume_bridge()

    async def _close_resume_bridge(self) -> None:
        stack = self._resume_conn_stack
        self._resume_conn_stack = None
        self._resume_conn = None
        if stack is not None:
            with suppress(OSError, RuntimeError):
                await stack.aclose()

    async def _activate_plan(
        self,
        skill: Any,
        plan: ValidatedPlan,
        ctx: SkillContext,
        conn: Any,
        *,
        role_scope: Any = None,
    ) -> dict[str, Any]:
        self.last_blocker = None
        self._last_autonomous_failure_sig = None
        self.catalog.clear()

        if skill.control_mode == "l0_native":
            outcome = await skill.execute(ctx, plan, monotonic() + 5.0)
            if outcome.status != "succeeded":
                self.feedback.failed(ctx.frame.raw, plan.action, plan.target, outcome.reason)
                return {"status": "rejected", "reason": outcome.reason}
            self.active_plan = plan
            self.state = "native_coop"
            self.follow_commitment = None
            defer = plan.policy.get("defer")
            if defer == "food" and plan.action == "follow" and plan.target and food_gap(ctx.frame.raw):
                agreement = outcome.evidence.get("agreement") or {}
                accepted_tick = agreement.get("tick")
                accepted_raw = (
                    {**ctx.frame.raw, "tick": accepted_tick}
                    if type(accepted_tick) is int and accepted_tick >= ctx.frame.tick
                    else ctx.frame.raw
                )
                self.follow_commitment = FollowCommitment(
                    accepted_raw,
                    role_scope,
                    plan.target,
                    revision=agreement.get("revision"),
                )
            self.observer.ledger.record_plan_start(plan.plan_id, ctx.frame)
            self._signal()
            return {
                "status": "accepted",
                "planId": plan.plan_id,
                "action": plan.action,
                "target": plan.target,
                **outcome.detail,
            }

        # l1_worker
        self.active_plan = plan
        self.state = "running"
        self.follow_commitment = None
        if plan.payload.get("forageStrategy") is not None:
            self.forage_strategy = plan.payload["forageStrategy"]
        else:
            self.forage_strategy = None
        self.observer.ledger.record_plan_start(plan.plan_id, ctx.frame)
        self.observer.ledger.prune_plans({plan.plan_id})
        self.feedback.started(ctx.frame.raw, plan.action, plan.target, None)
        seconds = float(plan.payload.get("seconds") or 30.0)
        self._worker_task = asyncio.create_task(self._run_worker(skill, plan, monotonic() + seconds))
        self._signal()
        return {
            "status": "accepted",
            "planId": plan.plan_id,
            "action": plan.action,
            "target": plan.target,
            "seconds": seconds,
        }

    async def _run_worker(self, skill: Any, plan: ValidatedPlan, deadline: float) -> None:
        outcome: PlanOutcome | None = None
        final_frame: FrameSnapshot | None = None
        try:
            async with self.bridge.connect() as conn:
                ctx = self.make_context(self.observer.latest or self._fallback_frame(plan), conn=conn)
                outcome = await skill.execute(ctx, plan, deadline)
                await release_motion(conn)
                with suppress(OSError, TimeoutError, ValueError):
                    raw = await conn.observe()
                    final_frame, _ = self.observer.ingest(
                        raw,
                        game_pid=conn.game_pid,
                        menu_solo_authorized=bool(raw.get("menuSoloAuthorized")),
                        active_plan_id=plan.plan_id,
                    )
        except asyncio.CancelledError:
            outcome = PlanOutcome(
                plan_id=plan.plan_id,
                action=plan.action,
                target=plan.target,
                status="cancelled",
                reason="cancelled",
                room=plan.room,
                epoch=plan.epoch,
            )
            raise
        except (OSError, TimeoutError, ValueError) as exc:
            outcome = PlanOutcome(
                plan_id=plan.plan_id,
                action=plan.action,
                target=plan.target,
                status="interrupted",
                reason="bridge_or_control_error",
                room=(self.observer.latest.room if self.observer.latest else plan.room),
                epoch=(self.observer.latest.epoch if self.observer.latest else plan.epoch),
                evidence={"errorType": type(exc).__name__, "error": str(exc)},
            )
        except Exception as exc:
            outcome = PlanOutcome(
                plan_id=plan.plan_id,
                action=plan.action,
                target=plan.target,
                status="interrupted",
                reason="worker_internal_error",
                room=(self.observer.latest.room if self.observer.latest else plan.room),
                epoch=(self.observer.latest.epoch if self.observer.latest else plan.epoch),
                evidence={"errorType": type(exc).__name__, "error": str(exc)},
            )
        finally:
            if outcome is not None:
                resolved_room = (
                    ((outcome.raw_goal or {}).get("pathFailure") or {}).get("room")
                    or (outcome.raw_goal or {}).get("room")
                    or (final_frame.room if final_frame is not None else None)
                    or outcome.room
                )
                resolved_epoch = final_frame.epoch if final_frame is not None else outcome.epoch
                resolved_blocker = dict(outcome.blocker) if outcome.blocker is not None else None
                if resolved_blocker is not None and resolved_room:
                    resolved_blocker["room"] = resolved_room
                if (
                    resolved_room != outcome.room
                    or resolved_epoch != outcome.epoch
                    or resolved_blocker != outcome.blocker
                ):
                    outcome = PlanOutcome(
                        plan_id=outcome.plan_id,
                        action=outcome.action,
                        target=outcome.target,
                        status=outcome.status,
                        reason=outcome.reason,
                        room=resolved_room,
                        epoch=resolved_epoch,
                        tick=final_frame.tick if final_frame is not None else outcome.tick,
                        detail=outcome.detail,
                        evidence=outcome.evidence,
                        blocker=resolved_blocker,
                        raw_goal=outcome.raw_goal,
                    )
                if final_frame is not None:
                    self.feedback.finished(final_frame.raw, {
                        "kind": plan.action,
                        "target": plan.target,
                        "status": outcome.status,
                        "reason": outcome.reason,
                    })
                    self.observer.record_plan_terminal(
                        final_frame.raw,
                        {
                            "actor": plan.scope.actor,
                            "goalId": plan.plan_id,
                            "status": outcome.status,
                            "reason": outcome.reason,
                        },
                    )
                self.last_outcome = outcome
                if outcome.status == "blocked":
                    self.last_blocker = outcome.blocker or {
                        "planId": outcome.plan_id,
                        "action": outcome.action,
                        "target": outcome.target,
                        "reason": outcome.reason,
                        "room": outcome.room,
                        "progress": self.observer.ledger.plan_progress(outcome.plan_id),
                    }
                if plan.meta.get("autonomous"):
                    if outcome.status in ("blocked", "interrupted"):
                        self._idle_retry_at = monotonic() + 8.0
                        fail_sig = (
                            plan.scope.key,
                            outcome.room,
                            outcome.epoch,
                            outcome.action,
                            outcome.target,
                            outcome.status,
                            outcome.reason,
                        )
                        if fail_sig != self._last_autonomous_failure_sig:
                            self._last_autonomous_failure_sig = fail_sig
                            self.pending_outcomes.append(outcome)
                    else:
                        if outcome.status == "succeeded":
                            self._last_autonomous_failure_sig = None
                        self.pending_outcomes.append(outcome)
                else:
                    self.pending_outcomes.append(outcome)
            if self.active_plan is plan:
                self.active_plan = None
                self.forage_strategy = None
                if self.state in ("running", "defense_paused"):
                    self.state = "idle"
            self._worker_task = None
            self._signal()

    @staticmethod
    def _fallback_frame(plan: ValidatedPlan) -> FrameSnapshot:
        return FrameSnapshot(
            scope=plan.scope,
            tick=plan.accepted_tick,
            epoch=plan.epoch,
            room=plan.room,
            view_room=plan.room,
            status="ready",
            danger_generation=plan.danger_generation,
            action_revision=plan.action_revision,
            intent="manual",
            carried=False,
            defense_active=False,
            grounded=True,
            food=0,
            food_needed=None,
            food_max=None,
            rain_ticks=None,
            cycle=None,
            hands=(),
            partner_visible=None,
            controller="idle",
            raw={"room": plan.room, "epoch": plan.epoch, "tick": plan.accepted_tick},
        )

    async def maybe_run_autonomous_forage(self, frame: FrameSnapshot) -> bool:
        """Start local autonomous forage when idle and permitted, NEVER gated on event reads."""
        if (
            not self.autonomous_survival
            or self.busy
            or self.is_paused
            or self.state != "idle"
            or frame.scope is None
            or not frame.scope.is_solo_story
            or not frame.selection_ready
            or frame.intent != "manual"
            or monotonic() < self._idle_retry_at
            or emergency_danger(frame.raw)
            or frame.food_needed is None
            or frame.food >= frame.food_needed
            or (frame.raw.get("habitat") or {}).get("doorClosing")
        ):
            return False

        hands_key = (
            frame.scope.key,
            frame.room,
            frame.epoch,
            tuple(item.get("itemId") for item in frame.hands),
            food_hand_budget(frame.raw)[0],
        )
        if self._idle_hands_exhausted_key == hands_key:
            return False

        planner = self.observer.ensure_planner(frame)
        if planner is None:
            return False
        planner.observe(frame.raw)
        if not self.forage_controller.candidate(frame.raw, planner):
            return False

        forage_skill = self.skills.for_action("forage")
        if forage_skill is None:
            return False
        ctx = self.make_context(frame)
        req = ActionRequest(
            action="forage",
            target=frame.room,
            params={"then": "wait", "food_target": frame.food_needed, "source": "local_survival"},
        )
        validated = forage_skill.validate(ctx, req, None)
        if isinstance(validated, str):
            if validated == "hands_full":
                self._idle_hands_exhausted_key = hands_key
            return False

        validated.meta["autonomous"] = True
        self.active_plan = validated
        self.state = "running"
        self.observer.ledger.record_plan_start(validated.plan_id, frame)
        seconds = float(validated.payload.get("seconds") or 30.0)
        self._worker_task = asyncio.create_task(self._run_worker(forage_skill, validated, monotonic() + seconds))
        self._signal()
        return True

    async def _stop_worker(self, *, reason: str = "stopped") -> None:
        task = self._worker_task
        if task is not None and not task.done():
            task.cancel()
            with suppress(asyncio.CancelledError):
                await task
        self._worker_task = None
        if self.active_plan is not None and self.active_plan.control_mode == "l1_worker":
            self.active_plan = None
        self.forage_strategy = None
        if self.state in ("running", "defense_paused"):
            self.state = "idle"

    async def close(self) -> None:
        await self._stop_worker(reason="closed")
        if self._resume_task is not None and not self._resume_task.done():
            self._resume_task.cancel()
            with suppress(asyncio.CancelledError):
                await self._resume_task
        self._resume_task = None
        await self._close_resume_bridge()
        self.catalog.clear()
        self.state = "idle"
        self.active_plan = None
        self.pause_state = None
        self.resume_snapshot = None
        self.forage_strategy = None
        self.follow_commitment = None
        self.forage_controller = ForageController()
        self.feedback = ExecutorFeedback()
        self.visited_frontiers.clear()
        self.last_outcome = None
        self.last_blocker = None
        self.pending_outcomes.clear()
        self.pending_continuations.clear()
        self.pending_detours.clear()
        self._idle_retry_at = 0.0
        self._idle_hands_exhausted_key = None
        self._last_autonomous_failure_sig = None
        self._cycle_token = None
        self._restraint_token = None
        self._restraint_seen_key = None
        self.cycle_lifecycle = None
        self.changed.clear()
