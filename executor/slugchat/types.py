"""Immutable domain values and envelopes shared across Slugchat v2 modules."""

from __future__ import annotations

from dataclasses import dataclass, field
from typing import Any, Literal

from actor_session import ActorSessionIdentity, actor_goal_profile

ControlMode = Literal["l1_worker", "l0_native", "instant"]
OutcomeStatus = Literal["succeeded", "blocked", "interrupted", "cancelled"]


@dataclass(frozen=True)
class ActorScope:
    """Explicit identity boundary for one bound slugcat session."""

    identity: ActorSessionIdentity
    story_session: int
    slot: int
    mode: str = "story"
    sandbox_session_id: int | None = None
    game_pid: int | None = None
    solo: bool = False

    @property
    def actor(self) -> list[Any]:
        return self.identity.actor

    @property
    def actor_tuple(self) -> tuple[Any, ...]:
        return tuple(self.identity.actor)

    @property
    def key(self) -> tuple[Any, ...]:
        return (self.actor_tuple, self.story_session, self.mode, self.sandbox_session_id)

    @property
    def is_solo_story(self) -> bool:
        return self.mode == "story" and self.slot == 1 and self.solo

    def matches_raw(self, raw: dict[str, Any]) -> bool:
        if not isinstance(raw, dict):
            return False
        mode = raw.get("sessionMode") or "story"
        if mode != self.mode or raw.get("slot") != self.slot or raw.get("storySession") != self.story_session:
            return False
        if self.mode == "sandbox" and raw.get("sandboxSessionId") != self.sandbox_session_id:
            return False
        profile = actor_goal_profile(raw)
        return profile == self.actor


@dataclass(frozen=True)
class FrameSnapshot:
    """Normalized, immutable observation frame produced solely by WorldObserver."""

    scope: ActorScope | None
    tick: int
    epoch: int
    room: str | None
    view_room: str | None
    status: str
    danger_generation: int | None
    action_revision: int | None
    intent: str | None
    carried: bool
    defense_active: bool
    grounded: bool
    food: int
    food_needed: int | None
    food_max: int | None
    rain_ticks: int | None
    cycle: int | None
    hands: tuple[dict[str, Any], ...]
    partner_visible: bool | None
    controller: str
    raw: dict[str, Any] = field(repr=False)

    @property
    def rain_sec(self) -> int | None:
        return self.rain_ticks // 40 if type(self.rain_ticks) is int else None

    @property
    def in_camera(self) -> bool:
        return bool(self.room and self.view_room == self.room)

    @property
    def is_ready(self) -> bool:
        return self.status == "ready"

    @property
    def native_owns_motion(self) -> bool:
        from threat_state import emergency_danger

        escape = self.raw.get("escape") or {}
        return bool(
            self.carried
            or self.defense_active
            or emergency_danger(self.raw)
            or escape.get("routeState") == "committed"
        )

    @property
    def selection_ready(self) -> bool:
        from threat_state import intent_selection_state

        selected = intent_selection_state(self.raw)
        escape = selected.get("escape") or {}
        from threat_state import emergency_danger

        native = bool(
            selected.get("carried")
            or selected.get("defenseActive")
            or emergency_danger(selected)
            or escape.get("routeState") == "committed"
        )
        return selected.get("status") == "ready" and not native

    @property
    def stamp(self) -> tuple[Any, ...]:
        return (
            self.scope.key if self.scope else None,
            self.room,
            self.epoch,
            self.danger_generation,
            self.action_revision,
        )


@dataclass(frozen=True)
class WitnessedFact:
    """One verified first-hand or attributed event between observations."""

    kind: str
    room: str | None
    epoch: int | None
    tick: int
    source: str
    summary: str
    data: dict[str, Any] = field(default_factory=dict)

    def to_dict(self) -> dict[str, Any]:
        payload: dict[str, Any] = {
            "kind": self.kind,
            "tick": self.tick,
            "source": self.source,
            "summary": self.summary,
        }
        if self.room is not None:
            payload["room"] = self.room
        if self.epoch is not None:
            payload["epoch"] = self.epoch
        if self.data:
            payload["data"] = dict(self.data)
        return payload


@dataclass(frozen=True)
class ActionOption:
    """One executable choice offered by a registered skill for the current scene."""

    option_id: str
    action: str
    target: str | None
    source: str
    status: str
    label: str
    skill_name: str
    meta: dict[str, Any] = field(default_factory=dict)
    internal: dict[str, Any] = field(default_factory=dict, repr=False)

    def to_public(self) -> dict[str, Any]:
        row: dict[str, Any] = {
            "id": self.option_id,
            "action": self.action,
            "target": self.target,
            "source": self.source,
            "status": self.status,
            "label": self.label,
        }
        for key, value in self.meta.items():
            if value is not None:
                row[key] = value
        return row


@dataclass(frozen=True)
class ActionRequest:
    """Normalized L2 intent submission targeting either an option_id or semantic action."""

    option_id: str | None = None
    action: str | None = None
    target: str | None = None
    params: dict[str, Any] = field(default_factory=dict)
    confirm: str | None = None
    summary: str | None = None


@dataclass
class ValidatedPlan:
    """Authorized intention held and supervised by IntentEngine."""

    plan_id: str
    skill_name: str
    action: str
    target: str | None
    control_mode: ControlMode
    scope: ActorScope
    accepted_tick: int
    room: str | None
    epoch: int
    danger_generation: int | None
    action_revision: int | None
    payload: dict[str, Any] = field(default_factory=dict)
    policy: dict[str, Any] = field(default_factory=dict)
    summary: str | None = None
    status: str = "accepted"
    phase: str | None = None
    recovery: dict[str, Any] | None = None
    meta: dict[str, Any] = field(default_factory=dict)


@dataclass(frozen=True)
class PlanOutcome:
    """Terminal result of an executed plan with structured progress and blocker."""

    plan_id: str
    action: str
    target: str | None
    status: OutcomeStatus
    reason: str
    room: str | None = None
    epoch: int | None = None
    tick: int | None = None
    detail: dict[str, Any] = field(default_factory=dict)
    evidence: dict[str, Any] = field(default_factory=dict)
    blocker: dict[str, Any] | None = None
    raw_goal: dict[str, Any] = field(default_factory=dict, repr=False)


@dataclass(frozen=True)
class WatchHit:
    """One-shot trigger emitted by a registered WatchRule."""

    name: str
    room: str | None
    epoch: int | None
    tick: int
    summary: str

    def to_dict(self) -> dict[str, Any]:
        return {
            "kind": self.name,
            "room": self.room,
            "epoch": self.epoch,
            "tick": self.tick,
            "summary": self.summary,
        }


@dataclass(frozen=True)
class TurnEnvelope:
    """Galgame-oriented turn packet delivered to L2."""

    wake: str
    why: str
    handoff: bool
    scene: dict[str, Any]
    self_info: dict[str, Any]
    plan: dict[str, Any]
    since: list[dict[str, Any]]
    chat: dict[str, Any]
    options: list[dict[str, Any]]
    receipt: dict[str, Any] | None = None
    cycle_prompt: dict[str, Any] | None = None
    mind: dict[str, Any] | None = None
    extra: dict[str, Any] = field(default_factory=dict)

    def to_dict(self) -> dict[str, Any]:
        out: dict[str, Any] = {
            "wake": self.wake,
            "why": self.why,
            "handoff": self.handoff,
            "scene": self.scene,
            "self": self.self_info,
            "plan": self.plan,
            "since": self.since,
            "chat": self.chat,
            "options": self.options,
        }
        if self.receipt is not None:
            out["receipt"] = self.receipt
        if self.cycle_prompt is not None:
            out["cycle_prompt"] = self.cycle_prompt
        if self.mind is not None:
            out["mind"] = self.mind
        for key, value in self.extra.items():
            if value is not None:
                out[key] = value
        return out
