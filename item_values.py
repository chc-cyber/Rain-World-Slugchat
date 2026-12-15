"""Shared value and automatic placement policy for observed items."""

from dataclasses import dataclass
from types import MappingProxyType


@dataclass(frozen=True)
class ItemValue:
    category: str
    base_value: float
    protect_from_auto_drop: bool


FOOD = ItemValue("food", 1.15, True)
PEARL = ItemValue("treasure", .8, True)
UNKNOWN = ItemValue("unknown", 0, True)
DEFAULT_ITEM_VALUES = MappingProxyType({
    "Food": FOOD,
    "Rock": ItemValue("weapon", .45, False),
    "Spear": ItemValue("weapon", .95, True),
    "Pearl": PEARL,
    "DataPearl": PEARL,
    "Lantern": ItemValue("light", .65, False),
})
DETERRENTS = frozenset(("Rock", "FlareBomb"))
DEFENSIVE_WEAPONS = DETERRENTS | {"Spear"}
LOADOUT_WEAPON_VALUES = {
    "light": {kind: ItemValue("weapon", 0, False) for kind in DEFENSIVE_WEAPONS},
    "deter": {kind: ItemValue("weapon", .8, True) for kind in DETERRENTS},
    "armed": {"Spear": ItemValue("weapon", 1.15, True),
              **{kind: ItemValue("weapon", .7, True) for kind in DETERRENTS}},
}


def loadout_wants_item(state, item):
    """Reserve one deterrent and, when armed, one spear."""
    kind = item.get("itemType")
    loadout = state.get("loadout")
    if kind not in DEFENSIVE_WEAPONS or loadout not in LOADOUT_WEAPON_VALUES:
        return True
    if loadout == "light" or loadout == "deter" and kind == "Spear":
        return False
    reserved = DETERRENTS if kind in DETERRENTS else {"Spear"}
    return not any(held.get("itemType") in reserved for held in (state.get("heldItems") or ()))


def item_value(state, item):
    """Apply the type override first, then the concrete item's override."""
    kind = item.get("foodCreatureType") or item.get("itemType")
    food = item.get("kind") in ("food", "forage_prey") or item.get("carryValue") == "food"
    loadout = LOADOUT_WEAPON_VALUES.get(state.get("loadout"), {})
    profile = FOOD if food else loadout.get(kind, DEFAULT_ITEM_VALUES.get(kind, UNKNOWN))
    values = state.get("itemValueOverrides") or {}
    alias = "Pearl" if kind == "DataPearl" else None
    overrides = {}
    for key in ("Food" if food else None, alias, item.get("itemType"), kind, item.get("itemId")):
        if key is not None and (override := values.get(key)):
            overrides.update(override)
    value = overrides.get("baseValue", profile.base_value)
    protected = overrides.get("protectFromAutoDrop", profile.protect_from_auto_drop)
    habitat = state.get("habitat") or {}
    held = state.get("heldItems") or ()
    environment = state.get("environment") or {}
    if profile.category == "food":
        needed = habitat.get("foodNeeded") or 0
        hunger = max(0, needed - state.get("food", 0)) / max(1, needed)
        value *= 1 + .8 * hunger
    elif profile.category == "weapon":
        armed = any(loadout.get(other.get("itemType"), DEFAULT_ITEM_VALUES.get(other.get("itemType"), UNKNOWN)).category == "weapon"
                    and other.get("itemId") != item.get("itemId") for other in held)
        value *= .65 if armed else 1.35
    elif profile.category == "light":
        value *= environment.get("lightValueMultiplier") or 1
        protected |= bool(environment.get("protectLight"))
    return ItemValue(profile.category, value, protected)


def survival_food_needed(state):
    habitat = state.get("habitat") or {}
    need, current = habitat.get("foodNeeded"), state.get("food")
    rain = habitat.get("rainTicks")
    return (type(need) is int and type(current) is int and current < need and
            type(rain) is int and 0 < rain and (rain <= 1800 or current == 0 and need > 1 and rain <= 3600))
