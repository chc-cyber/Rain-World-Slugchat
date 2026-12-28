"""Structured witnessed facts and per-plan verified progress (P6.7)."""

from __future__ import annotations

from typing import Any

from slugchat.registries import FactExtractorRegistry
from slugchat.types import FrameSnapshot, WitnessedFact


def _matches_scope(receipt: dict[str, Any], raw: dict[str, Any], keys: tuple[str, ...]) -> bool:
    return all(type(receipt.get(k)) is type(raw.get(k)) and receipt[k] == raw[k] for k in keys)


class MealExtractor:
    """Extracts verified food consumption from native lastFoodEaten receipts."""

    name = "meal"

    def extract(self, prev: FrameSnapshot | None, curr: FrameSnapshot) -> list[WitnessedFact]:
        if curr.scope is None or curr.tick < 0:
            return []
        meal = curr.raw.get("lastFoodEaten") or {}
        if not isinstance(meal, dict):
            return []
        item = meal.get("itemId")
        before, after = meal.get("foodBefore"), meal.get("foodAfter")
        mtick = meal.get("tick")
        after_tick = prev.tick if (prev is not None and prev.scope == curr.scope) else -1
        if (
            type(mtick) is not int
            or not (after_tick < mtick <= curr.tick)
            or not _matches_scope(meal, curr.raw, ("slot", "storySession", "room", "epoch"))
            or not isinstance(item, str)
            or not item.strip()
            or not all(type(v) is int for v in (before, after))
            or not (0 <= before < after <= curr.food)
        ):
            return []
        return [
            WitnessedFact(
                kind="ate",
                room=curr.room,
                epoch=curr.epoch,
                tick=mtick,
                source="native_receipt",
                summary=f"食量 {before}→{after}（原生回执）",
                data={
                    "itemId": item,
                    "foodBefore": before,
                    "foodAfter": after,
                    "creatureType": meal.get("creatureType"),
                },
            )
        ]


class PassageExtractor:
    """Extracts verified room crossings (active or carried) between rooms."""

    name = "passage"

    def extract(self, prev: FrameSnapshot | None, curr: FrameSnapshot) -> list[WitnessedFact]:
        if prev is None or curr.scope is None or prev.scope != curr.scope:
            return []
        if not curr.room or not prev.room or curr.room == prev.room:
            return []
        receipt = curr.raw.get("roomTransfer") or {}
        if not isinstance(receipt, dict):
            return []
        mode, evidence = receipt.get("mode"), receipt.get("evidence")
        native = evidence == "native_passage" and mode in ("active", "carried")
        carried_witnessed = (
            evidence == "carried_room_change"
            and mode == "carried"
            and prev.carried is True
            and curr.carried is True
        )
        rtick = receipt.get("tick")
        if (
            not (native or carried_witnessed)
            or type(rtick) is not int
            or not (prev.tick < rtick <= curr.tick)
            or receipt.get("from") != prev.room
            or receipt.get("to") != curr.room
            or not _matches_scope(
                receipt,
                curr.raw,
                tuple(k for k in ("slot", "storySession", "epoch") if k in receipt),
            )
        ):
            return []
        verb = "主动穿过管道" if mode == "active" else "被带往房间"
        data: dict[str, Any] = {"mode": mode, "from": prev.room, "to": curr.room}
        if type(receipt.get("passageId")) is int and receipt["passageId"] > 0:
            data["passageId"] = receipt["passageId"]
        return [
            WitnessedFact(
                kind="room_transfer",
                room=curr.room,
                epoch=curr.epoch,
                tick=rtick,
                source=str(evidence),
                summary=f"{verb} {prev.room} → {curr.room}",
                data=data,
            )
        ]


class PartnerSightingExtractor:
    """Extracts partner entering or leaving the actor's visible camera in the same room."""

    name = "partner_sighting"

    def extract(self, prev: FrameSnapshot | None, curr: FrameSnapshot) -> list[WitnessedFact]:
        if prev is None or curr.scope is None or prev.scope != curr.scope:
            return []
        if not curr.in_camera or not prev.in_camera:
            return []
        if prev.room != curr.room or prev.epoch != curr.epoch or curr.tick <= prev.tick:
            return []
        if prev.partner_visible is False and curr.partner_visible is True:
            return [
                WitnessedFact(
                    kind="partner_seen",
                    room=curr.room,
                    epoch=curr.epoch,
                    tick=curr.tick,
                    source="witnessed",
                    summary=f"在 {curr.room} 看见同伴",
                )
            ]
        if prev.partner_visible is True and curr.partner_visible is False:
            return [
                WitnessedFact(
                    kind="partner_left_view",
                    room=curr.room,
                    epoch=curr.epoch,
                    tick=curr.tick,
                    source="witnessed",
                    summary=f"同伴离开视野（{curr.room}）",
                )
            ]
        return []


def _captor_id(frame: FrameSnapshot) -> str | None:
    if frame.status != "stunned" or frame.carried is not True:
        return None
    cap = (frame.raw.get("capture") or {}).get("self") or {}
    if cap.get("slot", frame.raw.get("slot")) != frame.raw.get("slot"):
        return None
    actor = cap.get("captorId")
    return actor if isinstance(actor, str) and actor.strip() else None


class CaptureExtractor:
    """Extracts self capture start and confirmed release within the same room/epoch."""

    name = "capture"

    def extract(self, prev: FrameSnapshot | None, curr: FrameSnapshot) -> list[WitnessedFact]:
        if curr.scope is None or not curr.room:
            return []
        curr_captor = _captor_id(curr)
        prev_captor = _captor_id(prev) if (prev is not None and prev.scope == curr.scope) else None
        if curr_captor is not None and prev_captor != curr_captor:
            return [
                WitnessedFact(
                    kind="capture_started",
                    room=curr.room,
                    epoch=curr.epoch,
                    tick=curr.tick,
                    source="native_observation",
                    summary=f"在 {curr.room} 被生物抓住",
                    data={"captorId": curr_captor},
                )
            ]
        if (
            prev is not None
            and prev.scope == curr.scope
            and prev_captor is not None
            and curr_captor is None
            and prev.room == curr.room
            and prev.epoch == curr.epoch
            and curr.tick > prev.tick
            and curr.status == "ready"
            and curr.carried is False
            and not (curr.raw.get("capture") or {}).get("self")
        ):
            return [
                WitnessedFact(
                    kind="capture_ended",
                    room=curr.room,
                    epoch=curr.epoch,
                    tick=curr.tick,
                    source="native_observation",
                    summary=f"在 {curr.room} 已脱离抓捕",
                    data={"fromTick": prev.tick, "tick": curr.tick, "captorId": prev_captor},
                )
            ]
        return []


class CreatureEmergenceExtractor:
    """Extracts creatures (including Fly batflies and predators) emerging from visible pipes."""

    name = "creature_emergence"

    def extract(self, prev: FrameSnapshot | None, curr: FrameSnapshot) -> list[WitnessedFact]:
        if curr.scope is None or not curr.room:
            return []
        entries = curr.raw.get("creatureEmergences") or ()
        if not isinstance(entries, (list, tuple)) or not entries:
            return []
        same_room = (
            prev is not None
            and prev.scope == curr.scope
            and prev.room == curr.room
            and prev.epoch == curr.epoch
        )
        seen_prev: set[tuple[Any, Any]] = set()
        if same_room:
            for row in prev.raw.get("creatureEmergences") or ():
                if isinstance(row, dict):
                    seen_prev.add((row.get("id"), row.get("tick")))
        after_tick = prev.tick if same_room else curr.tick - 120
        out: list[WitnessedFact] = []
        for row in entries:
            if not isinstance(row, dict):
                continue
            if row.get("room") != curr.room or row.get("slot") not in (None, curr.scope.slot):
                continue
            etick = row.get("tick")
            if type(etick) is not int or not (after_tick < etick <= curr.tick):
                continue
            if (row.get("id"), etick) in seen_prev:
                continue
            creature = str(row.get("creature") or "Creature")
            tx, ty = row.get("tileX"), row.get("tileY")
            out.append(
                WitnessedFact(
                    kind="creature_emergence",
                    room=curr.room,
                    epoch=curr.epoch,
                    tick=etick,
                    source="native_emergence",
                    summary=f"管口 ({tx},{ty}) 钻出 {creature}",
                    data={
                        "creature": creature,
                        "creatureId": row.get("creatureId"),
                        "tile": [tx, ty],
                        "predator": bool(row.get("predator")),
                    },
                )
            )
        return out


_COMBAT_HIT_KINDS = frozenset(("hit", "creature_hit", "weapon_hit", "throw_hit", "kill", "stun"))
_COMBAT_TERMINAL_STATUSES = frozenset(("succeeded", "blocked", "interrupted"))
_COMBAT_SCOPE_KEYS = ("slot", "storySession", "room", "epoch")


class CombatFactExtractor:
    """Extracts verified weapon hits/stuns/kills and terminal combatAction receipts."""

    name = "combat"

    def extract(self, prev: FrameSnapshot | None, curr: FrameSnapshot) -> list[WitnessedFact]:
        if curr.scope is None or curr.tick < 0:
            return []
        after_tick = prev.tick if (prev is not None and prev.scope == curr.scope) else -1
        out: list[WitnessedFact] = []

        for row in curr.raw.get("itemInteractions") or ():
            if not isinstance(row, dict):
                continue
            itick = row.get("tick")
            if type(itick) is not int or not (after_tick < itick <= curr.tick):
                continue
            if not _matches_scope(row, curr.raw, _COMBAT_SCOPE_KEYS):
                continue
            target_id = row.get("targetId") or row.get("combatTargetId")
            if not isinstance(target_id, str) or not target_id.strip():
                continue
            target_dead = row.get("targetDead") is True
            stun_before = row.get("stunBefore")
            stun_after = row.get("stunAfter")
            stun_increased = (
                type(stun_after) is int
                and stun_after > (stun_before if type(stun_before) is int else 0)
            )
            kind = str(row.get("kind") or "")
            if not (target_dead or stun_increased or kind in _COMBAT_HIT_KINDS):
                continue
            weapon = str(row.get("itemType") or "武器")
            target_label = str(row.get("targetType") or target_id)
            if target_dead or kind == "kill":
                verb = "击杀"
            elif stun_increased or kind == "stun":
                verb = "击晕"
            else:
                verb = "击中"
            out.append(
                WitnessedFact(
                    kind="combat_hit",
                    room=curr.room,
                    epoch=curr.epoch,
                    tick=itick,
                    source="native_receipt",
                    summary=f"投掷 {weapon} {verb} {target_label}",
                    data={
                        "itemId": row.get("itemId"),
                        "itemType": row.get("itemType"),
                        "targetId": target_id,
                        "targetType": row.get("targetType"),
                        "targetDead": row.get("targetDead"),
                        "stunBefore": stun_before,
                        "stunAfter": stun_after,
                    },
                )
            )

        action = curr.raw.get("combatAction")
        if isinstance(action, dict):
            status = action.get("status")
            ctick = action.get("tick")
            present_scope = tuple(k for k in _COMBAT_SCOPE_KEYS if k in action)
            if (
                status in _COMBAT_TERMINAL_STATUSES
                and type(ctick) is int
                and after_tick < ctick <= curr.tick
                and present_scope
                and _matches_scope(action, curr.raw, present_scope)
            ):
                target_label = str(action.get("targetCreature") or action.get("targetId") or "目标")
                reason = str(action.get("reason") or status)
                status_cn = {"succeeded": "成功", "blocked": "受阻", "interrupted": "中断"}[status]
                out.append(
                    WitnessedFact(
                        kind="combat_result",
                        room=curr.room,
                        epoch=curr.epoch,
                        tick=ctick,
                        source="native_receipt",
                        summary=f"战斗{status_cn}：{target_label}（{reason}）",
                        data={
                            "id": action.get("id"),
                            "status": status,
                            "reason": reason,
                            "targetId": action.get("targetId"),
                            "targetCreature": action.get("targetCreature"),
                            "mode": action.get("mode"),
                            "throws": action.get("throws", 0),
                            "hits": action.get("hits", 0),
                            "targetDead": action.get("targetDead"),
                            "targetStunned": action.get("targetStunned"),
                        },
                    )
                )
        return out


_NOTABLE_ITEM_TYPES = frozenset(
    ("Spear", "Rock", "DataPearl", "Lantern", "FlareBomb", "ScavengerBomb", "VultureMask")
)
_COMBAT_ROLES_SET = frozenset(("hunt", "deter"))


def _tile_xy(raw_obj: dict[str, Any]) -> tuple[Any, Any]:
    tx, ty = raw_obj.get("tileX"), raw_obj.get("tileY")
    if tx is not None and ty is not None:
        return tx, ty
    ex, ey = raw_obj.get("x"), raw_obj.get("y")
    if isinstance(ex, (int, float)) and isinstance(ey, (int, float)):
        return int(ex // 20), int(ey // 20)
    return None, None


def _snapshot_sight_entities(raw: dict[str, Any]) -> dict[str, dict[str, Any]]:
    partner_id = (raw.get("combat") or {}).get("partnerId")
    out: dict[str, dict[str, Any]] = {}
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
        tx, ty = _tile_xy(entity)
        out[eid] = {
            "id": eid,
            "creature": creature,
            "tile": [tx, ty] if tx is not None and ty is not None else None,
            "predator": bool(entity.get("predator")),
        }
    return out


def _snapshot_sight_items(raw: dict[str, Any]) -> dict[Any, dict[str, Any]]:
    out: dict[Any, dict[str, Any]] = {}
    for mark in (raw.get("habitat") or {}).get("visible") or ():
        if not isinstance(mark, dict):
            continue
        kind = mark.get("kind")
        tx, ty = _tile_xy(mark)
        if kind == "food":
            label = str(mark.get("foodCreatureType") or mark.get("itemType") or "Food")
            key = mark.get("itemId") or ("food", label, tx, ty)
            out[key] = {
                "kind": "food",
                "itemId": mark.get("itemId"),
                "label": label,
                "tile": [tx, ty] if tx is not None and ty is not None else None,
            }
        elif kind == "item":
            item_type = str(mark.get("itemType") or "")
            if (
                mark.get("equipmentPickable") is True
                or mark.get("combatRole") in _COMBAT_ROLES_SET
                or item_type in _NOTABLE_ITEM_TYPES
            ):
                label = item_type or "Item"
                key = mark.get("itemId") or ("item", label, tx, ty)
                out[key] = {
                    "kind": "item",
                    "itemId": mark.get("itemId"),
                    "label": label,
                    "combatRole": mark.get("combatRole"),
                    "tile": [tx, ty] if tx is not None and ty is not None else None,
                }
    return out


class SightDeltaExtractor:
    """Universal same-room camera set-diff for newly appeared/vanished creatures and notable items."""

    name = "sight_delta"

    def extract(self, prev: FrameSnapshot | None, curr: FrameSnapshot) -> list[WitnessedFact]:
        if (
            prev is None
            or curr.scope is None
            or prev.scope != curr.scope
            or not curr.room
            or prev.room != curr.room
            or prev.epoch != curr.epoch
            or not prev.in_camera
            or not curr.in_camera
            or curr.tick <= prev.tick
        ):
            return []

        prev_creatures = _snapshot_sight_entities(prev.raw)
        curr_creatures = _snapshot_sight_entities(curr.raw)
        prev_items = _snapshot_sight_items(prev.raw)
        curr_items = _snapshot_sight_items(curr.raw)

        # Deduplicate creatures already emitted by CreatureEmergenceExtractor on the same transition.
        emerged_ids: set[Any] = set()
        for row in curr.raw.get("creatureEmergences") or ():
            if not isinstance(row, dict):
                continue
            etick = row.get("tick")
            if (
                row.get("room") == curr.room
                and row.get("slot") in (None, curr.scope.slot)
                and type(etick) is int
                and prev.tick < etick <= curr.tick
                and row.get("creatureId") is not None
            ):
                emerged_ids.add(row["creatureId"])

        new_creatures = [
            info
            for eid, info in curr_creatures.items()
            if eid not in prev_creatures and eid not in emerged_ids
        ]
        new_items = [info for key, info in curr_items.items() if key not in prev_items]
        gone_creatures = [info for eid, info in prev_creatures.items() if eid not in curr_creatures]

        out: list[WitnessedFact] = []
        if new_creatures or new_items:
            labels: list[str] = []
            for info in new_creatures:
                tile = info["tile"]
                labels.append(f"{info['creature']} ({tile[0]},{tile[1]})" if tile else info["creature"])
            for info in new_items:
                tile = info["tile"]
                labels.append(f"{info['label']} ({tile[0]},{tile[1]})" if tile else info["label"])
            out.append(
                WitnessedFact(
                    kind="sight_appeared",
                    room=curr.room,
                    epoch=curr.epoch,
                    tick=curr.tick,
                    source="witnessed",
                    summary=f"新看到：{'、'.join(labels[:4])}",
                    data={
                        "creatures": new_creatures,
                        "items": new_items,
                        "creatureIds": [c["id"] for c in new_creatures],
                    },
                )
            )

        if gone_creatures:
            vlabels: list[str] = []
            for info in gone_creatures:
                name = info["creature"]
                if name not in vlabels:
                    vlabels.append(name)
            out.append(
                WitnessedFact(
                    kind="sight_vanished",
                    room=curr.room,
                    epoch=curr.epoch,
                    tick=curr.tick,
                    source="witnessed",
                    summary=f"离开视野：{'、'.join(vlabels[:3])}",
                    data={
                        "creatures": gone_creatures,
                        "creatureIds": [c["id"] for c in gone_creatures],
                    },
                )
            )
        return out


def default_fact_registry() -> FactExtractorRegistry:
    registry = FactExtractorRegistry()
    registry.register(MealExtractor())
    registry.register(PassageExtractor())
    registry.register(PartnerSightingExtractor())
    registry.register(CaptureExtractor())
    registry.register(CreatureEmergenceExtractor())
    registry.register(CombatFactExtractor())
    registry.register(SightDeltaExtractor())
    return registry


class FactLedger:
    """Owns short-lived witnessed facts since last delivery and per-plan progress."""

    MAX_SINCE = 8
    MAX_PLAN_PROGRESS = 12

    def __init__(self) -> None:
        self._since: list[WitnessedFact] = []
        self._omitted: int = 0
        self._seen_keys: set[tuple[Any, ...]] = set()
        self._plan_progress: dict[str, list[WitnessedFact]] = {}

    def reset(self) -> None:
        self._since.clear()
        self._omitted = 0
        self._seen_keys.clear()
        self._plan_progress.clear()

    def record_plan_start(self, plan_id: str, frame: FrameSnapshot | None = None) -> None:
        self._plan_progress.setdefault(plan_id, [])

    def record(self, facts: list[WitnessedFact], *, active_plan_id: str | None = None) -> None:
        for fact in facts:
            dedup_key = (fact.kind, fact.room, fact.epoch, fact.tick, fact.summary)
            if dedup_key in self._seen_keys:
                continue
            self._seen_keys.add(dedup_key)
            if len(self._seen_keys) > 256:
                self._seen_keys.clear()
                self._seen_keys.add(dedup_key)

            # Coalesce repeated partner sightings or identical sight-delta flicker in the same room/epoch.
            if fact.kind in ("partner_seen", "partner_left_view"):
                for existing in list(self._since):
                    if existing.kind == fact.kind and existing.room == fact.room and existing.epoch == fact.epoch:
                        self._since.remove(existing)
                        self._omitted += 1
                        break
            elif fact.kind in ("sight_appeared", "sight_vanished"):
                for existing in list(self._since):
                    if (
                        existing.kind == fact.kind
                        and existing.room == fact.room
                        and existing.epoch == fact.epoch
                        and existing.summary == fact.summary
                    ):
                        self._since.remove(existing)
                        self._omitted += 1
                        break

            self._since.append(fact)
            if len(self._since) > self.MAX_SINCE:
                self._since.pop(0)
                self._omitted += 1

            if active_plan_id is not None and fact.kind in (
                "ate",
                "room_transfer",
                "capture_ended",
                "combat_hit",
                "combat_result",
            ):
                bucket = self._plan_progress.setdefault(active_plan_id, [])
                bucket.append(fact)
                if len(bucket) > self.MAX_PLAN_PROGRESS:
                    bucket.pop(0)

    def peek_since(self) -> tuple[list[dict[str, Any]], int]:
        return [fact.to_dict() for fact in self._since], self._omitted

    def consume_since(self) -> tuple[list[dict[str, Any]], int]:
        items, omitted = self.peek_since()
        self._since.clear()
        self._omitted = 0
        return items, omitted

    def plan_progress(self, plan_id: str | None) -> list[str]:
        if not plan_id:
            return []
        return [fact.summary for fact in self._plan_progress.get(plan_id, ())]

    def plan_facts(self, plan_id: str | None) -> list[WitnessedFact]:
        if not plan_id:
            return []
        return list(self._plan_progress.get(plan_id, ()))

    def prune_plans(self, keep_ids: set[str]) -> None:
        for key in list(self._plan_progress):
            if key not in keep_ids:
                del self._plan_progress[key]
