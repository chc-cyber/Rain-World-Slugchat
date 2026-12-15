"""A role's live food policy for one authorized goal."""

from dataclasses import dataclass, field, replace


@dataclass
class ForageStrategy:
    goal_id: str
    food_target: int
    food_minimum: int
    food_maximum: int
    on_target: str | None = None
    rain_reserve_ticks: int = 0
    revision: int = 0
    skip_revision: int = 0
    skipped_food: set[str] = field(default_factory=set)

    def snapshot(self):
        return {"goalId": self.goal_id, "revision": self.revision, "foodTarget": self.food_target,
                "foodNeeded": self.food_minimum, "foodMax": self.food_maximum,
                "onTarget": self.on_target or "default", "rainReserveTicks": self.rain_reserve_ticks}

    def update(self, *, food_target, on_target, rain_reserve_ticks, skip_current):
        before = self.snapshot()
        for key, value in (("food_target", food_target), ("on_target", on_target),
                           ("rain_reserve_ticks", rain_reserve_ticks)):
            if value is not None:
                setattr(self, key, value)
        if skip_current or self.snapshot() != before:
            self.revision += 1
        if skip_current:
            self.skip_revision = self.revision
        return self.revision != before["revision"]

    def reserve(self, budget):
        return replace(budget, margin=budget.margin + self.rain_reserve_ticks) if self.rain_reserve_ticks else budget

    def stop_food(self, state, started_revision):
        if self.skip_revision > started_revision:
            return "forage_skipped"
        if state["food"] >= self.food_target:
            return "forage_target_reached"
        return None

    def return_reason(self, state, budget):
        if self.on_target == "shelter" and state["food"] >= self.food_target:
            return "forage_target_reached"
        if self.rain_reserve_ticks and budget.remaining < budget.required + self.rain_reserve_ticks:
            return "forage_rain_reserve"
        return None
