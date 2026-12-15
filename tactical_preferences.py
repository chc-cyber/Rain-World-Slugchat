"""Role contract for advance preferences applied by the native defense controller."""

import asyncio
import json
from dataclasses import dataclass
from hashlib import sha256
from math import isfinite
from typing import Literal, get_args
from uuid import uuid4

from actor_session import ActorSessionIdentity, actor_scope
from memory import player_data_directory
from threat_state import emergency_danger


TacticalPreference = Literal["native_default", "evade_first", "deter_with_rock", "spear_counter", "prioritize_rescue"]
RetreatBias = Literal["leave_room", "high_ground", "stay_near_ally"]
Loadout = Literal["light", "deter", "armed"]
TACTICAL_PREFERENCES = get_args(TacticalPreference)
RETREAT_BIASES = get_args(RetreatBias)
LOADOUTS = get_args(Loadout)
UNCHANGED = object()
NATIVE_TACTICS = {
    "preference": "tacticalPreference", "courage": "courage", "retreat_bias": "retreatBias",
    "loadout": "loadout", "rescue": "rescueEnabled",
}
ADVANCED_TACTICS = frozenset(("stance", "retreat_bias", "loadout", "rescue"))
RETRYABLE_TACTICS = frozenset(("unknown_operation", "stale_observation", "actor_identity_changed",
                              "danger_active", "stale_danger_generation", "stale_story_session",
                              "sandbox_identity_changed"))


@dataclass(frozen=True)
class StanceSpec:
    engage: TacticalPreference = "native_default"
    courage: int = 0
    retreat_bias: RetreatBias = "leave_room"
    loadout: Loadout = "light"
    rescue: bool = False
    hunt_policy: str | None = None
    social_posture: str | None = None

    def settings(self):
        return {"preference": self.engage, "courage": self.courage, "retreat_bias": self.retreat_bias,
                "loadout": self.loadout, "rescue": self.rescue}


StanceRegistry = {
    "ghost": StanceSpec(engage="evade_first"),
    "skirmisher": StanceSpec("spear_counter", 55, "high_ground", "deter", True),
    "hunter": StanceSpec("spear_counter", 85, "high_ground", "armed", True),
    "guardian": StanceSpec("spear_counter", 65, "stay_near_ally", "armed", True),
}


def setting_error(key, value):
    choices = {"preference": TACTICAL_PREFERENCES, "retreat_bias": RETREAT_BIASES, "loadout": LOADOUTS}
    if key in choices and value not in choices[key]:
        return "invalid_tactical_preference" if key == "preference" else f"invalid_{key}"
    if key == "courage" and (type(value) is not int or not 0 <= value <= 100):
        return "invalid_courage"
    if key == "rescue" and type(value) is not bool:
        return "invalid_rescue"
    if key == "stance" and (not isinstance(value, str) or value not in StanceRegistry):
        return "invalid_stance"


def effective_tactics(state):
    effective = {name: state.get(field) for name, field in NATIVE_TACTICS.items()}
    if effective["rescue"] is None:
        effective["rescue"] = effective["preference"] == "prioritize_rescue"
    return effective


def encounter_active(state):
    return bool(state.get("defenseActive")) or emergency_danger(state)


def merge_item_values(existing, changes):
    """Resolve an actor's incremental overrides. Null removes the selected override."""
    if changes is None:
        return {}
    if not isinstance(changes, dict):
        raise ValueError("invalid_item_values")
    merged = dict(existing)
    for key, value in changes.items():
        if not isinstance(key, str) or not key.strip() or len(key) > 128:
            raise ValueError("invalid_item_key")
        if value is None:
            merged.pop(key, None)
            continue
        if type(value) in (float, int):
            value = {"baseValue": value}
        if not isinstance(value, dict) or not value or value.keys() - {"baseValue", "protectFromAutoDrop"}:
            raise ValueError("invalid_item_value")
        if "baseValue" in value:
            weight = value["baseValue"]
            if type(weight) not in (float, int) or not 0 <= weight or not isfinite(weight):
                raise ValueError("invalid_item_value")
        if "protectFromAutoDrop" in value and type(value["protectFromAutoDrop"]) is not bool:
            raise ValueError("invalid_item_protection")
        merged[key] = {**merged.get(key, {}), **value}
    return merged
TACTICAL_PREFERENCE_RULE = (
    ' When tacticalPlan is present, optionally set tactical_preference before an emergency to native_default, '
    'evade_first, deter_with_rock, spear_counter, or prioritize_rescue. Use null to keep the current preference. '
    'Native defense uses this preference. spear_counter also allows risky spear foraging during an authorized forage. '
    'Include it with a goal choice or without movement.'
)


def tactical_plan(state):
    preference = state.get("tacticalPreference")
    configurable = state.get("tacticalConfigSupported") is True
    if (state.get("status") == "ready" and preference in TACTICAL_PREFERENCES
            and (configurable or not emergency_danger(state)) and type(state.get("epoch")) is int
            and type(state.get("dangerGeneration")) is int):
        plan = {"preference": preference, "epoch": state["epoch"], "dangerGeneration": state["dangerGeneration"]}
        if type(state.get("courage")) is int:
            plan["courage"] = state["courage"]
        if values := state.get("itemValueOverrides"):
            plan["itemValueOverrides"] = values
        if configurable:
            plan["effective"] = effective_tactics(state)
            if stance := state.get("tacticalStance"):
                plan["stance"] = stance
        return plan


async def apply_tactical_fields(game, state, **fields):
    await game.request("tactical_preference", epoch=state["epoch"], target=state["slot"],
                       dangerGeneration=state["dangerGeneration"], **fields, **tactical_scope_fields(state))


async def apply_preference(game, state, preference):
    await apply_tactical_fields(game, state, tacticalPreference=preference)


async def apply_courage(game, state, courage):
    await game.request("actor_courage", epoch=state["epoch"], target=state["slot"], courage=courage,
                       **tactical_scope_fields(state))


def tactical_scope_fields(state):
    habitat = state.get("habitat") or {}
    return {"expectedCampaign": habitat.get("campaign"), "expectedSaveSlot": habitat.get("saveSlot"),
            "expectedSeed": habitat.get("seed"), "tacticalStorySession": state.get("storySession"),
            **({"expectedSandboxSessionId": state.get("sandboxSessionId")} if state.get("sessionMode") == "sandbox" else {})}


def profile_identity(actor):
    identity = ActorSessionIdentity.from_actor(actor)
    if identity is None:
        raise ValueError("actor_identity_unavailable")
    return identity


class ActorProfileStore:
    """Store story tactics on disk and keep only the active sandbox profile in memory."""

    def __init__(self):
        self.lock = asyncio.Lock()
        self.saved = {}

    @staticmethod
    def file(actor):
        identity = profile_identity(actor)
        if not identity.persistent:
            raise ValueError("sandbox_profile_has_no_file")
        key = sha256(json.dumps(identity.actor, ensure_ascii=True).encode()).hexdigest()[:24]
        return player_data_directory() / f"tactical-preference-{key}.json"

    def discard_ephemeral(self, keep=None):
        identity = ActorSessionIdentity.from_actor(keep)
        key = identity.key if identity is not None else None
        for previous in tuple(self.saved):
            if previous[0] == "sandbox" and previous != key:
                del self.saved[previous]

    def profile(self, actor):
        identity = profile_identity(actor)
        key = identity.key
        if not identity.persistent:
            return self.saved.get(key, {})
        if key not in self.saved:
            path = self.file(identity)
            values = {}
            # Older executors stored courage in a separate file with the same identity digest.
            legacy = path.with_name(path.name.replace("tactical-preference-", "courage-", 1))
            for source in (legacy, path):
                try:
                    row = json.loads(source.read_text(encoding="utf-8"))
                except (OSError, ValueError):
                    continue
                if not isinstance(row, dict) or row.get("identity") != identity.actor:
                    continue
                for field in (*NATIVE_TACTICS, "stance"):
                    if field in row and not setting_error(field, row[field]):
                        values[field] = row[field]
                if "item_value_overrides" in row:
                    try:
                        values["item_value_overrides"] = merge_item_values({}, row["item_value_overrides"])
                    except (ValueError, OverflowError):
                        pass
            self.saved[key] = values
        return self.saved[key]

    def write(self, actor, preference=None, *, courage=None, item_values=UNCHANGED,
              stance=None, retreat_bias=None, loadout=None, rescue=None):
        identity = profile_identity(actor)
        values = dict(self.profile(identity))
        fields = dict(preference=preference, courage=courage, stance=stance, retreat_bias=retreat_bias,
                      loadout=loadout, rescue=rescue)
        values.update((key, value) for key, value in fields.items() if value is not None)
        if item_values is not UNCHANGED:
            values["item_value_overrides"] = merge_item_values(values.get("item_value_overrides", {}), item_values)
        if not identity.persistent:
            self.discard_ephemeral(keep=identity)
            self.saved[identity.key] = values
            return True
        path = self.file(identity)
        draft = path.with_suffix(f".{uuid4().hex}.tmp")
        try:
            path.parent.mkdir(parents=True, exist_ok=True)
            draft.write_text(json.dumps({"identity": identity.actor, **values}) + "\n", encoding="utf-8")
            draft.replace(path)
            self.saved[identity.key] = values
        except OSError:
            return False
        finally:
            try:
                draft.unlink(missing_ok=True)
            except OSError:
                pass
        return True

    def native_updates(self, state, identity):
        saved = self.profile(identity)
        return {field: saved[name] for name, field in NATIVE_TACTICS.items()
                if name in saved and state.get(field) != saved[name]
                and (name not in ADVANCED_TACTICS or state.get("tacticalConfigSupported") is True)
                and (name != "preference" or state.get(field) in TACTICAL_PREFERENCES)}

    def matches(self, state, identity):
        return not self.native_updates(state, identity)

    def annotate(self, state, identity):
        saved = self.profile(identity)
        if "item_value_overrides" in saved:
            state["itemValueOverrides"] = saved["item_value_overrides"]
        if (state.get("tacticalConfigSupported") is True and "stance" in saved and self.matches(state, identity)):
            state["tacticalStance"] = saved["stance"]

    async def restore_actor_profile(self, game, state, binding):
        scope = actor_scope(state)
        if scope is None or binding != scope or state.get("status") != "ready" or state.get("carried"):
            return state
        async with self.lock:
            return await self.apply_saved_profile(game, state, scope[0])

    async def apply_saved_profile(self, game, state, identity, *, courage_during_encounter=False, native_errors=None):
        """Called with the store locked so a concurrent update cannot replace the saved values."""
        self.annotate(state, identity)
        updates = self.native_updates(state, identity)
        if not updates:
            return state
        configurable = state.get("tacticalConfigSupported") is True
        if configurable and encounter_active(state):
            if updates.get("rescueEnabled") is True:
                updates = {"rescueEnabled": True}
            elif courage_during_encounter and "courage" in updates:
                updates = {"courage": updates["courage"]}
                configurable = False
            else:
                return state
        elif not configurable and emergency_danger(state) and not courage_during_encounter:
            return state
        try:
            if configurable:
                await apply_tactical_fields(game, state, **updates)
            else:
                if "tacticalPreference" in updates:
                    await apply_preference(game, state, updates["tacticalPreference"])
                if "courage" in updates:
                    await apply_courage(game, state, updates["courage"])
        except ValueError as error:
            if native_errors is not None:
                native_errors.append(str(error))
            if str(error) not in RETRYABLE_TACTICS:
                raise
        fresh = await game.observe()
        if actor_scope(fresh) == (profile_identity(identity).actor, state.get("storySession")):
            self.annotate(fresh, identity)
        return fresh


async def update_actor_tactics(backend, preference, courage, item_values, *, stance=None, retreat_bias=None,
                               loadout=None, rescue=None):
    edits = {key: value for key, value in (("stance", stance), ("preference", preference), ("courage", courage),
             ("retreat_bias", retreat_bias), ("loadout", loadout), ("rescue", rescue)) if value is not None}
    if not edits and item_values is UNCHANGED:
        return {"status": "rejected", "reason": "no_tactical_change"}
    for key, value in edits.items():
        if reason := setting_error(key, value):
            return {"status": "rejected", "reason": reason}
    if stance is not None:
        edits = {**StanceRegistry[stance].settings(), **edits}
    session = backend.goal_session
    store = session.actor_profile
    async with session.settlement_lock, store.lock, backend.connected() as game:
        state = await game.observe()
        scope = actor_scope(state)
        if scope is None or session.binding != scope or backend.goal_session is not session:
            return {"status": "rejected", "reason": "story_not_bound"}
        identity = profile_identity(scope[0])
        if edits and state.get("status") != "ready":
            return {"status": "rejected", "reason": "stale_observation"}
        configurable = state.get("tacticalConfigSupported") is True
        advanced = bool(ADVANCED_TACTICS.intersection(edits))
        if advanced and not configurable:
            return {"status": "rejected", "reason": "tactical_config_unavailable"}
        in_danger = encounter_active(state) if configurable else emergency_danger(state)
        hot_rescue = in_danger and edits.get("rescue") is True
        if in_danger and (advanced or preference is not None) and not hot_rescue:
            return {"status": "rejected", "reason": "danger_active"}
        if "preference" in edits and state.get("tacticalPreference") not in TACTICAL_PREFERENCES:
            return {"status": "rejected", "reason": "tactical_preference_unavailable"}
        try:
            saved = store.write(identity, item_values=item_values, **edits)
        except (ValueError, OverflowError):
            return {"status": "rejected", "reason": "invalid_item_values"}
        if not saved:
            return {"status": "rejected", "reason": "actor_profile_write_failed"}
        result = {"status": "accepted", "saved": identity.persistent}
        if not identity.persistent:
            result.update(ephemeral=True, nativeApplied=True)
        if item_values is not UNCHANGED:
            result["itemValueOverrides"] = store.profile(identity)["item_value_overrides"]
        fresh = state
        if edits:
            result.update((key, edits[key]) for key in ("preference", "courage", "stance") if key in edits)
            result["applies"] = "current_encounter" if hot_rescue and edits.keys() == {"rescue"} else "next_encounter"
            # The committed profile is authoritative across frames and reconnects.
            # A stale or lost native reply can be retried from the same saved profile.
            native_errors = []
            try:
                observed = await store.apply_saved_profile(
                    game, state, identity, courage_during_encounter=edits.keys() == {"courage"},
                    native_errors=native_errors)
            except (ValueError, OSError, TimeoutError) as error:
                result["nativeApplied"] = False
                result["nativeError"] = native_errors[0] if native_errors else str(error) or type(error).__name__
            else:
                same_scope = actor_scope(observed) == scope and session.binding == scope and backend.goal_session is session
                if same_scope:
                    fresh = observed
                result["nativeApplied"] = same_scope and store.matches(observed, identity)
                if native_errors:
                    result["nativeError"] = native_errors[0]
                elif not result["nativeApplied"]:
                    result["nativeError"] = "native_tactics_mismatch" if same_scope else "actor_identity_changed"
        if configurable:
            result["effective"] = effective_tactics(fresh)
        return result
