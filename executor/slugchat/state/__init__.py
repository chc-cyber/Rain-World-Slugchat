"""Single-owner observation normalization, fact extraction, and map memory updates."""

from slugchat.state.facts import (
    CaptureExtractor,
    FactLedger,
    MealExtractor,
    PassageExtractor,
    PartnerSightingExtractor,
    default_fact_registry,
)
from slugchat.state.observer import WorldObserver

__all__ = [
    "CaptureExtractor",
    "FactLedger",
    "MealExtractor",
    "PassageExtractor",
    "PartnerSightingExtractor",
    "WorldObserver",
    "default_fact_registry",
]
