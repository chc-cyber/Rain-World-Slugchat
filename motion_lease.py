"""Pace native navigation renewal and bounded interaction inputs."""
from time import monotonic


async def release_motion(game):
    if game.has_input:
        await game.request("release")


def prepare_motion_lease(state, plan, inputs, *, target=None):
    return inputs


def motion_renewal_delay(brain, plan, inputs):
    return .1 if "navigation" in inputs else brain.feedback_frames(plan, inputs) / 40


def motion_renewal_time(brain, plan, inputs, sent_at, received_at):
    return received_at + motion_renewal_delay(brain, plan, inputs)


async def survival_pulse(game, state, brain, plan, inputs, *, planner=None, options=None):
    from route_debug import route_command_args
    route = route_command_args(state, brain, plan, inputs, planner)
    sent_at = monotonic()
    try:
        action = await game.act(state, avoidDanger=True, **(options or {}), **route, **inputs)
    except ValueError as error:
        return None, inputs, route, sent_at, error
    return action, inputs, route, sent_at, None
