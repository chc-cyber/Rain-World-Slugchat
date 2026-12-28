"""Timing and entry requirements for the shared support route."""

from dataclasses import dataclass


@dataclass(frozen=True)
class MotionProfile:
    lease_frames: int = 0
    prefetch_frames: int = 0
    settle_frames: tuple[int, int] | None = None
    risk_ticks: int = 0


MOTION_PROFILES = {
    "flat_walk": MotionProfile(16, 4),
    "slope_walk": MotionProfile(16, 4),
    "beam_climb": MotionProfile(16, 4),
    "corridor_move": MotionProfile(16, 4),
    "corridor_entry": MotionProfile(12, 0),
    "pole_jump": MotionProfile(settle_frames=(3, 6), risk_ticks=8),
    "narrow_ledge_jump": MotionProfile(settle_frames=(3, 6), risk_ticks=10),
    "edge_takeoff": MotionProfile(settle_frames=(3, 6), risk_ticks=6),
}

EDGE_MOTION = {
    "walk": "flat_walk", "climb": "beam_climb", "slope_walk": "slope_walk", "corridor_move": "corridor_move",
    "jump_grab": "pole_jump", "jump_land": "edge_takeoff", "step_up": "edge_takeoff", "beam_transfer": "pole_jump",
    "ledge": "edge_takeoff", "ledge_gap": "narrow_ledge_jump", "ledge_slope": "narrow_ledge_jump",
    "slope_ledge": "narrow_ledge_jump",
}

PHYSICAL_BLOCKERS = frozenset(("missed_pole_grab", "slip_before_takeoff", "corridor_blocked"))


def stability_weight(state):
    value = state.get("stability")
    return float(value) if type(value) in (int, float) and 0 <= value <= 1 else .5


def edge_profile(kind):
    return MOTION_PROFILES.get(EDGE_MOTION.get(kind))


def settle_ticks(state, profile):
    low, high = profile.settle_frames
    return round(low + (high - low) * stability_weight(state))


@dataclass
class SettleGate:
    seen: bool = False

    def ready(self, state, profile, *, attached=False):
        if not state.get("motionProfilesSupported"):
            return True
        self.seen = True
        observed = state.get("beamSettleFrames" if attached else "groundSettleFrames") or 0
        return observed >= settle_ticks(state, profile)
