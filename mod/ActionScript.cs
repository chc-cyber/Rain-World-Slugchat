using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Slugchat
{
    public sealed class ActionScriptCondition
    {
        public string kind, itemId, targetId, targetRoom;
        public float? x, y, tolerance;
        public int? mouthX, mouthY;

        internal bool Valid()
        {
            bool coordinates = x.HasValue || y.HasValue;
            if (!ValidCoordinate(x) || !ValidCoordinate(y) ||
                tolerance.HasValue && (!coordinates || !(tolerance.Value >= 8f && tolerance.Value <= 80f)))
                return false;
            if (kind == "arrive_room")
                return !coordinates && itemId == null && targetId == null && ValidItemId(targetRoom) &&
                    ValidTile(mouthX) && ValidTile(mouthY);
            if (targetRoom != null || mouthX.HasValue || mouthY.HasValue) return false;
            if (kind == "hit_enemy") return !coordinates && itemId == null && ValidItemId(targetId);
            if (targetId != null) return false;
            if (kind == "held_item" || kind == "ate_fly")
                return !coordinates && ValidItemId(itemId);
            if (itemId != null) return false;
            if (kind == "position") return coordinates;
            if (kind == "settled_at") return x.HasValue && y.HasValue;
            if (kind == "beam" || kind == "floor") return true;
            return !coordinates && (kind == "launch" || kind == "settled" || kind == "grounded");
        }

        private static bool ValidCoordinate(float? value)
        { return !value.HasValue || value.Value >= -100000f && value.Value <= 100000f; }

        private static bool ValidTile(int? value)
        { return value.HasValue && value.Value >= 0 && value.Value <= 5000; }

        internal bool IsNativeGoal
        { get { return kind == "hit_enemy" || kind == "ate_fly" || kind == "arrive_room"; } }

        internal bool ObservedAt(Observation frame)
        {
            if (!IsNativeGoal) return true;
            var marks = frame.habitat == null ? null : frame.habitat.visible;
            if (kind == "hit_enemy") return marks != null && Array.Exists(marks,
                mark => mark != null && mark.predator && mark.creatureId == targetId);
            if (kind == "ate_fly") return marks != null && Array.Exists(marks,
                mark => mark != null && mark.kind == "food" && mark.foodCreatureType == "Fly" && mark.itemId == itemId) ||
                frame.heldItems != null && Array.Exists(frame.heldItems,
                    item => item != null && item.creatureType == "Fly" && item.itemId == itemId);
            return targetRoom != frame.room && (marks != null && Array.Exists(marks,
                mark => mark != null && mark.kind == "exit" && mark.tileX == mouthX && mark.tileY == mouthY) ||
                frame.roomMemory != null && Array.Exists(frame.roomMemory, fact => fact != null &&
                    fact.room == frame.room && fact.kind == "exit" && fact.x == mouthX && fact.y == mouthY &&
                    fact.to == targetRoom));
        }

        private static bool ValidItemId(string value)
        {
            if (String.IsNullOrEmpty(value) || value.Length > 48) return false;
            foreach (char ch in value)
                if (!(ch >= 'a' && ch <= 'z' || ch >= 'A' && ch <= 'Z' || ch >= '0' && ch <= '9' ||
                    ch == '.' || ch == '_' || ch == ':' || ch == '-')) return false;
            return true;
        }

        internal bool Contains(float headX, float headY, float rearX, float rearY)
        {
            float limit = tolerance ?? 20f;
            return (!x.HasValue || Math.Abs(headX - x.Value) <= limit && Math.Abs(rearX - x.Value) <= limit) &&
                (!y.HasValue || Math.Abs(headY - y.Value) <= limit && Math.Abs(rearY - y.Value) <= limit);
        }
    }

    public sealed class ActionScriptStep
    {
        public int x, y, frames;
        public bool jump, pickup, toss;
        public ActionScriptCondition until;

        internal bool Valid()
        { return x >= -1 && x <= 1 && y >= -1 && y <= 1 && frames >= 1 && frames <= 40 &&
            (until == null || until.kind != "arrive_room" && until.Valid()); }

        internal Command Input()
        { return new Command { x = x, y = y, jump = jump, pickup = pickup, toss = toss }; }
    }

    public sealed class ActionScriptFrame
    {
        public long tick, epoch, storySession, lastApplied;
        public int slot, facing, jumpStun, jumpCharge;
        public string room, status, bodyMode, animation;
        public float x, y, footX, footY, vx, vy;
        public bool grounded, groundedBoth, standing;
        public ActorInputReceipt appliedInput;
        public NativeMotionReceipt nativeMotion;
        public HeldItem[] heldItems;

        internal static ActionScriptFrame Read(Observation state)
        {
            return new ActionScriptFrame { tick = state.tick, epoch = state.epoch, storySession = state.storySession,
                lastApplied = state.lastApplied, slot = state.slot,
                room = state.room, status = state.status, bodyMode = state.bodyMode, animation = state.animation,
                x = state.x, y = state.y, footX = state.footX, footY = state.footY, vx = state.vx, vy = state.vy,
                grounded = state.grounded, groundedBoth = state.groundedBoth, standing = state.standing,
                facing = state.facing, jumpStun = state.jumpStun, jumpCharge = state.jumpCharge,
                appliedInput = state.appliedInput,
                nativeMotion = state.nativeMotion, heldItems = state.heldItems };
        }
    }

    public sealed class ActionScriptStepReceipt
    {
        public int index, appliedFrames;
        public long action, startTick, endTick;
        public string status, reason;
        public ActionScriptFrame end;

        internal ActionScriptStepReceipt Snapshot()
        { return (ActionScriptStepReceipt)MemberwiseClone(); }
    }

    public sealed class ActionScriptReceipt
    {
        public long id, epoch, storySession, startTick, endTick;
        public int slot, step;
        public string room, status, reason;
        public bool success;
        public ActionScriptCondition successCondition;
        public ActionScriptEvidence evidence;
        public ActionScriptFrame start, end;
        public ActionScriptStepReceipt[] steps;
    }

    public sealed class ActionScriptEvidence
    {
        public ItemInteraction @throw, hit;
        public FoodConsumption food;
        public Passage entry, arrival;

        internal ActionScriptEvidence Snapshot() { return (ActionScriptEvidence)MemberwiseClone(); }
    }

    internal sealed class ActorActionScript
    {
        internal const int MaxWireBytes = 4096;
        internal const int MaxSteps = 8;
        internal const int MaxFrames = 120;
        private readonly long id, epoch, session, danger, revision;
        private readonly int slot;
        private readonly string room;
        private readonly ActionScriptFrame start;
        private readonly ActionScriptStep[] steps;
        private readonly Command[] inputs;
        private readonly ActionScriptCondition success;
        private readonly ActionScriptEvidence evidence = new ActionScriptEvidence();
        private readonly Dictionary<long, ItemInteraction> launched = new Dictionary<long, ItemInteraction>();
        private readonly List<ActionScriptEvidence> hits = new List<ActionScriptEvidence>();
        private readonly List<FoodConsumption> consumptions = new List<FoodConsumption>();
        private readonly ActionScriptStepReceipt[] receipts;
        private readonly long previousEntry, previousTunnelEntry;
        private int index, sentFrames;
        private long lastObservedTick;
        private bool pendingInput, awaitingArrival;
        private ActionScriptFrame floorLanding;
        private ActionScriptReceipt terminal;

        internal ActorActionScript(long id, Observation state, Command request)
        {
            this.id = id;
            epoch = state.epoch;
            session = state.storySession;
            danger = state.dangerGeneration;
            revision = state.actionRevision;
            slot = state.slot;
            room = state.room;
            start = ActionScriptFrame.Read(state);
            previousEntry = state.ownEntry == null ? 0 : state.ownEntry.id;
            previousTunnelEntry = state.ownTunnelEntry == null ? 0 : state.ownTunnelEntry.id;
            lastObservedTick = state.tick;
            steps = request.scriptSteps;
            success = request.scriptSuccess;
            inputs = Array.ConvertAll(steps, step => step.Input());
            receipts = new ActionScriptStepReceipt[steps.Length];
            for (int i = 0; i < receipts.Length; i++)
                receipts[i] = new ActionScriptStepReceipt { index = i, status = "pending" };
        }

        internal bool Running { get { return terminal == null; } }
        internal long Id { get { return id; } }
        internal bool HasPendingInput { get { return pendingInput; } }
        internal bool AwaitingArrival { get { return Running && awaitingArrival; } }
        internal Command PlannedInput { get { return inputs[index]; } }

        internal static bool Valid(Command request)
        {
            var steps = request.scriptSteps;
            if (steps == null || steps.Length == 0 || steps.Length > MaxSteps ||
                request.scriptSuccess == null || !request.scriptSuccess.Valid()) return false;
            int frames = 0;
            foreach (var step in steps)
            {
                if (step == null || !step.Valid()) return false;
                frames += step.frames;
            }
            return frames <= MaxFrames;
        }

        internal string ScopeProblem(Observation state)
        {
            if (state.slot != slot || state.storySession != session || state.epoch != epoch ||
                state.room != room || state.tick < start.tick) return "scene_changed";
            if (state.actionRevision != revision) return "action_revision_changed";
            if (state.dangerGeneration != danger) return "danger_changed";
            return null;
        }

        internal bool OwnsInput(long action)
        {
            if (action == 0) return false;
            for (int i = 0; i <= index; i++)
                if (receipts[i].action == action) return true;
            return false;
        }

        internal bool OwnsToss(long action)
        {
            if (action == 0) return false;
            for (int i = 0; i <= index; i++)
                if (receipts[i].action == action) return steps[i].toss;
            return false;
        }

        private bool OwnsPickup(long action)
        {
            if (action == 0) return false;
            for (int i = 0; i <= index; i++)
                if (receipts[i].action == action) return steps[i].pickup;
            return false;
        }

        internal bool TargetsEnemy(string target)
        {
            return target != null && (success.kind == "hit_enemy" && success.targetId == target ||
                Array.Exists(steps, step => step.until != null && step.until.kind == "hit_enemy" &&
                    step.until.targetId == target));
        }

        internal bool HasCombatGoal
        {
            get { return success.kind == "hit_enemy" ||
                Array.Exists(steps, step => step.until != null && step.until.kind == "hit_enemy"); }
        }

        private bool ThrowScope(ItemInteraction receipt)
        {
            return receipt != null && receipt.epoch == epoch && receipt.slot == slot && receipt.room == room &&
                receipt.tick > start.tick && OwnsToss(receipt.action);
        }

        internal bool RecordThrow(ItemInteraction launch)
        {
            if (!Running || !HasCombatGoal || !ThrowScope(launch) || launch.kind != "thrown" ||
                launch.id <= 0 || launch.throwId != launch.id || launch.itemId == null || launched.ContainsKey(launch.id))
                return false;
            launched.Add(launch.id, launch);
            evidence.@throw = launch;
            return true;
        }

        internal void RecordHit(ItemInteraction launch, ItemInteraction hit)
        {
            ItemInteraction registered;
            if (!Running || !ThrowScope(launch) || !launched.TryGetValue(launch.id, out registered) ||
                !ReferenceEquals(registered, launch) || !ThrowScope(hit) || hit.kind != "hit" ||
                hit.id <= launch.id || launch.id <= 0 || launch.kind != "thrown" || launch.throwId != launch.id ||
                hit.throwId != launch.id || hit.action != launch.action || hit.itemId != launch.itemId ||
                hit.tick < launch.tick) return;
            // Retain the last genuine impact as feedback even when the target differs.
            evidence.@throw = launch;
            evidence.hit = hit;
            if (TargetsEnemy(hit.targetId)) hits.Add(new ActionScriptEvidence { @throw = launch, hit = hit });
        }

        private void ObserveFood(FoodConsumption food)
        {
            if (food == null || food.creatureType != "Fly" || food.room != room || food.slot != slot ||
                food.epoch != epoch || food.tick <= start.tick || food.foodAfter <= food.foodBefore || !OwnsPickup(food.action) ||
                consumptions.Contains(food)) return;
            consumptions.Add(food);
            evidence.food = food;
        }

        internal bool ObserveEntry(Observation state, long appliedAction)
        {
            if (success.kind != "arrive_room" || AwaitingArrival || state.slot != slot || state.storySession != session)
                return false;
            var entry = FreshPassage(state.ownEntry, previousEntry) ? state.ownEntry :
                FreshPassage(state.ownTunnelEntry, previousTunnelEntry) ? state.ownTunnelEntry : null;
            if (entry == null) return false;
            evidence.entry = entry;
            if (entry.kind != "exit" || entry.carried || state.carried || !OwnsInput(entry.action) ||
                entry.inputX * entry.inwardX + entry.inputY * entry.inwardY <= 0 ||
                entry.tileX != success.mouthX || entry.tileY != success.mouthY)
            {
                Fail(entry.carried || state.carried ? "carried_passage" : "designated_mouth_mismatch", state);
                return false;
            }
            var receipt = receipts[index];
            if (entry.action != receipt.action || (!pendingInput || appliedAction != entry.action) &&
                (receipt.appliedFrames == 0 || receipt.endTick < entry.tick))
            {
                Fail("passage_input_unconfirmed", state);
                return false;
            }
            if (pendingInput && appliedAction == entry.action)
            {
                if (receipt.appliedFrames == 0) receipt.startTick = state.tick;
                receipt.appliedFrames++;
                receipt.endTick = state.tick;
            }
            pendingInput = false;
            awaitingArrival = true;
            receipt.status = "completed";
            receipt.end = ActionScriptFrame.Read(state);
            for (int next = index + 1; next < receipts.Length; next++)
                receipts[next].status = "skipped";
            return true;
        }

        private bool FreshPassage(Passage entry, long previous)
        { return entry != null && entry.id > 0 && entry.id != previous && entry.tick >= start.tick && entry.room == room; }

        internal void ObserveArrival(Observation state, bool expired)
        {
            var entry = evidence.entry;
            if (state.slot != slot || state.storySession != session || state.status == "menu" ||
                state.status == "dead" || state.carried)
            { Interrupt("arrival_scope_changed", state); return; }
            if (expired || state.tick - entry.tick > 240)
            { Fail("passage_arrival_timeout", state); return; }
            var arrived = state.ownArrival;
            if (arrived != null && arrived.tick >= entry.tick)
            {
                evidence.arrival = arrived;
                if (arrived.kind != "exit" || arrived.id != entry.id || arrived.action != entry.action ||
                    arrived.carried || arrived.room != success.targetRoom)
                { Fail("destination_mismatch", state); return; }
                if (state.room == success.targetRoom && state.status == "ready" && state.epoch > epoch)
                    terminal = Receipt(state, "succeeded", null);
            }
            else if (state.room != null && state.room != room && state.room != success.targetRoom)
                Fail("destination_mismatch", state);
        }

        internal Command Take(ref long nextAction, out long action)
        {
            action = 0;
            var input = steps[index];
            if (sentFrames >= input.frames) return null;
            var receipt = receipts[index];
            if (receipt.action == 0)
            {
                receipt.action = ++nextAction;
                receipt.status = "running";
            }
            action = receipt.action;
            sentFrames++;
            pendingInput = true;
            return PlannedInput;
        }

        internal void Observe(Observation state, string interruption)
        {
            if (!Running) return;
            var receipt = receipts[index];
            bool newTick = state.tick > lastObservedTick;
            var input = state.appliedInput;
            var planned = PlannedInput;
            bool applied = newTick && pendingInput && receipt.action != 0 && input != null &&
                input.source == "action_script" && input.action == receipt.action &&
                input.x == planned.x && input.y == planned.y && input.jump == planned.jump &&
                input.pickup == planned.pickup && input.toss == planned.toss;
            if (newTick)
            {
                pendingInput = false;
                lastObservedTick = state.tick;
                if (state.lastFoodEaten != null && state.lastFoodEaten.tick <= state.tick)
                    ObserveFood(state.lastFoodEaten);
                var motion = state.nativeMotion;
                if (motion != null && OwnsInput(motion.action) &&
                    motion.settledTick == state.tick && motion.support == "floor")
                    floorLanding = ActionScriptFrame.Read(state);
            }
            if (applied)
            {
                if (receipt.appliedFrames == 0) receipt.startTick = state.tick;
                receipt.appliedFrames++;
                receipt.endTick = state.tick;
            }
            // Native results can arrive before the planned input window expires.
            if (newTick && (success.kind == "hit_enemy" || success.kind == "ate_fly") &&
                (interruption == null || success.kind == "hit_enemy" && interruption == "danger_active") &&
                Matches(success, state, start.tick + 1))
            {
                if (receipt.appliedFrames > 0)
                {
                    receipt.status = "completed";
                    receipt.end = ActionScriptFrame.Read(state);
                    receipt.endTick = state.tick;
                }
                else receipt.status = "skipped";
                for (int next = index + 1; next < receipts.Length; next++) receipts[next].status = "skipped";
                terminal = Receipt(state, "succeeded", null);
                return;
            }
            if (interruption != null)
            {
                Interrupt(interruption, state);
                return;
            }
            var step = steps[index];
            if (!applied)
            {
                if (newTick && sentFrames >= step.frames)
                    Fail("input_not_confirmed", state);
                return;
            }
            bool complete = step.until == null ? receipt.appliedFrames >= step.frames :
                Matches(step.until, state, receipt.startTick);
            if (!complete)
            {
                if (sentFrames >= step.frames)
                    Fail(receipt.appliedFrames < step.frames ? "input_not_confirmed" : "step_timeout", state);
                return;
            }
            receipt.status = "completed";
            receipt.end = ActionScriptFrame.Read(state);
            if (index == steps.Length - 1)
            {
                bool succeeded = Matches(success, state, start.tick + 1);
                terminal = Receipt(state, succeeded ? "succeeded" : "failed",
                    succeeded ? null : "success_condition_unmet");
                return;
            }
            index++;
            sentFrames = 0;
        }

        private bool Matches(ActionScriptCondition condition, Observation state, long firstTick)
        {
            var motion = state.nativeMotion;
            bool ownMotion = motion != null && OwnsInput(motion.action);
            switch (condition.kind)
            {
                case "launch": return ownMotion && motion.launchTick >= firstTick;
                case "settled": return ownMotion && motion.settledTick >= firstTick &&
                    NativeMotionTracker.Support(state) == motion.support;
                case "settled_at": return ownMotion && motion.support == "floor" &&
                    motion.settledTick >= firstTick && floorLanding != null && floorLanding.tick == motion.settledTick &&
                    condition.Contains(floorLanding.x, floorLanding.y, floorLanding.footX, floorLanding.footY) &&
                    NativeMotionTracker.Support(state) == "floor" &&
                    condition.Contains(state.x, state.y, state.footX, state.footY);
                case "grounded": return state.grounded;
                case "floor": return NativeMotionTracker.Support(state) == "floor" &&
                    condition.Contains(state.x, state.y, state.footX, state.footY);
                case "beam": return NativeMotionTracker.Support(state) == "beam" &&
                    condition.Contains(state.x, state.y, state.footX, state.footY);
                case "position": return condition.Contains(state.x, state.y, state.footX, state.footY);
                case "held_item":
                    return state.heldItems != null && Array.Exists(state.heldItems,
                        item => item != null && item.itemId == condition.itemId);
                case "hit_enemy":
                    var proof = hits.FindLast(item => item.hit.targetId == condition.targetId && item.hit.tick <= state.tick);
                    if (proof == null) return false;
                    evidence.@throw = proof.@throw;
                    evidence.hit = proof.hit;
                    return true;
                case "ate_fly":
                    var food = consumptions.FindLast(item => item.itemId == condition.itemId);
                    if (food == null) return false;
                    evidence.food = food;
                    return true;
                default: return false;
            }
        }

        internal void Interrupt(string reason, Observation state)
        {
            if (!Running) return;
            if (!AwaitingArrival) FinishStep("interrupted", reason, state);
            terminal = Receipt(state, "interrupted", reason);
        }

        private void Fail(string reason, Observation state)
        {
            if (!AwaitingArrival) FinishStep("failed", reason, state);
            terminal = Receipt(state, "failed", reason);
        }

        private void FinishStep(string status, string reason, Observation state)
        {
            var receipt = receipts[index];
            receipt.status = status;
            receipt.reason = reason;
            receipt.end = ActionScriptFrame.Read(state);
            receipt.endTick = state.tick;
        }

        internal ActionScriptReceipt Snapshot()
        { return terminal ?? Receipt(null, "running", null); }

        private ActionScriptReceipt Receipt(Observation state, string status, string reason)
        {
            return new ActionScriptReceipt { id = id, slot = slot, room = room, epoch = epoch, storySession = session,
                startTick = start.tick, endTick = state == null ? 0 : state.tick, step = index,
                status = status, reason = reason, success = status == "succeeded", successCondition = success,
                start = start, end = state == null ? null : ActionScriptFrame.Read(state), evidence = evidence.Snapshot(),
                steps = Array.ConvertAll(receipts, receipt => receipt.Snapshot()) };
        }
    }

    internal sealed partial class Control
    {
        private ActorActionScript actionScript;
        private bool ActionScriptRunning { get { return actionScript != null && actionScript.Running; } }

        private string ScriptInputProblem(Observation frame)
        {
            if (frame.status != "ready" || frame.room == null || frame.carried) return "scene_changed";
            if (frame.bodyMode == null || frame.animation == null ||
                !Finite(frame.x) || !Finite(frame.y) || !Finite(frame.footX) || !Finite(frame.footY) ||
                !Finite(frame.vx) || !Finite(frame.vy)) return "action_script_observation_incomplete";
            if (frame.defenseActive || DangerLevels.IsEmergency(frame.danger))
                return "danger_active";
            if (frame.breathControl || frame.breathSurfacing || CanRecoverBreath(frame)) return "breath_recovery_active";
            if (intent != "manual") return "companion_" + intent;
            if (chat.ActiveRendezvous(AgreementSlot) != 0) return "companion_rendezvous";
#if SLUGCHAT_QA
            if (huntOrder != null) return "hunt_active";
#endif
            return null;
        }

        private static bool ScriptUsesTravel(Command input)
        {
            return !input.toss && !input.pickup && (input.x != 0 || input.y != 0 || input.jump);
        }

        private static bool Finite(float value) { return !Single.IsNaN(value) && !Single.IsInfinity(value); }

        private Reply StartActionScript(long client, Command req)
        {
            if (client == 0 || !ActorActionScript.Valid(req)) return Error("invalid_action_script");
            if (ActionScriptRunning) return Error("action_script_running");
            if (!req.scriptSuccess.ObservedAt(latest) || Array.Exists(req.scriptSteps,
                    step => step.until != null && !step.until.ObservedAt(latest)))
                return Error("action_script_target_not_observed");
            var reason = ScriptInputProblem(latest);
            if (reason != null) return Error(reason);
            var now = Stopwatch.GetTimestamp();
            if (req.epoch != epoch || req.tick > latest.tick || req.tick < latest.tick - 20 ||
                now - publishedAt > Stopwatch.Frequency / 2) return Error("stale_observation");
            if (req.dangerGeneration != latest.dangerGeneration) return Error("stale_danger_generation");
            if (req.actionRevision != actionRevision) return Error("stale_action_revision");
            if (owner != 0 && owner != client && now < deadline) return Error("slot_busy");
            var first = req.scriptSteps[0].Input();
            if (ScriptUsesTravel(first) && CheckRoute(null, first, false) != null) return RefuseOccupiedRoute();
            Clear("superseded");
            owner = client;
            deadline = now + 6 * Stopwatch.Frequency;
            actionScript = new ActorActionScript(++nextId, ObservedState(), req);
            latest.actionScript = actionScript.Snapshot();
            return new Reply { ok = true, id = actionScript.Id, actionScript = latest.actionScript };
        }

        private Reply CancelActionScript(long client, Command req)
        {
            if (!ActionScriptRunning || owner != client || req.after != actionScript.Id)
                return Error("action_script_not_owned");
            Clear("cancelled");
            return new Reply { ok = true, id = actionScript.Id, actionScript = latest.actionScript };
        }

        private void InterruptActionScript(string reason, Observation frame)
        {
            if (!ActionScriptRunning) return;
            actionScript.Interrupt(reason, frame);
            latest.actionScript = actionScript.Snapshot();
        }

        private void PublishActionScript(Observation next)
        {
            next.actionScriptsSupported = true;
            if (ActionScriptRunning)
            {
                string scopeProblem = actionScript.AwaitingArrival ? null : actionScript.ScopeProblem(next);
                if (actionScript.AwaitingArrival)
                    actionScript.ObserveArrival(next, Stopwatch.GetTimestamp() >= deadline);
                else if (scopeProblem == "scene_changed") InterruptActionScript(scopeProblem, latest);
                else
                {
                    string problem = ScriptInputProblem(next) ?? scopeProblem;
                    if (problem == null && Stopwatch.GetTimestamp() >= deadline) problem = "time_limit";
                    actionScript.Observe(next, problem);
                    // Keep the existing direct-input defense lease alive after
                    // a danger interruption, with every scripted input removed.
                    if (!ActionScriptRunning && problem == "danger_active" && next.defenseActive)
                    {
                        action = new Command { avoidDanger = true };
                        remaining = 0;
                    }
                }
                if (!ActionScriptRunning)
                {
                    if (action == null) owner = 0;
                    consumed = null;
                    consumedAction = 0;
                }
            }
            next.actionScript = actionScript == null ? null : actionScript.Snapshot();
        }

        private bool ObserveActionScriptEntry(Observation next)
        {
            if (!ActionScriptRunning || actionScript.AwaitingArrival) return false;
            bool entered = actionScript.ObserveEntry(next, consumedAction);
            if (!entered && ActionScriptRunning) return false;
            // Only the receipt survives. No queued axes are sent to the destination.
            consumed = null;
            applied = consumedAction = 0;
            if (entered) deadline = Stopwatch.GetTimestamp() + 8 * Stopwatch.Frequency;
            else owner = 0;
            return entered;
        }

        internal long ActionScriptToss(string observedRoom, out int observedSlot, out long observedEpoch)
        {
            lock (gate)
            {
                observedSlot = latest.slot;
                observedEpoch = latest.epoch;
                return ActionScriptRunning && !actionScript.AwaitingArrival && actionScript.HasPendingInput &&
                    actionScript.HasCombatGoal && latest.room == observedRoom && actionScript.OwnsToss(consumedAction)
                    ? consumedAction : 0;
            }
        }

        internal bool RecordActionScriptThrow(ItemInteraction launch)
        { lock (gate) return ActionScriptRunning && actionScript.RecordThrow(launch); }

        internal void RecordActionScriptHit(ItemInteraction launch, ItemInteraction hit)
        {
            lock (gate) if (ActionScriptRunning) actionScript.RecordHit(launch, hit);
        }

        internal bool ActionScriptFlightCurrent(ItemInteraction launch)
        {
            lock (gate) return ActionScriptRunning && latest.room == launch.room && latest.epoch == launch.epoch &&
                latest.slot == launch.slot && actionScript.OwnsToss(launch.action);
        }

        private Command ReadActionScript()
        {
            if (actionScript.AwaitingArrival) return Neutral;
            string problem = ScriptInputProblem(latest) ?? actionScript.ScopeProblem(latest);
            if (problem == null && Stopwatch.GetTimestamp() >= deadline) problem = "time_limit";
            if (problem != null)
            {
                Clear(problem);
                return Neutral;
            }
            long id;
            var input = actionScript.Take(ref nextId, out id);
            consumed = input ?? Neutral;
            if (id != 0) applied = consumedAction = id;
            return consumed;
        }
    }
}
