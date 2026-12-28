"""Four lightweight extension registries for skills, facts, watch rules, and look topics."""

from __future__ import annotations

from typing import Any, Protocol, runtime_checkable

from slugchat.types import (
    ActionOption,
    ActionRequest,
    ControlMode,
    FrameSnapshot,
    PlanOutcome,
    ValidatedPlan,
    WatchHit,
    WitnessedFact,
)


@runtime_checkable
class Skill(Protocol):
    """Contract for any pluggable action domain (travel, forage, shelter, coop, combat, ...)."""

    name: str
    actions: tuple[str, ...]
    control_mode: ControlMode

    def offer(self, ctx: Any) -> list[ActionOption]:
        """Return candidate ActionOptions (without scene prefix) for ctx.frame."""

    def validate(self, ctx: Any, req: ActionRequest, option: ActionOption | None) -> ValidatedPlan | str:
        """Validate a request against current frame; return ValidatedPlan or rejection reason string."""

    async def execute(self, ctx: Any, plan: ValidatedPlan, deadline: float) -> PlanOutcome:
        """Run the validated plan (only required for l1_worker or l0_native skills)."""

    def can_resume(self, ctx: Any, plan: ValidatedPlan, frame: FrameSnapshot) -> str | None:
        """Return None if plan may resume after L0 defense/interruption, else a rejection reason."""


@runtime_checkable
class FactExtractor(Protocol):
    """Extracts verified WitnessedFacts from consecutive FrameSnapshots."""

    name: str

    def extract(self, prev: FrameSnapshot | None, curr: FrameSnapshot) -> list[WitnessedFact]:
        ...


@runtime_checkable
class WatchRule(Protocol):
    """One-shot condition monitored by AttentionScheduler (e.g. food_sufficient, partner_seen)."""

    name: str

    def check(
        self,
        prev: FrameSnapshot | None,
        curr: FrameSnapshot,
        facts: list[WitnessedFact],
    ) -> WatchHit | None:
        ...


@runtime_checkable
class LookTopic(Protocol):
    """Read-only on-demand inspection topic exposed via look(what=...)."""

    name: str

    def read(self, runtime: Any, frame: FrameSnapshot | None) -> dict[str, Any]:
        ...


class SkillRegistry:
    """Ordered registry mapping action names and skill names to Skill instances."""

    def __init__(self) -> None:
        self._skills: dict[str, Skill] = {}
        self._by_action: dict[str, Skill] = {}

    def register(self, skill: Skill) -> None:
        if skill.name in self._skills:
            raise ValueError(f"duplicate_skill:{skill.name}")
        for action in skill.actions:
            if action in self._by_action:
                raise ValueError(f"duplicate_action:{action}")
        self._skills[skill.name] = skill
        for action in skill.actions:
            self._by_action[action] = skill

    def get(self, name: str) -> Skill | None:
        return self._skills.get(name)

    def for_action(self, action: str | None) -> Skill | None:
        return self._by_action.get(action) if action else None

    def all(self) -> tuple[Skill, ...]:
        return tuple(self._skills.values())

    def action_names(self) -> tuple[str, ...]:
        return tuple(self._by_action.keys())


class FactExtractorRegistry:
    """Ordered registry of frame-diff fact extractors."""

    def __init__(self) -> None:
        self._extractors: dict[str, FactExtractor] = {}

    def register(self, extractor: FactExtractor) -> None:
        if extractor.name in self._extractors:
            raise ValueError(f"duplicate_extractor:{extractor.name}")
        self._extractors[extractor.name] = extractor

    def extract_all(self, prev: FrameSnapshot | None, curr: FrameSnapshot) -> list[WitnessedFact]:
        facts: list[WitnessedFact] = []
        for extractor in self._extractors.values():
            facts.extend(extractor.extract(prev, curr))
        return facts


class WatchRuleRegistry:
    """Ordered registry of one-shot wake conditions (exact names and prefix patterns like 'see:*')."""

    def __init__(self) -> None:
        self._rules: dict[str, WatchRule] = {}
        self._prefix_rules: list[tuple[str, Any]] = []

    def register(self, rule: WatchRule) -> None:
        if rule.name in self._rules:
            raise ValueError(f"duplicate_watch_rule:{rule.name}")
        self._rules[rule.name] = rule

    def register_prefix(self, prefix: str, rule: Any) -> None:
        if any(p == prefix for p, _ in self._prefix_rules):
            raise ValueError(f"duplicate_watch_prefix:{prefix}")
        self._prefix_rules.append((prefix, rule))

    def names(self) -> tuple[str, ...]:
        return tuple(self._rules.keys())

    def has(self, name: str) -> bool:
        if name in self._rules:
            return True
        for prefix, rule in self._prefix_rules:
            if name.startswith(prefix) and rule.accepts(name):
                return True
        return False

    def check_all(
        self,
        active_names: set[str] | tuple[str, ...],
        prev: FrameSnapshot | None,
        curr: FrameSnapshot,
        facts: list[WitnessedFact],
    ) -> list[WatchHit]:
        hits: list[WatchHit] = []
        for name in active_names:
            rule = self._rules.get(name)
            if rule is not None:
                if hit := rule.check(prev, curr, facts):
                    hits.append(hit)
                continue
            for prefix, prule in self._prefix_rules:
                if name.startswith(prefix) and prule.accepts(name):
                    if hit := prule.check_named(name, prev, curr, facts):
                        hits.append(hit)
                    break
        return hits


class LookTopicRegistry:
    """Ordered registry of read-only inspection topics."""

    def __init__(self) -> None:
        self._topics: dict[str, LookTopic] = {}

    def register(self, topic: LookTopic) -> None:
        if topic.name in self._topics:
            raise ValueError(f"duplicate_look_topic:{topic.name}")
        self._topics[topic.name] = topic

    def names(self) -> tuple[str, ...]:
        return tuple(self._topics.keys())

    def read(self, name: str, runtime: Any, frame: FrameSnapshot | None) -> dict[str, Any]:
        topic = self._topics.get(name)
        if topic is None:
            return {"status": "rejected", "reason": f"unknown_look_topic:{name}"}
        return topic.read(runtime, frame)
