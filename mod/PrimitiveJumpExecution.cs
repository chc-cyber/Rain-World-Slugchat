using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal sealed partial class PrimitiveExecutor
    {
        private const int LaunchWindow = 6;
        private ActorInputReceipt launchInput;
        private long jumpReadySince;

        private Command ExecuteJumpTo(Player actor, Observation frame, Room room, HashSet<IntVector2> seen, Rect view,
            PrimitiveStep step, IntVector2 from, IntVector2 to, Vector2 landing, int direction, bool leavingPole, bool capture)
        {
            if (step.launchMode==PoleCorner.Mode)
                return ExecuteCorner(actor,frame,room,seen,view,step,from,to,direction);
            if(step.launchMode=="short_drop" && (!OrdinaryJump.VerticalProfile(frame.physics) ||
                to!=from+new IntVector2(direction,-3) ||
                !ShaftTurn.NarrowDrop(from,direction,p=>ObserveTile(room,p,seen,view),p=>room.GetTile(p))))
            { End("blocked","short_drop_changed",frame.tick);return new Command(); }
            if (step.launchMode=="bar_lip")
                return PassageMove(actor,frame,room,seen,view,step,from,to,direction);
            string launchMode = String.IsNullOrEmpty(step.launchMode) ? step.InferredLaunchMode() : step.launchMode;
            if (launchMode == "running_grip")
            {
                var running = RunningLaunch(actor, frame, room, seen, view, step, from, to, direction);
                if (running != null) return running;
            }
            if (launchMode == "running_ledge" || launchMode == "running_floor" || launchMode == "running_beam")
            {
                var runningLedge = RunningLedgeLaunch(actor, frame, room, seen, view, step, from, to, direction);
                if (runningLedge != null) return runningLedge;
            }
            bool floorToBeam = step.fromSupport == "floor" && (step.toSupport == "beam" || step.toSupport == "verticalBeam");
            bool raisedFromFloor = (launchMode == "floor_raised_beam" || floorToBeam) && step.fromSupport == "floor" &&
                (step.toSupport == "beam" || step.toSupport == "verticalBeam");
            bool hanging=launchMode=="hanging_span";
            if ((hanging || launchMode == "pole_span" || launchMode == PoleRelay.Mode) && !launched)
            {
                bool relay=launchMode==PoleRelay.Mode;
                bool pole=step.toSupport=="beam";
                if (relay && (!OrdinaryJump.Profile(frame.physics) ||
                    to!=from+new IntVector2(direction*(pole?4:7),pole?1:-4) ||
                    !PoleRelay.Clear(from,direction,pole,p=>ObserveTile(room,p,seen,view),p=>room.GetTile(p))))
                { End("blocked","pole_relay_changed",frame.tick);return new Command(); }
                if (hanging && (!OrdinaryJump.Profile(frame.physics) || to.x!=from.x+6*direction ||
                    HangingSpan.CatchRow(from,direction,p=>ObserveTile(room,p,seen,view),p=>room.GetTile(p))!=to.y))
                { End("blocked","hanging_span_changed",frame.tick);return new Command(); }
                if (!hanging && !relay && (!OrdinaryJump.Profile(frame.physics) || to!=from+new IntVector2(7*direction,-2) ||
                    !PoleSpan.Clear(from,direction,p=>ObserveTile(room,p,seen,view),p=>room.GetTile(p))))
                { End("blocked","pole_span_changed",frame.tick); return new Command(); }
                if (frame.animation!="ClimbOnBeam" || room.GetTilePosition(actor.mainBodyChunk.pos).x!=from.x)
                { Replan("pole_span_support_changed",actor,frame,room,seen,view,frame.physics,step);return new Command(); }
                var center=room.MiddleOfTile(from);
                if (hanging && to.y==from.y) center.y+=10f;
                receipt.phase=relay?"aligning_pole_relay":"aligning_pole_span";
                if (frame.y<center.y-1f)return new Command{x=direction,y=1};
                if (frame.y>center.y+3f)return new Command{y=-1};
                if ((frame.x-center.x)*direction<4.6f || (frame.footX-center.x)*direction<2f || frame.jumpStun!=0 || actor.input[0].jmp)
                    return new Command{x=direction};
                launched=true; launchTick=frame.tick; held=1; launchInput=null;
                receipt.phase="launch";
                return new Command{x=direction,jump=true};
            }
            if (launchMode == "beam_tip" && !launched)
            {
                if (step.toSupport == "horizontalBeam" && to.y < from.y &&
                    !ReceivingBar(room, to, direction, seen, view))
                { End("blocked", "tip_grip_changed", frame.tick); return new Command(); }
                var cap = from + new IntVector2(0, 1);
                if (!OrdinaryJump.VerticalProfile(frame.physics) || !KnownOpen(room,to,seen,view) ||
                    step.tipClearance == null || step.tipClearance.Length == 0 ||
                    !KnownOpen(room, from, seen, view) || !room.GetTile(from).verticalBeam ||
                    !KnownOpen(room, cap, seen, view) || room.GetTile(cap).verticalBeam || room.GetTile(cap).horizontalBeam ||
                    !KnownOpen(room, cap + new IntVector2(0, 1), seen, view) ||
                    !(step.toSupport == "floor" ? PoleBankValid(room,from,to,seen,view) || ItemTarget && KnownFloor(room,to,seen,view) :
                        step.toSupport == "corridor" ? TipMouthValid(room,from,to,seen,view) :
                        step.toSupport == "beam" ? room.GetTile(to).verticalBeam : room.GetTile(to).horizontalBeam))
                { End("blocked", "tip_grip_changed", frame.tick); return new Command(); }
                if (!NativeMovement.OnVerticalBeam(frame) || Math.Abs(actor.mainBodyChunk.pos.x - room.MiddleOfTile(from).x) > 12f)
                { Replan("tip_support_changed", actor, frame, room, seen, view, frame.physics, step); return new Command(); }
                receipt.phase = "ascending_to_tip";
                if (frame.animation != "BeamTip" || Math.Abs(frame.footY - room.MiddleOfTile(cap).y) > 1f ||
                    frame.canJump <= 0 || frame.jumpStun != 0 || ActorInputReceipt.Keys(frame).jump)
                    return new Command { y = 1 };
                foreach (var tile in step.tipClearance)
                {
                    var failure = ObservedTileFailure(room, tile, seen, view, "tip_path", true);
                    if (failure != null) { End("blocked", failure, frame.tick); return new Command(); }
                    var terrain = room.GetTile(tile).Terrain;
                    if (!TerrainContact.DryOpen(room.GetTile(tile)) || terrain == Room.Tile.TerrainType.Slope ||
                        terrain == Room.Tile.TerrainType.ShortcutEntrance)
                    { End("blocked", "tip_path_terrain_changed", frame.tick); return new Command(); }
                }
                launched = true; launchTick = frame.tick; held = 1; launchInput = null;
                receipt.phase = "launch";
                return new Command { x = direction, jump = true };
            }
            // MovementUpdate can grab the pole before Player.Jump reads the floor pose.
            bool columnJump = raisedFromFloor && direction == 0;
            // Pressing up while still in the launch column hooks the
            // source pole before Player.Jump consumes the ground impulse.
            bool leavingFloorPole = raisedFromFloor && direction != 0 && room.GetTile(from).verticalBeam &&
                room.GetTilePosition(actor.mainBodyChunk.pos).x == from.x;
            if (!launched)
            {
                if ((step.toSupport == "beam" || step.toSupport == "verticalBeam") && !room.GetTile(to).verticalBeam)
                { End("blocked", "landing_support_changed", frame.tick); return new Command(); }
                if (BeamPose(frame) && frame.jumpStun != 0) return new Command();
                // Native get-up animations consume the input before Jump.
                // Do not start the launch clock until that transition ends.
                if (frame.animation == "GetUpOnBeam" || frame.animation == "GetUpToBeamTip")
                { receipt.phase = "waiting_beam_ready"; return new Command(); }
                if ((launchMode == "horizontal_beam" || launchMode == "bar_shelf" || launchMode == "bar_rise") && frame.animation == "HangFromBeam" ||
                    BeamSupport(step.fromSupport) && frame.animation == "HangUnderVerticalBeam")
                { receipt.phase = "climbing_on_beam"; return new Command { y = frame.animation == "HangFromBeam" && (held++ & 1) != 0 ? 0 : 1 }; }
                if (receipt.phase != "waiting_for_jump_ready") jumpReadySince = frame.tick;
                receipt.phase = "aligning_takeoff";
                if (step.fromSupport == "floor" && frame.grounded && CorridorPose(frame))
                {
                    var approach = AlignCorridorTakeoff(actor, frame, room, seen, view, from);
                    if (approach != null) return approach;
                }
                if (frame.bodyMode == "CorridorClimb")
                {
                    if (returnedTick < 0) returnedTick = frame.tick;
                    receipt.phase = "waiting_for_corridor_release";
                    if (frame.tick - returnedTick >= 3)
                        Replan("corridor_takeoff_support_retained", actor, frame, room, seen, view, frame.physics);
                    return new Command();
                }
                returnedTick = -1;
                bool needsStand = !actor.standing || actor.slideCounter > 0 && actor.slideCounter < 10;
                // On an uphill crawl the standing flag can precede the actual
                // turn. A jump here is consumed by StandUp while still inverted.
                if (step.fromSupport == "floor" && step.toSupport == "corridor" && to.y > from.y &&
                    (frame.y < frame.footY || frame.animation == "StandUp" ||
                     from.x == to.x && frame.y - frame.footY < frame.physics.bodyLength * .85f)) needsStand = true;
                // A later reversal can impose a fresh slide lock after successful alignment frames.
                if (!needsStand) standingTick = -1;
                if (!BeamPose(frame) && needsStand && frame.grounded &&
                    BodyNear(actor, frame, room, from, step.fromSupport, ApproachTolerance(frame.physics)))
                    return StandForJump(actor, frame, room, seen, view, from);
                bool airborne = !frame.grounded && !BeamPose(frame);
                bool coyote = airborne && step.fromSupport == "floor" && frame.canJump > 0;
                bool atTakeoff = AtTakeoff(actor, frame, room, from, step.fromSupport, coyote);
                if (step.poleAperture && BeamPose(frame))
                {
                    var correction = AlignPoleAperture(actor, frame, room, seen, view, from, to, atTakeoff);
                    if (correction != null) return correction;
                }
                if (BeamPose(frame) && launchMode == "vertical_beam" && !atTakeoff)
                    return new Command { y = SteerAxis(BodyAnchor(actor, frame, step.fromSupport).y,
                        BodyVelocity(actor).y, room.MiddleOfTile(from).y, frame.physics) };
                if (airborne && (!coyote || !atTakeoff || frame.jumpStun != 0 ||
                    raisedFromFloor && !CanLaunchToBeam(actor, frame, room, seen, view, step, to, direction)))
                {
                    if (coyote) { receipt.phase = "waiting_for_takeoff_envelope"; return new Command(); }
                    if (WaitForFloorContact(actor, frame, room, seen, view, step)) return new Command();
                    // A short raised lip can shed contact during alignment.
                    // Recollect support under this action's bounded wait, with
                    // no airborne launch or assertion that the pipe was taken.
                    if (step.fromSupport == "floor" && step.toSupport == "corridor" &&
                        Math.Abs(to.x - from.x) == 1 && to.y > from.y &&
                        KnownFloor(room, from, seen, view) && KnownFloor(room, to, seen, view) &&
                        BodyNear(actor, frame, room, from, "floor", ApproachTolerance(frame.physics)))
                    {
                        Replan("corridor_takeoff_contact_gap", actor, frame, room, seen, view, frame.physics, step);
                        return new Command();
                    }
                    if (step.fromSupport == "floor" && step.toSupport == "horizontalBeam")
                    {
                        var headAt = room.GetTilePosition(actor.mainBodyChunk.pos);
                        bool overBeam = capture;
                        if (!overBeam && headAt.y >= to.y && headAt.y <= to.y + 3)
                        {
                            var beamTile = new IntVector2(headAt.x, to.y);
                            if (KnownOpen(room, beamTile, seen, view) && room.GetTile(beamTile).horizontalBeam)
                            {
                                bool clearDown = true;
                                for (int checkY = headAt.y; checkY > to.y; checkY--)
                                {
                                    if (!KnownOpen(room, new IntVector2(headAt.x, checkY), seen, view))
                                    { clearDown = false; break; }
                                }
                                overBeam = clearDown;
                            }
                        }
                        if (overBeam && (actor.mainBodyChunk.pos.x - room.MiddleOfTile(from).x) * direction > 0f)
                        {
                            launched = true;
                            detached = true;
                            launchTick = frame.tick;
                            held = Math.Max(1, step.holdFrames);
                            if (capture || headAt.y <= to.y + 1)
                            {
                                receipt.phase = "beam_capture";
                                return new Command { x = Steer(actor, landing.x, false), y = 1 };
                            }
                            receipt.phase = "flight";
                            bool gripNow = WantBeamGrip(actor, frame, room, step, from, to, landing, direction, columnJump, leavingPole, leavingFloorPole);
                            return new Command { x = Steer(actor, landing.x, true), y = gripNow ? 1 : 0 };
                        }
                    }
                    End("blocked", "takeoff_support_lost", frame.tick); return new Command();
                }
                if (raisedFromFloor && !airborne && (!atTakeoff ||
                    !CanLaunchToBeam(actor, frame, room, seen, view, step, to, direction)))
                    return AlignBeamLaunch(actor, frame, room, seen, view, from, atTakeoff);
                IntVector2 slope;
                float plane;
                if (!atTakeoff && step.fromSupport == "floor" && frame.grounded &&
                    !KnownFloor(room, room.GetTilePosition(actor.bodyChunks[1].pos), seen, view) &&
                    frame.footTerrainRadius.HasValue && NativeMovement.TryFloorSlopeContact(room,
                        actor.bodyChunks[1].pos, frame.footTerrainRadius.Value, frame.footContactY,
                        frame.footOnSlope, p => KnownTile(room,p,seen,view), out slope, out plane) &&
                    slope != from && slope + new IntVector2(0,1) != from)
                {
                    Replan("takeoff_slope_changed", actor, frame, room, seen, view, frame.physics, step);
                    return new Command();
                }
                if (!atTakeoff)
                    return new Command { x = Steer(actor, room.MiddleOfTile(from).x, false, TakeoffTolerance(frame.physics)) };
                if (launchMode=="bar_shelf")
                {
                    if (!OrdinaryJump.Profile(frame.physics) || to!=from+new IntVector2(2*direction,2) ||
                        BarShelf.Direction(from,p=>ObserveTile(room,p,seen,view),p=>room.GetTile(p))!=direction)
                    { End("blocked","bar_shelf_changed",frame.tick);return new Command(); }
                    if (frame.animation!="StandOnBeam" || actor.input[0].jmp || frame.y-frame.footY<15f || Math.Abs(frame.vy)>1.5f)
                        return new Command();
                }
                if (launchMode=="bar_rise")
                {
                    bool floor=step.fromSupport=="floor";
                    bool low=floor && to==from+new IntVector2(0,2);
                    if (!OrdinaryJump.VerticalProfile(frame.physics) || (low ?
                        BarShelf.Direction(to,p=>ObserveTile(room,p,seen,view),p=>room.GetTile(p))==0 :
                        to!=from+new IntVector2(0,3) || !BarRise.Clear(from,floor,p=>ObserveTile(room,p,seen,view),p=>room.GetTile(p))))
                    { End("blocked","bar_rise_changed",frame.tick); return new Command(); }
                    float center=room.MiddleOfTile(from).x;
                    if ((floor ? !frame.grounded || frame.canJump<=0 : frame.animation!="StandOnBeam") ||
                        actor.input[0].jmp || Math.Abs(frame.x-center)>5f || Math.Abs(frame.footX-center)>5f ||
                        Math.Abs(frame.vx)>1f || Math.Abs(frame.footVx)>1f)
                    {
                        receipt.phase="aligning_bar_rise";
                        return new Command{x=Steer(actor,center,false,4f)};
                    }
                }
                if (launchMode == "raised_mouth")
                {
                    var prepare = PrepareRaisedMouth(actor, frame, room, seen, view, from, to, direction);
                    if (prepare != null) return prepare;
                }
                // Floor contact alone does not arm Player.Jump. Let an old held
                // button release before spending the defense action's launch edge.
                if (DefenseRetreat && step.fromSupport == "floor" && frame.grounded && !BeamPose(frame) &&
                    (frame.canJump <= 0 || frame.jumpStun != 0 || actor.input[0].jmp))
                {
                    receipt.phase = "waiting_for_jump_ready";
                    if (frame.tick - jumpReadySince >= LaunchWindow)
                    {
                        failureDetail = frame.jumpStun != 0 ? "takeoff_jump_stun" :
                            frame.canJump <= 0 ? "takeoff_can_jump_expired" : "takeoff_jump_held";
                        Replan("no_native_launch", actor, frame, room, seen, view, frame.physics, step);
                    }
                    return new Command();
                }
                if (frame.jumpStun != 0) return new Command();
                if (frame.grounded && !BeamPose(frame) && needsStand)
                    return StandForJump(actor, frame, room, seen, view, from);
                launched = true; launchTick = frame.tick; held = 1;
                launchInput = null;
                receipt.phase = "launch";
                bool wantGrip = launchMode != "bar_rise" && WantBeamGrip(actor, frame, room, step, from, to, landing, direction, columnJump, leavingPole, leavingFloorPole);
                return new Command { x = direction, y = wantGrip ? 1 :
                    BeamSupport(step.toSupport) ? 0 : step.inward == null ? 0 : step.inward[1], jump = true };
            }
            if (DefenseRetreat && !detached && frame.tick > launchTick)
            {
                var applied = frame.appliedInput;
                if (frame.appliedInputFinal && applied != null && applied.tick == frame.tick &&
                    applied.room == frame.room && applied.epoch == frame.epoch && applied.slot == frame.slot &&
                    applied.storySession == frame.storySession &&
                    (applied.action != receipt.id || applied.source != "defense"))
                {
                    End("interrupted", "launch_control_changed", frame.tick);
                    return new Command();
                }
                if (frame.tick == launchTick + 1 && OwnsFailureInput(confirmedInput, frame.tick) &&
                    confirmedInput.tick == frame.tick &&
                    confirmedInput.source == "defense" && confirmedInput.reason == "danger_retreat")
                    launchInput = confirmedInput;
                // A held follow-up after an unconfirmed or suppressed press
                // could become an unowned second rising edge on the floor.
                if (frame.grounded && (!OwnsFailureInput(launchInput, frame.tick) || !launchInput.jump))
                    held = Math.Max(held, step.holdFrames);
            }
            if (columnJump && NativeMovement.OnVerticalBeam(frame) && OnTargetPole(actor, room, seen, view, to))
            {
                // An early native grip on the connected pole can climb to the
                // capture envelope. Never pulse jump again while attached.
                held = Math.Max(held, step.holdFrames);
                if (!capture || frame.grounded)
                {
                    if (frame.tick - launchTick >= Math.Max(18, step.flightTicks + 14))
                    {
                        Replan("same_column_launch_stalled", actor, frame, room, seen, view, frame.physics, step);
                        return new Command();
                    }
                    receipt.phase = "climbing_to_capture";
                    return new Command { y = 1 };
                }
            }
            if (!frame.grounded && (!BeamPose(frame) || capture && BeamSupport(step.toSupport))) detached = true;
            if (detached && receipt.inputTick > 0 && BeamSupport(step.toSupport) && capture && NextClimbsFrom(to, step.toSupport))
            { Advance(frame.tick); return Continue(actor, frame, room, seen, view, step); }
            if (hanging && detached && capture && HasStepInput(frame.tick) &&
                frame.animation=="HangUnderVerticalBeam" && room.GetTile(to).verticalBeam &&
                room.GetTilePosition(actor.mainBodyChunk.pos)+new IntVector2(0,1)==to)
            {
                receipt.phase="climbing_to_capture";
                return new Command{y=1};
            }
            // Native capture owns the body transition; the target stays observed.
            bool ledgeReady = KnownOpen(room, to, seen, view);
            if (ledgeReady && detached && receipt.inputTick > 0 && receipt.stepIndex + 1 < plan.steps.Length && CorridorLanding(actor, frame, room, step))
            {
                Advance(frame.tick);
                return Continue(actor, frame, room, seen, view, step);
            }
            if (launchMode=="bar_shelf" && detached && frame.grounded &&
                (frame.footX-room.MiddleOfTile(to).x)*direction < -6f)
                return new Command{x=direction};
            // A corner contact can precede both centers crossing onto the bank.
            // Finish the owned landing before handing off to walk validation.
            if (launchMode == PoleRelay.Mode && step.toSupport == "floor" && detached && frame.grounded &&
                frame.tick - launchTick <= step.flightTicks + 5 && ledgeReady && KnownFloor(room,to,seen,view) &&
                (frame.footX - landing.x)*direction < -4f)
                return new Command { x = direction };
            if (ledgeReady && detached && !leavingPole && TrySettle(actor, frame, room, seen, view, step, true)) return Continue(actor, frame, room, seen, view, step);
            int effectiveHold = activeBeamHold > 0 ? activeBeamHold : Math.Max(1, step.holdFrames);
            if (capture)
            {
                receipt.phase = BeamSupport(step.toSupport) ? "beam_capture" : "ledge_capture";
                // Holding up after the final lower grip prevents BodyStill from
                // confirming arrival. Keep steering until the target is occupied.
                if (detached && ledgeReady && from.y > to.y &&
                    (step.fromSupport == "floor" || step.fromSupport == "horizontalBeam") &&
                    receipt.stepIndex + 1 == plan.steps.Length && step.toSupport == "horizontalBeam" &&
                    frame.animation == "HangFromBeam" && room.GetTilePosition(actor.mainBodyChunk.pos) == to &&
                    Supported(actor, frame, room, to, step.toSupport))
                    return new Command();
                int captureY = BeamSupport(step.toSupport) ?
                    ((step.toSupport == "beam" || step.toSupport == "verticalBeam") && NativeMovement.OnVerticalBeam(frame) && frame.animation != "HangUnderVerticalBeam"
                        ? SteerAxis(BodyAnchor(actor, frame, step.toSupport).y, BodyVelocity(actor).y, landing.y, frame.physics) : 1) :
                    step.inward == null ? 0 : step.inward[1];
                bool onTargetVerticalPole = (step.toSupport == "beam" || step.toSupport == "verticalBeam") &&
                    NativeMovement.OnVerticalBeam(frame);
                int captureX = ledgeReady && Supported(actor, frame, room, to, step.toSupport)
                    ? (onTargetVerticalPole ? 0 : Steer(actor, landing.x, false))
                    : CaptureDirection(step);
                return new Command { x = captureX,
                    y = captureY,
                    jump = held++ < effectiveHold && !frame.grounded };
            }
            if (launchMode=="pole_span" && detached && frame.grounded && !BeamPose(frame) &&
                HasStepInput(frame.tick) && frame.tick-launchTick<=step.flightTicks+5 &&
                (room.GetTilePosition(actor.mainBodyChunk.pos).x-to.x)*direction>=-1 &&
                Math.Abs(frame.x-room.MiddleOfTile(to).x)<=20f &&
                Math.Abs(frame.footY-(to.y-1)*20f)<=10f && KnownOpen(room,to,seen,view) && room.GetTile(to).verticalBeam)
            {
                receipt.phase="landing_at_pole";
                return new Command{x=direction,y=1};
            }
            bool risingTakeoffGraze = frame.tick - launchTick <= LaunchWindow &&
                actor.mainBodyChunk.vel.y > 0f && actor.bodyChunks[1].vel.y >= -0.5f;
            if (detached && BeamSupport(step.toSupport) && frame.grounded && !risingTakeoffGraze)
            {
                if (!ObservedGroundContact(actor, room, seen, view))
                    End("blocked", "beam_capture_landing_unconfirmed", frame.tick);
                else Replan("jump_landed_before_capture", actor, frame, room, seen, view, frame.physics, step);
                return new Command();
            }
            // The tail can touch the launch floor while the head is
            // already pushing horizontally against the aperture.
            bool atCorridorLip = step.toSupport == "corridor" && direction != 0 &&
                room.GetTilePosition(actor.mainBodyChunk.pos) == to + new IntVector2(-direction, 0);
            // On a rising ramp, the head can already be resting inside
            // the tunnel while the rear is still touching the takeoff slope.
            if (detached && ledgeReady && direction != 0 && step.toSupport == "corridor" &&
                to == from + new IntVector2(direction,1) && HasStepInput(frame.tick) &&
                room.GetTilePosition(actor.mainBodyChunk.pos) == to && frame.headContactY < 0 &&
                KnownFloor(room,to,seen,view) && CorridorContact(room,to) &&
                NativeMovement.FloorSlope(room,from) && frame.footContactY < 0 && frame.footOnSlope == -direction &&
                room.GetTilePosition(actor.bodyChunks[1].pos).x == from.x &&
                receipt.stepIndex + 1 < plan.steps.Length)
            {
                var next = plan.steps[receipt.stepIndex+1];
                if (ValidStep(next) && next.kind == "CrawlCorridor" &&
                    next.takeoffTile[0] == to.x && next.takeoffTile[1] == to.y &&
                    next.landingTile[1] == to.y && (next.landingTile[0]-to.x)*direction > 0 &&
                    SurfaceFailure(actor,frame,room,seen,view,next) == null)
                {
                    receipt.phase = "entering_ramp_corridor";
                    return new Command { x=direction };
                }
            }
            if (!(ItemTarget && from == to) && !atCorridorLip && detached && frame.grounded && !BodyNear(actor, frame, room, to, step.toSupport, LandingTolerance(frame.physics)) &&
                AtTakeoff(actor, frame, room, from, step.fromSupport))
            {
                if (returnedTick < 0) returnedTick = frame.tick;
                receipt.phase = "confirming_failed_jump";
                if (frame.tick - returnedTick >= SettleFrames) End("blocked", "jump_returned_to_takeoff", frame.tick);
                return new Command();
            }
            returnedTick = -1;
            if (!detached && frame.tick - launchTick >= LaunchWindow)
            {
                bool confirmed = DefenseRetreat && OwnsFailureInput(launchInput, frame.tick);
                failureDetail = !DefenseRetreat ? "launch_not_detached" : !confirmed ? "launch_input_unconfirmed" :
                    launchInput.jump ? "launch_pressed_not_detached" : "launch_input_suppressed";
                if (columnJump) Replan("same_column_launch_stalled", actor, frame, room, seen, view, frame.physics, step);
                else if (confirmed && launchInput.jump)
                    Replan("no_native_launch", actor, frame, room, seen, view, frame.physics, step);
                else End("blocked", "no_native_launch", frame.tick);
                return new Command();
            }
            if (frame.tick - launchTick > Math.Max(18, step.flightTicks + 14) && !frame.grounded)
            {
                // A vine animation is evidence of an interrupted jump, never
                // proof of beam capture. Let the normal planner own support
                // waits, exclusion edges and the remaining replan budget.
                var rearTile = room.GetTilePosition(actor.bodyChunks[1].pos);
                bool vine = BeamSupport(step.toSupport) && actor.animation == Player.AnimationIndex.VineGrab;
                bool overrun = step.fromSupport == "floor" && step.toSupport == "floor" &&
                    (rearTile.x - to.x) * direction > 0 && rearTile.y >= to.y &&
                    (KnownFloor(room, rearTile, seen, view) ||
                     KnownFloor(room, rearTile + new IntVector2(0, -1), seen, view));
                if (detached && HasStepInput(frame.tick) && (vine || overrun))
                    Replan(vine ? "jump_interrupted_by_vine" : "jump_overshot_floor", actor, frame, room, seen, view, frame.physics, step);
                else End("blocked", "trajectory_deviation", frame.tick);
                return new Command();
            }
            receipt.phase = "flight";
            if (launchMode=="bar_rise")
                return new Command { y=1, jump=held++<step.holdFrames };
            if (launchMode=="bar_shelf") return new Command{x=direction,jump=held++<step.holdFrames};
            if (launchMode==PoleRelay.Mode)
            {
                // Do not reach up beneath an intervening suspended pole.
                if (step.toSupport=="beam")
                    return new Command{x=direction,y=(frame.x-landing.x)*direction>=-30f?1:0};
                return new Command{x=frame.grounded && detached ? 0 : direction};
            }
            if (hanging) return new Command{x=direction,y=frame.tick-launchTick>=5?1:0};
            if (launchMode=="pole_span") return new Command{x=direction,y=1};
            // Delay grip until the native jump boost is spent, avoiding reattachment to the source.
            // Stop driving across the bank once the rear center has crossed
            // the lip. TrySettle still requires actual contact and stillness.
            if (launchMode == "beam_tip" && step.toSupport == "floor" && direction != 0 &&
                !ItemTarget && (frame.footX - room.MiddleOfTile(to).x) * direction >= -9f)
                return new Command();
            if (launchMode == "beam_tip" && step.toSupport == "floor" && direction != 0 &&
                ItemTarget && !frame.grounded && (frame.footX - room.MiddleOfTile(to).x) * direction >= -9f)
                return new Command();
            if (launchMode == "beam_tip" && from == to)
                return new Command { x = 0, y = held >= effectiveHold && actor.mainBodyChunk.vel.y <= 0f ? 1 : 0, jump = held++ < effectiveHold };
            if (launchMode == "beam_tip")
                return new Command { x = direction, y = step.toSupport != "corridor" && held >= effectiveHold &&
                    WantBeamGrip(actor, frame, room, step, from, to, landing, direction, columnJump, leavingPole, leavingFloorPole) ? 1 : 0, jump = held++ < effectiveHold };
            bool wantFlightGrip = WantBeamGrip(actor, frame, room, step, from, to, landing, direction, columnJump, leavingPole, leavingFloorPole);
            return new Command { x = leavingPole ? direction : step.inward != null && step.inward.Length == 2 && step.inward[0] != 0 ? step.inward[0] :
                NarrowLanding(step) && (step.inward == null || step.inward[0] != 0) &&
                    Math.Abs(actor.mainBodyChunk.pos.x - landing.x) <= frame.physics.bodyLength + frame.physics.headRadius + frame.physics.rearRadius ?
                    InwardX(step, direction) : raisedFromFloor ?
                    frame.physics.BeamSteer(BodyAnchor(actor, frame, step.toSupport).x, BodyVelocity(actor).x, landing.x, true) : Steer(actor, landing.x, true),
                y = BeamSupport(step.toSupport) ? (wantFlightGrip ? 1 : 0) : step.inward == null ? 0 : step.inward[1],
                jump = held++ < effectiveHold && (!frame.grounded || !detached) };
        }

        private bool WantBeamGrip(Player actor, Observation frame, Room room, PrimitiveStep step,
            IntVector2 from, IntVector2 to, Vector2 landing, int direction, bool columnJump, bool leavingPole, bool leavingFloorPole)
        {
            if (!BeamSupport(step.toSupport) || leavingPole || leavingFloorPole) return false;
            var head = actor.mainBodyChunk.pos;
            var nextHead = head + actor.mainBodyChunk.vel;
            if (step.toSupport == "beam" || step.toSupport == "verticalBeam")
            {
                if (columnJump) return detached && head.y >= landing.y - ApproachTolerance(frame.physics);
                if (direction == 0) return detached || head.y >= landing.y - ApproachTolerance(frame.physics);
                return room.GetTilePosition(head).x == to.x || room.GetTilePosition(nextHead).x == to.x;
            }
            if (step.toSupport == "horizontalBeam")
            {
                if (DeferFollowBeamGrip(actor, frame, room, step, from, to)) return false;
                bool nearX = Math.Abs(head.x - landing.x) <= 20f || Math.Abs(nextHead.x - landing.x) <= 20f;
                bool nearY = from.y <= to.y || head.y <= (to.y + 1) * 20f || nextHead.y <= (to.y + 1) * 20f;
                return nearX && nearY;
            }
            return false;
        }

        private bool CanLaunchToBeam(Player actor, Observation frame, Room room, HashSet<IntVector2> seen,
            Rect view, PrimitiveStep step, IntVector2 target, int direction)
        {
            var head = actor.mainBodyChunk;
            var rear = actor.bodyChunks[1];
            if (frame.bodyMode == "Crawl" || head.pos.y - rear.pos.y < frame.physics.bodyLength * .75f)
                return false;
            if (direction != 0 && (head.vel.x * direction < -2f || rear.vel.x * direction < -2f))
                return false;
            int maxHold = Math.Max(1, Mathf.CeilToInt(frame.physics.jumpHoldBoost / frame.physics.jumpBoostDecay));
            int chosenHold;
            int flight = PrimitiveGrid.ResolveBeamHold(frame.physics, room, target,
                () => frame.physics.BeginBeamJump(rear.pos, direction, head.pos, head.vel.x, rear.vel.x),
                maxHold,
                p => KnownOpen(room, p, seen, view) && !room.GetTile(p).verticalBeam,
                (oldHead, h, oldRear, r) => OpenCenterPath(room, seen, view, oldHead, h) &&
                    OpenCenterPath(room, seen, view, oldRear, r),
                out chosenHold,
                p => KnownOpen(room, p, seen, view),
                allowSamePole: true);
            activeBeamHold = flight > 0 ? chosenHold : 0;
            return flight > 0;
        }

        private bool OpenCenterPath(Room room, HashSet<IntVector2> seen, Rect view, Vector2 from, Vector2 to)
        {
            var first = room.GetTilePosition(from);
            var last = room.GetTilePosition(to);
            if (!KnownOpen(room, last, seen, view)) return false;
            // The start was checked at the preceding integration or observation.
            if (Math.Abs(first.x - last.x) + Math.Abs(first.y - last.y) <= 1) return true;
            beamPathTiles.Clear();
            SharedPhysics.RayTracedTilesArray(from, to, beamPathTiles);
            foreach (var tile in beamPathTiles) if (!KnownOpen(room, tile, seen, view)) return false;
            return true;
        }

        private Command AlignBeamLaunch(Player actor, Observation frame, Room room, HashSet<IntVector2> seen,
            Rect view, IntVector2 from, bool atTakeoff)
        {
            var head = actor.mainBodyChunk;
            var rear = actor.bodyChunks[1];
            float x = room.MiddleOfTile(from).x;
            float offset = Math.Max(Math.Abs(head.pos.x - x), Math.Abs(rear.pos.x - x));
            float speed = Math.Max(Math.Abs(head.vel.x), Math.Abs(rear.vel.x));
            float distance = offset + speed * Math.Max(1, Step.flightTicks);
            receipt.phase = "aligning_beam_takeoff";
            float center = (head.pos.x + rear.pos.x) * .5f;
            int align = frame.physics.BeamSteer(center, BodyVelocity(actor).x, x, false);
            if (align == 0 && speed < frame.physics.horizontalAcceleration)
                align = Math.Sign(x - center);
            var next = room.GetTilePosition(rear.pos + Vector2.right * align * frame.physics.runSpeed);
            var floor = next + new IntVector2(0, -1);
            bool clear = KnownOpen(room, next, seen, view) && KnownOpen(room, room.GetTilePosition(head.pos + Vector2.right * align * frame.physics.runSpeed), seen, view) &&
                (KnownTile(room, floor, seen, view) && NativeMovement.Floor(room, floor) || NativeMovement.FloorSlope(room, next));
            if (!clear) align = 0;
            if (align == 0 && speed < frame.physics.horizontalAcceleration || Stalled(frame, distance, frame.physics.runSpeed))
            {
                string reason = !clear ? BeamTakeoffAlignmentObstructed :
                    atTakeoff ? BeamTakeoffTrajectoryUnreachable : "beam_takeoff_alignment_stalled";
                Replan(reason, actor, frame, room, seen, view, frame.physics);
                return new Command();
            }
            return new Command { x = align };
        }

        private Command AlignCorridorTakeoff(Player actor, Observation frame, Room room, HashSet<IntVector2> seen,
            Rect view, IntVector2 from)
        {
            var head = room.GetTilePosition(actor.mainBodyChunk.pos);
            var rear = room.GetTilePosition(actor.bodyChunks[1].pos);
            var above = new IntVector2(0,1);
            // The leading chunk can still be pinned under the corridor roof
            // even when the rear is already in the launch column.
            var approach = from;
            if (head.y == from.y && head.x != from.x &&
                (frame.bodyMode == "CorridorClimb" || !KnownOpen(room, head + above, seen, view)))
                approach = head;
            else if (rear.y == from.y && rear.x != from.x && !KnownOpen(room, rear + above, seen, view))
                approach = rear;
            if (approach.x == from.x)
            {
                if (head == from && !KnownOpen(room, from + above, seen, view))
                {
                    End("blocked", KnownTile(room, from + above, seen, view) ?
                        "ordinary_jump_requires_standing" : "takeoff_headroom_unseen", frame.tick);
                    return new Command();
                }
                return null;
            }
            int direction = Math.Sign(from.x - approach.x);
            var next = approach + new IntVector2(direction,0);
            var offset = Vector2.right * direction * frame.physics.runSpeed;
            if (!KnownOpen(room, next, seen, view) || !KnownFloor(room, next, seen, view) ||
                !KnownOpen(room, room.GetTilePosition(actor.mainBodyChunk.pos + offset), seen, view) ||
                !KnownOpen(room, room.GetTilePosition(actor.bodyChunks[1].pos + offset), seen, view))
            {
                Replan("corridor_takeoff_approach_obstructed", actor, frame, room, seen, view, frame.physics);
                return new Command();
            }
            standingTick = -1;
            receipt.phase = "aligning_corridor_takeoff";
            return new Command { x = direction };
        }

        private Command StandForJump(Player actor, Observation frame, Room room, HashSet<IntVector2> seen, Rect view, IntVector2 from)
        {
            if (standingTick < 0) standingTick = frame.tick;
            var head = actor.bodyChunks[1].pos + Vector2.up * frame.physics.bodyLength;
            if (!KnownOpen(room, room.GetTilePosition(head), seen, view))
            { End("blocked", "ordinary_jump_requires_standing", frame.tick); return new Command(); }
            float span = frame.physics.bodyLength + frame.physics.headRadius + frame.physics.rearRadius;
            if (frame.tick - standingTick > span * 2f / frame.physics.runSpeed + SettleFrames)
            { End("blocked", "native_standing_unconfirmed", frame.tick); return new Command(); }
            receipt.phase = "standing_for_jump";
            int x = frame.grounded && SlopeLanding(actor, room, from, TakeoffTolerance(frame.physics)) &&
                AtTakeoff(actor, frame, room, from, "floor") ? 0 :
                Steer(actor, room.MiddleOfTile(from).x, false, TakeoffTolerance(frame.physics));
            var offset = Vector2.right * x * frame.physics.runSpeed;
            var nextRear = room.GetTilePosition(actor.bodyChunks[1].pos + offset);
            var foot = nextRear + new IntVector2(0, -1);
            bool supported = KnownTile(room, foot, seen, view) && NativeMovement.Floor(room, foot) ||
                KnownTile(room, nextRear, seen, view) && NativeMovement.FloorSlope(room, nextRear);
            if (!supported ||
                !KnownOpen(room, room.GetTilePosition(actor.mainBodyChunk.pos + offset), seen, view) ||
                !KnownOpen(room, nextRear, seen, view)) x = 0;
            return new Command { x = x, y = 1 };
        }

        private int InwardX(PrimitiveStep step, int fallback)
        {
            if (step.inward != null && step.inward.Length == 2) return step.inward[0];
            if (receipt.stepIndex + 1 < plan.steps.Length)
            {
                var next = plan.steps[receipt.stepIndex + 1];
                if (next.kind == "EnterPipe" && next.inward != null) return next.inward[0];
                if (ValidStep(next) && next.kind == "CrawlCorridor") return Math.Sign(next.landingTile[0] - next.takeoffTile[0]);
            }
            return fallback;
        }
        private bool CorridorLanding(Player actor, Observation frame, Room room, PrimitiveStep step)
        {
            if (!NarrowLanding(step) || !CorridorPose(frame)) return false;
            var at = room.GetTilePosition(actor.mainBodyChunk.pos);
            var tile = new IntVector2(step.landingTile[0], step.landingTile[1]);
            if (at != tile || !BodyNear(actor, frame, room, tile, step.toSupport, LandingTolerance(frame.physics))) return false;
            var delta = actor.mainBodyChunk.pos - actor.bodyChunks[1].pos;
            var axis = CaptureAxis(step);
            // Capture is led by the head; the connected rear must follow behind,
            // not already occupy the far side of a supposedly inward transfer.
            return Vector2.Dot(delta, axis) >= -actor.bodyChunks[1].rad;
        }
    }
}
