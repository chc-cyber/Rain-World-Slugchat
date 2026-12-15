"""Inspect observed fruit terminal descriptors; native primitives select routes."""







GROUND_LIMIT = 5
AIR_LIMIT = 3


def coordinates(value, size):
    if (isinstance(value, (list, tuple)) and len(value) == size
            and all(type(axis) is int and axis >= 0 for axis in value)):
        return tuple(value)
    return ()


def fruit_approach_key(hint):
    finish, direction = hint.get("finish"), hint.get("direction")
    return (finish if isinstance(finish, str) else None, coordinates(hint.get("at"), 2), coordinates(hint.get("beam"), 3),
            direction if finish == "air_pickup" and type(direction) is int else None,
            coordinates(hint.get("landing"), 3))


def fruit_approach_options(mark):
    """Keep the original hints usable and recheck each terminal descriptor."""
    if not isinstance(mark, dict) or mark.get("kind") != "food" or mark.get("itemType") != "DangleFruit":
        return
    seen = set()
    for field, allowed, limit in (("foodApproach", {"pickup", "jump", "beam"}, GROUND_LIMIT),
                                  ("foodAirApproach", {"air_pickup"}, AIR_LIMIT)):
        primary = mark.get(field)
        if not isinstance(primary, dict):
            continue
        alternatives = primary.get("alternatives")
        if not isinstance(alternatives, (list, tuple)):
            alternatives = ()
        for hint in (primary, *alternatives[:limit - 1]):
            if not isinstance(hint, dict):
                continue
            key = fruit_approach_key(hint)
            finish, at, beam, direction, landing = key
            if finish not in allowed or not at or key in seen:
                continue
            if finish in ("beam", "air_pickup") and (
                    not beam or beam[1] != at[1] or beam[2] <= beam[1] or abs(beam[0] - at[0]) > 1):
                continue
            if finish == "air_pickup" and (type(direction) is not int or direction not in (-1, 1)
                                             or not landing or landing[0] > landing[1]):
                continue
            seen.add(key)
            if finish == "pickup":
                terminal_ticks = 4
            elif finish == "jump":
                terminal_ticks = 18
            else:
                terminal_ticks = (32 if finish == "air_pickup" else 20) + 7 * (beam[2] - beam[1])
            yield key, ("floor" if finish == "pickup" else "stand", *at), terminal_ticks, hint
