"""Built-in pluggable skills and default SkillRegistry builder."""

from slugchat.registries import SkillRegistry
from slugchat.skills.combat import CombatSkill
from slugchat.skills.control import ControlSkill
from slugchat.skills.coop import CoopSkill
from slugchat.skills.drop import DropSkill
from slugchat.skills.forage import ForageSkill
from slugchat.skills.pickup import PickupSkill
from slugchat.skills.shelter import ShelterSkill
from slugchat.skills.travel import TravelSkill


def default_skill_registry() -> SkillRegistry:
    registry = SkillRegistry()
    registry.register(TravelSkill())
    registry.register(ForageSkill())
    registry.register(ShelterSkill())
    registry.register(PickupSkill())
    registry.register(DropSkill())
    registry.register(CombatSkill())
    registry.register(CoopSkill())
    registry.register(ControlSkill())
    return registry


__all__ = [
    "CombatSkill",
    "ControlSkill",
    "CoopSkill",
    "DropSkill",
    "CoopSkill",
    "ForageSkill",
    "PickupSkill",
    "ShelterSkill",
    "TravelSkill",
    "default_skill_registry",
]
