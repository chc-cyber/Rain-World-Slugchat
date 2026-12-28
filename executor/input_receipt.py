"""Match native input to the actor and observation that produced it."""

ACTOR_SCOPE = ("slot", "room", "epoch", "storySession")

def scoped_input(state):
    receipt = state.get("appliedInput")
    if (isinstance(receipt, dict) and receipt.get("tick") == state.get("tick")
            and all(receipt.get(key) == state.get(key) for key in ACTOR_SCOPE)):
        return receipt
    return None


def applied_action(state, *, coast=False):
    if receipt := scoped_input(state):
        if receipt.get("action"):
            return receipt["action"]
        lease = state.get("inputLease") or {}
        bounded_stop = (receipt.get("reason") in ("continuous_support_ended", "corridor_entry_window_ended",
                                                 "corridor_entry_clearance_ended")
                        and lease.get("action") == state.get("lastApplied") and lease.get("remaining") == 0)
        if coast and receipt.get("source") == "idle" and (receipt.get("reason") == "input_frames_complete" or bounded_stop):
            # An already applied pulse can still be moving the two chunks.
            # The caller must verify its own bounded displacement and scope.
            return state.get("lastApplied")
    return None


def input_keys(state):
    return scoped_input(state) or {}


def action_motion(state, request):
    motion = state.get("nativeMotion") or {}
    if request and motion.get("action") == request[0] and request[1] < (motion.get("inputTick") or 0) <= state["tick"]:
        return motion
    return {}


def floor_launch(motion, tick):
    launch = motion.get("launchTick") or 0
    if motion.get("fromSupport") == "floor" and (motion.get("inputTick") or 0) <= launch <= tick:
        return launch
    return None


def flat_walk_receipt(state, action, started, lane):
    result = state.get("flatFloor") or {}
    if (action is not None and result.get("action") == action
            and all(result.get(key) == state.get(key) for key in ACTOR_SCOPE)
            and (result.get("fromX"), result.get("toX"), result.get("row")) == lane
            and started <= result.get("startedTick", -1) <= result.get("tick", -1) <= state["tick"]):
        return result
    return None
