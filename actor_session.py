"""Identity of one native role, with an explicit persistence boundary."""

from dataclasses import dataclass


@dataclass(frozen=True)
class ActorSessionIdentity:
    mode: str
    parts: tuple

    @property
    def persistent(self):
        return self.mode == "story"

    @property
    def slot(self):
        return self.parts[-1]

    @property
    def key(self):
        return self.mode, *self.parts

    @property
    def actor(self):
        # Story records already use [campaign, saveSlot, seed, slot].
        return list(self.parts if self.persistent else self.key)

    @classmethod
    def from_actor(cls, actor):
        if isinstance(actor, cls):
            return actor
        if not isinstance(actor, (list, tuple)) or len(actor) != 4:
            return None
        first, second, third, slot = actor
        if type(slot) is not int or not 1 <= slot <= 4:
            return None
        if first == "sandbox":
            if isinstance(second, str) and second.strip() and type(third) is int:
                return cls("sandbox", (second, third, slot))
            return None
        if isinstance(first, str) and first and type(second) is int and second >= 0 and type(third) is int:
            return cls("story", tuple(actor))
        return None

    @classmethod
    def from_observation(cls, state):
        habitat = state.get("habitat") or {}
        mode, slot = state.get("sessionMode"), state.get("slot")
        if mode == "sandbox":
            if habitat.get("campaign") is None:
                return cls.from_actor(("sandbox", state.get("arenaName"), state.get("sandboxSessionId"), slot))
            return None
        if mode is not None and mode != "story":
            return None
        return cls.from_actor((habitat.get("campaign"), habitat.get("saveSlot"), habitat.get("seed"), slot))


def actor_goal_profile(state):
    identity = ActorSessionIdentity.from_observation(state)
    if (identity is None and state.get("sessionMode") in (None, "story")
            and state.get("menuSoloAuthorized") is True and state.get("soloAvailable")
            and (state.get("slot") == 1 or state.get("status") == "no_p2" and state.get("sessionMode") is None)):
        identity = ActorSessionIdentity.from_actor(
            (state.get("soloCampaign"), state.get("soloSaveSlot"), state.get("soloSeed"), 1))
    return identity.actor if identity is not None else None


def actor_scope(state):
    profile, session = actor_goal_profile(state), state.get("storySession")
    return (profile, session) if profile is not None and type(session) is int else None
