"""Intent execution, physical handoff guards, choice catalog, and attention scheduling."""

from slugchat.runtime.catalog import ChoiceCatalog
from slugchat.runtime.handoff import (
    intent_selection_ready,
    manual_frame,
    native_owns_motion,
    recover_after_defense,
    witness_stop,
)
from slugchat.runtime.intent_engine import IntentEngine, SkillContext

__all__ = [
    "ChoiceCatalog",
    "IntentEngine",
    "SkillContext",
    "intent_selection_ready",
    "manual_frame",
    "native_owns_motion",
    "recover_after_defense",
    "witness_stop",
]
