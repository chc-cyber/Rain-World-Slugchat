"""WorldObserver: the single write entry point from raw bridge JSON to FrameSnapshot and memory."""

from __future__ import annotations

import os
from pathlib import Path
from typing import Any

from actor_session import ActorSessionIdentity, actor_goal_profile
from companion_context import load_goal_map, solo_goal_profile
from context.incident_timeline import IncidentTimeline, TERMINAL_STATUSES, incident_actor
from exploration import Exploration
from food_source_memory import FoodSourceMemory
from gameplay_experience import GameplayExperience
from input_receipt import scoped_input
from journey_memory import MapMemory, RoomTransferWitness
from memory import player_data_directory
from slugchat.registries import FactExtractorRegistry
from slugchat.state.facts import FactLedger, default_fact_registry
from slugchat.types import ActorScope, FrameSnapshot, WitnessedFact


def _resolve_scope(raw: dict[str, Any], game_pid: int | None) -> ActorScope | None:
    identity = ActorSessionIdentity.from_observation(raw)
    if identity is None:
        profile = actor_goal_profile(raw)
        if profile is not None:
            identity = ActorSessionIdentity.from_actor(profile)
    story = raw.get("storySession")
    if identity is None or type(story) is not int:
        return None
    mode = raw.get("sessionMode") or "story"
    sandbox_id = raw.get("sandboxSessionId") if mode == "sandbox" else None
    solo = mode == "story" and identity.slot == 1 and bool(raw.get("soloAvailable")) and not raw.get("peers")
    return ActorScope(
        identity=identity,
        story_session=story,
        slot=identity.slot,
        mode=mode,
        sandbox_session_id=sandbox_id,
        game_pid=game_pid,
        solo=solo,
    )


def _derive_controller(raw: dict[str, Any]) -> str:
    if raw.get("carried"):
        return "carried"
    receipt = scoped_input(raw)
    if (
        receipt
        and raw.get("appliedInputFinal") is True
        and type(raw.get("dangerGeneration")) is int
        and receipt.get("dangerGeneration") == raw["dangerGeneration"]
    ):
        return str(receipt.get("source") or "idle")
    if raw.get("defenseActive"):
        return "defense"
    return "unknown"


class WorldObserver:
    """Single owner of FrameSnapshot construction, MapMemory updates, FactLedger, and IncidentTimeline."""

    def __init__(
        self,
        *,
        fact_registry: FactExtractorRegistry | None = None,
        journeys_dir: Any = None,
    ) -> None:
        self.fact_registry = fact_registry or default_fact_registry()
        self.journeys_dir = Path(journeys_dir) if journeys_dir is not None else None
        self.ledger = FactLedger()
        self.incidents = IncidentTimeline()
        self.room_transfers = RoomTransferWitness()

        self._latest: FrameSnapshot | None = None
        self._prev_room_frame: FrameSnapshot | None = None
        self._planner: Exploration | None = None
        self._planner_scope: tuple[Any, ...] | None = None
        self._food_sources: FoodSourceMemory | None = None

    @property
    def latest(self) -> FrameSnapshot | None:
        return self._latest

    @property
    def planner(self) -> Exploration | None:
        return self._planner

    def reset(self) -> None:
        self._latest = None
        self._prev_room_frame = None
        self._planner = None
        self._planner_scope = None
        self._food_sources = None
        self.room_transfers = RoomTransferWitness()
        self.ledger.reset()

    def normalize(
        self,
        raw: dict[str, Any],
        *,
        game_pid: int | None = None,
        menu_solo_authorized: bool = False,
    ) -> FrameSnapshot:
        """Pure snapshot normalization with zero mutations to memories or ledger."""
        enriched = dict(raw)
        if menu_solo_authorized:
            enriched["menuSoloAuthorized"] = True
        habitat = enriched.get("habitat") or {}
        scope = _resolve_scope(enriched, game_pid)
        hands = tuple(
            dict(item)
            for item in (enriched.get("heldItems") or ())
            if isinstance(item, dict)
        )
        room = enriched.get("room")
        view_room = enriched.get("viewRoom")
        partner_visible = enriched.get("partnerOnScreen") if (room and view_room == room) else None
        return FrameSnapshot(
            scope=scope,
            tick=enriched.get("tick") if type(enriched.get("tick")) is int else -1,
            epoch=enriched.get("epoch") if type(enriched.get("epoch")) is int else -1,
            room=room,
            view_room=view_room,
            status=str(enriched.get("status") or "unknown"),
            danger_generation=enriched.get("dangerGeneration")
            if type(enriched.get("dangerGeneration")) is int
            else None,
            action_revision=enriched.get("actionRevision")
            if type(enriched.get("actionRevision")) is int
            else None,
            intent=enriched.get("intent"),
            carried=bool(enriched.get("carried")),
            defense_active=bool(enriched.get("defenseActive")),
            grounded=bool(enriched.get("grounded")),
            food=enriched.get("food") if type(enriched.get("food")) is int else 0,
            food_needed=habitat.get("foodNeeded") if type(habitat.get("foodNeeded")) is int else None,
            food_max=habitat.get("foodMax") if type(habitat.get("foodMax")) is int else None,
            rain_ticks=habitat.get("rainTicks") if type(habitat.get("rainTicks")) is int else None,
            cycle=habitat.get("cycle") if type(habitat.get("cycle")) is int else None,
            hands=hands,
            partner_visible=partner_visible,
            controller=_derive_controller(enriched),
            raw=enriched,
        )

    def ensure_planner(self, frame: FrameSnapshot) -> Exploration | None:
        if frame.scope is None:
            return None
        scope_key = frame.scope.key
        if scope_key != self._planner_scope or self._planner is None:
            identity = frame.scope.identity
            directory = self.journeys_dir or (player_data_directory() if identity.persistent else None)
            if self._food_sources is None or self._food_sources.identity != tuple(identity.actor):
                self._food_sources = FoodSourceMemory(identity.actor, data_directory=directory)
            if identity.persistent:
                memory = load_goal_map(frame.raw, journeys_dir=self.journeys_dir)
            else:
                memory = MapMemory(None, identity.actor)
            outcomes = GameplayExperience.for_actor(directory, identity.actor) if directory is not None else None
            learn = outcomes if os.environ.get("SLUGCHAT_LEARN_FROM_PLAY") == "1" else None
            self._planner = Exploration(
                memory,
                experience=learn,
                food_sources=self._food_sources,
                outcome_memory=outcomes,
            )
            self._planner_scope = scope_key
        return self._planner

    def ingest(
        self,
        raw: dict[str, Any],
        *,
        game_pid: int | None = None,
        menu_solo_authorized: bool = False,
        active_plan_id: str | None = None,
        expected_scope: ActorScope | None = None,
    ) -> tuple[FrameSnapshot, list[WitnessedFact]]:
        """Normalize raw state and commit map/fact/timeline updates."""
        enriched = dict(raw)
        if menu_solo_authorized:
            enriched["menuSoloAuthorized"] = True
        if transfer := self.room_transfers.observe(enriched, game_pid):
            enriched["roomTransfer"] = transfer

        frame = self.normalize(enriched, game_pid=game_pid, menu_solo_authorized=menu_solo_authorized)
        self.incidents.observe(frame.raw, game_pid=game_pid)

        prev = self._latest
        # Clear short-lived ledger on death/settlement/scope switch/clock rewind.
        if (
            prev is not None
            and (
                (frame.scope is not None and prev.scope is not None and frame.scope.key != prev.scope.key)
                or (frame.scope == prev.scope and frame.tick >= 0 and prev.tick >= 0 and frame.tick < prev.tick)
                or frame.status in ("dead", "death_screen", "sleep_screen", "dream_screen", "tip_screen")
            )
        ):
            self.ledger.reset()
            self._prev_room_frame = None

        # Only learn map/facts when bound scope matches (or no expected_scope restriction).
        scoped_ok = frame.scope is not None and (expected_scope is None or frame.scope.key == expected_scope.key)
        facts: list[WitnessedFact] = []
        if scoped_ok:
            planner = self.ensure_planner(frame)
            habitat = frame.raw.get("habitat") or {}
            if (
                planner is not None
                and frame.is_ready
                and frame.in_camera
                and {"visible", "shelter", "gate"} <= habitat.keys()
            ):
                planner.memory.observe(frame.raw)

            # Use last room-bearing frame for passage comparison across roomless transition frames.
            compare_prev = prev if (prev is not None and prev.room) else self._prev_room_frame
            facts = self.fact_registry.extract_all(compare_prev, frame)
            if facts:
                self.ledger.record(facts, active_plan_id=active_plan_id)

        if frame.room:
            self._prev_room_frame = frame
        self._latest = frame
        return frame, facts

    def record_command(
        self,
        raw: dict[str, Any],
        op: str,
        request: dict[str, Any],
        action_id: int | None,
        *,
        rejected: str | None = None,
        plan_id: str | None = None,
    ) -> None:
        identity = incident_actor(raw)
        if identity is None:
            return
        if rejected is None and (
            type(action_id) is not int
            or action_id <= 0
            or request.get("epoch", raw.get("epoch")) != raw.get("epoch")
        ):
            return
        intended = {
            k: request[k]
            for k in ("x", "y", "jump", "pickup", "toss", "frames", "technique", "boost")
            if k in request
        }
        status = "command_rejected" if rejected is not None else "command_accepted"
        receipt = {"reason": rejected} if rejected is not None else {"action": action_id}
        self.incidents.record(
            identity,
            status,
            raw,
            op=op,
            issuedTick=request.get("tick"),
            issuedEpoch=request.get("epoch"),
            intendedInput=intended,
            **receipt,
            **({"goalId": plan_id} if plan_id else {}),
        )

    def record_plan_terminal(self, raw: dict[str, Any], goal: dict[str, Any]) -> None:
        if goal.get("status") not in TERMINAL_STATUSES:
            return
        actor = goal.get("actor")
        if actor:
            self.incidents.record(
                actor,
                "goal_lifecycle",
                raw,
                goalId=goal.get("goalId"),
                lifecycle={"goalId": goal.get("goalId"), "status": goal.get("status"), "reason": goal.get("reason")},
            )
