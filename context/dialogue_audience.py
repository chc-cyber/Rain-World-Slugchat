"""Respect the native recipient list, with compatibility for old observations."""


def heard_by(message, slot):
    audience = message.get("heardSlots")
    return slot in audience if audience is not None else message.get("heardBy") == slot


def delivered(message):
    audience = message.get("heardSlots")
    return bool(audience if audience is not None else message.get("heardBy"))


def teammate_audible(state, slot):
    audience = state.get("audibleSlots")
    if audience is not None:
        return slot in audience
    return bool(state.get("canHearPartner")) and (slot is None or slot in (1, 2) and state.get("slot") == 3 - slot)
