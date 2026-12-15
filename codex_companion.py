"""Event-driven cooperative play over the same role MCP as the solo actor."""

import asyncio
from contextlib import suppress
import json
from time import monotonic

from api_actor import (APIActor, ActorError, DECISION_SCOPE, MAX_INSPECTIONS, _FAILED, inspect_actor_state,
                       safe_code, same_repair_scope)
from context.api_decision import (INSPECTION_VIEWS, direct_targets, movement_context, parse_decision,
                                  requested_tactical_preference)
from context.dialogue_audience import heard_by, teammate_audible
from support_graph import SupportSearch
from navigation_feedback import food_reachability, portal_reachability
from navigation_repair import RepairStop
from tactical_preferences import TACTICAL_PREFERENCE_RULE, tactical_plan
from threat_state import danger_level


COMPANION_INSTRUCTIONS = """For decision=companion, return JSON fields choice, inspect, intent, tactical_preference, text, target_slot.
Use a numbered choice, a listed inspection, or a scoped direct intent, one at a time. All unused fields are null.
Example inspections are "actor", "local", "failure", or {"view":"navigation","target":"3,4","via_support":null}.
An intent is {"kind":"food","target":"ID.-1.42","via_support":null} with an actual listed target.
Use an observed and successfully inspected floor/beam waypoint when including via_support.
Treat conditionalRoutes as ways to prepare or investigate. They are not approved movement or confirmed paths.
You are one assigned cat. Use your own observations, witnessed entrances, and heard speech to guide your route.
Read text in heard as game dialogue.
Respect an active wait, follow or rendezvous. The local executor moves without more model turns.
At a junction choose one of the valid destinations. If blocked, use a different visible route or wait.
repairStop explains why local script repair stopped. Its alternative.choice is a current authorized option.
Choose inspect_room to request the current room's complete terrain and landmarks when you need detail.
That option reads your own room, yields a separate decision with the details, and issues no movement.
Use proven shelter options before critical rain. Prefer the agreed destination when it remains feasible.
If you cannot catch up before rain, say where you can shelter when your teammate can hear you.
Reply to the sender of heard. For a new private message choose an audible slot in target_slot; null broadcasts.
State your intention without claiming travel or agreement already happened. Any selected action will be
submitted first. Do not echo thanks or acknowledgements indefinitely. Leave text null when unnecessary.""" + TACTICAL_PREFERENCE_RULE

IDLE_REASONS = {"scene", "agreement", "danger", "follow", "rendezvous", "rescue", "dialogue",
                "survival", "settlement", "partner_passage", "nearby"}
READY_ROLES = {"ready", "paused", "stunned", "dead"}
ACTION_SCOPE = ("slot", "epoch", "storySession", "room", "actionRevision", "dangerGeneration")


def scope(state):
    return tuple(state.get(key) for key in ACTION_SCOPE)


def route_readiness(state):
    habitat = state.get("habitat") or {}
    exits = tuple(sorted((mark["tileX"], mark["tileY"], bool(mark.get("reachable")),
                          bool((mark.get("portalRoute") or {}).get("via")))
                         for mark in habitat.get("visible") or () if mark.get("kind") == "exit"
                         and type(mark.get("tileX")) is int and type(mark.get("tileY")) is int))
    return state.get("viewRoom"), habitat.get("doorOpening"), habitat.get("doorClosing"), exits


def can_inspect_room(state):
    terrain = (state.get("habitat") or {}).get("supportTerrain")
    return (state.get("room") and state["room"] == state.get("viewRoom") and state.get("viewSource") == "actor_room"
            and isinstance(terrain, dict) and bool(terrain.get("rows")))


def room_detail(state):
    if not can_inspect_room(state):
        return None
    habitat = state["habitat"]
    landmarks = []
    for mark in habitat.get("visible") or ():
        row = {key: value for key, value in mark.items() if not key.startswith("debug")}
        if isinstance(segment := row.get("nativeSegment"), dict):
            row["nativeSegment"] = {key: value for key, value in segment.items() if not key.startswith("debug")}
        landmarks.append(row)
    room_info = {key: value for key, value in habitat.items() if type(value) in (bool, int, float, str)}
    return {"room": state["room"], "tick": state["tick"], "terrain": habitat["supportTerrain"], "landmarks": landmarks,
            "entities": habitat.get("entities") or [], "roomInfo": room_info,
            "body": {key: state.get(key) for key in ("x", "y", "footX", "footY", "bodyMode", "animation")},
            "danger": state.get("danger")}


def selection(text, count, packet):
    def unique_fields(pairs):
        result = dict(pairs)
        if len(result) != len(pairs):
            raise ValueError("duplicate companion response field")
        return result

    if not isinstance(text, str) or len(text) > 1024:
        raise ValueError("invalid companion decision")
    result = json.loads(text, object_pairs_hook=unique_fields)
    inputs = {"choice", "text", "inspect", "intent", "tactical_preference"}
    if (not isinstance(result, dict) or not inputs & result.keys() or result.keys() - inputs - {"target_slot"}):
        raise ValueError("invalid companion decision")
    number, speech = result.get("choice"), result.get("text")
    requests = {key: result[key] for key in ("inspect", "intent") if result.get(key) is not None}
    if number is not None and (type(number) is not int or not 1 <= number <= count or requests):
        raise ValueError("invalid companion choice")
    mode, value = parse_decision(json.dumps(requests), packet) if requests else ("choice", number)
    preference = requested_tactical_preference(result.get("tactical_preference"), packet)
    if mode == "inspect" and preference is not None:
        raise ValueError("set a preference with the decision after inspection")
    receiver = result.get("target_slot")
    if receiver is not None and (type(receiver) is not int or receiver not in packet["audibleSlots"] or
                                 packet.get("heard") is not None or speech is None):
        raise ValueError("invalid companion recipient")
    if speech is not None:
        if not isinstance(speech, str) or len(speech.encode("utf-16-le")) > 320 or any(ord(c) < 32 for c in speech):
            raise ValueError("invalid companion speech")
        speech = speech.strip() or None
    return mode, value, speech, receiver, preference


def companion_targets(state, *, moving):
    if (moving or state.get("room") != state.get("viewRoom") or state.get("status") != "ready"
            or state.get("intent") != "manual" or state.get("carried") or state.get("defenseActive")
            or (state.get("rendezvous") or {}).get("status") == "active"
            or any(type(state.get(key)) is not int for key in (*DECISION_SCOPE, "tick", "actionRevision"))):
        return []
    habitat = state.get("habitat") or {}
    if not habitat.get("campaign") or habitat.get("gate"):
        return []
    marks = habitat.get("visible") or ()
    targets = []
    search, food_search = SupportSearch(state), SupportSearch(state, for_food=True)
    for mark in marks:
        kind = mark.get("kind")
        if (kind in ("exit", "tunnel") and state.get("parallelDialogue") is True
                and type(mark.get("tileX")) is int and type(mark.get("tileY")) is int):
            target = f"{mark['tileX']},{mark['tileY']}"
            reach = portal_reachability(state, mark, search=search)
        elif kind == "food" and isinstance(mark.get("itemId"), str):
            target = mark["itemId"]
            reach = food_reachability(state, mark, search=search, forage_search=food_search)
        else:
            continue
        targets.append({**mark, "kind": kind, "target": target, "source": "observed",
                        "reachable": reach.status == "complete", "canAttempt": reach.can_approach,
                        "reachability": reach.packet()})
    return direct_targets({"directTargets": targets})


def companion_scope(state):
    return {"epoch": state["epoch"], "observed_tick": state["tick"], "story_session": state["storySession"],
            "danger_generation": state["dangerGeneration"], "action_revision": state["actionRevision"]}


def options_for(state, context, heard, *, moving, targets=None):
    """Produce model-visible labels with their matching server-side tool calls."""
    options = []
    epoch = {"epoch": state["epoch"]}
    revision = {"action_revision": state.get("actionRevision"), "danger_generation": state.get("dangerGeneration")}
    scoped = all(type(value) is int for value in revision.values())
    ready = state.get("status") == "ready" and not state.get("carried") and not state.get("defenseActive")
    rain = context.get("coopRain") or {}
    if not ready or not scoped:
        return options
    intent = (heard or {}).get("requestedIntent")
    if (intent in ("follow", "wait", "manual") and teammate_audible(state, heard.get("speaker"))
            and (state.get("lastAgreement") or {}).get("messageId") != heard["id"]
            and (intent != "follow" or (rain.get("follow") or {}).get("status") != "blocked")):
        options.append((["accept_agreement", intent], "accept_agreement",
                        {**epoch, **revision, "message_id": heard["id"], "intent": intent}))
    meeting = state.get("rendezvous") or {}
    if (state.get("canHearPartner") and meeting.get("status") == "proposed"
            and type(meeting.get("id")) is int and meeting.get("proposerSlot") != state["slot"]):
        options.append((["accept_rendezvous", meeting.get("room"), [meeting.get("tileX"), meeting.get("tileY")]],
                        "accept_rendezvous", {**epoch, **revision, "tick": state["tick"],
                                              "agreement_id": meeting["id"]}))
    if moving:
        return options
    game = state.get("habitat") or {}
    launch = {**epoch, **revision, "observed_tick": state["tick"], "story_session": state["storySession"]}
    shelter_options = [row for row in rain.get("shelters", ())
                       if row.get("feasible") and isinstance(row.get("room"), str)]
    manual = state.get("intent") == "manual" and meeting.get("status") != "active"
    critical = (rain.get("follow") or {}).get("status") == "blocked"
    if manual or critical:
        for row in shelter_options[:4]:
            options.append((["shelter", row["room"], row.get("requiredTicks"), row.get("source")],
                            "start_companion_shelter", {**launch, "target": row["room"]}))
    if not manual:
        return options
    if game.get("campaign") and state.get("room") == state.get("viewRoom"):
        marks = game.get("visible") or ()
        has_food = any(mark.get("kind") == "food" for mark in marks) or bool(state.get("heldEdibleIds"))
        if has_food and state.get("food", 0) < game.get("foodMax", game.get("foodNeeded", 0)):
            options.append((["forage"], "survival_action", {**epoch, "goal": "forage", "seconds": 8}))
        partner_entry = (context.get("passageEvidence") or {}).get("partnerEntry") or {}
        witnessed = partner_entry.get("entry") if partner_entry.get("status") == "witnessed" else None
        if state.get("parallelDialogue") is True and not critical:
            exits = {row["target"]: row for row in (targets if targets is not None else
                    companion_targets(state, moving=moving)) if row["kind"] == "exit"}
            for mark in (mark for mark in marks if mark.get("kind") == "exit"):
                x, y = mark.get("tileX"), mark.get("tileY")
                if type(x) is not int or type(y) is not int:
                    continue
                mouth = f"{x},{y}"
                reachable = exits.get(mouth, {}).get("reachable", False)
                witnessed_here = bool(witnessed and (x, y) == (witnessed.get("tileX"), witnessed.get("tileY")))
                options.append((["exit", mouth, reachable, witnessed_here], "start_companion_exit",
                                {**launch, "target": mouth, "seconds": 30}))
    return options[:16]


class CompanionActor(APIActor):
    """Model turns are short; single role MCP, executor, and dialogue survive between turns."""

    def __init__(self, *args, slot, save_thread, **kwargs):
        super().__init__(*args, **kwargs)
        self.slot = slot
        self.save_thread = save_thread
        self.heard_id = 0
        self.heard_session = None
        self.last_decision = None
        self.last_reason = None
        self.last_repair_stop = None
        self.denied = set()
        self.denied_scope = None
        self.retry_decision = False
        self.bound = False
        self.body_identity = None
        self.motion = None
        self.inspection = None
        self.inspected_scope = None
        self.inspected_count = 0

    def model_messages(self, packet, kind):
        if kind != "companion":
            return super().model_messages(packet, kind)
        messages = [{"role": "user", "content": json.dumps({"decision": "companion", **packet},
                                                            ensure_ascii=False, separators=(",", ":"))}]
        if not self.save_thread:
            messages.insert(0, {"role": "system", "content": f"{COMPANION_INSTRUCTIONS}\nObjective: {self.objective}"})
        return messages

    def reconnect(self, call):
        self.call = call
        self.bound = False
        self.last_decision = None

    async def phase(self, state, active):
        reply = await self.call("model_activity", epoch=state["epoch"], active=active)
        return reply.get("status") == "acknowledged" and reply.get("slot", self.slot) == self.slot

    async def complete_turn(self, packet, messages, max_tokens):
        state = packet.get("scene") or packet
        if "epoch" not in state:
            return await super().complete_turn(packet, messages, max_tokens)
        try:
            if not await self.phase(state, True):
                return _FAILED
            return await super().complete_turn(packet, messages, max_tokens)
        finally:
            with suppress(ActorError, TimeoutError, OSError):
                await self.phase(state, False)

    async def bind(self, state):
        if state.get("status") not in READY_ROLES:
            return False
        if state.get("sessionMode") not in (None, "story"):
            raise ActorError("legacy_companion_requires_story")
        slot = state.get("slot")
        if (slot not in (1, 2, 3, 4) or self.slot not in (None, slot)
                or state.get("soloAvailable") or not state.get("parallelDialogue")):
            raise ActorError("companion_slot_unavailable")
        self.slot = slot
        habitat = state.get("habitat") or {}
        identity = tuple(habitat.get(key) for key in ("campaign", "saveSlot", "seed"))
        if self.body_identity is not None and state.get("status") == "ready" and identity != self.body_identity:
            raise ActorError("companion_actor_profile_changed")
        if not self.bound:
            if state.get("status") != "ready":
                return False
            if not await self.phase(state, False):
                return False
            if state.get("tacticalPreference") is not None:
                await self.call("actor_tactics")
            if self.save_thread:
                await self.save_thread(state)
            self.body_identity = identity
            self.bound = True
            self.emit("companion_bound", slot=self.slot, room=state.get("room"))
        self.start_encounters(state)
        return True

    async def first_heard(self, state):
        if state.get("lastHeardMessage", 0) <= self.heard_id:
            return None
        inbox = await self.call("wait_for_dialogue", after=self.heard_id, seconds=.25)
        rows = sorted((row for row in inbox.get("messages") or () if type(row.get("id")) is int
                       and row["id"] > self.heard_id and heard_by(row, self.slot)), key=lambda row: row["id"])
        for row in rows:
            if row.get("room") == state.get("room"):
                return row
            # The native dialogue belonged to a room already left. A later message in this room is still eligible.
            self.heard_id = row["id"]
            self.emit("dialogue_scope_ended", message_id=row["id"])
        return None

    async def companion_decision(self, situation, options):
        packet = {**situation, "options": [[i, *row] for i, (row, _, _) in enumerate(options, 1)]}
        deadline = monotonic() + min(self.timeout, 18.0)
        asked = set()
        if situation.get("currentGoal"):
            packet["pathFailure"] = situation["currentGoal"].get("pathFailure")
        for attempt in range(MAX_INSPECTIONS + 1):
            answer = await self.ask(packet, lambda text: selection(text, len(options), packet), kind="companion",
                                    max_tokens=264, deadline=deadline)
            if answer is _FAILED or answer[0] != "inspect":
                return answer
            request = answer[1]
            if attempt >= MAX_INSPECTIONS or request in asked:
                return _FAILED
            asked.add(request)
            detail, _, _ = await self.inspect_decision(packet, request, deadline)
            if detail is None:
                return _FAILED
            self.emit("companion_inspection", view=detail["view"], status=detail["status"])
            packet = {**packet, "inspection": detail, "scene": detail.get("scene") or packet["scene"],
                      "inspectionOptions": [view for view in packet["inspectionOptions"] if view not in asked]}
            if attempt + 1 == MAX_INSPECTIONS:
                packet.update(inspectionOptions=[], navigationTargets=[], foodNavigationTargets=[])
        return _FAILED

    async def follow_motion(self, tool, arguments):
        try:
            return await self.call(tool, **arguments)
        except ActorError as error:
            if str(error) != f"{tool}_failed":
                raise
            return {"status": "interrupted", "reason": "action_scope_changed"}

    async def process_event(self, state, context, events):
        if not await self.bind(state):
            return
        observed_context = (context.get("observation") or {}).get("value") or {}
        if any(key in observed_context and observed_context[key] != state.get(key) for key in ACTION_SCOPE):
            return "scene"
        session = state.get("storySession")
        if self.heard_session != session:
            self.heard_session, self.heard_id = session, 0
            self.last_decision = None
        denial_scope = scope(state), route_readiness(state)
        if denial_scope != self.denied_scope:
            self.denied_scope = denial_scope
            self.denied.clear()
        room_scope = scope(state)[:4]
        if room_scope != self.inspected_scope:
            self.inspected_scope = room_scope
            self.inspected_count = 0
            self.inspection = None
        heard = await self.first_heard(state)
        direct = companion_targets(state, moving=self.motion is not None)
        executor = context.get("executor") or {}
        blocked = {(row[0], row[1]) for row in executor.get("cooldowns", ()) if len(row) == 4 and not row[2]}
        options = [offer for offer in options_for(state, context, heard, moving=self.motion is not None, targets=direct)
                   if self.action_key(offer[1], offer[2]) not in self.denied
                   and (offer[0][0], offer[2].get("target")) not in blocked]
        direct = [row for row in direct if self.action_key("start_companion_navigation", row) not in self.denied
                  and (row["kind"], row["target"]) not in blocked]
        requested_detail = self.inspection
        if requested_detail:
            self.inspection = None
        elif ((self.inspected_count == 0 or self.inspected_count == 1 and "goal_result" in events)
              and (options or heard or "goal_result" in events or "nearby" in events and not state.get("canHearPartner"))
              and state.get("status") == "ready" and can_inspect_room(state)):
            options.append((["inspect_room", state["room"]], "inspect_room", {}))
        danger = state.get("danger") or {}
        level = danger_level(state)
        rain = context.get("coopRain") or {}
        habitat = state.get("habitat") or {}
        goal = context.get("goalExecution") or {}
        audible = [slot for slot in state.get("audibleSlots") or () if type(slot) is int and slot in (1, 2, 3, 4)
                   and slot != self.slot]
        peers = [row for row in state.get("peers") or () if type(row.get("slot")) is int and row["slot"] != self.slot]
        inspection_options = list(INSPECTION_VIEWS) if state.get("status") == "ready" and not state.get("defenseActive") else []
        situation = {"executor": executor, "room": state.get("room"), "slot": self.slot, "intent": state.get("intent"),
                     "canHearPartner": bool(state.get("canHearPartner")), "partnerVisible": bool(state.get("partnerOnScreen")),
                     "audibleSlots": audible, "peers": peers,
                     "food": [state.get("food"), habitat.get("foodNeeded")], "cycle": habitat.get("cycle"),
                     "rainSec": habitat.get("rainTicks", 0) // 40 if type(habitat.get("rainTicks")) is int else None,
                     "rain": rain or None, "danger": danger.get("creature") or danger.get("reason"), "dangerLevel": level,
                      "events": sorted(events), "currentGoal": {key: goal[key] for key in
                          ("goalId", "kind", "target", "status", "reason", "pathFailure", "diagnostic") if key in goal},
                     "lastResult": self.last_reason, "agreement": context.get("agreement"),
                      "capture": state.get("capture"), "actor": inspect_actor_state(state, "actor"),
                     "scene": {key: state[key] for key in DECISION_SCOPE if type(state.get(key)) is int},
                     "inspectionOptions": inspection_options, "directTargets": direct,
                     "navigationTargets": [row["target"] for row in direct if row["kind"] in ("exit", "tunnel")],
                     "foodNavigationTargets": [row["target"] for row in direct if row["kind"] == "food"],
                     **movement_context(context),
                     **{key: context[key] for key in ("routeMemory", "teammateReports", "passageEvidence", "recalled", "routeHints")
                        if context.get(key)}}
        if (stop := self.last_repair_stop) and stop.applies(state):
            feedback = situation["repairStop"] = stop.packet()
            if alternative := stop.alternative:
                shelter_routes = {(row.get("room"), row.get("firstExit")) for row in rain.get("shelters", ())
                                  if row.get("feasible") and row.get("canAttempt")}
                for number, (row, _, arguments) in enumerate(options, 1):
                    if (row[0] == alternative.kind and arguments.get("target") == alternative.target
                            and (alternative.kind == "exit" and row[2] or alternative.kind == "shelter"
                                 and (alternative.target, alternative.mouth) in shelter_routes)):
                        feedback["alternative"] = {**alternative.packet(), "choice": number}
                        break
        else:
            self.last_repair_stop = None
        if plan := tactical_plan(state):
            situation["tacticalPlan"] = plan
        if heard:
            situation["heard"] = {key: heard[key] for key in
                                   ("id", "speaker", "heardSlots", "text", "requestedIntent", "kind", "replyTo") if key in heard}
        if requested_detail:
            situation["roomDetail"] = requested_detail
        numbered = [[i, *row] for i, (row, _, _) in enumerate(options, 1)]
        signature = (scope(state), situation["canHearPartner"], state.get("intent"),
                     situation["food"], situation["danger"], level, plan, situation["lastResult"], situation.get("repairStop"), numbered,
                     [(row["kind"], row["target"], row.get("reachable"), row.get("blockedReason")) for row in direct], audible,
                     situation["actor"].get("creatureEmergences"))
        fresh_speech = heard and (state.get("status") == "ready" or (state.get("capture") or {}).get("self"))
        can_report = (state.get("canHearPartner") and {"danger", "rescue"} & events
                      and (danger or situation["capture"]))
        can_plan = plan and level in {"watch", "caution"} and "danger" in events
        if not (fresh_speech or requested_detail) and (not (options or direct or can_report or can_plan) or signature == self.last_decision):
            self.retry_decision = False
            return False
        if monotonic() < self.retry_after:
            return
        answer = await self.companion_decision(situation, options)
        if answer is _FAILED:
            self.retry_decision = True
            self.inspection = requested_detail
            return False
        self.retry_decision = False
        self.last_decision = signature
        mode, selection_value, speech, receiver, preference = answer
        current = await self.call("observe", view="full")
        if scope(current) != scope(state):
            self.retry_decision = bool(heard)
            self.emit("decision_quiet", reason="stale_companion_scope")
            return False
        await self.update_tactical_preference(situation, preference)
        if selection_value is not None:
            if mode == "intent":
                kind, target = selection_value[:2]
                fresh = companion_targets(current, moving=self.motion is not None)
                if not any(row["kind"] == kind and row["target"] == target for row in fresh):
                    self.retry_decision = bool(heard)
                    return "goal_result"
                tool, args = "start_companion_navigation", {**companion_scope(current), "kind": kind, "target": target}
                if len(selection_value) == 3:
                    args["via_support"] = dict(zip(("kind", "x", "y"), selection_value[2]))
            else:
                _, tool, args = options[selection_value - 1]
            if tool == "inspect_room":
                self.inspected_count += 1
                self.inspection = room_detail(current)
                self.emit("companion_room_inspection", room=current.get("room"), tick=current.get("tick"),
                          available=self.inspection is not None)
                return "room_inspection"
            if "observed_tick" in args:
                args["observed_tick"] = current["tick"]
            if tool == "survival_action":
                self.motion = asyncio.create_task(self.follow_motion(tool, args))
            else:
                result = await self.call(tool, **args)
                self.record_motion(result)
                if result.get("status") == "accepted" and result.get("goalId"):
                    self.motion = asyncio.create_task(self.follow_motion_result(result))
                elif result.get("status") in {"rejected", "unavailable"}:
                    if not executor or tool not in ("start_companion_navigation", "start_companion_exit"):
                        self.denied.add(self.action_key(tool, args))
                    # An unaccepted movement or agreement cannot substantiate the draft reply.
                    return "goal_result"
        if speech and (current.get("status") == "ready" or (current.get("capture") or {}).get("self")):
            if heard:
                answer = await self.call("reply_message", epoch=current["epoch"], message_id=heard["id"], text=speech)
            else:
                address = {"target_slot": receiver} if receiver is not None else {"nearby": True}
                answer = await self.call("speak", epoch=current["epoch"], text=speech, **address)
            self.emit("dialogue_result", status=safe_code(answer.get("status")), reason=safe_code(answer.get("reason"), ""))
            if (heard and answer.get("status") not in {"sent", "local_only"}
                    and answer.get("reason") not in {"already_answered", "dialogue_message_expired"}):
                self.retry_decision = True
                return False
        if heard:
            self.heard_id = heard["id"]
            if state.get("lastHeardMessage", 0) > self.heard_id:
                return "dialogue"
        return False

    @staticmethod
    def action_key(tool, args):
        return tool, args.get("target"), args.get("message_id"), args.get("agreement_id"), args.get("goal")

    async def resume_repaired_goal(self, accepted, packet):
        state = await self.call("observe", view="full")
        if state.get("intent") != "manual" or not same_repair_scope(state, packet):
            return None
        kind, target = accepted.get("kind"), accepted.get("target")
        if not isinstance(target, str):
            return None
        arguments = {**companion_scope(state), "target": target}
        if kind == "shelter":
            tool = "start_companion_shelter"
        elif kind == "exit" and not accepted.get("viaSupport"):
            tool = "start_companion_exit"
        else:
            tool = "start_companion_navigation"
            arguments["kind"] = kind
            if waypoint := accepted.get("viaSupport"):
                arguments["via_support"] = dict(zip(("kind", "x", "y"), waypoint))
        reply = await self.call(tool, **arguments)
        self.emit("navigation_repair_resume", kind=kind, target=target, status=safe_code(reply.get("status")))
        return reply if reply.get("status") == "accepted" and reply.get("goalId") else None

    async def follow_motion_result(self, result):
        attempted_repair = False
        while True:
            update = await self.call("wait_for_decision", goal_id=result["goalId"], view="brief", seconds=10,
                                     lifecycle=True)
            self.note_continuation(update)
            if lifecycle := update.get("goalLifecycle"):
                self.emit("goal_lifecycle", goalId=result["goalId"], lifecycle=lifecycle)
            if update.get("changed"):
                context = update.get("context") or {}
                execution = update.get("goalExecution") or context.get("goalExecution")
                if execution and not update.get("historical") and not attempted_repair:
                    observed = (context.get("observation") or {}).get("value") or {}
                    packet = {**observed, "goalExecution": execution}
                    repaired = await self.try_navigation_repair(result, packet)
                    if isinstance(repaired, RepairStop):
                        return {**execution, "reason": repaired.reason, "repairStop": repaired}
                    if isinstance(repaired, tuple):
                        attempted_repair = True
                        if resumed := await self.resume_repaired_goal(result, packet):
                            result = resumed
                            continue
                        return {**execution, "repair": "native_landing_confirmed", "reason": "repair_resume_unavailable"}
                return execution or update

    def record_motion(self, result):
        self.last_reason = safe_code(result.get("reason"), safe_code(result.get("status"), "completed"))
        self.last_repair_stop = result.get("repairStop")
        self.emit("companion_action_result", status=safe_code(result.get("status")), reason=self.last_reason)

    async def play(self):
        events = {"scene"}
        try:
            while True:
                context = await self.call("companion_context", view="brief")
                state = await self.call("observe", view="full")
                if trigger := await self.process_event(state, context, events):
                    events = {trigger}
                    continue
                cursor = context.get("waitCursor") or context.get("cursor")
                if not cursor:
                    await asyncio.sleep(.65)
                    events = {"scene"}
                    continue
                while True:
                    event = asyncio.create_task(self.call("wait_for_decision", cursor=cursor, view="brief",
                                                          event_only=True, seconds=4))
                    try:
                        waiting = (event, self.motion) if self.motion is not None else (event,)
                        await asyncio.wait(waiting, return_when=asyncio.FIRST_COMPLETED)
                        events = set()
                        if self.motion is not None and self.motion.done():
                            completed, self.motion = self.motion, None
                            self.record_motion(await completed)
                            events.add("goal_result")
                        if event.done():
                            update = await event
                            change = update.get("context") or {}
                            cursor = change.get("waitCursor") or change.get("cursor") or cursor
                            if update.get("changed"):
                                events.update(set(change.get("waitEvents", IDLE_REASONS)) & IDLE_REASONS)
                            elif self.retry_decision and monotonic() >= self.retry_after:
                                events.add("model_retry")
                        if events:
                            break
                    finally:
                        if not event.done():
                            event.cancel()
                            with suppress(asyncio.CancelledError):
                                await event
        finally:
            await self.stop_encounters()
            if self.motion is not None:
                self.motion.cancel()
                with suppress(asyncio.CancelledError, ActorError):
                    await self.motion
