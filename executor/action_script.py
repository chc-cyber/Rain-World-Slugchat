"""Typed game input for a model-authored, short action script."""

from typing import Annotated, Literal

from pydantic import BaseModel, ConfigDict, Field, model_validator


MAX_SCRIPT_STEPS = 8
MAX_SCRIPT_TICKS = 120
EntityId = Annotated[str | None, Field(pattern=r"^[A-Za-z0-9_.:-]{1,48}$")]
MouthCoordinate = Annotated[int | None, Field(ge=0, le=5000, strict=True)]
WorldCoordinate = Annotated[float, Field(ge=-100000, le=100000, allow_inf_nan=False)]


class ActionScriptStart(BaseModel):
    """Optional observed start guard for a script drafted from real body geometry."""

    model_config = ConfigDict(extra="forbid")
    room: str
    slot: Annotated[int, Field(ge=1, le=4, strict=True)]
    epoch: int
    storySession: int
    dangerGeneration: int | None = None
    actionRevision: int | None = None
    tick: int
    bodyMode: str
    animation: str
    standing: bool | None = None
    grounded: bool
    jumpStun: int | None = None
    x: WorldCoordinate
    y: WorldCoordinate
    footX: WorldCoordinate
    footY: WorldCoordinate
    vx: WorldCoordinate
    vy: WorldCoordinate

    def matches(self, state):
        if (state.get("intent") != "manual" or state.get("viewRoom") != self.room or state.get("carried")
                or not 0 <= state["tick"] - self.tick <= 12):
            return False
        positions = {"x", "y", "footX", "footY", "vx", "vy"}
        for key, value in self.model_dump(exclude_none=True, exclude={"tick"}).items():
            observed = state.get(key)
            if key in positions:
                if type(observed) not in (int, float) or not abs(observed - value) <= (1.5 if key in ("vx", "vy") else 5):
                    return False
            elif observed != value:
                return False
        return True


class ActionScriptCondition(BaseModel):
    model_config = ConfigDict(extra="forbid")

    kind: Literal["launch", "beam", "floor", "settled", "settled_at", "grounded", "position", "held_item",
                  "hit_enemy", "ate_fly", "arrive_room"]
    x: Annotated[float | None, Field(ge=-100000, le=100000, allow_inf_nan=False)] = None
    y: Annotated[float | None, Field(ge=-100000, le=100000, allow_inf_nan=False)] = None
    tolerance: Annotated[float | None, Field(ge=8, le=80, allow_inf_nan=False)] = None
    item_id: EntityId = Field(default=None, serialization_alias="itemId")
    target_id: EntityId = Field(default=None, serialization_alias="targetId")
    mouth_x: MouthCoordinate = Field(default=None, serialization_alias="mouthX")
    mouth_y: MouthCoordinate = Field(default=None, serialization_alias="mouthY")
    target_room: Annotated[str | None, Field(pattern=r"^[A-Za-z0-9_.:-]{1,48}$", serialization_alias="targetRoom")] = None

    @model_validator(mode="after")
    def check_fields(self):
        has_position = self.x is not None or self.y is not None
        if self.kind == "settled_at" and (self.x is None or self.y is None):
            raise ValueError("settled_at_requires_x_and_y")
        if not has_position and (self.kind == "position" or self.tolerance is not None):
            raise ValueError("position_condition_requires_coordinate")
        if has_position and self.kind not in ("position", "settled_at", "beam", "floor"):
            raise ValueError("condition_does_not_accept_position")
        if self.kind == "ate_fly" and self.item_id is None:
            raise ValueError("ate_fly_requires_item_id")
        if self.kind != "ate_fly" and (self.kind == "held_item") != (self.item_id is not None):
            raise ValueError("held_item_condition_requires_item_id")
        if (self.kind == "hit_enemy") != (self.target_id is not None):
            raise ValueError("hit_enemy_requires_target_id")
        passage = (self.mouth_x, self.mouth_y, self.target_room)
        if self.kind == "arrive_room":
            if any(value is None for value in passage):
                raise ValueError("arrive_room_requires_mouth_and_room")
        elif any(value is not None for value in passage):
            raise ValueError("passage_fields_require_arrive_room")
        return self


class ActionScriptStep(BaseModel):
    model_config = ConfigDict(extra="forbid")

    frames: Annotated[int, Field(ge=1, le=40, strict=True)]
    x: Annotated[int, Field(ge=-1, le=1, strict=True)] = 0
    y: Annotated[int, Field(ge=-1, le=1, strict=True)] = 0
    jump: bool = False
    pickup: bool = False
    toss: bool = False
    until: ActionScriptCondition | None = None

    @model_validator(mode="after")
    def check_until(self):
        if self.until is not None and self.until.kind == "arrive_room":
            raise ValueError("arrive_room_requires_final_success")
        return self
