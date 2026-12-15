"""Hold and release the native hibernation input once the actor is stable."""

from input_receipt import applied_action, scoped_input, input_keys


class ShelterRest:
    def __init__(self):
        self.scope = None
        self.started = 0
        self.released = False
        self.actions = {}
        self.press = None

    def note(self, state, plan, action):
        if action and plan == "shelter_rest":
            self.actions[action] = state["tick"]
            if len(self.actions) > 12:
                self.actions.pop(next(iter(self.actions)))

    def observe_input(self, state):
        issued = self.actions.get(applied_action(state))
        if (issued is not None and self.press is None and state["tick"] > issued
                and (keys := scoped_input(state)) and keys.get("source") == "command"
                and keys.get("x", 0) == 0 and keys.get("y") == -1):
            self.press = state["tick"]

    @staticmethod
    def still(state):
        return (state.get("grounded", not state["habitat"].get("tiles"))
                and state.get("bodyMode") not in ("CorridorClimb", "Swimming", "ZeroG")
                and abs(state.get("vx") or 0) <= 2.5 and abs(state.get("vy") or 0) <= 2.5)

    def choose(self, state, *, fed=True):
        if not self.still(state):
            return "shelter_settle", {"frames": 4}
        if not fed:
            return "shelter_wait", {"frames": 20}
        tick = state["tick"]
        scope = state.get("slot"), state.get("storySession"), state["epoch"], state["room"], state["habitat"]["cycle"]
        if self.scope != scope:
            self.scope, self.started, self.released = scope, tick, False
            self.actions.clear()
            self.press = None
        # Native readiness replaces the HUD cue when a fed player already
        # qualifies for a win. The counter drives the HUD's shake otherwise.
        ready = state.get("restReady")
        charged = (state.get("restCharge") or 0) > 10
        began = self.press if self.actions else self.started
        if (began is not None and input_keys(state).get("y") == -1 and tick - began >= 12
                and (ready is not False or charged)):
            self.released = True
        if self.released:
            return "shelter_release", {"frames": 60}
        return "shelter_rest", {"frames": 80, "y": -1}
