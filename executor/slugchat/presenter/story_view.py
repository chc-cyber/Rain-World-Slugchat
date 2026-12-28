"""StoryPresenter & default LookTopicRegistry: natural Galgame turns + strict on-demand detail."""

from __future__ import annotations

from typing import Any

from context.actor_payload import fields
from slugchat.registries import LookTopicRegistry
from slugchat.types import ActionOption, FrameSnapshot, PlanOutcome, TurnEnvelope


class SelfTopic:
    name = "self"

    def read(self, runtime: Any, frame: FrameSnapshot | None) -> dict[str, Any]:
        if frame is None or frame.scope is None:
            return {"status": "unavailable", "reason": "actor_not_bound"}
        raw = frame.raw
        tx = raw.get("tileX")
        ty = raw.get("tileY")
        if (tx is None or ty is None) and isinstance(raw.get("x"), (int, float)) and isinstance(raw.get("y"), (int, float)):
            tx, ty = int(raw["x"] // 20), int(raw["y"] // 20)
        body = {
            "room": frame.room,
            "tile": [tx, ty] if tx is not None and ty is not None else None,
            "tick": frame.tick,
            "epoch": frame.epoch,
            "status": frame.status,
            "food": frame.food,
            "food_needed": frame.food_needed,
            "food_max": frame.food_max,
            "rain_sec": frame.rain_sec,
            "cycle": frame.cycle,
            "body_mode": raw.get("bodyMode"),
            "grounded": frame.grounded,
            "carried": frame.carried,
            "hands": [
                {
                    "hand": h.get("hand"),
                    "id": h.get("itemId"),
                    "type": h.get("creatureType") or h.get("itemType"),
                    "throwable": h.get("throwable"),
                }
                for h in frame.hands
            ],
            "controller": frame.controller,
            "intent": frame.intent,
            "courage": raw.get("courage"),
            "tactical_preference": raw.get("tacticalPreference"),
            "stance": raw.get("tacticalStance") or raw.get("tacticalPreference"),
            "loadout": raw.get("loadout"),
            "retreat_bias": raw.get("retreatBias"),
        }
        if mind := runtime.attention.mind_summary():
            body["mind"] = mind
        if commitment := runtime.engine.follow_commitment:
            if summary := commitment.view(raw, None):
                body["commitment"] = summary
        return {"status": "observed", "topic": self.name, "self": body}


class SurroundingsTopic:
    name = "surroundings"

    def read(self, runtime: Any, frame: FrameSnapshot | None) -> dict[str, Any]:
        if frame is None or frame.scope is None:
            return {"status": "unavailable", "reason": "actor_not_bound"}
        if not frame.in_camera:
            return {"status": "unavailable", "reason": "outside_camera"}
        raw = frame.raw
        marks = (raw.get("habitat") or {}).get("visible") or []
        visible = [
            fields(m, ("kind", "tileX", "tileY", "itemId", "itemType", "foodCreatureType", "reachable"))
            for m in marks
            if isinstance(m, dict)
        ]
        out: dict[str, Any] = {
            "status": "observed",
            "topic": self.name,
            "room": frame.room,
            "tick": frame.tick,
            "visible": visible,
        }
        if frame.partner_visible is True:
            out["partner"] = fields(raw, ("partnerOnScreen", "partnerDx", "partnerDy"))
        danger = raw.get("danger") or {}
        if danger.get("visible") is True:
            out["danger"] = fields(danger, ("creature", "creatureId", "level", "x", "y", "blocksRoute"))
        partner_id = (raw.get("combat") or {}).get("partnerId")
        creatures: list[dict[str, Any]] = []
        for entity in (raw.get("habitat") or {}).get("entities") or ():
            if not isinstance(entity, dict):
                continue
            eid = entity.get("id")
            creature = entity.get("creature")
            if not isinstance(eid, str) or not eid or not isinstance(creature, str) or not creature:
                continue
            if entity.get("alive") is False:
                continue
            if (partner_id and eid == partner_id) or creature == "Slugcat" or entity.get("type") == "Player":
                continue
            ex, ey = entity.get("x"), entity.get("y")
            tile = [int(ex // 20), int(ey // 20)] if isinstance(ex, (int, float)) and isinstance(ey, (int, float)) else None
            row: dict[str, Any] = {"id": eid, "creature": creature}
            if tile is not None:
                row["tile"] = tile
            creatures.append(row)
        if creatures:
            out["creatures"] = creatures
        return out


class MemoryTopic:
    name = "memory"

    def read(self, runtime: Any, frame: FrameSnapshot | None) -> dict[str, Any]:
        if frame is None or frame.scope is None:
            return {"status": "unavailable", "reason": "actor_not_bound"}
        if frame.scope.mode == "sandbox":
            return {"status": "unavailable", "reason": "story_memory_unavailable"}
        planner = runtime.observer.planner
        exits: dict[str, Any] = {}
        if planner is not None and frame.room:
            for mouth, edge in planner.memory.rooms.get(frame.room, {}).get("exits", {}).items():
                if edge.get("to") and edge.get("source") in ("traversed", "carried"):
                    exits[mouth] = {"to": edge["to"], "source": edge["source"]}
        return {
            "status": "observed",
            "topic": self.name,
            "room": frame.room,
            "exits": exits,
            "historical": True,
        }


class ChatHistoryTopic:
    name = "chat"

    def read(self, runtime: Any, frame: FrameSnapshot | None) -> dict[str, Any]:
        return {
            "status": "observed",
            "topic": self.name,
            "messages": runtime.attention.chat_history,
        }


class BlockerTopic:
    name = "blocker"

    def read(self, runtime: Any, frame: FrameSnapshot | None) -> dict[str, Any]:
        blocker = runtime.engine.last_blocker
        if blocker is None:
            return {"status": "unavailable", "reason": "no_current_blocker"}
        raw = frame.raw if frame else {}
        nav = raw.get("primitiveNavigation") or {}
        combat = raw.get("combatAction") or {}
        return {
            "status": "observed",
            "topic": self.name,
            "blocker": blocker,
            "navigation_receipt": fields(
                nav,
                ("id", "status", "phase", "reason", "target", "lastReplanReason", "replanFailureReason", "failedStep", "failureFrame"),
            )
            if nav
            else None,
            "combat_receipt": fields(
                combat,
                (
                    "id",
                    "status",
                    "phase",
                    "reason",
                    "targetId",
                    "targetCreature",
                    "mode",
                    "throws",
                    "hits",
                    "targetDead",
                    "targetStunned",
                ),
            )
            if combat
            else None,
        }


def default_look_registry() -> LookTopicRegistry:
    registry = LookTopicRegistry()
    registry.register(SelfTopic())
    registry.register(SurroundingsTopic())
    registry.register(MemoryTopic())
    registry.register(ChatHistoryTopic())
    registry.register(BlockerTopic())
    return registry


class StoryPresenter:
    """Formats a compact, narrative-friendly Galgame TurnEnvelope without leaking wire internals."""

    def present(
        self,
        *,
        wake: str,
        why: str,
        handoff: bool,
        frame: FrameSnapshot | None,
        scene_id: str,
        options: list[ActionOption],
        active_plan: Any | None,
        outcome: PlanOutcome | None,
        since: list[dict[str, Any]],
        since_omitted: int,
        unread_chat: list[dict[str, Any]],
        plan_progress: list[str],
        receipt: dict[str, Any] | None = None,
        cycle_prompt: dict[str, Any] | None = None,
        mind: dict[str, Any] | None = None,
        extra: dict[str, Any] | None = None,
        rain_urgent: bool = False,
        saw: list[str] | None = None,
        hints: list[str] | None = None,
    ) -> TurnEnvelope:
        scene_dict: dict[str, Any] = {"id": scene_id}
        self_dict: dict[str, Any] = {}
        if frame is not None:
            scene_dict.update(
                room=frame.room,
                cycle=frame.cycle,
                rain_sec=frame.rain_sec,
                status=frame.status,
                mode=frame.scope.mode if frame.scope else None,
            )
            if rain_urgent:
                scene_dict["rain_urgent"] = True
            if saw:
                scene_dict["saw"] = saw
            if hints:
                scene_dict["hints"] = list(hints)
            self_dict = {
                "food": frame.food,
                "food_needed": frame.food_needed,
                "food_max": frame.food_max,
                "hands": [h.get("creatureType") or h.get("itemType") or h.get("itemId") for h in frame.hands],
                "controller": frame.controller,
                "partner_visible": frame.partner_visible,
            }
            if stance := (frame.raw.get("tacticalStance") or frame.raw.get("tacticalPreference")):
                self_dict["stance"] = stance
            if danger := frame.raw.get("danger"):
                self_dict["danger"] = fields(danger, ("creature", "level", "blocksRoute"))

        if outcome is not None:
            plan_dict: dict[str, Any] = {
                "id": outcome.plan_id,
                "intent": outcome.action,
                "target": outcome.target,
                "status": outcome.status,
                "reason": outcome.reason,
                "progress": plan_progress,
            }
            if outcome.blocker:
                plan_dict["failure"] = {
                    "reason": outcome.blocker.get("reason"),
                    "room": outcome.blocker.get("room"),
                }
        elif active_plan is not None:
            plan_dict = {
                "id": active_plan.plan_id,
                "intent": active_plan.action,
                "target": active_plan.target,
                "status": active_plan.status,
                "phase": active_plan.phase,
                "progress": plan_progress,
            }
        else:
            plan_dict = {"status": "idle"}

        chat_dict: dict[str, Any] = {
            "unread": [
                {
                    "from": m.get("speakerName") or f"P{m.get('speaker')}",
                    "slot": m.get("speaker"),
                    "addressed_to_me": bool(m.get("addressedToMe")),
                    "room": m.get("room"),
                    "text": m.get("text"),
                }
                for m in unread_chat
            ]
        }

        if receipt and isinstance(receipt.get("speech"), dict) and receipt["speech"].get("status") == "rejected":
            why = f"{why}（发言未发出：{receipt['speech'].get('reason')}）"

        envelope_extra = dict(extra or {})
        if since_omitted:
            envelope_extra["since_omitted"] = since_omitted

        presented_since: list[dict[str, Any]] = []
        for entry in since:
            if (
                frame is not None
                and frame.tick >= 0
                and type(entry.get("tick")) is int
                and (
                    frame.tick - entry["tick"] >= 400
                    or (entry.get("room") and frame.room and entry.get("room") != frame.room)
                )
            ):
                presented_since.append({**entry, "age_sec": max(0, (frame.tick - entry["tick"]) // 40)})
            else:
                presented_since.append(entry)

        return TurnEnvelope(
            receipt=receipt,
            wake=wake,
            why=why,
            handoff=handoff,
            scene=scene_dict,
            self_info=self_dict,
            plan=plan_dict,
            since=presented_since,
            chat=chat_dict,
            options=[opt.to_public() for opt in options],
            cycle_prompt=cycle_prompt,
            mind=mind,
            extra=envelope_extra,
        )

    def present_unchanged_timeout(
        self,
        *,
        handoff: bool,
        scene_id: str,
        active_plan: Any | None,
        plan_progress: list[str],
    ) -> dict[str, Any]:
        """Return a minimal keep-alive response when nothing meaningful changed during wait."""
        out: dict[str, Any] = {
            "wake": "timeout",
            "handoff": handoff,
            "changed": False,
            "scene_id": scene_id,
        }
        if active_plan is not None:
            plan_row: dict[str, Any] = {
                "id": active_plan.plan_id,
                "intent": active_plan.action,
                "target": active_plan.target,
                "status": active_plan.status,
            }
            if active_plan.phase:
                plan_row["phase"] = active_plan.phase
            if plan_progress:
                plan_row["progress"] = plan_progress
            out["plan"] = plan_row
        return out
