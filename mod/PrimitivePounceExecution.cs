using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal sealed partial class PrimitiveExecutor
    {
        private const int PounceChargeTicks = 35;
        private const int PounceLaunchTicks = 7;
        private const int PouncePrepareTicks = 80;
        private long pounceChargeTick, pounceReleaseTick, pounceSupportSince, pounceContactSince;
        private Player pounceChargeActor;
        private long pounceChargeOwner;
        private bool pounceReleaseInputConfirmed;

        private bool PounceInFlight { get { return Step != null && Step.kind == "PounceTo" && pounceReleaseTick >= 0; } }

        internal bool TracksPounce(long action)
        { return Running && receipt.id == action && Step != null && Step.kind == "PounceTo"; }

        private void ResetPounceStep()
        {
            pounceChargeTick = pounceReleaseTick = pounceSupportSince = pounceContactSince = -1;
            pounceReleaseInputConfirmed = false;
        }

        // A canceled neutral packet would otherwise release an armed charge in Player.MovementUpdate.
        // Only clear a native charge whose held input this executor actually delivered to this body.
        internal void ConfirmPounceInput(Player actor, ActorInputReceipt input, long tick, int x, int y, bool jump)
        {
            bool owned = input != null && TracksPounce(input.action.GetValueOrDefault()) &&
                ReferenceEquals(actor, controlledActor) && input.slot == receipt.slot && input.room == receipt.room &&
                input.epoch == receipt.epoch && input.storySession == receipt.storySession &&
                input.dangerGeneration == receipt.generation && input.revision == receipt.actionRevision &&
                (input.source == "primitive_navigation" || input.source == "defense") &&
                lastTick + 1 == tick && pounceChargeTick >= 0 && x == 0 && y == 0 &&
                pendingHazard == null && lastInput != null;
            bool charging = owned && pounceReleaseTick < 0 && jump && lastInput.jump;
            bool release = owned && pounceReleaseTick == tick && !jump &&
                pounceChargeOwner == receipt.id && ReferenceEquals(pounceChargeActor, actor);
            if (release) pounceReleaseInputConfirmed = true;
            if (ReferenceEquals(pounceChargeActor, actor) && !release && (!charging || pounceChargeOwner != receipt.id))
                actor.superLaunchJump = 0;
            if (charging)
            {
                pounceChargeActor = actor;
                pounceChargeOwner = receipt.id;
            }
            else if (ReferenceEquals(pounceChargeActor, actor))
            {
                pounceChargeActor = null;
                pounceChargeOwner = 0;
            }
        }

        private Command ExecutePounce(Player actor, Observation frame, Room room, HashSet<IntVector2> seen, Rect view,
            PrimitiveStep step, IntVector2 from, IntVector2 to)
        {
            int direction = Math.Sign(to.x - from.x);
            bool pole = step.launchMode == PolePounce.Mode;
            if (!MotionContract.Pounce.AcceptsEdge(step) || direction == 0 ||
                step.inward == null || step.inward.Length != 2 || step.inward[0] != direction || step.inward[1] != 0)
            { End("blocked", "pounce_invalid_step", frame.tick); return new Command(); }

            string failure = pole ? PolePounce.Failure(frame.physics, from, to,
                p => ObserveTile(room,p,seen,view), p => room.GetTile(p)) : PounceBankFailure(room, to, seen, view, "pounce_landing");
            if (failure == null && pounceReleaseTick < 0)
                failure = PounceBankFailure(room, from, seen, view, "pounce_takeoff");
            if (failure != null) { End("blocked", failure, frame.tick); return new Command(); }

            var motion = frame.nativeMotion;
            bool ownedMotion = pounceChargeTick >= 0 && motion != null && motion.action == receipt.id &&
                motion.inputTick >= pounceChargeTick && motion.fromSupport == "floor";
            if (ownedMotion && (motion.releaseTick == 0 || pounceReleaseInputConfirmed)) receipt.pounceMotion = motion.Snapshot();
            if (pounceReleaseTick >= 0)
                return PounceFlight(actor, frame, room, seen, view, step, to, direction,
                    pounceReleaseInputConfirmed && ownedMotion ? motion : null);

            if (frame.tick - stepTick >= PouncePrepareTicks)
            {
                Replan("pounce_prepare_timeout", actor, frame, room, seen, view, frame.physics, step);
                return new Command();
            }
            if (pounceChargeTick >= 0 && frame.tick - pounceChargeTick >= PounceChargeTicks)
            { End("blocked", "pounce_charge_timeout", frame.tick); return new Command(); }

            bool floorMode = frame.animation == "None" &&
                (frame.bodyMode == "Stand" || frame.bodyMode == "Crawl" || frame.bodyMode == "Default");
            bool crouched = floorMode && frame.bodyMode == "Crawl" && frame.groundedBoth &&
                frame.facing == direction && (frame.x - frame.footX) * direction > 10f;
            bool atFloor = NativeMotionTracker.Support(frame) == "floor";
            if (!atFloor || frame.jumpStun != 0 || pounceChargeTick >= 0 && !crouched)
            {
                if (pounceSupportSince < 0) pounceSupportSince = frame.tick;
                if (frame.tick - pounceSupportSince >= SupportWaitTicks)
                    End("blocked", "pounce_takeoff_support_timeout", frame.tick);
                else if (frame.tick - pounceSupportSince >= 2 &&
                    (NativeMotionTracker.Support(frame) == "beam" || NativeMotionTracker.Support(frame) == "ledge"))
                    Replan("pounce_takeoff_support_deviation", actor, frame, room, seen, view, frame.physics, step);
                else receipt.phase = "waiting_for_pounce_support";
                return new Command { jump = Running && pounceChargeTick >= 0 };
            }
            pounceSupportSince = -1;

            var center = room.MiddleOfTile(from);
            float originX = step.pounceTakeoffX ?? center.x;
            float midpoint = (frame.x + frame.footX) * .5f;
            float speed = (frame.vx + frame.footVx) * .5f;
            bool aligned = PounceTakeoffAligned(frame, room, step, from);
            if (pounceChargeTick >= 0)
            {
                receipt.phase = "pounce_charging";
                if (frame.jumpCharge < PhysicsProfile.PounceCharge || !ownedMotion || !PounceInputWasHeld(frame))
                    return new Command { jump = true };
                if (!aligned || !NativeMovement.DryStableSupport(frame, frame.groundedBoth))
                {
                    Replan("pounce_takeoff_pose_deviation", actor, frame, room, seen, view, frame.physics, step);
                    return new Command();
                }
                failure = PounceClearanceFailure(room, step, from, to, direction, seen, view);
                if (failure != null) { End("blocked", failure, frame.tick); return new Command(); }
                pounceReleaseTick = frame.tick + 1;
                receipt.phase = "pounce_releasing";
                return new Command();
            }

            if (frame.jumpCharge != 0 || ActorInputReceipt.Keys(frame).jump)
            { receipt.phase = "waiting_for_pounce_neutral"; return new Command(); }
            if (!floorMode)
            {
                bool crouching = frame.animation == "DownOnFours";
                receipt.phase = crouching ? "pounce_crouching" : "waiting_for_pounce_stance";
                return new Command { y = crouching ? -1 : 0 };
            }
            if (room.GetTilePosition(new Vector2(midpoint, frame.footY)).y != from.y ||
                Math.Abs(midpoint - originX) > 20f)
            {
                Replan("pounce_takeoff_position_deviation", actor, frame, room, seen, view, frame.physics, step);
                return new Command();
            }
            // Crouch while the rear still has runway. Walking to the narrow
            // release window first carries the leading chunk over the edge.
            // Braking a walk can leave the actor facing back at the lip.
            // Reserve space for the turn and DownOnFours before lining up
            // the crouched body. The release envelope remains unchanged.
            if (pole && actor.standing && frame.facing != direction)
            {
                float runway = (originX - midpoint) * direction;
                float projected = runway - speed * direction * 2f;
                if (projected < 6f && KnownFloor(room,from + new IntVector2(-direction,0),seen,view))
                {
                    receipt.phase = "pounce_backing_up";
                    return new Command { x = -direction };
                }
                if (speed * direction >= -.05f && projected >= 6f || Math.Abs(speed) <= .05f)
                {
                    receipt.phase = "pounce_facing";
                    return new Command { x = direction };
                }
            }
            if ((pole || step.launchMode == "lip_pounce") && !actor.standing && frame.facing != direction)
            {
                float runway = (originX - midpoint) * direction;
                float projected = runway - speed * direction * 2f;
                if (projected >= 6f && speed * direction >= -.05f || Math.Abs(speed) <= .05f)
                {
                    receipt.phase = "pounce_facing";
                    return new Command { x = direction };
                }
            }
            if ((pole || step.launchMode == "lip_pounce") && actor.standing && frame.facing == direction)
            {
                receipt.phase = "pounce_crouching";
                return new Command { y = -1 };
            }
            if ((pole || step.launchMode == "lip_pounce") && Math.Abs(speed) > .05f)
            {
                receipt.phase = "pounce_braking";
                return new Command();
            }
            if (!aligned)
            {
                receipt.phase = "pounce_aligning";
                return new Command { x = Math.Sign(originX - midpoint - speed * 2f) };
            }
            if (frame.facing != direction)
            { receipt.phase = "pounce_facing"; return new Command { x = direction }; }
            if (!crouched)
            { receipt.phase = "pounce_crouching"; return new Command { y = -1 }; }
            failure = PounceClearanceFailure(room, step, from, to, direction, seen, view);
            if (failure != null) { End("blocked", failure, frame.tick); return new Command(); }
            pounceChargeTick = frame.tick + 1;
            receipt.pounceMotion = null;
            receipt.phase = "pounce_charging";
            return new Command { jump = true };
        }

        private bool PounceInputWasHeld(Observation frame)
        {
            var input = frame.appliedInput;
            return frame.appliedInputFinal && input != null && input.action == receipt.id && input.tick == frame.tick && input.slot == receipt.slot &&
                input.room == receipt.room && input.epoch == receipt.epoch && input.storySession == receipt.storySession &&
                input.dangerGeneration == receipt.generation && input.revision == receipt.actionRevision &&
                input.x == 0 && input.y == 0 && input.jump &&
                (input.source == "primitive_navigation" || input.source == "defense");
        }

        private static bool PounceTakeoffAligned(Observation frame, Room room, PrimitiveStep step, IntVector2 takeoff)
        {
            float originX = step.pounceTakeoffX ?? room.MiddleOfTile(takeoff).x;
            float midpoint = (frame.x + frame.footX) * .5f;
            float tolerance = step.launchMode == PolePounce.Mode || step.launchMode == "lip_pounce" ? PrimitiveGrid.LipTolerance : PhysicsProfile.PounceTakeoffTolerance;
            return Math.Abs(midpoint - originX) <= tolerance &&
                room.GetTilePosition(new Vector2(midpoint, frame.footY)).y == takeoff.y;
        }

        private Command PounceFlight(Player actor, Observation frame, Room room, HashSet<IntVector2> seen, Rect view,
            PrimitiveStep step, IntVector2 to, int direction, NativeMotionReceipt motion)
        {
            if (launchTick == 0 && motion != null && motion.releaseTick == pounceReleaseTick &&
                motion.launchTick >= motion.releaseTick && motion.launchTick - motion.releaseTick <= 3 &&
                motion.launchDirection == direction)
                launchTick = motion.launchTick;
            if (launchTick == 0)
            {
                if (frame.tick - pounceReleaseTick >= PounceLaunchTicks)
                    End("blocked", motion == null || motion.releaseTick != pounceReleaseTick ?
                        "pounce_release_unconfirmed" : "pounce_native_launch_unconfirmed", frame.tick);
                return new Command();
            }

            var ramp = step.risingBank;
            if (ramp != null && !RampMatches(ramp, room, seen, view))
            {
                End("blocked", "pounce_ramp_changed", frame.tick);
                return new Command();
            }
            detached |= motion != null && motion.detachedTick > 0;
            string support = NativeMotionTracker.Support(frame);
            var rear = room.GetTilePosition(actor.bodyChunks[1].pos);
            bool pole = step.launchMode == PolePounce.Mode;
            if (pole && detached && support == "beam" && frame.animation == "ClimbOnBeam" &&
                room.GetTilePosition(actor.mainBodyChunk.pos) == to)
            {
                Advance(frame.tick);
                return Continue(actor, frame, room, seen, view, step);
            }
            bool onBank = !pole && detached && support == "floor" && frame.footContactY < 0 &&
                PounceOnBank(room, to, rear, direction, seen, view);
            bool offBank = false;
            if (onBank)
            {
                pounceContactSince = -1;
                receipt.phase = "pounce_settling";
                if (motion != null && motion.support == "floor" && motion.settledTick != 0 &&
                    NativeMovement.BodyStill(actor, frame)) settled++;
                else settled = 0;
                if (settled >= SettleFrames)
                {
                    Advance(frame.tick);
                    return Continue(actor, frame, room, seen, view, step);
                }
            }
            else
            {
                settled = 0;
                var head = room.GetTilePosition(actor.mainBodyChunk.pos);
                // A rear center in the gap can still have native contact on the bank's lip.
                bool crossingLip = !pole && support == "floor" && rear.y == to.y && (rear.x - to.x) * direction == -1 &&
                    PounceOnBank(room, to, head, direction, seen, view);
                // The native slope solver may support both chunks while the
                // rear is still below the lip. Keep the original flight deadline.
                bool ascending = ramp != null && detached && support == "floor" &&
                    (ramp.Contact(room, actor.mainBodyChunk, p => KnownTile(room, p, seen, view)) ||
                     ramp.Contact(room, actor.bodyChunks[1], p => KnownTile(room, p, seen, view)));
                offBank = detached && !ascending && !crossingLip && (frame.groundedBoth || support == "beam" || support == "ledge");
                if (!offBank) pounceContactSince = -1;
                else if (pounceContactSince < 0) pounceContactSince = frame.tick;
                else if (frame.tick - pounceContactSince >= SettleFrames)
                {
                    Replan("pounce_landing_support_deviation", actor, frame, room, seen, view, frame.physics, step);
                    return new Command();
                }
            }

            if (frame.tick - launchTick > Math.Max(45, step.flightTicks + 30))
            {
                if (support != null && support != "wall")
                    Replan("pounce_landing_settle_timeout", actor, frame, room, seen, view, frame.physics, step);
                else End("blocked", "pounce_flight_support_timeout", frame.tick);
                return new Command();
            }
            if (onBank) return new Command();
            if (offBank)
            { receipt.phase = "pounce_confirming_landing_support"; return new Command(); }
            if (pole)
            {
                receipt.phase = "pounce_grip_flight";
                return new Command { y = frame.tick - pounceReleaseTick >= 7 ? 1 : 0 };
            }
            receipt.phase = detached && frame.grounded ? "pounce_landing_contact" : "pounce_flight";
            return new Command { x = direction };
        }

        private bool PounceOnBank(Room room, IntVector2 to, IntVector2 rear, int direction, HashSet<IntVector2> seen, Rect view)
        {
            int advance = (rear.x - to.x) * direction;
            if (rear.y != to.y || advance < 0 || advance > 2) return false;
            for (int i = 0; i <= advance; i++)
                if (PounceBankFailure(room, to + new IntVector2(direction * i, 0), seen, view, "pounce_bank") != null)
                    return false;
            return true;
        }

        private string PounceBankFailure(Room room, IntVector2 tile, HashSet<IntVector2> seen, Rect view, string location)
        {
            var failure = ObservedTileFailure(room, tile, seen, view, location, true);
            var below = tile + new IntVector2(0, -1);
            if (failure == null) failure = ObservedTileFailure(room, below, seen, view, location + "_support");
            if (failure != null) return failure;
            if (!NativeMovement.DryRunway(room.GetTile(tile), room.GetTile(below)))
                return location + "_support_changed";
            return null;
        }

        private bool RampMatches(RisingBank ramp, Room room, HashSet<IntVector2> seen, Rect view)
        {
            return ramp.Matches(room, p => ObserveTile(room, p, seen, view), p => room.GetTile(p));
        }

        private string PounceClearanceFailure(Room room, PrimitiveStep step, IntVector2 from, IntVector2 to, int direction,
            HashSet<IntVector2> seen, Rect view)
        {
            var dx = new IntVector2(direction, 0);
            if (step.launchMode == PolePounce.Mode)
                return PounceBankFailure(room, from - dx, seen, view, "pounce_takeoff_runway");
            var runwayFailure = PounceBankFailure(room, from - dx, seen, view, "pounce_takeoff_runway") ??
                PounceBankFailure(room, to + dx, seen, view, "pounce_landing_runway") ??
                PounceBankFailure(room, to + dx + dx, seen, view, "pounce_landing_runway");
            if (runwayFailure != null) return runwayFailure;
            var ramp = step.risingBank;
            if (ramp != null && (step.pounceClearance == null || step.pounceClearance.Length == 0 ||
                ramp.landing != to || ramp.direction != direction ||
                !RampMatches(ramp, room, seen, view)))
                return "pounce_ramp_changed";
            if (step.pounceClearance == null) return null;
            foreach (var tile in step.pounceClearance)
            {
                var failure = ObservedTileFailure(room, tile, seen, view, "pounce_path", true);
                if (failure != null) return failure;
                var terrain = room.GetTile(tile).Terrain;
                if (terrain == Room.Tile.TerrainType.Slope || terrain == Room.Tile.TerrainType.ShortcutEntrance)
                    return "pounce_path_terrain_changed";
            }
            return null;
        }
    }
}
