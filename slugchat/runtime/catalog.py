"""Single-cache scene-anchored ChoiceCatalog replacing dual offer tables and watch_offers polling."""

from __future__ import annotations

from collections import OrderedDict
from time import monotonic
from typing import Any

from slugchat.registries import SkillRegistry
from slugchat.types import ActionOption, FrameSnapshot


class ChoiceCatalog:
    """Builds and validates short scene-anchored options (e.g. 's18:1') from SkillRegistry."""

    MAX_SCENES = 8
    TTL_SECONDS = 45.0

    def __init__(self, registry: SkillRegistry) -> None:
        self._registry = registry
        self._counter = 0
        self._scenes: OrderedDict[str, tuple[tuple[Any, ...], float, dict[str, ActionOption]]] = OrderedDict()

    def clear(self) -> None:
        self._scenes.clear()

    def refresh(self, scene_id: str, frame: FrameSnapshot) -> bool:
        """Extend TTL for an already-issued scene_id when the frame stamp has not changed."""
        entry = self._scenes.get(scene_id)
        if entry is None:
            return False
        stamp, _issued_at, by_id = entry
        if stamp != frame.stamp:
            return False
        self._scenes[scene_id] = (stamp, monotonic(), by_id)
        self._scenes.move_to_end(scene_id)
        return True

    def build(
        self,
        ctx: Any,
        *,
        allow_options: bool = True,
        prioritize_shelter: bool = False,
    ) -> tuple[str, list[ActionOption]]:
        """Collect offers from all registered skills and mint a scene-anchored option list."""
        self._prune_expired()
        frame: FrameSnapshot = ctx.frame
        self._counter += 1
        scene_id = f"s{self._counter}"

        if not allow_options or frame.scope is None or not frame.selection_ready:
            return scene_id, []

        raw_options: list[ActionOption] = []
        for skill in self._registry.all():
            offered = skill.offer(ctx)
            if offered:
                raw_options.extend(offered)

        if prioritize_shelter:
            raw_options.sort(key=lambda opt: 0 if opt.action in ("shelter", "hibernate") else 1)

        anchored: list[ActionOption] = []
        by_id: dict[str, ActionOption] = {}
        for idx, opt in enumerate(raw_options, 1):
            oid = f"{scene_id}:{idx}"
            bound = ActionOption(
                option_id=oid,
                action=opt.action,
                target=opt.target,
                source=opt.source,
                status=opt.status,
                label=opt.label,
                skill_name=opt.skill_name,
                meta=dict(opt.meta),
                internal=dict(opt.internal),
            )
            anchored.append(bound)
            by_id[oid] = bound

        self._scenes[scene_id] = (frame.stamp, monotonic(), by_id)
        while len(self._scenes) > self.MAX_SCENES:
            self._scenes.popitem(last=False)
        return scene_id, anchored

    def resolve(self, option_id: str, frame: FrameSnapshot) -> tuple[ActionOption | None, str | None]:
        """Resolve an option_id against the current FrameSnapshot stamp."""
        if not isinstance(option_id, str) or ":" not in option_id:
            return None, "invalid_option_id"
        scene_id, _, _ = option_id.partition(":")
        entry = self._scenes.get(scene_id)
        if entry is None:
            return None, "stale_option"
        stamp, issued_at, by_id = entry
        if monotonic() - issued_at > self.TTL_SECONDS:
            self._scenes.pop(scene_id, None)
            return None, "stale_option"
        if stamp != frame.stamp:
            return None, "stale_option"
        option = by_id.get(option_id)
        if option is None:
            return None, "unknown_option"
        return option, None

    def _prune_expired(self) -> None:
        now = monotonic()
        for sid in list(self._scenes):
            if now - self._scenes[sid][1] > self.TTL_SECONDS:
                del self._scenes[sid]
