"""Observe native follow/rendezvous/wait navigation; C# owns its shared executor."""


class CompanionSupport:
    def __init__(self):
        self.feedback = self.attempt = self.support_tile = None
        self.key = None

    def choose(self, state):
        target = state.get("supportNavigation") or {}
        receipt = state.get("primitiveNavigation") or {}
        if target.get("kind") not in ("follow", "rendezvous", "wait"):
            self.feedback = None
            return None
        self.feedback = {"supportKind": target.get("kind"), "supportId": target.get("id"),
                         "status": receipt.get("status", "waiting"), "supportReceipt": receipt}
        return None

    async def send(self, game, state, *, phase=None, trace=None):
        self.choose(state)
        if self.feedback and trace:
            trace("companion_support", state, **self.feedback)

    def rejected(self, tick):
        self.feedback = None
