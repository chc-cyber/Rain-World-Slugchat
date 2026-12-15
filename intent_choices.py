"""Inspect and validate movement choices scoped to the current observation."""

import asyncio
from time import monotonic
from actor_session import actor_goal_profile
from advanced_movement import observed_movement_resources
from companion_context import (
    actor_goal_scene,
    build_companion_context,
    choice_packet,
    compact_goal_context,
    decision_cursor,
    gate_offer_scope,
    room_frontier_candidates,
    solo_gate_scene,
    solo_goal_candidates,
    solo_goal_profile,
    solo_goal_scene,
    visible_gate_goal,
)
from context.actor_payload import brief_context, omit_duplicate_food_checks
from context.coop_wait import cooperative_wait_scene
from context.coop_rain import shelter_routes
from navigation_feedback import usable_exit_route
from context.decision_feedback import decision_feedback, decision_recall_rooms
from goal_execution import companion_exit_profile
from support_graph import staged_support_route
from gameplay_experience import DEFAULT_LEG_TICKS
from journey_memory import portal_key, shelter_food_shortfall
from solo_intent import room_food_search, witnessed_leg
from tactical_preferences import tactical_plan
from threat_state import emergency_danger, intent_selection_state
from intent_commands import rejected


def numbered_choice_source(candidate):
    """Describe the offered target's evidence for the role client."""
    if candidate["kind"] in ("exit", "tunnel"):
        return "observed_exit"
    if candidate["kind"] == "room_frontier":
        return "room_frontier"
    if candidate["kind"] == "known_route" or candidate.get("source") == "witnessed_route":
        return "witnessed_route"
    return "recalled" if candidate.get("source") == "actor_memory" else "observed"


class IntentChoices:
    def player_movement_scene(self, state):
        """Only the bound story seat can replace its own cooperative motion."""
        return (self.binding is not None and self.owns_actor(state)
                and companion_exit_profile(state) is not None and actor_goal_scene(state)
                and state.get("viewRoom") == state.get("room")
                and type(state.get("actionRevision")) is int)

    def clear_offers(self):
        self.offers.clear()
        self.choice_offers.clear()

    def numbered_scope(self, state):
        return (self.scene_key(state), state.get("actionRevision"), state.get("status"), state.get("intent"),
                state.get("viewRoom"), bool(state.get("carried")))

    def remember_offer(self, cache, ref, state, targets):
        scope = self.numbered_scope(state) if cache is self.choice_offers else self.scene_key(state)
        cache.setdefault(ref, (scope, state["tick"], monotonic(), targets))
        if len(cache) > 16:
            cache.pop(next(iter(cache)))
        if "dangerGeneration" in state:
            self.offer_generations[ref] = state["dangerGeneration"]
            if len(self.offer_generations) > 32:
                self.offer_generations.pop(next(iter(self.offer_generations)))

    def offer_for_scene(self, cache, ref, state):
        generation = self.offer_generations.get(ref)
        if generation is not None and state.get("dangerGeneration") != generation:
            return None, "stale_danger_generation"
        offer = cache.get(ref)
        scope = self.numbered_scope(state) if cache is self.choice_offers else self.scene_key(state)
        return (offer, None) if offer and offer[0] == scope else (None, "stale_offer")

    def observe_guard(self, state):
        state = intent_selection_state(state)
        profile = actor_goal_profile(state) or solo_goal_profile(state)
        if self.binding and self.binding != (profile, state.get("storySession")):
            profile = None
        urgent_threat = emergency_danger(state)
        guard = (self.numbered_scope(state), state.get("dangerGeneration"),
                 ((state.get("danger") or {}).get("episode"), True) if urgent_threat else None,
                 self.rain_urgent(state), gate_offer_scope(state)) if profile else None
        if guard != self.guard or self.guard_tick is not None and state["tick"] < self.guard_tick:
            self.clear_offers()
            self.revision += 1
        self.guard, self.guard_tick = guard, state["tick"] if guard else None
        return self.revision if profile else None

    def rain_urgent(self, state):
        return (state["status"] == "ready" and (actor_goal_scene(state) or solo_gate_scene(state))
                and self.planner_for(state).return_budget(state).urgent)

    def goal_budget(self, state, candidate):
        kind = candidate["kind"]
        legs = candidate["legs"] if kind == "known_route" else None
        return self.planner_for(state).return_budget(state, "food" if kind in ("eat_held", "forage_room") else kind,
                                                     candidate["target"], planned_legs=legs, witnessed=kind == "forage_room",
                                                     home_target=candidate.get("returnShelter"))

    def with_room_forage(self, state, candidates):
        if (candidates and self.player_movement_scene(state)
                and any(row["kind"] in ("food", "eat_held") and row.get("canAttempt", True) for row in candidates)
                and (state.get("habitat") or {}).get("foodMax", 0) > state.get("food", 0)
                and state.get("viewRoom") == state.get("room") and not emergency_danger(state)):
            return [*candidates, {"kind": "forage_room", "target": state["room"], "canAttempt": True,
                                  "source": "observed", "returnShelter": None}]
        if (candidates is None or not self.survival_enabled
                or not self.owns_solo_story(state)
                or state.get("viewRoom") != state["room"] or emergency_danger(state)):
            return candidates
        habitat = state["habitat"]
        if state["food"] >= habitat["foodNeeded"] or habitat.get("doorClosing"):
            return candidates
        planner = self.planner_for(state)
        held = set(state.get("heldEdibleIds") or ())
        pickup = planner.nearby_native_food(state)
        food = next((item for item in candidates if item["kind"] == "food" and item["canAttempt"]
                     and max(planner.goal_cooldowns.get((state["room"], item["target"]), 0),
                             planner.brain.failed.get((state["room"], item["target"]), 0)) <= state["tick"]), None)
        if len(held) > 2:
            return candidates
        budget = planner.return_budget(state, "food", witnessed=True)
        if budget.route is None or budget.urgent:
            return candidates
        if not (held or pickup):
            food_budget = planner.food_budget(state, home_target=budget.shelter)
            if food_budget.urgent or not (food or room_food_search(state, planner, home_target=budget.shelter,
                                                                  budget=food_budget)):
                return candidates
        return [*candidates, {"kind": "forage_room", "target": state["room"], "canAttempt": True,
                              "source": "local_survival", "returnShelter": budget.shelter}]

    def expire_offers(self):
        now = monotonic()
        if any(now - offer[2] > self.OFFER_SECONDS for offer in self.offers.values()):
            self.offers.clear()
            self.revision += 1
        for ref, offer in tuple(self.choice_offers.items()):
            if now - offer[2] > self.RECHECK_SECONDS:
                del self.choice_offers[ref]

    def view(self, state, *, replacement=False):
        self.executor_feedback.observe(state)
        if self.journal:
            self.journal.observe(state)
        self.expire_offers()
        revision = self.observe_guard(state)
        memory, candidates = None, None
        event = self.event
        if event:
            actor = companion_exit_profile(state) if event.get("companionExit") else (
                actor_goal_profile(state) or solo_goal_profile(state))
            if (event["actor"], event["storySession"]) != (actor, state.get("storySession")):
                event = None
        # An offer may describe a replacement while the old agreement still owns
        # movement. Execution calls view() again after a confirmed manual handoff.
        paired = self.player_movement_scene(state)
        manual = state.get("intent") == "manual"
        preview = replacement and paired and state.get("intent") in ("follow", "wait")
        owns_scene = (state["status"] == "ready" and (manual or preview)
                      and (not self.binding or paired or self.owns_solo_story(state)
                           or state.get("sessionMode") == "sandbox" and self.owns_actor(state)))
        if owns_scene and not state.get("carried") and (actor_goal_scene(state) or solo_goal_scene(state)):
            planner = self.planner_for(state)
            memory = planner.memory
            shots = {}

            def refine_food(observed, mark, evidence):
                shot = None
                if mark.get("itemType") == "DangleFruit":
                    shot = shots[mark["itemId"]] = planner.brain.throw_forage.preview(observed, mark)
                return planner.food_approach_evidence(observed, mark, evidence, shot=shot)

            # Use exactly the route the personal return executor can revalidate.
            # A reported shelter alone cannot authorize an unobserved connection.
            homes = None
            if paired:
                homes = {r.room: r.mouths for r in shelter_routes(state, planner, usable_exit=usable_exit_route)
                         if r.can_attempt and r.mouths}
            candidates = solo_goal_candidates(state, memory, shelter_paths=homes,
                                               blocked_first=planner.local_exit_blocks(state),
                                               context_cost=planner.route_context_cost(state, None),
                                               retry_cost=lambda node, mouth: planner.recent_transfer_retry_cost(
                                                   state, node, mouth) / DEFAULT_LEG_TICKS,
                                               food_failures=planner.food_support_failures(state), refine_food=refine_food,
                                               visited_frontiers=self.visited_frontiers)
            for item in candidates:
                if item["kind"] == "food":
                    if item["reachability"]["reason"] == "hands_full":
                        item["blockedReason"] = "hands_full"
                    item.update(shots.get(item["target"], {}))
            experience = planner.experience
            if experience:
                prior = experience.passage_prior()
                marks = {(mark["tileX"], mark["tileY"]): mark for mark in state["habitat"]["visible"]
                         if mark["kind"] == "exit"}
                for candidate in candidates:
                    if candidate["kind"] == "exit":
                        learned = experience.estimate(state["room"], candidate["target"], state=state)
                        if learned and learned["sameStart"]:
                            candidate["passageExperience"] = learned
                        elif prior != DEFAULT_LEG_TICKS:
                            candidate["actorTypicalPassageTicks"] = prior
                        risk = experience.risk_ticks(state["room"], candidate["target"])
                        if risk:
                            candidate["pastRouteRiskTicks"] = risk
                        mark = marks[candidate["tileX"], candidate["tileY"]]
                        movement, stats = experience.select_terrain(exit_terrain_options(state, mark, alternatives=True))
                        if movement and stats["samples"]:
                            candidate["terrainExperience"] = {"action": movement.variant, **stats}
        elif owns_scene and not state.get("carried") and solo_gate_scene(state):
            planner = self.planner_for(state)
            candidates = room_frontier_candidates(state, self.visited_frontiers)
            if gate := visible_gate_goal(state):
                candidates.insert(0, gate)
            if candidates:
                memory = planner.memory
        if candidates and self.survival_enabled:
            candidates = [item for item in candidates if item["kind"] == "shelter" or not self.goal_budget(state, item).urgent]
        if candidates and shelter_food_shortfall(state):
            candidates = [item for item in candidates if (item["kind"], item["target"]) != ("shelter", state["room"])]
        if candidates and not state.get("soloAvailable") and not paired:
            candidates = [item for item in candidates if item["kind"] != "shelter"]
        return memory, candidates, event, revision

    def cursor(self, state):
        _, candidates, event, revision = self.view(state)
        return decision_cursor(state, candidates, event, revision, session=self.decision_session)

    def context(self, packet, *, compact=False, view="context", seen_recall=(), coop_wait=False):
        state = packet["state"]
        if view == "choices":
            return self.choices(state, seen_recall=seen_recall)
        memory, candidates, event, revision = self.view(state)
        context = build_companion_context(state, packet["messages"], state["slot"],
                                          goal_candidates=candidates, goal_execution=event, goal_revision=revision,
                                          decision_session=self.decision_session)
        if candidates and not self.busy and not emergency_danger(state):
            self.remember_offer(self.offers, context["cursor"], state, {(item["kind"], item["target"]) for item in candidates})
        if view == "brief":
            result = brief_context(context, state)
        else:
            result = compact_goal_context(context) if compact and state["slot"] == 1 else context
        if self.executor_feedback.cooldowns and "goalCandidates" in result:
            result["goalCandidates"] = [
                {**item, "blockedReason": "retry_cooldown"}
                if self.executor_feedback.cooling(state, item["kind"], item["target"]) else item
                for item in result["goalCandidates"]
            ]
        if memory is not None and not self.busy and not emergency_danger(state):
            result.update(self.feedback(state, candidates, event, memory, seen_recall=seen_recall))
        result = self.with_tactical_plan(state, self.with_survival_status(result, state))
        self.with_coop_rain(result, state)
        self.with_movement_requirements(result, state)
        if view == "brief" and cooperative_wait_scene(state):
            rain_floor = ((result.get("coopRain") or {}).get("follow") or {}).get("requiredTicks")
            watch = self.coop_wait_history.remember(result["cursor"], state, rain_floor=rain_floor)
            if coop_wait or self.backend.PREFER_COOP_WAIT_EVENTS:
                result["waitCursor"] = watch
        return omit_duplicate_food_checks(result) if view == "brief" else result

    def feedback(self, state, candidates, event, memory, *, seen_recall=(), decision_reason=None):
        habitat = state.get("habitat") or {}
        if (state["room"] != state.get("viewRoom") or type(habitat.get("foodNeeded")) is not int
                or type(habitat.get("rainTicks")) is not int):
            return {}
        planner = self.planner_for(state)
        home = planner.return_budget(state, witnessed=True)
        food_budget = (planner.food_budget(state) if home.route is not None
                       and state["food"] < habitat["foodNeeded"] else None)
        relevant_rooms = decision_recall_rooms(state, candidates, memory=memory, execution=event,
                                               return_budget=home, food_budget=food_budget, decision_reason=decision_reason)
        history = [row for room in relevant_rooms for row in planner.food_outcomes(room, limit=3)]
        checked = planner.food_sources.checked_rooms(state, rooms=relevant_rooms)
        return decision_feedback(state, candidates, execution=event, memory=memory,
                                 food_history=history, return_budget=home, food_budget=food_budget,
                                 checked_rooms=checked, acknowledged=seen_recall, identify=True,
                                 decision_reason=decision_reason)

    def with_tactical_plan(self, state, packet):
        if plan := tactical_plan(state):
            packet["tacticalPlan"] = plan
        return packet

    def phase_at(self, state):
        phase = self.intent_phase
        if (phase and all(phase[key] == state.get(key) for key in ("room", "epoch", "storySession"))
                and phase["tick"] <= state["tick"]):
            return {key: phase[key] for key in ("phase", "room", "target")}
        return {}

    def with_survival_status(self, packet, state):
        packet["executor"] = self.executor_feedback.summary(state, busy=self.busy, survival=self.survival_status)
        if self.goal_driven and self.binding == (solo_goal_profile(state), state.get("storySession")):
            packet["goalDriven"] = True
            if self.local_forage_status and all(self.local_forage_status.get(key) == state.get(key)
                                                for key in ("room", "epoch")):
                packet["localForage"] = self.local_forage_status
        if self.solo_pause and self.solo_pause["storySession"] == state.get("storySession") and state.get("slot") == 1:
            packet["soloPause"] = dict(self.solo_pause)
        companion = self.companion_planner_for(state) if state.get("status") == "ready" else None
        sources = companion.food_sources if companion else self.food_sources
        if sources and (checked := sources.checked_rooms(state)):
            packet["foodCheckedThisCycle"] = checked
        if self.cycle_lifecycle:
            packet["cycleLifecycle"] = dict(self.cycle_lifecycle)
            if self.cycle_lifecycle["status"] == "resumed" and "decisionTriggers" in packet:
                packet["decisionTriggers"].append("cycle_resumed")
        if self.survival_status:
            packet["survival"] = {**self.survival_status, "revision": self.survival_revision}
        current = packet.get("goalExecution")
        if current and self.event and self.event["kind"] == "solo_intent" and current.get("goalId") == self.event["goalId"]:
            current.update(intentKind=self.event.get("intentKind", "forage"))
            if self.event["status"] == "accepted":
                current.update(self.phase_at(state))
        if strategy := self.current_forage_strategy(state):
            packet["forageStrategy"] = strategy.snapshot()
        return packet

    def with_movement_requirements(self, packet, state):
        if (self.busy or state.get("status") != "ready" or state.get("intent") != "manual"
                or state.get("room") != state.get("viewRoom") or emergency_danger(state)):
            return packet
        if resources := observed_movement_resources(state):
            packet["movementResources"] = resources
        return packet

    def choices(self, state, *, seen_recall=(), replacement=False, allow_guard=False, extra_choices=()):
        if allow_guard:
            state = intent_selection_state(state)
        memory, candidates, event, _ = self.view(state, replacement=replacement)
        candidates = self.with_room_forage(state, candidates)
        if candidates:
            candidates = [row for row in candidates if not self.executor_feedback.cooling(state, row["kind"], row["target"])]
        offers_allowed = (replacement or not self.busy) and not emergency_danger(state)
        if candidates and offers_allowed and self.rain_urgent(state):
            candidates = [item for item in candidates if item["kind"] == "shelter"]
        if extra_choices:
            candidates = [*(candidates or ()), *extra_choices]
        if not (offers_allowed and candidates):
            return self.with_tactical_plan(state, self.with_survival_status(choice_packet(state, execution=event), state))
        ref = self.next_choice_offer
        self.next_choice_offer += 1
        self.remember_offer(self.choice_offers, ref, state, candidates)
        handoff = (event.get("goalId"), self.scene_key(state), state.get("dangerGeneration")) if event else None
        reason = None
        if (handoff is not None and handoff == self.unknown_junction_handoff and state.get("viewRoom") == state["room"]
                and any(item["kind"] == "exit" and item.get("canAttempt", item.get("reachable"))
                        and item.get("traversedDestination") is None
                        for item in candidates)):
            reason = self.backend.UNKNOWN_JUNCTION_DECISION_REASON
        packet = self.with_tactical_plan(state, self.with_survival_status(
            choice_packet(state, candidates, offer=ref, execution=event, decision_reason=reason), state))
        if memory is not None:
            packet.update(self.feedback(state, candidates, event, memory, seen_recall=seen_recall, decision_reason=reason))
        self.trace("choice_offer_ready", state, offer=ref, precedingGoalId=event.get("goalId") if event else None)
        self.with_movement_requirements(packet, state)
        return omit_duplicate_food_checks(packet) if self.backend.PREFER_SHORT_PAYLOAD else packet

    def select(self, state, cursor, epoch, kind, target, seconds, summary, *, via_support=None, hibernate=False):
        def reject(reason):
            self.executor_feedback.failed(state, kind, target, reason, via_support)
            self.trace("goal_rejected", state, reason=reason, target=target,
                       offerDangerGeneration=self.offer_generations.get(cursor))
            return {"status": "rejected", "reason": reason}

        if self.solo_paused:
            return {"status": "rejected", "reason": "solo_paused"}
        if self.busy:
            return reject("goal_in_progress")
        memory, candidates, event, revision = self.view(state)
        if memory is None:
            return reject("solo_goal_unavailable")
        if emergency_danger(state):
            return reject("danger")
        offer, reason = self.offer_for_scene(self.offers, cursor, state)
        if reason == "stale_danger_generation":
            return reject(reason)
        if (not offer or epoch != state["epoch"] or not 0 <= state["tick"] - offer[1] <= self.OFFER_TICKS
                or decision_cursor(state, candidates, event, revision, session=self.decision_session) != cursor):
            return reject("stale_context")
        current = {(item["kind"], item["target"]): item for item in candidates}
        if (kind, target) not in offer[3] or (kind, target) not in current:
            return reject("target_not_observed")
        if hibernate and kind != "shelter":
            return reject("hibernation_requires_shelter_goal")
        if via_support is not None:
            if kind not in ("exit", "tunnel"):
                return reject("waypoint_requires_portal_goal")
            reason, _ = staged_support_route(state, via_support)
            if reason not in ("planned", "at_support"):
                return reject(reason)
        accepted = self.start_goal(state, memory, current[kind, target], offer[1], seconds, summary,
                                   via_support=via_support, hibernate=hibernate)
        if accepted["status"] == "accepted":
            accepted = {**accepted, "cursor": decision_cursor(state, candidates, accepted, revision,
                                                               session=self.decision_session)}
        return accepted

    def issued_choice(self, state, ref, number, *, recheck_expired):
        offer, reason = self.offer_for_scene(self.choice_offers, ref, state)
        if reason:
            details = ({"offerDangerGeneration": self.offer_generations[ref]} if reason == "stale_danger_generation" else {})
            self.trace("goal_rejected", state, reason=reason, offer=ref, **details)
            return None, reason
        age_ticks, age_seconds = state["tick"] - offer[1], monotonic() - offer[2]
        expired = age_seconds > self.OFFER_SECONDS or age_ticks > self.OFFER_TICKS
        if (age_seconds > self.RECHECK_SECONDS or age_ticks < 0 or age_ticks > self.RECHECK_TICKS
                or expired and not recheck_expired):
            self.trace("goal_rejected", state, reason="stale_offer", offer=ref)
            return None, "stale_offer"
        if not 1 <= number <= len(offer[3]):
            return None, "unknown_choice"
        return (offer[3][number - 1], offer[1], expired), None

    def choose(self, state, ref, number, seconds, *, recheck_expired=False, solo_intent=False, extended_wait=False,
               hibernate=False, decision_summary=None, prepare_only=False, forage_policy=None):
        if self.solo_paused and not prepare_only:
            return rejected("solo_paused")
        if self.busy and not prepare_only:
            return rejected("goal_in_progress")
        if emergency_danger(state):
            return rejected("danger")
        issued, reason = self.issued_choice(state, ref, number, recheck_expired=recheck_expired)
        if reason:
            return rejected(reason)
        memory, candidates, _, _ = self.view(state)
        if memory is None:
            return rejected("stale_offer")
        candidates = self.with_room_forage(state, candidates)
        selected, issued_tick, expired = issued
        kind, target = selected["kind"], selected["target"]
        if hibernate and kind != "shelter":
            return {"status": "rejected", "reason": "hibernation_requires_shelter_goal"}
        if extended_wait and kind not in ("known_route", "forage_room"):
            return {"status": "rejected", "reason": "extended_wait_requires_known_route"}
        current = next((item for item in candidates if (item["kind"], item["target"]) == (kind, target)), None)
        if current is None:
            return {"status": "rejected", "reason": "target_not_observed"}
        identity_fields = ("traversedDestination", "firstExit", "roomsAway", "legs", "supportItemId", "placementId",
                           "fromRegion", "direction", "point", "support", "requirement", "heldFoodIds", "hand", "returnShelter")
        if any(current.get(key) != selected.get(key) for key in identity_fields):
            return {"status": "rejected", "reason": "target_changed"}
        if (prepare_only and kind in ("exit", "tunnel", "known_route")
                and not current.get("canAttempt", current.get("reachable", True))):
            return rejected("target_no_longer_usable")
        if kind == "food" and selected["canAttempt"] and not current["canAttempt"]:
            reason = current.get("blockedReason") or "target_no_longer_usable"
            self.executor_feedback.failed(state, kind, target, reason)
            return {"status": "rejected", "reason": reason}
        issued_tick = state["tick"] if expired else issued_tick
        solo_legs = None
        if forage_policy:
            current = {**current, **forage_policy}
        if kind == "forage_room":
            solo_legs = []
        elif solo_intent:
            leg = witnessed_leg(memory, state["room"], target) if kind == "exit" else None
            solo_legs = current["legs"] if kind == "known_route" else [leg] if leg else None
            if not solo_legs:
                return {"status": "rejected", "reason": "intent_requires_witnessed_route"}
            budget = self.planner_for(state).return_budget(state, witnessed=True, planned_legs=solo_legs)
            if budget.urgent or budget.route is None:
                return {"status": "rejected", "reason": "rain_critical" if budget.urgent else "no_confirmed_home_route"}
        result = self.start_goal(state, memory, current, issued_tick, seconds, decision_summary, solo_legs=solo_legs,
                                 offer=ref, hibernate=hibernate, prepare_only=prepare_only, refreshed=expired)
        return result

    def submit_solo_intent(self, state, ref, number, seconds, request_id):
        if self.solo_paused:
            return {"status": "rejected", "reason": "solo_paused"}
        if not self.survival_enabled or state["slot"] != 1 or not self.owns_solo_story(state):
            return {"status": "rejected", "reason": "survival_binding_required"}
        request = (ref, number, seconds)
        if request_id is not None and request_id in self.intent_requests:
            previous, outcome = self.intent_requests[request_id]
            if previous != request:
                return {"status": "rejected", "reason": "request_id_conflict"}
            return {**outcome, "replayed": True}
        result = self.choose(state, ref, number, seconds, recheck_expired=True, solo_intent=True)
        if result["status"] == "accepted" and request_id is not None:
            self.intent_requests[request_id] = (request, self.backend.numbered_goal_ack(result))
            if len(self.intent_requests) > 32:
                self.intent_requests.pop(next(iter(self.intent_requests)))
        return result

    async def watch_offers(self):
        while True:
            await asyncio.sleep(.1)
            if self.busy or not (self.offers or self.choice_offers):
                continue
            self.expire_offers()
            try:
                async with self.backend.connected() as game:
                    while (self.offers or self.choice_offers) and not self.busy:
                        self.observe_guard(await game.observe())
                        self.expire_offers()
                        await asyncio.sleep(.1)
            except (OSError, ValueError, TimeoutError):
                self.clear_offers()
                self.revision += 1
