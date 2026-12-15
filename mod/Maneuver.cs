using System;

namespace Slugchat
{
    public sealed class ManeuverReceipt
    {
        public long id, startTick, launchTick, landingTick, throwId;
        public string technique, phase, status, reason, itemId, source;
        public float rise, advance;
        public float? targetX, targetY;
        public NativeMotionReceipt motion;
    }

    public sealed class NativeMotionReceipt
    {
        public long action, inputTick, releaseTick, launchTick, detachedTick;
        public long lockStartTick, lockEndTick, contactTick, settledTick;
        public int lockDirection, launchDirection;
        public string phase, fromSupport, support;
        public float contactX, contactY;

        internal NativeMotionReceipt Snapshot() { return (NativeMotionReceipt)MemberwiseClone(); }
    }

    // A pulse can be consumed even while the original game overrides its direction.
    // Track one physical jump from its input edge through genuinely stable support.
    internal sealed class NativeMotionTracker
    {
        private Observation previous;
        private NativeMotionReceipt motion;
        private long motionGroup, previousInputGroup;

        internal void Update(Observation state, long consumedAction, long inputGroup = 0, bool trackPounce = false)
        {
            if (previous == null || previous.epoch != state.epoch || previous.slot != state.slot ||
                previous.room != state.room || previous.storySession != state.storySession || state.tick < previous.tick)
            {
                motion = null;
                motionGroup = 0;
            }
            else if (state.tick > previous.tick)
                Advance(state, consumedAction, inputGroup, trackPounce);
            state.nativeMotion = motion == null ? null : motion.Snapshot();
            previous = state;
            previousInputGroup = inputGroup;
        }

        private void Advance(Observation state, long action, long inputGroup, bool trackPounce)
        {
            if (state.status != "ready" || DangerLevels.IsEmergency(state.danger) && !trackPounce || state.carried || state.submersion > .1f)
            {
                if (motion != null && Active()) motion.phase = "interrupted";
                return;
            }
            if (motion != null && state.tick - motion.inputTick > 120) motion = null;
            string origin = Support(previous), contact = Support(state);
            bool lockStarted = state.jumpStun != 0 && Math.Sign(state.jumpStun) != Math.Sign(previous.jumpStun);
            bool jump = ActorInputReceipt.Keys(state).jump, previousJump = ActorInputReceipt.Keys(previous).jump;
            bool newPress = action > 0 && jump && !previousJump && origin != null;
            if (newPress)
            {
                motion = new NativeMotionReceipt { action = action, inputTick = state.tick, phase = "input",
                    fromSupport = origin };
                motionGroup = inputGroup;
            }
            if (motion == null || !Active()) return;

            if (motion.launchTick == 0)
            {
                bool continuingInput = action == motion.action || inputGroup != 0 && inputGroup == motionGroup &&
                    inputGroup == previousInputGroup;
                bool release = continuingInput && previousJump && !jump &&
                    previous.jumpCharge >= PhysicsProfile.PounceCharge && state.jumpCharge == 0;
                if (release) motion.releaseTick = state.tick;
                if (motion.detachedTick == 0 && (motion.fromSupport == "beam" || motion.fromSupport == "wall") &&
                    origin == motion.fromSupport && contact != origin)
                    motion.detachedTick = state.tick;
                bool chargedRelease = motion.releaseTick != 0 && state.tick - motion.releaseTick <= 3 &&
                    !jump && state.jumpCharge == 0;
                bool sameInput = continuingInput && (jump || chargedRelease);
                bool upward = !state.grounded && state.vy > 0f && (contact == null || contact == "wall");
                bool beamPush = motion.fromSupport == "beam" && motion.detachedTick == state.tick &&
                    contact == null && Math.Abs(state.vx) >= 2f;
                // Native release and turnflip can already have their launch impulse while one chunk still touches.
                bool chargedImpulse = Math.Abs(state.vx) >= PounceImpulseThreshold(trackPounce ? state.physics : null) && state.vy >= 2f;
                bool turnImpulse = state.animation == "Flip" && previous.animation != "Flip" && state.vy >= 2f;
                if (!sameInput || !(chargedRelease ? chargedImpulse : !trackPounce && (upward || beamPush || lockStarted || turnImpulse)))
                {
                    if (state.tick - motion.inputTick >= 48) motion.phase = "no_launch";
                    return;
                }
                motion.launchTick = state.tick;
                if (chargedRelease) motion.launchDirection = Math.Sign(state.vx);
            }

            if (motion.detachedTick == 0 && (motion.fromSupport == "beam" || motion.fromSupport == "wall") &&
                origin == motion.fromSupport && contact != origin)
                motion.detachedTick = state.tick;
            if (motion.releaseTick != 0 && motion.detachedTick == 0 && (contact == null || contact == "wall"))
                motion.detachedTick = state.tick;
            if (state.jumpStun != 0)
            {
                if (motion.lockStartTick == 0)
                {
                    motion.lockStartTick = state.tick;
                    motion.lockDirection = Math.Sign(state.jumpStun);
                }
                motion.phase = "horizontal_lock";
                return;
            }
            if (motion.lockStartTick != 0 && motion.lockEndTick == 0) motion.lockEndTick = state.tick;
            if (contact == null || contact == "wall" || state.tick == motion.launchTick ||
                (motion.fromSupport == "beam" || motion.releaseTick != 0) && motion.detachedTick == 0)
            {
                motion.contactTick = 0;
                motion.support = null;
                motion.contactX = motion.contactY = 0f;
                motion.phase = "flight";
                return;
            }
            if (motion.support != contact || motion.contactTick == 0)
            {
                motion.support = contact;
                motion.contactTick = state.tick;
                motion.contactX = state.x;
                motion.contactY = state.y;
            }
            motion.phase = "contact";
            if (state.tick - motion.contactTick >= 2)
            {
                motion.settledTick = state.tick;
                motion.phase = "settled";
            }
        }

        private bool Active()
        {
            return motion.phase != "settled" && motion.phase != "interrupted" && motion.phase != "no_launch";
        }

        internal static float PounceImpulseThreshold(PhysicsProfile profile)
        { return profile != null && profile.pounceImpulse > 0f ? profile.pounceImpulse * .65f : 7f; }

        internal static string Support(Observation state)
        {
            switch (state.animation)
            {
                case "ClimbOnBeam": case "HangFromBeam": case "HangUnderVerticalBeam": case "GetUpToBeamTip":
                case "BeamTip": case "StandOnBeam": case "GetUpOnBeam": return "beam";
                case "LedgeGrab": return "ledge";
            }
            if (state.grounded) return "floor";
            return state.bodyMode == "WallClimb" || state.nativeWallContact ? "wall" : null;
        }
    }

    // Runs on the native player's input ticks, using the normal control lease.
    internal sealed class Maneuver
    {
        private readonly long id, startTick;
        private readonly string technique, itemId, source;
        private readonly int direction;
        private readonly float startX, startY;
        private readonly float? targetX, targetY;
        private string phase, status = "running", reason;
        private int frames;
        private long launchTick, landingTick, throwId;
        private float rise, advance;
        private bool airborne, tossed;
        private NativeMotionReceipt motion;

        internal long Id { get { return id; } }
        internal bool Running { get { return status == "running"; } }

        internal Maneuver(long id, Observation state, Command req, float? targetX = null, float? targetY = null,
            string source = "follow")
        {
            this.id = id;
            this.targetX = targetX;
            this.targetY = targetY;
            this.source = targetX.HasValue ? source : null;
            startTick = state.tick;
            startX = state.x;
            startY = state.y;
            technique = req.technique;
            direction = req.x;
            itemId = req.boost ? ThrowItem(state).itemId : null;
            phase = technique == "pounce" ? "face" : "stand";
        }

        internal static string CheckStart(Observation state, Command req)
        {
            if ((req.x != -1 && req.x != 1) ||
                (req.technique != "jump" && req.technique != "pounce" && req.technique != "backflip") ||
                (req.boost && req.technique == "backflip"))
                return "invalid_maneuver";
            if (!state.grounded || state.jumpStun != 0 || state.carried || state.submersion > .1f || DangerLevels.IsEmergency(state.danger) ||
                state.animation != "None" || (state.bodyMode != "Stand" && state.bodyMode != "Crawl" &&
                                              state.bodyMode != "Default"))
                return "maneuver_requires_clear_ground";
            if (req.boost && ThrowItem(state) == null)
                return "maneuver_requires_throwable_rock_or_spear";
            if (req.boost && !ClearOfPartner(state, req.x))
                return "maneuver_throw_lane_unconfirmed";
            if (req.bank.HasValue != req.height.HasValue || req.bank.HasValue &&
                ((req.bank.Value - state.x) * req.x < 0 || Math.Abs(req.bank.Value - state.x) > 240f ||
                Math.Abs(req.height.Value - state.footY) > 55f))
                return "invalid_maneuver_landing";
            return null;
        }

        internal ManeuverReceipt Receipt()
        {
            return new ManeuverReceipt { id = id, technique = technique, phase = phase, status = status,
                reason = reason, itemId = itemId, startTick = startTick, launchTick = launchTick,
                landingTick = landingTick, throwId = throwId, rise = rise, advance = advance,
                source = source, targetX = targetX, targetY = targetY, motion = motion };
        }

        internal void Interrupt(string cause)
        {
            if (status == "running") Finish("interrupted", cause);
        }

        internal void Observe(Observation state)
        {
            if (status != "running") return;
            if (state.nativeMotion != null && state.nativeMotion.action == id) motion = state.nativeMotion;
            if (DangerLevels.IsEmergency(state.danger) || state.carried)
            {
                Interrupt(DangerLevels.IsEmergency(state.danger) ? "danger" : "carried");
                return;
            }
            if (state.tick - startTick > 118)
            {
                Finish("blocked", "maneuver_timeout");
                return;
            }
            if (phase == "takeoff" && motion != null && motion.launchTick == state.tick)
            {
                // From Crawl, the ground charge release can use the normal airborne animation.
                bool launched = technique == "pounce" ? motion.releaseTick > 0 && state.tick - motion.releaseTick <= 3 &&
                    state.vx * direction >= 7f && state.vy >= 2f :
                    technique == "backflip" ? state.animation == "Flip" : !state.grounded && state.vy > 0f;
                if (launched)
                {
                    launchTick = state.tick;
                    SetPhase("flight");
                }
            }
            if (phase != "flight") return;
            rise = Math.Max(rise, state.y - startY);
            advance = Math.Max(advance, (state.x - startX) * direction);
            if (tossed && throwId == 0 && state.itemInteractions != null)
                foreach (var interaction in state.itemInteractions)
                    if (interaction.action == id && interaction.kind == "thrown" && interaction.itemId == itemId)
                    {
                        throwId = interaction.id;
                        break;
                    }
            if (!state.grounded)
            {
                airborne = true;
                landingTick = 0;
                if (targetY.HasValue && Math.Max(state.y, state.footY) < targetY.Value - 18f)
                    Finish("blocked", "missed_gap_landing");
            }
            else if (airborne)
            {
                if (landingTick == 0) landingTick = state.tick;
                else if (ReachedTarget(state) && state.tick >= landingTick + 2 && motion != null &&
                         motion.support == "floor" && motion.settledTick != 0 && NativeMotionTracker.Support(state) == "floor")
                {
                    bool releasedItem = itemId == null || throwId != 0;
                    Finish(releasedItem ? "succeeded" : "blocked",
                        releasedItem ? "native_landing" : "boost_not_applied");
                }
                else if (state.tick >= landingTick + 14)
                    Finish("blocked", "missed_gap_landing");
            }
        }

        private bool ReachedTarget(Observation state)
        {
            return !targetX.HasValue || (state.footX - targetX.Value) * direction >= 2f &&
                state.footY >= targetY.Value - 2f;
        }

        internal Command Next(Observation state)
        {
            if (status != "running") return null;
            if (phase == "face")
            {
                if (state.facing == direction) SetPhase("crouch");
                else return Pulse(8, "could_not_face", x: direction);
            }
            if (phase == "crouch")
            {
                if (state.bodyMode == "Crawl" && state.animation == "None" && state.facing == direction &&
                    (state.x - state.footX) * direction > 10f && state.groundedBoth && !ActorInputReceipt.Keys(state).jump)
                    SetPhase("charge");
                else return Pulse(20, "could_not_crouch", y: -1);
            }
            if (phase == "charge")
            {
                if (!state.grounded || state.bodyMode != "Crawl") return Blocked("lost_crouch");
                if (state.jumpCharge >= PhysicsProfile.PounceCharge)
                {
                    SetPhase("takeoff");
                    frames = 1;
                    return new Command();
                }
                return Pulse(35, "could_not_charge", jump: true);
            }
            if (phase == "stand")
            {
                if (state.standing && state.bodyMode == "Stand" && state.animation == "None" &&
                    state.grounded && !ActorInputReceipt.Keys(state).jump)
                    SetPhase(technique == "backflip" ? "run" : "takeoff");
                else if (state.animation == "ClimbOnBeam") return Blocked("takeoff_on_beam");
                else return Pulse(18, "could_not_stand", y: state.standing ? 0 : 1);
            }
            if (phase == "run")
            {
                if (!state.grounded) return Blocked("lost_runway");
                if (state.runTicks >= 11 && state.vx * -direction > 1f && !ActorInputReceipt.Keys(state).jump) SetPhase("turn");
                else return Pulse(20, "no_runup", x: -direction);
            }
            if (phase == "turn")
            {
                if (!state.grounded) return Blocked("lost_runway");
                if (frames >= 1 && state.turnTicks > 0 && state.turnTicks < 9) SetPhase("takeoff");
                else return Pulse(8, "no_native_turn", x: direction);
            }
            if (phase == "takeoff")
            {
                if (technique == "pounce") return Pulse(7, "no_native_pounce");
                return Pulse(9, "no_native_jump", x: direction, jump: true);
            }
            // The first chunk can touch while the rear still hangs over the
            // edge. Continue steering until the rear has crossed as well.
            if (landingTick != 0 && ReachedTarget(state)) return new Command();
            long flight = state.tick - launchTick;
            bool holdJump = technique != "pounce" && flight < 6;
            var held = itemId == null || tossed ? null : ThrowItem(state);
            float torso = (state.x - state.footX) * direction;
            if (held != null && held.itemId == itemId && !state.grounded && flight <= 8 &&
                direction * state.vx > 2f && (Math.Abs(torso) < 14f || torso >= 15f) &&
                ClearOfPartner(state, direction))
            {
                tossed = true;
                return new Command { x = direction, jump = holdJump, toss = true };
            }
            return new Command { x = direction, jump = holdJump };
        }

        private Command Pulse(int limit, string failure, int x = 0, int y = 0, bool jump = false)
        {
            if (frames++ >= limit) return Blocked(failure);
            return new Command { x = x, y = y, jump = jump };
        }

        private Command Blocked(string cause)
        {
            Finish("blocked", cause);
            return null;
        }

        private void SetPhase(string value)
        {
            phase = value;
            frames = 0;
        }

        private void Finish(string value, string cause)
        {
            status = value;
            reason = cause;
        }

        private static HeldItem ThrowItem(Observation state)
        {
            if (!state.nextThrowHand.HasValue || state.heldItems == null) return null;
            return Array.Find(state.heldItems, item => item.hand == state.nextThrowHand.Value && item.throwable &&
                (item.itemType == "Rock" || item.itemType == "Spear"));
        }

        private static bool ClearOfPartner(Observation state, int direction)
        {
            if (state.slot == 1 && state.soloAvailable) return true;
            return state.partnerOnScreen && state.partnerDx.HasValue && state.partnerDy.HasValue &&
                (state.partnerDx.Value * direction < -35f || Math.Abs(state.partnerDy.Value) > 80f);
        }
    }
}
