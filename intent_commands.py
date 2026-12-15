"""Commands registered by the six-tool actor profile."""

import asyncio
from inspect import signature
from math import hypot
from time import monotonic
from typing import Literal
from actor_session import actor_goal_profile
from companion_context import actor_goal_scene, solo_goal_profile, solo_goal_scene
from coop_intents import COOP_INTENTS, coop_choices, release_agreement, request_coop_intent, role_history
from input_receipt import scoped_input
from threat_state import emergency_danger, intent_selection_state


def native_owns_motion(state):
    return (state.get("carried") or state.get("defenseActive") or emergency_danger(state)
            or (state.get("escape") or {}).get("routeState") == "committed")


def intent_motion_ready(state):
    return state.get("status") == "ready" and not native_owns_motion(state)


def intent_selection_ready(state):
    return intent_motion_ready(intent_selection_state(state))


def rejected(reason):
    return {"status": "rejected", "reason": reason}


def intent_scope(state):
    return actor_goal_profile(state) or solo_goal_profile(state), state.get("storySession")


async def manual_frame(game, session, initial, agreement=None):
    """Witness release of the old inputs. Only pause claims physical stillness."""
    revision = agreement["revision"] if agreement else initial.get("actionRevision")
    after = agreement["tick"] if agreement else initial.get("tick")
    if any(type(value) is not int for value in (revision, after, initial.get("dangerGeneration"))):
        return initial, "manual_release_unconfirmed"
    frame = initial
    deadline = monotonic() + 1
    while monotonic() < deadline:
        frame = await game.observe()
        if (session.binding != intent_scope(initial) or intent_scope(frame) != session.binding
                or any(frame.get(k) != initial.get(k) for k in
                       ("slot", "room", "epoch", "viewRoom", "dangerGeneration", "sessionMode", "sandboxSessionId"))
                or frame.get("intent") != "manual" or frame.get("actionRevision") != revision
                or not intent_motion_ready(frame) or frame.get("breathControl") or frame.get("breathSurfacing")
                or type(frame.get("tick")) is not int or frame["tick"] < initial["tick"]
                or (agreement and (frame.get("lastAgreement") or {}).get("revision") != revision)):
            return frame, "scene_changed_during_replacement"
        keys = scoped_input(frame) or {}
        # Bound story seats with no owner use the quiet controller. A sandbox
        # seat must instead report bound idle; its input_lock can mean revocation.
        quiet = (frame.get("sessionMode") == "story" and keys.get("source") == "input_lock"
                 and keys.get("reason") == "menu_authorization")
        if (frame["tick"] > after and frame.get("appliedInputFinal") is True
                and (quiet or keys.get("source") == "idle")
                and keys.get("dangerGeneration") == frame.get("dangerGeneration")
                and keys.get("action") in (None, 0)
                and not any(keys.get(k) for k in ("x", "y", "jump", "pickup", "toss"))
                and (frame.get("primitiveNavigation") or {}).get("status") != "running"):
            return frame, None
        await asyncio.sleep(.025)
    return frame, "manual_release_unconfirmed"


def replacement_choice(session, state, selected):
    """Reissue against the manual frame. Never transplant a number across agreements."""
    offer = session.choices(state, replacement=True, allow_guard=True).get("offer")
    entry, reason = session.offer_for_scene(session.choice_offers, offer, state)
    if reason:
        return None, None, reason
    identity = ("kind", "target", "traversedDestination", "firstExit", "roomsAway", "legs", "supportItemId",
                "placementId", "fromRegion", "direction", "point", "support", "requirement", "heldFoodIds",
                "hand", "returnShelter", "tileX", "tileY", "description")
    for number, candidate in enumerate(entry[3], 1):
        if all(candidate.get(k) == selected.get(k) for k in identity):
            return offer, number, None
    return None, None, "target_changed"


async def select_cooperation(session, game, state, kind, target, issued, tile_x, tile_y):
    if not state.get("peers"):
        return rejected("coop_peer_unavailable")
    if (tile_x is None) != (tile_y is None) or tile_x is not None and kind != "rendezvous":
        return rejected("invalid_rendezvous_tile")
    messages = await role_history(game, state)
    if session.binding != intent_scope(state):
        return rejected("story_not_bound")
    candidates = coop_choices(state, messages, meeting_tile=(tile_x, tile_y) if tile_x is not None else None)
    matches = [row for row in candidates if row["kind"] == kind and (target is None or row["target"] == target)]
    if issued is not None:
        selected = next((row for row in matches if row == issued[0]), None)
        if selected is None:
            return rejected("target_changed")
    elif len(matches) != 1:
        return rejected("coop_peer_required" if matches else "coop_peer_unavailable")
    else:
        selected = matches[0]
    if kind == "follow" and (risk := session.follow_rain_rejection(state, state["epoch"], selected.get("replyTo", 0))):
        return risk
    return await request_coop_intent(game, state, selected)


STALE_CHOICES = {
    "body_not_ready", "danger", "scene_changed_during_replacement", "stale_danger_generation",
    "stale_offer", "target_changed", "target_not_observed", "target_no_longer_usable",
}


async def sandbox_pause_baseline(game, initial):
    """The first observation on a newly bound socket may predate the previous disconnect."""
    until = monotonic() + .5
    while monotonic() < until:
        fresh = await game.observe()
        if (intent_scope(fresh) != intent_scope(initial) or fresh.get("epoch") != initial.get("epoch")
                or fresh.get("room") != initial.get("room")):
            raise ValueError("pause_scope_changed")
        if fresh["tick"] > initial["tick"]:
            if fresh.get("intent") != "manual" or native_owns_motion(fresh):
                raise ValueError("pause_control_changed")
            return fresh
        await asyncio.sleep(.025)
    raise ValueError("pause_fresh_frame_missing")


async def witness_stop(game, initial, session, pause):
    """Require fresh neutral input and two stationary body chunks across distinct ticks."""
    deadline = monotonic() + 3
    previous = None
    reason = "body_still_in_motion"
    while monotonic() < deadline:
        state = await game.observe()
        if (session.solo_pause or {}).get("pauseId") != pause["pauseId"]:
            return rejected("pause_changed")
        if intent_scope(state) != intent_scope(initial):
            return rejected("story_changed")
        keys = state.get("appliedInput") or {}
        pose = tuple(state.get(k) for k in ("x", "y", "footX", "footY"))
        # NativeMovement proves known two-chunk corridor geometry, neutral native
        # input, actual per-tick body displacement and the corridor gravity offset.
        # Keep the fresh idle-input and cross-frame displacement witness here.
        corridor = state.get("bodyMode") == "CorridorClimb" and state.get("corridorStableSupport") is True
        gravity = (state.get("physics") or {}).get("effectiveGravity")
        vertical_limit = max(.3, gravity + .3) if corridor and isinstance(gravity, (int, float)) and gravity > 0 else .3
        danger = state.get("danger") or {}
        safe = (not native_owns_motion(state) and danger.get("level") not in ("emergency", "caution")
                and not danger.get("blocksRoute") and not danger.get("beamExitBlocked")
                and (state.get("primitiveNavigation") or {}).get("status") != "running")
        # With no installed Slugchat controller, Plugin reports the actual native
        # keyboard poll as human, even when every key is released. It is valid
        # only for this bound solo actor, with a fresh unowned final receipt.
        source_ok = (keys.get("source") == "idle" or keys.get("source") == "human"
                     and intent_scope(state)[0] is not None)
        scoped = all(keys.get(key) == state.get(key) for key in ("slot", "room", "epoch", "storySession"))
        neutral = (state.get("status") == "ready" and state.get("appliedInputFinal")
                   and safe
                   and (state.get("bodyMode") != "CorridorClimb" or corridor)
                   and keys.get("tick") == state["tick"] and source_ok and scoped
                   and keys.get("action") in (None, 0)
                   and state.get("actionRevision") == initial.get("actionRevision")
                   and not any(keys.get(k) for k in ("x", "y", "jump", "pickup", "toss"))
                   and all(isinstance(v, (float, int)) for v in pose)
                   and abs(state.get("vx", 0)) <= .3 and abs(state.get("footVx", 0)) <= .3
                   and abs(state.get("vy", 0)) <= vertical_limit and abs(state.get("footVy", 0)) <= vertical_limit)
        reason = "body_still_in_motion"
        if state.get("sessionMode") == "sandbox":
            if not scoped or not state.get("appliedInputFinal") or keys.get("tick") != state["tick"]:
                reason = "final_input_unconfirmed"
            elif keys.get("source") == "input_lock":
                reason = "input_authority_unconfirmed"
            elif state.get("actionRevision") != initial.get("actionRevision"):
                reason = "pause_revision_changed"
            elif not safe or not source_ok or keys.get("action") not in (None, 0):
                reason = "pause_control_changed"
        if neutral:
            if (previous and previous[0] == state["epoch"] and previous[3] == state["room"] and state["tick"] > previous[1]
                    and all(hypot(pose[i] - previous[2][i], pose[i+1] - previous[2][i+1]) <= .6 for i in (0, 2))):
                return {**pause, "settled": True, "settledReceipt": {"epoch": state["epoch"], "room": state["room"],
                        "fromTick": previous[1], "tick": state["tick"], "head": pose[:2], "rear": pose[2:],
                        "inputReason": keys.get("reason"), "actionRevision": state.get("actionRevision")}}
            previous = state["epoch"], state["tick"], pose, state["room"]
        else:
            previous = None
        await asyncio.sleep(.05)
    return {**pause, "status": "pause_pending", "settled": False, "reason": reason}


def intent_tool(backend, *, experiment=False):
    async def set_intent(kind: Literal["forage", "travel", "hibernate", "pause", "resume", "follow", "wait", "rendezvous"],
                         target: str | None = None, food_target: int | None = None,
                         then: Literal["shelter", "wait", "explore"] = "shelter",
                         offer: int | None = None, choice: int | None = None,
                         opportunity_weight: float = .5,
                         stability: float = .5,
                         tileX: int | None = None, tileY: int | None = None, description: str | None = None,
                         source: Literal["observed_exit", "observed", "witnessed_route", "recalled", "room_frontier"] | None = None,
                         defer: Literal["food"] | None = None) -> dict:
        """Use offer+choice or a target. Travel and forage can replace follow/wait. Travel to a shared shelter. Hibernate only solo.
        opportunity_weight and stability range from 0 to 1 (default .5). Forage uses food_target and then. Pause needs settled=true. Resume restores intent."""
        if defer is not None and (not experiment or defer != "food" or kind != "follow"):
            return rejected("defer_requires_follow")
        weight = opportunity_weight
        if not 0 <= weight <= 1 or not 0 <= stability <= 1:
            return rejected("intent_knob_out_of_range")
        session = backend.goal_session
        async with session.settlement_lock, backend.connected() as game:
            state = await game.observe()
            actor_story = intent_scope(state)
            numbered = offer is not None and choice is not None and kind not in ("pause", "resume")

            def reject(reason):
                result = rejected(reason)
                observed_story = intent_scope(state)
                if numbered and reason in STALE_CHOICES and session.binding == observed_story:
                    fresh = backend._p1_events.current_snapshot(session, state)
                    result.update(room=state.get("room"), offer=fresh["offer"], choices=fresh["choices"])
                return result

            if not session.binding or session.binding != actor_story:
                return rejected("story_not_bound")
            if defer:
                from context.actor_commitment import FollowCommitment, food_gap
                if not food_gap(state):
                    return rejected("food_gap_not_confirmed")
            if kind == "pause":
                previous = state.get("intent")
                meeting = (state.get("rendezvous") or {}).get("status")
                if previous in COOP_INTENTS or meeting in ("proposed", "active"):
                    cleared = await request_coop_intent(game, state, {"kind": "manual", "coopOperation": "select"})
                    if cleared["status"] != "accepted":
                        return cleared
                    session.follow_commitment = None
                    state = await game.observe()
                    if intent_scope(state) != session.binding:
                        return rejected("story_changed")
                active = session.event or {}
                goal_id = active["goalId"] if active.get("status") == "accepted" else None
                if session.solo_paused:
                    goal_id = session.solo_pause["goalId"]
                if (state.get("sessionMode") == "sandbox" and state.get("intent") == "manual"
                        and not goal_id and not session.solo_paused):
                    try:
                        state = await sandbox_pause_baseline(game, state)
                    except ValueError as exc:
                        return rejected(str(exc))
                pause = await session.pause_solo(state, goal_id)
                if pause.get("status") == "paused":
                    return await witness_stop(game, state, session, pause)
                return pause
            issued = None
            switching = state.get("intent") in ("follow", "wait") and kind in ("travel", "forage")
            if numbered:
                issued, reason = session.issued_choice(state, offer, choice,
                                                        recheck_expired=not switching and kind not in COOP_INTENTS)
                if reason:
                    return reject(reason)
            if not intent_selection_ready(state):
                return reject("body_not_ready")
            paused = session.solo_pause
            if kind == "resume":
                if not session.solo_paused:
                    return rejected("not_paused")
                prior = getattr(session, "resume_command", None)
                matching_goal = prior and prior[:2] == (actor_story, paused["goalId"])
                if not matching_goal or prior[3] is not None and prior[3] != session.numbered_scope(state):
                    session.solo_pause = None
                    session.resume_command = None
                    session.signal_survival_change()
                    session.ensure_worker()
                    resumed = {"status": "resumed"}
                    if matching_goal:
                        resumed.update(intentRestored=False, reason="previous_mouth_scene_changed")
                    return resumed
                kind, target, food_target, then, weight, stability = prior[2]
                offer = choice = None
            elif session.solo_paused:
                return rejected("solo_paused")
            if (choice is None) != (offer is None):
                return rejected("provide_offer_and_choice_together")
            if kind in COOP_INTENTS:
                if session.busy and session.resident_command is None:
                    return rejected("goal_in_progress")

                async def cooperate(frame):
                    if defer:
                        events = backend._p1_events
                        scope = events.role_scope()
                        if not food_gap(frame):
                            return rejected("food_gap_not_confirmed")
                        if (events.ready_tick is None or events.game_pid != game.game_pid
                                or events.executor != session.decision_session
                                or not events.scope_matches(tuple(actor_story[0]), actor_story[1])):
                            return rejected("story_not_bound")
                    result = await select_cooperation(session, game, frame, kind, target, issued, tileX, tileY)
                    if result["status"] == "accepted":
                        session.follow_commitment = None
                        if (defer and backend.goal_session is session and backend._p1_events is events
                                and scope == events.role_scope() and session.binding == actor_story
                                and events.game_pid == game.game_pid and result.get("target")):
                            agreement = result.get("agreement") or {}
                            peer = agreement.get("teammateSlot")
                            accepted_tick = agreement.get("tick")
                            if (agreement.get("intent", kind) == kind
                                    and (peer is None or result["target"] == f"P{peer}")
                                    and (accepted_tick is None or type(accepted_tick) is int
                                         and accepted_tick >= frame["tick"])):
                                accepted = frame if accepted_tick is None else {**frame, "tick": accepted_tick}
                                session.follow_commitment = FollowCommitment(
                                    accepted, scope, result["target"], revision=agreement.get("revision"))
                    return result

                if session.resident_command is None:
                    return await cooperate(state)
                async with session.replacement_window():
                    fresh, reason = await manual_frame(game, session, state)
                    if reason:
                        return rejected(reason)
                    if numbered:
                        issued, reason = session.issued_choice(fresh, offer, choice, recheck_expired=False)
                        if reason:
                            return rejected(reason)
                    result = await cooperate(fresh)
                    if result["status"] == "accepted":
                        session.forget_motion(fresh, "intent_replaced")
                        session.clear_offers()
                    return result

            forage = kind == "forage"
            solo = session.owns_solo_story(state)
            if kind == "hibernate" and not solo:
                return rejected("hibernate_requires_solo_story")
            if switching and not session.player_movement_scene(state):
                return rejected("story_not_bound")
            policy = {"opportunityWeight": weight, "stability": stability, "intentKind": kind}
            if forage:
                if issued and (issued[0]["kind"], issued[0]["target"]) != ("forage_room", state["room"]):
                    return rejected("choose_current_destination")
                habitat = state.get("habitat") or {}
                needed = habitat.get("foodNeeded") if solo else min(
                    state.get("food", 0) + 1, habitat.get("foodMax", 0))
                food_target = needed if food_target is None else food_target
                if needed is None or not needed <= food_target <= habitat.get("foodMax", needed):
                    return rejected("food_target_out_of_range")
                if state.get("sessionMode") == "sandbox" and then == "shelter":
                    then = "wait"
                policy.update(forageThen=then, foodTarget=food_target)
            if session.busy and not (paused or session.local_forage_goal or
                                     (session.event or {}).get("status") == "accepted"):
                return rejected("goal_in_progress")

            if not forage:
                if offer is None:
                    offer = session.choices(state, replacement=True, allow_guard=True).get("offer")
                entry, reason = session.offer_for_scene(session.choice_offers, offer, state)
                if reason:
                    return reject(reason)
                kinds = {"travel": ("known_route", "exit", "tunnel", "gate", "room_frontier"), "hibernate": ("shelter",)}[kind]
                if kind == "travel" and not solo:
                    kinds += ("shelter",)
                matches = [(i, row) for i, row in enumerate(entry[3], 1) if row["kind"] in kinds
                           and (target is None or target in (row["target"], row.get("traversedDestination")))
                           and (choice is None or i == choice)]
                if not matches or (len(matches) > 1 and target is None):
                    return rejected("choose_current_destination")
                choice, selected = matches[0]
                if any(value is not None and selected.get(key) != value
                       for key, value in (("tileX", tileX), ("tileY", tileY), ("description", description))):
                    return rejected("target_changed")

            def forage_scope_rejection(frame, *, preview=False):
                solo_story = session.owns_solo_story(frame)
                if ((not session.survival_enabled or not solo_goal_scene(frame)) if solo_story else not actor_goal_scene(frame)):
                    return "forage_room_not_currently_observed"
                if ((not preview and frame.get("intent") != "manual")
                        or frame.get("viewRoom") != frame["room"] or target not in (None, frame["room"])):
                    return "forage_room_not_currently_observed"
                habitat = frame["habitat"]
                minimum = habitat.get("foodNeeded") if solo_story else min(frame.get("food", 0) + 1, habitat.get("foodMax", 0))
                if minimum is None or not minimum <= food_target <= habitat.get("foodMax", minimum):
                    return "food_target_out_of_range"

            def prepare(frame):
                frame = intent_selection_state(frame)
                frame = {**frame, "stability": stability}
                if not forage:
                    return session.choose(frame, offer, choice, None, hibernate=kind == "hibernate",
                                          recheck_expired=True, prepare_only=True, forage_policy=policy)
                if reason := forage_scope_rejection(frame):
                    return rejected(reason)
                # A numbered forage choice authorizes searching the room, independent of individual prey.
                planner = session.planner_for(frame)
                planner.observe(frame)
                home = planner.return_budget(frame, witnessed=True)
                candidate = {"kind": "forage_room", "target": frame["room"], "canAttempt": True,
                             "returnShelter": home.shelter, **policy}
                return session.start_goal(frame, planner.memory, candidate, frame["tick"], None, None,
                                          solo_legs=[], offer=offer, prepare_only=True)

            if switching:
                if forage:
                    if reason := forage_scope_rejection(state, preview=True):
                        return reject(reason)
                elif not selected.get("canAttempt", selected.get("reachable", True)):
                    return reject("target_no_longer_usable")
                if session.resident_command is not None:
                    return rejected("goal_in_progress")
                async with session.replacement_window():
                    agreement, reason = await release_agreement(game, state)
                    if reason:
                        return reject(reason)
                    session.follow_commitment = None
                    session.clear_offers()
                    state, reason = await manual_frame(game, session, state, agreement)
                    if reason:
                        return reject(reason)
                    if backend.goal_session is not session or not session.player_movement_scene(state):
                        return rejected("story_not_bound")
                    if not forage or numbered:
                        offer, choice, reason = replacement_choice(session, state, issued[0] if forage else selected)
                        if reason:
                            return reject(reason)
                    prepared = prepare(state)
                    if prepared["status"] != "validated":
                        return {**prepared, **reject(prepared["reason"])}
                    result = prepared["accept"]()
            elif forage:
                current = session.current_forage_strategy(state)
                goal = session.local_forage_goal or session.event or {}
                if (current and goal.get("kind") == "solo_intent" and not goal.get("legs")
                        and goal.get("status") == "accepted"):
                    if reason := forage_scope_rejection(state):
                        return reject(reason)
                    result = session.set_forage_strategy(state, current.goal_id, food_target=food_target,
                                on_target=then, rain_reserve_ticks=None, skip_current=False)
                    if result["status"] == "accepted":
                        session.follow_commitment = None
                        goal.update(policy)
                        result.update(policy)
                        session.resume_command = (actor_story, current.goal_id, (kind, None, food_target, then, weight,
                                                  stability), session.numbered_scope(state))
                    return {**result, "goalId": current.goal_id}

            if not switching:
                prepared = prepare(state)
                if prepared["status"] != "validated":
                    return {**prepared, **reject(prepared["reason"])}
            if not switching and session.resident_command is not None and not paused:
                async with session.replacement_window():
                    original = state
                    state = await game.observe()
                    if numbered:
                        _, reason = session.issued_choice(state, offer, choice, recheck_expired=True)
                        if reason:
                            return reject(reason)
                    if (session.binding != actor_story or session.numbered_scope(state) != session.numbered_scope(original)
                            or state.get("dangerGeneration") != original.get("dangerGeneration")
                            or not intent_selection_ready(state)):
                        return reject("scene_changed_during_replacement")
                    prepared = prepare(state)
                    if prepared["status"] != "validated":
                        return {**prepared, **reject(prepared["reason"])}
                    result = prepared["accept"](replace=True)
            elif not switching:
                result = prepared["accept"]()
            if result["status"] != "accepted":
                return result
            session.follow_commitment = None
            result["intentKind"] = kind
            destination = None if forage else (target or selected.get("traversedDestination") or selected["target"])
            local = forage or selected["kind"] in ("exit", "tunnel", "room_frontier") and destination == selected["target"]
            session.resume_command = (actor_story, result["goalId"], (kind, destination, food_target, then,
                                      weight, stability), session.numbered_scope(state) if local else None)
            return {**backend.numbered_goal_ack(result), "intentKind": kind, "opportunityWeight": weight,
                    "stability": stability}
    if experiment:
        set_intent.__doc__ += " When hungry, defer='food' on follow asks to reconsider once food is in hand."
    else:
        # FastMCP reads the callable signature. Keep the existing public tool schema unchanged.
        public = signature(set_intent)
        set_intent.__signature__ = public.replace(parameters=[p for p in public.parameters.values() if p.name != "defer"])
    return set_intent
