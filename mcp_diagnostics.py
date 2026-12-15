"""Host tools for inspecting native observations and testing explicit input."""

import asyncio
import re
from contextlib import suppress
from time import monotonic, perf_counter
from typing import Annotated, Literal
from pydantic import BaseModel, Field
from action_script import (
    ActionScriptCondition,
    ActionScriptStart,
    ActionScriptStep,
    MAX_SCRIPT_STEPS,
    MAX_SCRIPT_TICKS,
)
from companion_context import solo_goal_scene
from context.actor_payload import short_observation, step_receipt
from context.coop_rain import shelter_routes
from context.incident_timeline import encounter_cursor as parse_encounter_cursor, incident_actor
from exploration import Exploration
from goal_execution import companion_exit_profile
from navigation_feedback import usable_exit_route
from input_receipt import applied_action
from forage_evidence import ForageEvidence
from forager import Forager
from journey_memory import MapMemory, portal_key, shelter_food_shortfall
from motion_lease import motion_renewal_time, survival_pulse
from navigation_feedback import food_details, portal_details
from threat_state import emergency_danger, interrupted_by_danger


PlayerMouth = Annotated[str | None, Field(pattern=r"^\d+,\d+$", max_length=16)]
Direction = Annotated[int, Field(ge=-1, le=1)]
Duration = Annotated[int, Field(ge=1, le=40)]
Slot = Annotated[int, Field(ge=1, le=4)]


class NavigationWaypoint(BaseModel):
    kind: Literal["floor", "beam", "beam_stand", "beam_hang", "slope", "crawl", "water"]
    x: int = Field(ge=0, le=2048)
    y: int = Field(ge=0, le=2048)

    def point(self):
        return self.kind, self.x, self.y


def _script_waits_for_arrival(start, state, receipt, script_id, success):
    if (success.get("kind") != "arrive_room" or receipt.get("id") != script_id or
            receipt.get("status") != "running" or state.get("slot") != start["slot"] or
            state.get("storySession") != start.get("storySession") or
            state.get("status") not in {"ready", "transition", "stunned", "scripted"} or
            state.get("room") not in (None, start["room"], success.get("targetRoom"))):
        return False
    entry = (receipt.get("evidence") or {}).get("entry") or {}
    return (type(entry.get("id")) is int and entry["id"] > 0 and entry.get("kind") == "exit" and
            entry.get("room") == start["room"] and entry.get("carried") is False and
            (entry.get("tileX"), entry.get("tileY")) == (success.get("mouthX"), success.get("mouthY")) and
            type(entry.get("action")) is int and entry["action"] > 0 and
            any(step.get("action") == entry["action"] for step in receipt.get("steps") or ()))


class Diagnostics:
    HOST_TOOLS = (
        "incident_timeline", "encounter_events", "observe", "inspect_navigation", "say",
        "solo_control", "step", "maneuver",
        "run_action_script", "survival_action",
    )

    def __init__(self, backend):
        self.backend = backend

    async def incident_timeline(self, story_session: Annotated[int | None, Field(ge=0)] = None,
                                      start_tick: Annotated[int | None, Field(ge=0)] = None,
                                      end_tick: Annotated[int | None, Field(ge=0)] = None,
                                      limit: Annotated[int, Field(ge=1, le=200)] = 120) -> dict:
        """Read recent native inputs, body samples and goal events for this actor.

        Use the goal's storySession and tick range to inspect a retained incident. Game
        samples contain final applied input when the native input hook witnessed it.
        """
        if start_tick is not None and end_tick is not None and start_tick > end_tick:
            raise ValueError("invalid_incident_window")
        async with self.backend.connected() as game:
            state = await self.backend.goal_session.decision_observe(game)
            identity = incident_actor(state)
            story = state.get("storySession") if story_session is None else story_session
            if identity is None or type(story) is not int:
                return {"status": "unavailable", "reason": "incident_scope_unavailable"}
            window = self.backend.goal_session.incidents.window(identity, story, start_tick, end_tick, limit)
            try:
                reply = await game.request("incident_timeline", target=identity[3], expectedCampaign=identity[0],
                                           expectedSaveSlot=identity[1], expectedSeed=identity[2], incidentStorySession=story,
                                           incidentStartTick=start_tick, incidentEndTick=end_tick, incidentLimit=limit,
                                           gameProcess=True)
                native = {"status": "observed", **reply["nativeIncidents"]}
                if type(reply.get("gamePid")) is int:
                    native["gamePid"] = reply["gamePid"]
            except (ValueError, OSError, TimeoutError, KeyError, TypeError):
                native = {"status": "unavailable"}
        return {"status": "observed", "actor": list(identity), "storySession": story, "executor": window, "native": native}

    async def encounter_events(self, cursor: Annotated[str | None, Field(max_length=116)] = None,
                                     seconds: Annotated[float, Field(ge=0, le=120)] = 0,
                                     limit: Annotated[int, Field(ge=1, le=16)] = 16) -> dict:
        """Read or wait for this actor's native encounter events without starting a goal.

        Pass the returned cursor for the next call. Use seconds=0 to read immediately
        and read again if more=true. The cursor follows the same actor across story
        sessions. Each event identifies its own story and tick. Separated reports
        measured distance gain. Clear gives the reason local risk fell quiet. Native
        final input events confirm applied keys. dropped=true means events were lost
        to retention.
        """
        previous, after = parse_encounter_cursor(cursor)
        end = perf_counter() + seconds
        async with self.backend.connected() as game:
            while True:
                request = {"incidentStream": previous, "incidentAfter": after} if previous is not None else {}
                packet = await game.request("observe", **request)
                if "nativeIncidentEvents" not in packet:
                    return {"status": "unavailable", "reason": "native_encounter_events_unavailable", "changed": False}
                native = packet["nativeIncidentEvents"]
                if game.incident_event_scope is not None:
                    page = self.backend.goal_session.incidents.encounter_page(packet["state"], game.incident_event_scope,
                                                                previous, after, limit, watermark=native["latest"],
                                                                sampled_ticks=native.get("sampledMonotonicTicks"))
                    if page["status"] != "observed" or page["changed"] or perf_counter() >= end:
                        return page
                    previous, after = parse_encounter_cursor(page["cursor"])
                elif native is not None or perf_counter() >= end:
                    return {"status": "unavailable", "reason": "encounter_scope_unavailable", "changed": False}
                await asyncio.sleep(max(0, min(.2, end - perf_counter())))

    async def observe(self, view: Literal["full", "status", "local"] | None = None, target_mouth: PlayerMouth = None) -> dict:
        """Read the bound actor. Use status for live state or local for the on-camera grid and lean landmarks.

        Local can include the native path hint for one visible target_mouth="x,y". O is a confirmed
        player shortcut, X is a native non-player hole, and U is unconfirmed. Use full for raw diagnostics.
        """
        view = view or ("local" if target_mouth else "status" if self.backend.PREFER_SHORT_PAYLOAD else "full")
        if target_mouth and view != "local":
            raise ValueError("target_mouth_requires_local_view")
        async with self.backend.connected() as game:
            state = await self.backend.goal_session.decision_observe(game)
        if self.backend.goal_session.journal:
            self.backend.goal_session.journal.observe(state)
        return state if view == "full" else short_observation(state, local=view == "local", target_mouth=target_mouth)

    async def inspect_navigation(self, target: Annotated[str | None, Field(max_length=80)],
                                       via_support: NavigationWaypoint | None = None,
                                       target_kind: Literal["portal", "food"] = "portal") -> dict:
        """Inspect one portal x,y or one exact food ID in this actor's observed room.

        Predicted route segments name their actions. A frontier gives an approach step with unverified continuation.
        Waiting reports an unavailable support or pending native search. Search reports when its budget was exhausted.
        """
        async with self.backend.connected() as game:
            state = await game.observe()
        if target_kind == "food":
            planner = None
            if state.get("status") == "ready" and state.get("viewRoom") == state.get("room"):
                planner = self.backend.goal_session.planner_for(state) if solo_goal_scene(state) else self.backend.goal_session.companion_planner_for(state)
            if planner is not None:
                return food_details(state, target, failed=planner.food_support_failures(state), refine=planner.food_approach_evidence)
            return food_details(state, target)
        if target is not None and not re.fullmatch(r"\d{1,4},\d{1,4}", target):
            return {"status": "unavailable", "reason": "invalid_portal_target"}
        return portal_details(state, target, via_support.point() if via_support else None)

    async def say(self, epoch: int, speaker: Slot, target: Annotated[int, Field(ge=0, le=4)],
                        text: Annotated[str, Field(min_length=1, max_length=160)]) -> dict:
        """Speak as a slot in the room. Target 0 broadcasts locally. Returns the speech ID."""
        async with self.backend.connected() as game:
            return await game.request("say", epoch=epoch, speaker=speaker, target=target, text=text)

    async def solo_control(self, epoch: int, enabled: bool) -> dict:
        """Opt into native control of the sole story player. A game-session reset releases it."""
        async with self.backend.connected() as game:
            return await game.request("solo_control", epoch=epoch, enabled=enabled)

    async def _motion_start(self, game, epoch, danger_generation):
        before = await game.observe()
        self.backend.require_ready(before, epoch)
        if danger_generation is not None and before.get("dangerGeneration") != danger_generation:
            raise ValueError("stale_danger_generation")
        return before

    async def step(self, epoch: int, x: Direction = 0, y: Direction = 0, frames: Duration | None = None,
                         jump: bool = False, pickup: bool = False, toss: bool = False,
                         decision_summary: Annotated[str | None, Field(max_length=160)] = None,
                         danger_generation: int | None = None,
                         target_mouth: PlayerMouth = None, ticks: Duration | None = None,
                         view: Literal["full", "receipt"] | None = None) -> dict:
        """Apply a short native input and measure displacement. Use frames for duration (ticks is an alias).

        The receipt view gives applied input, actual displacement, final posture and matching native events.
        Use full for complete before and after snapshots.
        For a deliberate pipe approach give target_mouth="x,y". Only the native visible exit/tunnel list
        authorizes it. An X in the grid is a non-player hole and a U is an unconfirmed tile.
        """
        if frames is not None and ticks is not None and frames != ticks:
            return {"status": "rejected", "reason": "conflicting_input_duration"}
        frames = frames if frames is not None else ticks if ticks is not None else 8
        async with self.backend.goal_session.direct_motion(), self.backend.connected() as game:
            before = await self._motion_start(game, epoch, danger_generation)
            mouth = None
            if target_mouth:
                if emergency_danger(before):
                    return {"status": "rejected", "reason": "danger_active", "targetMouth": target_mouth}
                habitat = before.get("habitat") or {}
                if before.get("room") == before.get("viewRoom"):
                    mouth = next((mark for mark in habitat.get("visible") or () if mark["kind"] in ("exit", "tunnel")
                                  and portal_key(mark) == target_mouth), None)
                if mouth is None:
                    tx, ty = map(int, target_mouth.split(","))
                    glyph = Forager.local_tile(habitat, tx - habitat.get("tileX", tx), ty - habitat.get("tileY", ty))
                    reason = "non_player_mouth" if glyph == "X" else "player_mouth_unconfirmed"
                    return {"status": "rejected", "reason": reason, "targetMouth": target_mouth}
            sent = perf_counter()
            action = await game.act(before, x=x, y=y, frames=frames, jump=jump, pickup=pickup, toss=toss, avoidDanger=True,
                                    **({"text": " ".join(decision_summary.split())} if decision_summary else {}))
            ack = perf_counter()
            first_seen = None
            first_tick = None
            after = before
            entry = None
            while perf_counter() - sent < 1.95:
                await asyncio.sleep(0.01)
                after = await game.observe()
                if mouth:
                    entry = next((native for native in (after.get("ownEntry"), after.get("ownTunnelEntry"))
                                  if native and native.get("action") == action and native.get("room") == before["room"]
                                  and native.get("tick", -1) >= before["tick"] and not native.get("carried")), None)
                    if entry:
                        break
                self.backend.require_ready(after, epoch)
                if applied_action(after) == action:
                    if first_seen is None:
                        first_seen, first_tick = perf_counter(), after["tick"]
                    if after["tick"] - first_tick >= frames:
                        break
            await game.request("release")
            result = {"action": action, "applied": entry is not None or first_seen is not None,
                    "observationWindowComplete": first_tick is not None and after["tick"] - first_tick >= frames,
                    "ackMs": round((ack - sent) * 1000, 2),
                    "firstAppliedObservedMs": None if first_seen is None else round((first_seen - sent) * 1000, 2),
                    "dx": after["x"] - before["x"], "dy": after["y"] - before["y"],
                      "before": before, "after": after}
            if mouth:
                outcome = "no_native_entry" if entry is None else (
                    "entered" if portal_key(entry) == target_mouth and entry.get("kind") == mouth["kind"] else "wrong_player_mouth")
                result["passageAttempt"] = {"kind": mouth["kind"], "mouth": target_mouth,
                                            "result": outcome,
                                            "input": [x, y, jump], "entry": entry}
            return step_receipt(result) if view == "receipt" or view is None and self.backend.PREFER_SHORT_PAYLOAD else result

    async def maneuver(self, epoch: int, technique: Literal["jump", "pounce", "backflip"],
                             direction: Literal[-1, 1], boost: bool = False, danger_generation: int | None = None) -> dict:
        """Execute a native jump on inspected terrain from clear ground.

        Direction is the desired movement direction. A backflip first runs the
        other way, then reverses and jumps. Boost uses the native throw hand's
        rock or spear near takeoff and is available for jump or pounce.
        """
        async with self.backend.goal_session.direct_motion(), self.backend.connected() as game:
            before = await self._motion_start(game, epoch, danger_generation)
            if not before.get("bodyMode"):
                raise ValueError("maneuver_unavailable_in_this_build")
            action = (await game.request("maneuver", epoch=epoch, tick=before["tick"],
                                         technique=technique, x=direction, boost=boost,
                                         **({"dangerGeneration": before["dangerGeneration"]} if "dangerGeneration" in before else {}),
                                         text=f"本地动作 {technique}，方向 {direction}"))["id"]
            deadline = monotonic() + 4.15
            try:
                while monotonic() < deadline:
                    after = await game.observe()
                    if (after["epoch"], after["room"], after["slot"], after["status"]) != (
                            epoch, before["room"], before["slot"], "ready"):
                        return {"id": action, "status": "interrupted", "reason": "scene_changed"}
                    result = after.get("maneuver")
                    if result and result["id"] != action and result["id"] > action:
                        return {"id": action, "status": "interrupted", "reason": "superseded"}
                    if result and result["id"] == action and result["status"] != "running":
                        return result
                    await asyncio.sleep(.025)
                return {"id": action, "status": "blocked", "reason": "time_limit"}
            finally:
                await game.request("release")

    async def run_action_script(self,
        epoch: int,
        steps: Annotated[list[ActionScriptStep], Field(min_length=1, max_length=MAX_SCRIPT_STEPS)],
        success: ActionScriptCondition | None = None,
        previous_attempt: Annotated[str | None, Field(min_length=1, max_length=64)] = None,
        expected_start: ActionScriptStart | None = None,) -> dict:
        """Run your own sequence on native game ticks and return what actually happened.

        Each step holds input for frames, or until its native condition is confirmed.
        An unmet until condition stops the script at its frame limit. The first attempt
        sets an independent success condition. Use settled_at for an observed platform,
        hit_enemy with the observed target_id, ate_fly with the exact observed item_id,
        or arrive_room with a confirmed native exit's mouth_x, mouth_y and target_room.
        Mark a final wait for a hit or meal with until and the same target when useful.
        For arrive_room, drive toward the chosen mouth. After native entry the game
        waits for the matching arrival without continuing old inputs into the next room.
        After a failed attempt, read the native step receipts and ending pose, restore
        a comparable start through ordinary controls, then submit changed steps with
        previous_attempt set to the returned attempt ID. Success stays fixed in that
        series. Stop after success or when canRevise becomes false.
        """
        return await self.execute_action_script(epoch, steps, success, previous_attempt, expected_start)

    async def execute_action_script(self, epoch, steps, success, previous_attempt, expected_start, *, validate_frame=None):
        if sum(step.frames for step in steps) > MAX_SCRIPT_TICKS:
            return {"status": "rejected", "reason": "action_script_tick_budget"}
        wire_steps = [step.model_dump(by_alias=True, exclude_none=True, exclude_defaults=True) for step in steps]
        wire_success = success.model_dump(by_alias=True, exclude_none=True) if success else None
        book = self.backend.goal_session.action_script_revisions
        try:
            async with self.backend.goal_session.direct_motion(), self.backend.connected() as game:
                before = await game.observe()
                if validate_frame and (reason := validate_frame(before)):
                    return {"status": "rejected", "reason": reason}
                self.backend.require_ready(before, epoch)
                if "actionScript" not in before:
                    return {"status": "unavailable", "reason": "action_script_unavailable_in_this_build"}
                if emergency_danger(before):
                    return {"status": "rejected", "reason": "danger_active"}
                if expected_start is not None and not expected_start.matches(before):
                    return {"status": "rejected", "reason": "action_script_start_changed"}
                attempt = book.begin(before, steps=wire_steps, success=wire_success, previous_attempt=previous_attempt)
                attempt_id = attempt["attempt"]
                action = None
                terminal = False
                try:
                    reply = await game.request("action_script_start", epoch=epoch, tick=before["tick"],
                                               dangerGeneration=before.get("dangerGeneration"),
                                               actionRevision=before.get("actionRevision"), scriptSteps=wire_steps,
                                               scriptSuccess=attempt["success"])
                    action = reply["id"]
                    deadline = monotonic() + (16 if attempt["success"]["kind"] == "arrive_room" else 12)
                    while monotonic() < deadline:
                        after = await game.observe()
                        receipt = after.get("actionScript") or {}
                        if receipt.get("id") == action and receipt.get("status") in {"succeeded", "failed", "interrupted"}:
                            terminal = True
                            result = book.finish(attempt_id, receipt=receipt, after=after, native_id=action)
                            return {"status": result["result"], **result}
                        if (self.backend.goal_session.scene_key(after) != self.backend.goal_session.scene_key(before) and
                                not _script_waits_for_arrival(before, after, receipt, action, attempt["success"])):
                            return {"status": "interrupted", **book.abort(attempt_id, "scene_changed")}
                        if type(receipt.get("id")) is int and receipt["id"] > action:
                            return {"status": "interrupted", **book.abort(attempt_id, "superseded")}
                        await asyncio.sleep(.025)
                    return {"status": "interrupted", **book.abort(attempt_id, "native_receipt_timeout")}
                except asyncio.CancelledError:
                    book.abort(attempt_id, "caller_cancelled")
                    raise
                except (OSError, TimeoutError):
                    return {"status": "interrupted", **book.abort(attempt_id, "bridge_unavailable")}
                except ValueError as error:
                    return {"status": "rejected", **book.abort(attempt_id, str(error))}
                finally:
                    if action is not None and not terminal:
                        with suppress(OSError, TimeoutError, ValueError):
                            await game.request("action_script_cancel", after=action)
        except (OSError, TimeoutError):
            return {"status": "unavailable", "reason": "bridge_unavailable"}
        except ValueError as error:
            return {"status": "rejected", "reason": str(error)}

    async def survival_action(self, epoch: int, goal: Literal["forage", "return_home"],
                                    seconds: Annotated[float, Field(ge=.25, le=30)] = 5) -> dict:
        """Delegate bounded local foraging or survival movement to the executor.

        Forage can keep pursuing a visible bat nearby and eat any edible it catches.
        For co-op, select an agreed shelter with start_companion_shelter. Return home can
        delegate a confirmed route while free of agreements, and may return an accepted goalId.
        Return home stops immediately on shelterFood.foodMissing.
        """
        session = self.backend.goal_session
        if session.busy:
            raise ValueError("goal_in_progress")
        async with self.backend.connected() as game:
            state = await game.observe()
            self.backend.require_ready(state, epoch)
            h = state.get("habitat") or {}
            returning = goal == "return_home"
            paired_return = session.companion_planner_for(state) if returning else None
            if not h.get("campaign") or state["intent"] != "manual" and not paired_return:
                raise ValueError("Select a free story player before starting a survival action")
            if returning and (shortfall := shelter_food_shortfall(state)):
                if session.journal:
                    session.journal.hungry_return(state, shortfall)
                return {"goal": goal, "status": "blocked", "reason": "food_below_hibernation_requirement",
                        "shelterFood": shortfall, "plans": [], "observedApplied": [], "forageEvidence": [],
                        "after": short_observation(state) if self.backend.PREFER_SHORT_PAYLOAD else state}
            if paired_return:
                if state["intent"] != "manual" or (state.get("rendezvous") or {}).get("status") == "active":
                    reason = "choose_shelter_to_replace_agreement"
                elif route := next((option for option in shelter_routes(state, paired_return, usable_exit=usable_exit_route)
                                    if option.can_attempt), None):
                    return {"goal": goal, **await session.start_companion_shelter(game, state, route.room, state["tick"],
                        epoch, state["storySession"], state["dangerGeneration"], state["actionRevision"], seconds)}
                else:
                    reason = "no_confirmed_shelter_route"
                return session.with_coop_rain({"goal": goal, "status": "rejected", "reason": reason}, state)
            async with session.direct_motion():
                return await self.run_survival_action(game, state, goal, seconds)

    async def run_survival_action(self, game, state, goal, seconds):
        session = self.backend.goal_session
        habitat = state["habitat"]
        epoch = state["epoch"]
        foraging = goal == "forage"
        plans, applied, evidence = [], [], []
        recorder = ForageEvidence()
        start = state
        paired = companion_exit_profile(state) if foraging and not habitat.get("gate") else None
        paired_revision = state.get("actionRevision") if paired else None
        if paired:
            planner = session.companion_planner_for(state)
        else:
            planner = session.planner_for(state) if solo_goal_scene(state) else None
        if not planner:
            memory = MapMemory(None, [habitat["campaign"], habitat["saveSlot"], habitat["seed"], state["slot"]])
            if foraging:
                planner = Exploration(memory)
            else:
                brain = Forager()
        end = monotonic() + seconds
        while (monotonic() < end and state["epoch"] == epoch and state["status"] == "ready"
               and state["intent"] == "manual" and not (paired and (state.get("carried")
                   or state.get("actionRevision") != paired_revision or companion_exit_profile(state) != paired))):
            if not foraging and shelter_food_shortfall(state):
                break
            if state.get("breathControl"):
                await asyncio.sleep(.05)
                state = await game.observe()
                continue
            if planner:
                planner.observe(state)
            else:
                memory.observe(state)
            habitat = state["habitat"]
            if foraging and state["food"] >= habitat.get("foodMax", habitat["foodNeeded"]):
                break
            if planner:
                brain = planner.brain
                plan, inputs = planner.local_survival_move(state, goal)
            else:
                plan, inputs = brain.choose(state, memory, return_home=not foraging,
                                            return_after_rooms=False, collect_reserve=foraging)
            if plan == "defense":
                plan, inputs = "avoid_danger", {"x": 0, "y": 0, "jump": False, "frames": 4}
            if plan == "native_floor_wait":
                await asyncio.sleep(.05)
                state = await game.observe()
                continue
            pulse = {"tick": state["tick"], "plan": plan}
            if planner and plan in ("rain_critical", "target_unavailable", "no_confirmed_home_route"):
                plans.append({**pulse, "action": None})
                break
            target = f" · 目标 {brain.target}" if brain.target is not None else ""
            summary = f"{goal} · {plan}{target} · 食物 {state['food']}/{state['habitat']['foodNeeded']}"
            try:
                scope = {"actionRevision": paired_revision} if paired_revision is not None else {}
                action, inputs, route, sent_at, rejection = await survival_pulse(
                    game, state, brain, plan, inputs, planner=planner, options={"text": summary, **scope})
                if rejection is not None:
                    raise rejection
            except ValueError as error:
                reason = str(error)
                retry = reason in ("breath_recovery_active", "stale_observation")
                if planner and "flatFloor" in inputs and reason == "flat_floor_unavailable":
                    planner.reject_flat_floor_run(state, {"reason": reason})
                    retry = True
                if not (retry or paired and reason == "stale_action_revision" or interrupted_by_danger(error)):
                    raise
                if reason == "route_hazard_blocked":
                    plans.append({**pulse, "action": None, "reason": reason})
                state = await game.observe()
                if retry:
                    continue
                break
            plans.append({**pulse, "action": action, **route})
            if planner:
                planner.action_issued(plan, action, state, inputs)
            if event := recorder.issued(state, plan, action, brain.collect_target):
                evidence.append(event)
            received_at = monotonic()
            renew_at = motion_renewal_time(brain, plan, inputs, sent_at, received_at)
            await asyncio.sleep(max(0, min(renew_at - received_at, end - received_at)))
            state = await game.observe()
            if applied_action(state) == action and state["epoch"] == epoch:
                applied.append(action)
            if event := recorder.observe(state):
                evidence.append(event)
                if foraging and event.get("meterIncrease"):
                    break
        result = {"goal": goal, "plans": plans, "observedApplied": applied, "forageEvidence": evidence, "after": state}
        if foraging and any(event.get("meterIncrease") for event in evidence):
            result.update(status="succeeded", reason="native_food_consumed")
        if foraging and session.journal:
            session.journal.short_forage(start, state, applied, evidence)
        if not foraging and (shortfall := shelter_food_shortfall(state)):
            result.update(status="blocked", reason="food_below_hibernation_requirement", shelterFood=shortfall)
            if session.journal:
                session.journal.hungry_return(state, shortfall)
        return result
