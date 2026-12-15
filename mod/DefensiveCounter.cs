using System;

namespace Slugchat
{
    internal enum CounterReason
    {
        none, no_target, no_throw_hand, unsupported_weapon, unsafe_stance, target_not_visible,
        actor_not_ready, actor_carried, breath_recovery, submerged, retreat_control_required,
        entering_shortcut, target_unwitnessed, attempt_unavailable, weapon_identity_unavailable,
        native_pose_changed, target_unavailable, target_identity_changed, target_not_hostile, target_holding_player,
        weapon_changed, throw_hand_changed, no_pressure_window, target_line_blocked, no_safe_trajectory,
        turn_wrong_side, turn_no_support, turn_unsafe_threat, turn_primary_threat_too_close, turn_timeout,
        native_aim_changed, not_emergency, weapon_ineffective, pressure_exceeds_courage, preference_weapon_mismatch,
        preference_disallows_counter, preference_disallows_rescue, courage_below_rescue_minimum,
        encounter_changed, no_tactical_candidate, forced_retreat, tactic_not_selected, invalid_plan,
        rescue_target_changed, input_not_consumed, native_direction_changed,
        // Ordered by the furthest stage reached by any one of the target's body chunks.
        origin_unseen, distance_out_of_range, target_chunk_unseen, launch_blocked, ally_blocks_throw,
        trajectory_obstructed, trajectory_miss, aim_point_unseen, armored_body_blocks_throw
    }

    public sealed class CounterDecision
    {
        public string status, reason, targetId, weapon;
        public int? hand, pressure;

        internal CounterDecision Copy() { return (CounterDecision)MemberwiseClone(); }

        internal bool Reject(CounterReason block, string outcome = "rejected")
        {
            status = outcome;
            reason = block.ToString();
            return false;
        }
    }

    public sealed class CounterObservation
    {
        public long id, epoch, storySession, generation, episode, plannedTick;
        public long? inputTick, launchTick, throwId, outcomeTick;
        public int slot, hand;
        public string room, itemId, itemType, targetId, choice, phase, reason;
        public string releaseBlock;

        internal CounterObservation Copy() { return (CounterObservation)MemberwiseClone(); }
    }

    internal sealed class CounterPlan
    {
        internal string itemId, itemType, targetId, choice;
        internal int hand, direction;
        internal bool localStrategy;
        internal Func<CounterReason> verify;
    }

    // This ledger watches the native throw. It never owns the retreat route.
    internal sealed class DefensiveCounter
    {
        private const int MaxFacingTicks = 8;
        private CounterObservation receipt;
        private CounterPlan pending;
        private long serial;
        private int facingSlot, facingDirection;
        private long firstFacingTick, lastFacingTick, facingStory, facingEpoch, facingEpisode;
        private string facingRoom, facingTarget;
        private bool facingTimedOut;

        internal void Reset()
        {
            pending = null;
            receipt = null;
            facingTarget = null;
            facingTimedOut = false;
        }

        internal CounterReason FacingBlock(Observation frame, int direction, bool consume)
        {
            if (frame.danger == null) return CounterReason.no_target;
            bool same = facingTarget != null && frame.slot == facingSlot && frame.room == facingRoom &&
                frame.epoch == facingEpoch && frame.storySession == facingStory &&
                frame.danger.episode == facingEpisode && frame.danger.creatureId == facingTarget &&
                facingDirection == direction;
            bool continuous = same && frame.tick <= lastFacingTick + 1;
            if (same && (facingTimedOut || continuous && frame.tick - firstFacingTick >= MaxFacingTicks))
            {
                facingTimedOut = true;
                return CounterReason.turn_timeout;
            }
            if (consume)
            {
                if (!continuous) firstFacingTick = frame.tick;
                facingSlot = frame.slot;
                facingRoom = frame.room;
                facingEpoch = frame.epoch;
                facingStory = frame.storySession;
                facingEpisode = frame.danger.episode;
                facingTarget = frame.danger.creatureId;
                facingDirection = direction;
                lastFacingTick = frame.tick;
                facingTimedOut = false;
            }
            return CounterReason.none;
        }

        internal bool Available(Observation frame)
        {
            return frame.danger != null && (receipt == null || receipt.outcomeTick.HasValue &&
                (!SameScene(frame) || receipt.episode != frame.danger.episode || receipt.targetId != frame.danger.creatureId ||
                (!receipt.throwId.HasValue &&
                    (receipt.reason == CounterReason.native_aim_changed.ToString() ||
                        receipt.reason == CounterReason.native_direction_changed.ToString()) &&
                    frame.tick > receipt.plannedTick && frame.tick >= receipt.outcomeTick.Value) ||
                !receipt.inputTick.HasValue && frame.tick >= receipt.outcomeTick.Value + 3));
        }

        internal CounterReason Plan(Observation frame, CounterPlan plan)
        {
            if (!frame.defenseActive) return CounterReason.retreat_control_required;
            if (!Available(frame)) return CounterReason.attempt_unavailable;
            var block = FrameBlock(frame, plan.localStrategy);
            if (block != CounterReason.none) return block;
            if (String.IsNullOrEmpty(plan.itemId) || String.IsNullOrEmpty(plan.targetId) ||
                plan.targetId != frame.danger.creatureId || Math.Abs(plan.direction) != 1) return CounterReason.invalid_plan;
            block = WeaponBlock(frame, plan);
            if (block != CounterReason.none) return block;
            receipt = new CounterObservation { id = ++serial, slot = frame.slot, room = frame.room, epoch = frame.epoch,
                storySession = frame.storySession,
                generation = frame.dangerGeneration, episode = frame.danger.episode, plannedTick = frame.tick,
                itemId = plan.itemId, itemType = plan.itemType, targetId = plan.targetId, hand = plan.hand,
                choice = plan.choice, phase = "planned" };
            pending = plan;
            return CounterReason.none;
        }

        internal Command Take(Observation frame)
        {
            if (pending == null) return null;
            var plan = pending;
            pending = null;
            var block = InputBlock(frame, plan);
            if (block != CounterReason.none)
            {
                End(frame.tick + 1, "not_thrown", block.ToString());
                return null;
            }
            return new Command { x = plan.direction, toss = true, nativeCounterId = receipt.id,
                nativeCounterTick = frame.tick + 1 };
        }

        private CounterReason InputBlock(Observation frame, CounterPlan plan)
        {
            if (!SameScope(frame) || frame.tick != receipt.plannedTick) return CounterReason.encounter_changed;
            if (!frame.defenseActive) return CounterReason.retreat_control_required;
            var block = FrameBlock(frame, plan.localStrategy);
            if (block != CounterReason.none) return block;
            block = WeaponBlock(frame, plan);
            if (block != CounterReason.none) return block;
            return plan.verify == null ? CounterReason.invalid_plan : plan.verify();
        }

        internal void ConfirmInput(Observation frame, ActorInputReceipt input)
        {
            if (receipt == null || pending != null || receipt.plannedTick + 1 != input.tick || receipt.outcomeTick.HasValue ||
                !SameScope(frame) || input.source != "defensive_counter" || !input.tossBySource) return;
            receipt.inputTick = input.tick;
            receipt.phase = "input_consumed";
        }

        internal void RejectRelease(Observation frame, long attempt, long tick, CounterReason reason, string releaseBlock = null)
        {
            if (receipt != null && receipt.id == attempt && receipt.inputTick == tick &&
                !receipt.outcomeTick.HasValue && SameScope(frame))
            {
                receipt.releaseBlock = releaseBlock;
                End(tick, "not_thrown", reason.ToString());
            }
        }

        internal void Observe(Observation frame)
        {
            if (receipt == null || receipt.outcomeTick.HasValue) return;
            if (frame.itemInteractions != null)
                foreach (var item in frame.itemInteractions)
                {
                    if (!Matching(item)) continue;
                    if (receipt.inputTick.HasValue && !receipt.throwId.HasValue && item.kind == "thrown" &&
                        item.tick == receipt.inputTick.Value && item.throwId > 0)
                    {
                        receipt.launchTick = item.tick;
                        receipt.throwId = item.throwId;
                        receipt.phase = "thrown";
                        continue;
                    }
                    if (!receipt.throwId.HasValue || item.throwId != receipt.throwId.Value || item.tick < receipt.launchTick.Value)
                        continue;
                    if (item.kind == "hit")
                    {
                        bool intended = item.targetId == receipt.targetId;
                        End(item.tick, intended ? "hit" : "hit_other", intended ? "native_hit" : "different_target");
                        return;
                    }
                    if (item.kind == "flight_ended" || item.kind == "wall_stuck")
                    {
                        End(item.tick, "missed", item.kind);
                        return;
                    }
                }
            if (!receipt.inputTick.HasValue && frame.tick > receipt.plannedTick)
                End(frame.tick, "not_thrown", "input_not_consumed");
            else if (receipt.inputTick.HasValue && !receipt.throwId.HasValue && frame.tick >= receipt.inputTick.Value + 2)
                End(frame.tick, "not_thrown", "no_native_throw");
            else if (receipt.throwId.HasValue && (!SameScene(frame) || frame.tick - receipt.launchTick.Value >= 60))
                End(frame.tick, "outcome_unobserved", "flight_receipt_unavailable");
        }

        internal CounterObservation Read(Observation frame)
        {
            return receipt != null && SameScene(frame) && frame.tick - (receipt.outcomeTick ?? frame.tick) <= 48 ?
                receipt.Copy() : null;
        }

        private bool SameScene(Observation frame)
        {
            return frame.slot == receipt.slot && frame.storySession == receipt.storySession && frame.room == receipt.room &&
                frame.epoch == receipt.epoch;
        }

        private bool SameScope(Observation frame)
        {
            return SameScene(frame) && frame.dangerGeneration == receipt.generation && frame.danger != null &&
                frame.danger.episode == receipt.episode && frame.danger.creatureId == receipt.targetId;
        }

        private bool Matching(ItemInteraction item)
        {
            return item.counterAttemptId == receipt.id && item.slot == receipt.slot && item.epoch == receipt.epoch &&
                item.storySession == receipt.storySession && item.room == receipt.room && item.itemId == receipt.itemId &&
                item.hand == receipt.hand;
        }

        private void End(long tick, string phase, string reason)
        {
            pending = null;
            receipt.phase = phase;
            receipt.reason = reason;
            receipt.outcomeTick = tick;
        }

        internal static bool SafeFrame(Observation frame, bool localStrategy = false)
        { return FrameBlock(frame, localStrategy) == CounterReason.none; }

        internal static CounterReason FrameBlock(Observation frame, bool localStrategy, bool turnOnly = false)
        {
            bool supported = frame.grounded && (frame.animation == "None" ||
                localStrategy && turnOnly && frame.animation == "CrawlTurn") ||
                localStrategy && (HorizontalCounterPose(frame.animation) && StableBeamMotion(frame.vy, frame.footVy) ||
                    HorizontalCorridorPose(frame.bodyMode, frame.x, frame.y, frame.footX, frame.footY));
            if (frame.danger == null) return CounterReason.no_target;
            if (!frame.danger.visible) return CounterReason.target_not_visible;
            if (frame.status != "ready") return CounterReason.actor_not_ready;
            if (frame.carried) return CounterReason.actor_carried;
            if (frame.breathSurfacing || frame.breathControl) return CounterReason.breath_recovery;
            if (frame.submersion >= .05f) return CounterReason.submerged;
            if (!supported) return CounterReason.unsafe_stance;
            if (frame.escape != null && (frame.escape.reason == "entering_witnessed_exit" || frame.escape.reason == "waiting_for_pipe_handoff"))
                return CounterReason.entering_shortcut;
            bool retreat = frame.navigation == "danger_retreat" || frame.navigation == "danger_counter" ||
                localStrategy && frame.navigation == "danger_hold";
            return retreat && (localStrategy || frame.RescueRetreatX != 0 && frame.navY == 0 && !frame.navJump &&
                (frame.escape == null || frame.escape.phase == "executing")) ? CounterReason.none :
                CounterReason.retreat_control_required;
        }

        internal static bool HorizontalCorridorPose(string mode, float x, float y, float footX, float footY)
        {
            return mode == "CorridorClimb" && Math.Abs(x - footX) >= 8f && Math.Abs(y - footY) <= 10f;
        }

        internal static bool HorizontalCounterPose(string animation)
        {
            return animation == "StandOnBeam" || animation == "HangFromBeam" || animation == "ClimbOnBeam";
        }

        internal static bool StableBeamMotion(float headYVelocity, float footYVelocity)
        {
            return Math.Abs(headYVelocity) <= 3f && Math.Abs(footYVelocity) <= 3f;
        }

        private static CounterReason WeaponBlock(Observation frame, CounterPlan plan)
        {
            if (frame.nextThrowHand != plan.hand) return CounterReason.throw_hand_changed;
            return frame.heldItems != null &&
                Array.Exists(frame.heldItems, item => item.hand == plan.hand && item.throwable &&
                    item.itemId == plan.itemId && item.itemType == plan.itemType) ? CounterReason.none :
                CounterReason.weapon_changed;
        }
    }
}
