using System;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    public sealed class NavigationTarget
    {
        public string kind, id, room;
        public int x, y;
        public float stability = .5f;
        public NavigationEdge[] avoidEdges;

        internal NavigationTarget WithoutAvoidEdges()
        {
            if (avoidEdges == null) return this;
            var target = (NavigationTarget)MemberwiseClone();
            target.avoidEdges = null;
            return target;
        }
    }

    public class NavigationEdge
    {
        public string kind;
        public int[] takeoffTile, landingTile;
        internal bool excluded;

        internal bool Valid()
        {
            return !String.IsNullOrEmpty(kind) && ValidTile(takeoffTile) && ValidTile(landingTile);
        }
        private static bool ValidTile(int[] tile)
        { return tile != null && tile.Length == 2 && tile[0] >= 0 && tile[1] >= 0 && tile[0] < 10000 && tile[1] < 10000; }

        internal bool Matches(string otherKind, int[] from, int[] to)
        {
            return kind == otherKind && takeoffTile[0] == from[0] && takeoffTile[1] == from[1] &&
                landingTile[0] == to[0] && landingTile[1] == to[1];
        }
        internal NavigationEdge Copy()
        {
            return new NavigationEdge { kind = kind, takeoffTile = (int[])takeoffTile.Clone(),
                landingTile = (int[])landingTile.Clone() };
        }
    }

    public sealed class FailedPrimitiveStep : NavigationEdge
    {
        public string fromSupport, toSupport;

        internal static FailedPrimitiveStep Capture(PrimitiveStep step)
        {
            return new FailedPrimitiveStep { kind = step.kind, takeoffTile = (int[])step.takeoffTile.Clone(),
                landingTile = (int[])step.landingTile.Clone(), fromSupport = step.fromSupport, toSupport = step.toSupport };
        }
    }

    public sealed class PrimitiveStep
    {
        public string kind;
        public int[] takeoffTile, landingTile, inward;
        public string targetRoom, fromSupport, toSupport, launchMode;
        public int holdFrames, flightTicks;
        public float cost, minGravity, maxGravity;
        public float? pounceTakeoffX;
        internal IntVector2[] tipClearance;
        internal IntVector2[] pounceClearance;
        internal RisingBank risingBank;
        internal bool poleAperture;

        internal string InferredLaunchMode()
        {
            if (fromSupport == "beam" || fromSupport == "verticalBeam") return "vertical_beam";
            if (fromSupport == "horizontalBeam") return "horizontal_beam";
            if (fromSupport == "floor" && (toSupport == "beam" || toSupport == "verticalBeam") &&
                landingTile[1] > takeoffTile[1]) return "floor_raised_beam";
            return "floor";
        }
    }

    public sealed class PrimitivePlan
    {
        public string status, reason, failureDetail;
        public PrimitiveStep[] steps;
        public PhysicsProfile physics;
        public float cost;
        internal string retreatWeapon;
        internal float? retreatScore;
        internal PartnerProtection protection;
        internal bool protecting;
        internal float retreatOpportunity;
        internal int retreatWeaponStepCount = -1;
        internal Vector2? retreatWeaponPoint;
    }

    // Units are native world units and game ticks, never tiles/seconds.
    public sealed class PhysicsProfile
    {
        public float roomGravity, effectiveGravity, airFriction, runSpeed, adrenaline;
        public float jumpBoostRemaining, jumpImpulse, jumpHoldBoost, jumpBoostDecay;
        public float jumpRearImpulse, jumpMultiplier = 1f;
        public float pounceImpulse, pounceAirSpeed = 4f;
        public float connectionWeightSymmetry = .5f, connectionElasticity = 1f;
        public float surfaceFriction = .5f, horizontalAcceleration = 1.2f;
        public float headRadius, rearRadius, bodyLength;
        public int mushroomTicks, gravityBucket, capabilitySignature;

        internal PhysicsProfile Snapshot() { return (PhysicsProfile)MemberwiseClone(); }

        public static PhysicsProfile Capture(Player actor)
        {
            if (actor == null || actor.room == null || actor.bodyChunks == null || actor.bodyChunks.Length < 2) return null;
            var head = actor.bodyChunks[0];
            var rear = actor.bodyChunks[1];
            // Player.UpdateBodyMode standing baseline (IL_0328); MovementUpdate
            // applies Adrenaline independently of animation. Never sample velocity
            // or dynamicRunSpeed: crawling/beam/pipe animations rewrite those.
            float adrenaline = actor.Adrenaline;
            float ability = Mathf.Floor(Mathf.Clamp01(adrenaline) * 4f) / 4f;
            float speed = actor.slugcatStats == null ? 0f : 4.2f * actor.slugcatStats.runspeedFac;
            float load = 1f;
            if (actor.grasps != null && actor.grasps.Length > 0 && actor.grasps[0] != null &&
                actor.grasps[0].grabbed != null && actor.HeavyCarry(actor.grasps[0].grabbed))
                load += Math.Max(0f, actor.grasps[0].grabbed.TotalMass - .2f) * 1.5f;
            speed = speed * Mathf.Lerp(1f, 1.5f, ability) / load;
            // Jump uses the actual mushroomEffect getter, without the running
            // profile's conservative quarter-step bucket.
            float boost = Mathf.Lerp(1f, 1.15f, adrenaline);
            if (actor.grasps != null && actor.grasps.Length > 0 && actor.grasps[0] != null &&
                actor.grasps[0].grabbed != null && actor.HeavyCarry(actor.grasps[0].grabbed) && !(actor.grasps[0].grabbed is Cicada))
                boost += Math.Min(Math.Max(0f, actor.grasps[0].grabbed.TotalMass - .2f) * 1.5f, 1.3f);
            var connection = actor.bodyChunkConnections != null && actor.bodyChunkConnections.Length > 0 ? actor.bodyChunkConnections[0] : null;
            var result = new PhysicsProfile
            {
                roomGravity = actor.room.gravity,
                effectiveGravity = actor.gravity,
                airFriction = actor.airFriction,
                runSpeed = speed,
                adrenaline = ability,
                jumpBoostRemaining = actor.jumpBoost,
                // Player.Jump standing, no slide (IL_13d0..146a). IL_15e6/1603
                // belongs to the crouched branch, which adds rear velocity/boost 6.
                jumpImpulse = (actor.PainJumps ? 2f : actor.isRivulet ? 6f : 4f) * boost,
                jumpRearImpulse = (actor.PainJumps ? 1f : actor.isRivulet ? 5f : 3f) * boost,
                jumpMultiplier = boost,
                // Player.Jump IL_14b7..167e. The charged crouch branch
                // uses the same jump multiplier for each chunk's X impulse.
                pounceImpulse = (actor.PainJumps ? 2.5f : actor.isRivulet ? 12f : actor.isSlugpup ? 5.5f : 9f) * boost,
                pounceAirSpeed = 4f * Mathf.Lerp(1f, 1.5f, adrenaline) / load,
                jumpHoldBoost = actor.isSlugpup ? 7f : 8f,
                jumpBoostDecay = 1.5f,
                connectionWeightSymmetry = connection == null ? .5f : connection.weightSymmetry,
                connectionElasticity = connection == null ? 1f : connection.elasticity,
                surfaceFriction = actor.surfaceFriction,
                horizontalAcceleration = 2.4f * Mathf.Lerp(1f, 1.2f, adrenaline) * actor.surfaceFriction,
                headRadius = head.rad,
                rearRadius = rear.rad,
                bodyLength = actor.bodyChunkConnections != null && actor.bodyChunkConnections.Length > 0 && actor.bodyChunkConnections[0] != null ?
                    actor.bodyChunkConnections[0].distance : head.rad + rear.rad,
                mushroomTicks = actor.mushroomCounter
            };
            result.gravityBucket = Bucket(result.roomGravity);
            result.capabilitySignature = Signature(result);
            return result;
        }

        public static int Bucket(float gravity)
        {
            return gravity <= .15f ? 0 : gravity <= .4f ? 1 : gravity <= .7f ? 2 : gravity <= 1f ? 3 : 4;
        }

        public static int Signature(PhysicsProfile value)
        {
            if (value == null) return 0;
            unchecked
            {
                int code = Bucket(value.roomGravity);
                code = code * 397 ^ Mathf.RoundToInt(value.runSpeed * 4f);
                code = code * 397 ^ Mathf.RoundToInt(value.jumpImpulse * 4f);
                code = code * 397 ^ Mathf.RoundToInt(value.jumpRearImpulse * 4f);
                code = code * 397 ^ Mathf.RoundToInt(value.jumpMultiplier * 4f);
                code = code * 397 ^ Mathf.RoundToInt(value.pounceImpulse * 4f);
                code = code * 397 ^ Mathf.RoundToInt(value.pounceAirSpeed * 4f);
                code = code * 397 ^ Mathf.RoundToInt(value.jumpHoldBoost * 4f);
                code = code * 397 ^ Mathf.RoundToInt(value.jumpBoostDecay * 4f);
                code = code * 397 ^ Mathf.RoundToInt(value.connectionWeightSymmetry * 100f);
                code = code * 397 ^ Mathf.RoundToInt(value.connectionElasticity * 100f);
                code = code * 397 ^ Mathf.RoundToInt(value.surfaceFriction * 100f);
                code = code * 397 ^ Mathf.RoundToInt(value.horizontalAcceleration * 100f);
                code = code * 397 ^ Mathf.RoundToInt(value.headRadius + value.rearRadius);
                code = code * 397 ^ (value.mushroomTicks > 0 ? 1 : 0);
                return code;
            }
        }

        public static bool SameCapabilities(PhysicsProfile a, PhysicsProfile b)
        {
            return a != null && b != null && Close(a.roomGravity, b.roomGravity) &&
                Close(a.effectiveGravity, b.effectiveGravity) && Close(a.airFriction, b.airFriction) &&
                Close(a.runSpeed, b.runSpeed) && Close(a.jumpImpulse, b.jumpImpulse) &&
                Close(a.jumpRearImpulse, b.jumpRearImpulse) && Close(a.jumpMultiplier, b.jumpMultiplier) &&
                Close(a.pounceImpulse, b.pounceImpulse) && Close(a.pounceAirSpeed, b.pounceAirSpeed) &&
                Close(a.jumpHoldBoost, b.jumpHoldBoost) && Close(a.jumpBoostDecay, b.jumpBoostDecay) &&
                Close(a.connectionWeightSymmetry, b.connectionWeightSymmetry) && Close(a.connectionElasticity, b.connectionElasticity) &&
                Close(a.surfaceFriction, b.surfaceFriction) && Close(a.horizontalAcceleration, b.horizontalAcceleration) &&
                Close(a.headRadius, b.headRadius) && Close(a.rearRadius, b.rearRadius) &&
                Close(a.bodyLength, b.bodyLength) && (a.mushroomTicks > 0) == (b.mushroomTicks > 0);
        }

        private static bool Close(float a, float b) { return Math.Abs(a - b) <= .0001f; }

        // Player.Jump ClimbOnBeam branch: side release gives head/rear 8/7,
        // down-only release gives the head 2 and leaves the rear unboosted.
        internal float BeamSideHeadImpulse { get { return 8f * jumpMultiplier; } }
        internal float BeamSideRearImpulse { get { return 7f * jumpMultiplier; } }
        internal float BeamDownHeadImpulse { get { return 2f * jumpMultiplier; } }

        internal const int PounceCharge = 20;
        internal const int PounceNativeHold = 6;
        internal const float PounceTakeoffTolerance = 7f;
        internal bool PounceUsable { get { return Finite(pounceImpulse) && pounceImpulse > 0f && Finite(pounceAirSpeed) && pounceAirSpeed > 0f; } }

        internal sealed class FlightState
        {
            internal Vector2 head, rear, headVelocity, rearVelocity, previousHead, previousRear;
            internal Vector2 integratedHead, integratedRear, preConnectionHead, preConnectionRear;
            internal Vector2 headTileCenter;
            internal int tick, direction, headContactX, headContactY, rearContactX, rearContactY, wallSlideCounter;
            internal bool headForwardSolid, rearForwardSolid, rearAboveSolid, ordinary, pouncing, ledgeCaptured;
            internal bool headReverseSolid, headDownTwoSolid, headForwardAboveSolid, ledgeGrabbed;
            internal int ledgeGrabCounter;
            internal float boost;
            internal string bodyMode = "Default";
        }

        internal FlightState BeginFlight(int kind, Vector2 rear, int direction, float horizontalSpeed)
        {
            bool ordinary = kind == 0 || kind == 5 || kind == 7 || kind == 8;
            bool side = kind == 2 || kind == 3, down = kind == 4 || kind == 6;
            return new FlightState {
                ordinary = ordinary, direction = direction, head = rear + Vector2.up * bodyLength, rear = rear,
                headVelocity = new Vector2(side ? 6f * jumpMultiplier * direction : horizontalSpeed,
                    ordinary ? jumpImpulse : side ? BeamSideHeadImpulse : down ? BeamDownHeadImpulse : 0f),
                rearVelocity = new Vector2(side ? 5f * jumpMultiplier * direction : horizontalSpeed,
                    ordinary ? jumpRearImpulse : side ? BeamSideRearImpulse : 0f),
                boost = ordinary ? jumpHoldBoost : 0f };
        }

        internal FlightState BeginRunningJump(Vector2 rear, int direction)
        {
            var state = BeginFlight(0, rear, direction, direction * runSpeed);
            state.headVelocity.x += direction * 1f * jumpMultiplier;
            state.rearVelocity.x = direction * runSpeed * (4f / 4.2f);
            return state;
        }

        // Standing MovementUpdate applies horizontal input before Jump rewrites
        // the Y impulses. A settled takeoff therefore has one ground-control
        // increment, rather than instant runSpeed or an invented stopped X arc.
        internal FlightState BeginBeamJump(Vector2 rear, int direction, Vector2? head = null, float headVx = 0f, float rearVx = 0f)
        {
            var state = BeginFlight(0, rear, direction, 0f);
            if (head.HasValue) state.head = head.Value;
            state.headVelocity.x = ControlledVelocity(headVx, direction, runSpeed, horizontalAcceleration);
            // Beam-bound launch holds Y=1: native Stand lowers the rear's
            // dynamic limit from 4 to 2 before the shared acceleration loop.
            state.rearVelocity.x = ControlledVelocity(rearVx, direction, runSpeed * (2f / 4.2f), horizontalAcceleration);
            return state;
        }

        // Both chunks charged from rest on flat ground. The release is neutral;
        // Player.Jump takes direction from their ordering and presses jump
        // internally for the next few MovementUpdate ticks.
        internal FlightState BeginPounce(Vector2 head, Vector2 rear, int direction)
        {
            float vx = pounceImpulse * direction;
            return new FlightState { ordinary = true, pouncing = true, direction = direction, head = head + Vector2.up * 6f, rear = rear,
                headVelocity = new Vector2(vx, 3f * jumpMultiplier), rearVelocity = new Vector2(vx, 4f * jumpMultiplier), boost = 6f };
        }

        // Shared prediction rule for the existing beam-bound input controller.
        // It selects no input authority; both planning and execution use the
        // same observed midpoint/velocity and original 2/3-tick anticipation.
        internal int BeamSteer(float center, float speed, float target, bool airborne)
        {
            if (Math.Abs(center - target) <= Math.Min(headRadius, rearRadius) * .75f && Math.Abs(speed) <= 2f) return 0;
            return Math.Sign(target - center - speed * (airborne ? 3f : 2f));
        }

        internal Vector2 ConnectionCorrection(Vector2 head, Vector2 rear)
        {
            var separation = head - rear;
            return separation.normalized * (separation.magnitude - bodyLength) * connectionElasticity;
        }

        // Resolver is called once after native dry-air integration, before the
        // connection, to resolve known terrain and set contacts; then once after
        // the connection to query forward/above tiles at the actual new centers.
        internal void AdvanceFlight(FlightState state, int hold, Action<FlightState, bool> resolve)
        {
            state.wallSlideCounter = state.bodyMode == "WallClimb" ? state.wallSlideCounter + 1 : 0;
            state.previousHead = state.head; state.previousRear = state.rear;
            state.headContactX = state.headContactY = state.rearContactX = state.rearContactY = 0;
            state.headForwardSolid = state.rearForwardSolid = state.rearAboveSolid = false;
            state.headReverseSolid = state.headDownTwoSolid = state.headForwardAboveSolid = false;
            state.tick++;
            state.headVelocity.y -= effectiveGravity; state.rearVelocity.y -= effectiveGravity;
            state.headVelocity *= airFriction; state.rearVelocity *= airFriction;
            state.head += state.headVelocity; state.rear += state.rearVelocity;
            state.integratedHead = state.head; state.integratedRear = state.rear;
            if (resolve != null) resolve(state, false);
            state.preConnectionHead = state.head; state.preConnectionRear = state.rear;
            var correction = ConnectionCorrection(state.head, state.rear);
            var headCorrection = correction * connectionWeightSymmetry;
            var rearCorrection = correction * (1f - connectionWeightSymmetry);
            state.head -= headCorrection; state.headVelocity -= headCorrection;
            state.rear += rearCorrection; state.rearVelocity += rearCorrection;
            if (resolve != null) resolve(state, true);
            if (!state.ordinary) return;

            bool grounded = state.headContactY == -1 || state.rearContactY == -1;
            state.bodyMode = grounded && state.head.y > state.rear.y + 3f && !state.rearAboveSolid && state.headContactY > -1 ? "Stand" : "Default";
            if (!grounded)
            {
                if (state.tick < hold && state.boost > 0f)
                {
                    state.boost -= jumpBoostDecay;
                    float addition = (state.boost + 1f) * .3f;
                    state.headVelocity.y += addition; state.rearVelocity.y += addition;
                }
                else state.boost = 0f;
            }
            if (state.direction != 0 && state.headContactX == state.direction) state.bodyMode = "WallClimb";
            state.ledgeCaptured = state.direction != 0 && state.head.y > state.rear.y &&
                !state.headForwardSolid && state.rearForwardSolid && state.rearContactX == state.direction;
            if (state.ledgeCaptured)
            {
                state.ledgeGrabbed = false; state.bodyMode = "Crawl"; state.headVelocity.x += 2f * state.direction;
                // UpdateBodyMode Crawl IL_0a1b..0aae lifts the trailing chunk
                // one unit while it still contacts the same wall under a clear head.
                if (state.headContactY > -1 && state.rear.y < state.head.y - 3f && state.rearContactX == state.direction)
                    state.rear.y += 1f;
                float crawlSpeed = (state.direction > 0) == (state.head.x < state.rear.x) ? 2.5f * .75f : 2.5f;
                ApplyHorizontal(state, crawlSpeed, crawlSpeed); return;
            }
            // The existing grab animation runs before the later MovementUpdate
            // acquisition check. It pulls the head only while the same wall lip
            // is still present, with all geometry supplied by the known-room resolver.
            if (state.ledgeGrabbed)
            {
                if (state.headForwardSolid && !state.headForwardAboveSolid)
                {
                    state.bodyMode = "Default";
                    state.headVelocity *= .5f;
                    state.head = (state.head + state.headTileCenter +
                        new Vector2(state.direction * state.ledgeGrabCounter, 8f + state.ledgeGrabCounter)) * .5f;
                    state.rearVelocity.x += .5f * state.direction;
                    state.rearVelocity.y -= .5f;
                    state.ledgeGrabCounter++;
                    if (resolve != null) resolve(state, true);
                }
                else { state.ledgeGrabbed = false; state.ledgeGrabCounter = 0; }
            }
            if (state.direction != 0 && state.headContactX == state.direction && state.head.y > state.headTileCenter.y &&
                (state.bodyMode == "Default" || state.bodyMode == "WallClimb") &&
                !state.headReverseSolid && !state.headDownTwoSolid && !state.headForwardAboveSolid)
            { state.ledgeGrabbed = true; state.bodyMode = "Default"; }
            if (state.bodyMode == "Default")
            {
                // UpdateBodyMode IL_02d2 gates standing posture torque. A
                // charged crawl release stays crouched in unimpeded air.
                if (!state.pouncing)
                {
                    state.headVelocity.y += 4f * roomGravity;
                    state.rearVelocity.y -= 4f * roomGravity;
                }
            }
            else if (state.bodyMode == "Stand")
            {
                state.headVelocity.y += 1.5f * roomGravity;
                state.rearVelocity.y -= 4.5f * roomGravity;
                if (state.direction != 0 && state.rearContactX == state.direction)
                {
                    state.headVelocity.x += state.direction;
                    state.headVelocity.y += 2f * roomGravity; state.rearVelocity.y += 2f * roomGravity;
                }
            }
            else if (state.head.y > state.rear.y && state.headForwardSolid && state.rearForwardSolid)
            {
                // UpdateBodyMode WallClimb IL_2f2c..2fb3: positional wall-slide
                // gravity compensation, not the grounded Stand wall lift.
                float lift = effectiveGravity * Mathf.Lerp(.8f, 0f, state.wallSlideCounter / 30f) * roomGravity;
                state.head.y += lift; state.rear.y += lift;
            }
            if (state.ledgeGrabbed) return;
            if (state.bodyMode == "WallClimb") ApplyHorizontal(state, 3.6f, 3.6f);
            else if (state.pouncing) ApplyHorizontal(state, pounceAirSpeed, pounceAirSpeed);
            else ApplyHorizontal(state, runSpeed, runSpeed * (4f / 4.2f));
        }

        private void ApplyHorizontal(FlightState state, float headLimit, float rearLimit)
        {
            bool air = state.bodyMode == "Default" && state.headContactX == 0 && state.headContactY == 0 &&
                state.rearContactX == 0 && state.rearContactY == 0;
            float acceleration = horizontalAcceleration * (air ? roomGravity : 1f);
            state.headVelocity.x = ControlledVelocity(state.headVelocity.x, state.direction, headLimit, acceleration);
            state.rearVelocity.x = ControlledVelocity(state.rearVelocity.x, state.direction, rearLimit, acceleration);
        }

        private static float ControlledVelocity(float velocity, int direction, float limit, float acceleration)
        {
            if (direction == 0) return velocity;
            float addition = Math.Min(acceleration, limit - velocity * direction);
            return addition > 0f ? velocity + direction * addition : velocity;
        }

        // Free dry-air trajectory from the end of Player.Jump. PhysicalObject.Update
        // runs BodyChunk.Update then the connection, before MovementUpdate adds the
        // next tick's hold boost. Both chunks are integrated, including the native
        // connection's equal/opposite position AND velocity corrections.
        internal float[] FlightCurve(int kind, int hold)
        {
            var state = BeginFlight(kind, Vector2.zero, kind == 2 || kind == 3 ? 1 : 0, 0f);
            int budget = FlightBudget(state);
            var heights = new float[budget + 1];
            bool returnHead = kind == 3 || kind == 4 || kind == 5 || kind == 7;
            for (int tick = 1; tick <= budget; tick++)
            {
                AdvanceFlight(state, hold, null);
                heights[tick] = kind == 7 ? state.preConnectionHead.y - bodyLength : kind == 8 ? state.preConnectionRear.y :
                    returnHead ? state.head.y - bodyLength : state.rear.y;
            }
            return heights;
        }

        internal int FlightBudget(FlightState state)
        { return Math.Min(512, Math.Max(40, Mathf.CeilToInt((Math.Max(state.headVelocity.y, state.rearVelocity.y) +
            jumpHoldBoost * 2f) / effectiveGravity * 4f))); }

        public bool Usable
        {
            get
            {
                return Finite(roomGravity) && Finite(effectiveGravity) && effectiveGravity > 0f &&
                Finite(runSpeed) && runSpeed > 0f && Finite(airFriction) && airFriction > 0f && airFriction <= 1f &&
                Finite(jumpImpulse) && jumpImpulse > 0f && Finite(jumpHoldBoost) && jumpHoldBoost >= 0f &&
                Finite(jumpRearImpulse) && jumpRearImpulse > 0f && Finite(jumpMultiplier) && jumpMultiplier > 0f &&
                Finite(connectionWeightSymmetry) && connectionWeightSymmetry >= 0f && connectionWeightSymmetry <= 1f &&
                Finite(connectionElasticity) && connectionElasticity >= 0f && connectionElasticity <= 1f &&
                Finite(surfaceFriction) && surfaceFriction >= 0f && surfaceFriction <= 1f &&
                Finite(horizontalAcceleration) && horizontalAcceleration >= 0f &&
                Finite(jumpBoostDecay) && jumpBoostDecay > 0f && Finite(headRadius) && headRadius > 0f &&
                Finite(rearRadius) && rearRadius > 0f && Finite(bodyLength) && bodyLength > 0f;
            }
        }

        private static bool Finite(float value) { return !float.IsNaN(value) && !float.IsInfinity(value); }
    }
}
