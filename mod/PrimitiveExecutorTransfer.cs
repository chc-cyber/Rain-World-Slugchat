using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal sealed partial class PrimitiveExecutor
    {
        private bool MatchesEntry(Passage entry, PrimitiveStep step)
        {
            return entry != null && entry.room == receipt.room && entry.tick >= stepTick && !entry.carried &&
                entry.action == receipt.id && entry.tileX == step.takeoffTile[0] && entry.tileY == step.takeoffTile[1];
        }

        private bool AdoptEarlyPipeEntry(Observation frame, out Passage entry)
        {
            entry = null;
            if (!ValidStep(Step) || receipt.stepIndex + 1 >= plan.steps.Length) return false;
            var pending = plan.steps[receipt.stepIndex + 1];
            if (!ValidStep(pending) || pending.kind != "EnterPipe" || pending.inward == null || pending.inward.Length != 2 ||
                Math.Abs(pending.inward[0]) + Math.Abs(pending.inward[1]) != 1) return false;
            entry = EarlyPipeEntry(frame.ownTunnelEntry, pending, frame.tick, "tunnel") ? frame.ownTunnelEntry :
                EarlyPipeEntry(frame.ownEntry, pending, frame.tick, "exit") ? frame.ownEntry : null;
            if (entry == null) return false;
            // Native suction can begin during the approach primitive. Adopt
            // only its already-planned successor, before Publish clears a
            // scene change; this still requires the same applied action.
            receipt.stepIndex++;
            if (AtRetreatWeaponWaypoint) ResolveRetreatWeaponWaypoint(entry.tick, "retreat_weapon_pipe_committed");
            else ResetStep(entry.tick);
            receipt.kind = "EnterPipe"; receipt.phase = "in_pipe";
            pipeSuctionObserved = true;
            return true;
        }

        private bool EarlyPipeEntry(Passage entry, PrimitiveStep pending, long tick, string kind)
        {
            return MatchesEntry(entry, pending) && entry.tick <= tick && entry.kind == kind &&
                entry.inwardX == pending.inward[0] && entry.inwardY == pending.inward[1] &&
                entry.inputX * pending.inward[0] + entry.inputY * pending.inward[1] == 1;
        }

        internal bool ReconcileArrivalScope(Observation frame)
        {
            if (!Running || arrivalScopeAdopted || !EnteringPipe || receipt.entry == null || receipt.arrival == null ||
                receipt.arrival.id != receipt.entry.id || receipt.arrival.action != receipt.id || receipt.arrival.room != frame.room ||
                frame.slot != receipt.slot || frame.storySession != receipt.storySession) return false;
            observedSolids.Clear();
            lastSupport = null;
            floorContactTick = -1;
            bodySpanSince = -1;
            if (receipt.room != frame.room || receipt.epoch != frame.epoch)
            {
                if (SameTarget(frame.nativeNavigation, receipt.target))
                    frame.nativeNavigation = frame.nativeNavigation.WithoutAvoidEdges();
                receipt.target = receipt.target.WithoutAvoidEdges();
            }
            receipt.room = frame.room; receipt.epoch = frame.epoch;
            receipt.generation = frame.dangerGeneration; receipt.actionRevision = frame.actionRevision;
            receipt.inputTick = 0; arrivalScopeAdopted = true;
            // Keep EnterPipe authoritative through transition Publish. A local
            // tunnel resumes its remaining plan only after final scope adoption.
            if (!pipeContinuation)
            {
                ResetReplanStage();
                receipt.stepIndex++;
                ResetStep(frame.tick);
            }
            return true;
        }

        private bool TrySettle(Player actor, Observation frame, Room room, HashSet<IntVector2> seen, Rect view,
            PrimitiveStep step, bool afterFlight, bool dropLanded = false)
        {
            if ((!afterFlight || frame.tick > launchTick) && (receipt.inputTick > 0 || SurfaceStep(step)) &&
                (Continuous(step) && Passed(actor, frame, room, step) || TransferReady(actor, frame, room, step)))
            {
                Advance(frame.tick);
                return true;
            }
            bool supported = AtLanding(actor, frame, room, step) || dropLanded && NativeMovement.BodyStill(actor, frame) ||
                pipeContinuation && receipt.stepIndex + 1 == plan.steps.Length && step.kind == "CrawlCorridor" &&
                step.toSupport == "floor" && !ShaftExitPending(actor, frame, room, step) &&
                NativeMovement.CorridorStableSupport(actor, frame, room, p => KnownTile(room, p, seen, view)) &&
                AtLanding(actor, frame, room, new IntVector2(step.landingTile[0], step.landingTile[1]), "corridor");
            supported = supported && (!afterFlight || frame.tick > launchTick);
            settled = supported ? settled + 1 : 0;
            if (settled == 0) return false;
            receipt.phase = "settling";
            if (settled >= SettleFrames && receipt.inputTick > 0)
            {
                Advance(frame.tick);
            }
            return true;
        }

        private bool NextClimbsFrom(IntVector2 tile, string support)
        {
            if (receipt.stepIndex + 1 >= plan.steps.Length) return false;
            var next = plan.steps[receipt.stepIndex + 1];
            return ValidStep(next) && next.kind == "ClimbBeam" && BeamSupport(next.fromSupport) &&
                (support == "horizontalBeam") == (next.fromSupport == "horizontalBeam") &&
                next.takeoffTile[0] == tile.x && next.takeoffTile[1] == tile.y;
        }

        private bool OwnedEgress
        {
            get { return pipeContinuation && arrivalScopeAdopted && receipt.arrival != null &&
                receipt.arrival.action == receipt.id && receipt.arrival.room == receipt.room; }
        }

        private bool TryAdoptNativeSupportAndReplan(Player actor, Observation frame, Room room, HashSet<IntVector2> seen, Rect view)
        {
            var step = Step;
            if (!ValidStep(step) || step.kind == "EnterPipe" || step.kind == "PounceTo" || ShaftExitPending(actor, frame, room, step)) return false;
            if (step.kind == "Walk" && walkLandingDeadline >= 0 && frame.grounded)
            {
                Replan("native_support_changed", actor, frame, room, seen, view, frame.physics);
                return true;
            }
            string support = TargetSupport(frame);
            bool changed = lastSupport != support;
            lastSupport = support;
            var at = room.GetTilePosition(support == "floor" ? FloorAnchor(actor, room) : BodyAnchor(actor, frame, support));
            if (!Supported(actor, frame, room, at, support) || BodySpaceFailure(actor, frame, room, seen, view) != null) return false;
            var end = new IntVector2(step.landingTile[0], step.landingTile[1]);
            if (EnteringBeamCorridor(actor, frame, room, step, end) && KnownOpen(room, end, seen, view)) return false;
            // At a low entrance the head can be inside while the rear still
            // touches the floor outside. The jump owns this handoff.
            if (step.kind == "JumpTo" && launched && step.toSupport == "corridor" &&
                receipt.stepIndex + 1 < plan.steps.Length && KnownOpen(room, end, seen, view))
            {
                var next = plan.steps[receipt.stepIndex + 1];
                // A one-cell throat goes straight to EnterPipe. The head
                // already rests inside the planned lip while the rear can
                // still be below it. Do not steer back to the launch floor.
                if (ValidStep(next) && next.kind == "EnterPipe" && receipt.inputTick > 0 &&
                    room.GetTilePosition(actor.mainBodyChunk.pos) == end &&
                    KnownOpen(room, new IntVector2(next.takeoffTile[0], next.takeoffTile[1]), seen, view) &&
                    TransferReady(actor, frame, room, step)) return false;
                if (ValidStep(next) && next.kind == "CrawlCorridor" &&
                    next.takeoffTile[0] == end.x && next.takeoffTile[1] == end.y &&
                    (room.GetTilePosition(actor.mainBodyChunk.pos) == end ||
                     CaptureObserved(actor, frame, room, step, seen, view)))
                    return false;
            }
            if (pipeContinuation && step.kind == "DropFromBeam" && detached && NarrowSource(step) && support == "floor" &&
                end.y < step.takeoffTile[1] && at.y == step.takeoffTile[1] && Math.Abs(at.x - step.takeoffTile[0]) <= 1)
                return false; // The tail may still touch the departure lip before reaching the landing row.
            if (DownToPole(step) && (corridorGrabTick >= 0 && frame.grounded ||
                NativeMovement.OnVerticalBeam(frame) && OnTargetPole(actor, room, seen, view, end))) return false;
            // A planned capture/landing is consumed normally. Only an unexpected
            // real support changes the start of the same target and action.
            if (support == step.toSupport && BodyNear(actor, frame, room, end, support, LandingTolerance(frame.physics))) return false;
            if (launched && NativeMovement.OnVerticalBeam(frame) && LeavingSourcePole(actor, room, step)) return false;
            if (launched && step.kind == "JumpTo" && support == "beam" && step.fromSupport == "floor" &&
                step.InferredLaunchMode() == "floor_raised_beam" && step.takeoffTile[0] == end.x &&
                OnTargetPole(actor, room, seen, view, end)) return false;
            // JumpTo can hand a native grip to the following climb before the
            // midpoint reaches the landing row. Keep the stricter settle test.
            if (launched && detached && step.kind == "JumpTo" && support == "beam" &&
                (step.toSupport == "beam" || step.toSupport == "verticalBeam") &&
                receipt.inputTick > 0 && NextClimbsFrom(end, step.toSupport) && CaptureObserved(actor, frame, room, step, seen, view) &&
                OnTargetPole(actor, room, seen, view, end)) return false;
            bool same = !detached && (support == step.fromSupport || BeamSupport(support) && BeamSupport(step.fromSupport));
            // Before launch the takeoff is the only expected floor for a jump.
            int lowestFloor = step.kind == "JumpTo" && !launched ? step.takeoffTile[1] : Math.Min(step.takeoffTile[1], end.y);
            bool lower = support == "floor" && (step.kind == "Walk" || step.kind == "JumpTo") &&
                at.y < lowestFloor && (at.x - step.takeoffTile[0]) * Math.Sign(end.x - step.takeoffTile[0]) > 0;
            var start = new IntVector2(step.takeoffTile[0], step.takeoffTile[1]);
            bool offDescent = receipt.phase == "descending_walk" && support == "floor" &&
                (at.x < Math.Min(start.x, end.x) || at.x > Math.Max(start.x, end.x) ||
                 at.y < end.y || at.y > start.y);
            // The jump branch owns a missed beam landing and its retry reason.
            if (launched && detached && step.kind == "JumpTo" && BeamSupport(step.toSupport) && support == "floor") return false;
            // Airborne Default already maps to "floor". A lower native
            // landing can therefore arrive without a support label change.
            bool missedLanding = launched && detached && frame.grounded && support == "floor" &&
                step.toSupport == "floor" && at.y < end.y && HasStepInput(frame.tick) &&
                (OwnedEgress && step.kind == "DropFromBeam" && NarrowSource(step) ||
                 step.kind == "JumpTo" && step.fromSupport == "floor" && (at.x - end.x) * Math.Sign(end.x - start.x) > 0) &&
                KnownFloor(room, at, seen, view) && ObservedGroundContact(actor, room, seen, view);
            if (!lower && !offDescent && !missedLanding && (!changed || same) || launched && !detached && support == "floor") return false;
            Replan("native_support_changed", actor, frame, room, seen, view, frame.physics);
            return true;
        }

        private bool TransferReady(Player actor, Observation frame, Room room, PrimitiveStep step)
        {
            if (receipt.stepIndex + 1 >= plan.steps.Length || ShaftExitPending(actor, frame, room, step)) return false;
            var next = plan.steps[receipt.stepIndex + 1];
            if (!ValidStep(next)) return false;
            var at = new IntVector2(next.takeoffTile[0], next.takeoffTile[1]);
            if (next.kind == "EnterPipe")
            {
                var end = new IntVector2(step.landingTile[0], step.landingTile[1]);
                bool narrow = next.inward != null && next.inward.Length == 2 &&
                    at == end + new IntVector2(next.inward[0], next.inward[1]) &&
                    (EnteringBeamCorridor(actor, frame, room, step, end) ||
                     launched && step.kind == "JumpTo" && step.toSupport == "corridor" &&
                     Math.Abs(next.inward[0]) == 1 && next.inward[1] == 0 &&
                     room.GetTilePosition(actor.mainBodyChunk.pos) == end &&
                     (actor.mainBodyChunk.pos.x - actor.bodyChunks[1].pos.x) * next.inward[0] > 0);
                return (narrow ? NearPipeMouth(actor, room.MiddleOfTile(at), frame.physics) :
                    BodyNear(actor, frame, room, at, "pipe", ApproachTolerance(frame.physics))) &&
                    Supported(actor, frame, room, at, TargetSupport(frame));
            }
            if (next.takeoffTile[0] != step.landingTile[0] || next.takeoffTile[1] != step.landingTile[1]) return false;
            if (next.kind == "PounceTo") return frame.grounded && PounceTakeoffAligned(frame, room, next, at);
            return next.kind == "JumpTo" ? AtTakeoff(actor, frame, room, at, next.fromSupport) :
                BodyNear(actor, frame, room, at, next.fromSupport, LandingTolerance(frame.physics)) &&
                Supported(actor, frame, room, at, next.fromSupport);
        }

        private static bool ShaftExitPending(Player actor, Observation frame, Room room, PrimitiveStep step)
        {
            if (step.kind != "CrawlCorridor" || step.toSupport != "floor" ||
                step.landingTile[0] != step.takeoffTile[0] || step.landingTile[1] <= step.takeoffTile[1]) return false;
            var below = new IntVector2(step.landingTile[0], step.landingTile[1] - 1);
            if (room.GetTile(below).Terrain != Room.Tile.TerrainType.Floor) return false;
            float top = (below.y + 1) * 20f;
            return actor.mainBodyChunk.pos.y - frame.physics.headRadius < top ||
                actor.bodyChunks[1].pos.y - frame.physics.rearRadius < top;
        }

        private Command NativeExitTail(Player actor, Observation frame, Room room, HashSet<IntVector2> seen, Rect view)
        {
            if (nativeExitCleared) return null;
            var arrival = receipt.arrival; var entry = receipt.entry;
            if (arrival == null || entry == null || arrival.action != receipt.id || entry.action != receipt.id ||
                arrival.id != entry.id || arrival.carried || frame.carried || arrival.room != frame.room ||
                actor.enteringShortCut.HasValue) return null;
            var mouth = new IntVector2(arrival.tileX, arrival.tileY);
            bool knownMouth = BodyValid(actor, frame.physics, room) && KnownOpen(room, mouth, seen, view) &&
                ObserveTile(room, mouth, seen, view) && room.GetTile(mouth).Terrain == Room.Tile.TerrainType.ShortcutEntrance;
            foreach (var neighbor in Custom.fourDirections)
                knownMouth &= ObserveTile(room, mouth + neighbor, seen, view);
            if (!knownMouth)
            { End("blocked", "native_exit_geometry_changed", frame.tick); return new Command(); }
            var direction = room.ShorcutEntranceHoleDirection(mouth);
            var back = mouth - direction;
            var head = room.GetTilePosition(actor.mainBodyChunk.pos);
            var rear = room.GetTilePosition(actor.bodyChunks[1].pos);
            if (Math.Abs(direction.x) + Math.Abs(direction.y) != 1 || !room.GetTile(back).Solid ||
                !KnownOpen(room, mouth + direction, seen, view) || !KnownOpen(room, head, seen, view) ||
                !KnownTile(room, rear, seen, view) || rear != back && !KnownOpen(room, rear, seen, view) ||
                room.GetTile(rear).wormGrass || room.GetTile(rear).AnyWater)
            { End("blocked", "native_exit_geometry_changed", frame.tick); return new Command(); }
            if (rear != back) { nativeExitCleared = true; return null; }
            return new Command { x = direction.x, y = direction.y };
        }

        private void LookAhead(Player actor, Observation frame, Room room, HashSet<IntVector2> seen, Rect view)
        {
            var current = Step;
            if (!ValidStep(current)) return;
            if (ShaftExitPending(actor, frame, room, current)) return;
            int limit = plan.steps.Length;
            if (HasPendingRetreatWeapon && plan.retreatWeaponStepCount >= 0)
                limit = Math.Min(limit, plan.retreatWeaponStepCount);
            int first = receipt.stepIndex;
            bool landed = (current.kind == "JumpTo" || current.kind == "DropFromBeam") && launched && detached &&
                frame.grounded && frame.tick > launchTick && receipt.inputTick > 0;
            if (landed)
            {
                first++;
                if (first >= limit || plan.steps[first].kind != "Walk" || current.toSupport != "floor" ||
                    plan.steps[first].takeoffTile[0] != current.landingTile[0] || plan.steps[first].takeoffTile[1] != current.landingTile[1]) return;
            }
            else if (!SurfaceStep(current)) return;
            var start = plan.steps[first];
            var from = room.MiddleOfTile(new IntVector2(start.takeoffTile[0], start.takeoffTile[1]));
            var oldEnd = room.MiddleOfTile(new IntVector2(current.landingTile[0], current.landingTile[1]));
            var axis = room.MiddleOfTile(new IntVector2(start.landingTile[0], start.landingTile[1])) - from;
            if (axis.sqrMagnitude == 0f || axis.x != 0f && axis.y != 0f) return;
            axis.Normalize();
            var anchor = BodyAnchor(actor, frame, start.toSupport);
            if (!landed && Vector2.Dot(anchor - oldEnd, axis) <= 0f) return;
            if (!landed && !Continuous(current) && TransferReady(actor, frame, room, current)) return;
            var liveTile = room.GetTilePosition(anchor);
            if (!BodyValid(actor, frame.physics, room) || !Supported(actor, frame, room, liveTile, start.toSupport)) return;
            int selected = receipt.stepIndex;
            PrimitiveStep previous = null;
            for (int i = first; i < limit; i++)
            {
                var candidate = plan.steps[i];
                if (!SurfaceStep(candidate) && previous != null &&
                    (candidate.kind == "JumpTo" || candidate.kind == "DropFromBeam" || candidate.kind == "PounceTo") &&
                    Vector2.Dot(anchor - room.MiddleOfTile(new IntVector2(previous.landingTile[0], previous.landingTile[1])), axis) > LandingTolerance(frame.physics) &&
                    !RequiredTakeoffReady(actor, frame, room, candidate))
                { Replan("required_takeoff_passed", actor, frame, room, seen, view, frame.physics, candidate); return; }
                if (!SurfaceStep(candidate) || candidate.kind != start.kind || candidate.toSupport != start.toSupport ||
                    previous != null && !SameRun(previous, candidate))
                    break;
                var a = room.MiddleOfTile(new IntVector2(candidate.takeoffTile[0], candidate.takeoffTile[1]));
                var b = room.MiddleOfTile(new IntVector2(candidate.landingTile[0], candidate.landingTile[1]));
                float along = Vector2.Dot(anchor - a, axis), length = Vector2.Distance(a, b);
                float across = Math.Abs((anchor.x - a.x) * axis.y - (anchor.y - a.y) * axis.x);
                float tolerance = LandingTolerance(frame.physics);
                if (along < 0f) break;
                if (landed && across > tolerance) return;
                var failure = SurfaceFailure(actor, frame, room, seen, view, candidate, landed);
                if (failure != null)
                {
                    if (selected == receipt.stepIndex) End("blocked", failure, frame.tick, candidate);
                    break;
                }
                if (along <= length + tolerance && across <= tolerance) selected = i;
                previous = candidate;
            }
            if (selected > receipt.stepIndex)
            { ConfirmReplanProgress(actor); receipt.stepIndex = selected; ResetStep(frame.tick); }
        }

        private static bool RequiredTakeoffReady(Player actor, Observation frame, Room room, PrimitiveStep step)
        {
            var tile = new IntVector2(step.takeoffTile[0], step.takeoffTile[1]);
            return step.kind == "PounceTo" ? frame.grounded && PounceTakeoffAligned(frame, room, step, tile) :
                AtTakeoff(actor, frame, room, tile, step.fromSupport);
        }

        private static bool SameRun(PrimitiveStep a, PrimitiveStep b)
        {
            int ax = a.landingTile[0] - a.takeoffTile[0], ay = a.landingTile[1] - a.takeoffTile[1];
            return a.landingTile[0] == b.takeoffTile[0] && a.landingTile[1] == b.takeoffTile[1] &&
                Math.Sign(ax) == Math.Sign(b.landingTile[0] - b.takeoffTile[0]) && Math.Sign(ay) == Math.Sign(b.landingTile[1] - b.takeoffTile[1]) &&
                (ax == 0 || ay == 0);
        }

        private bool CanHandoffAirbornePipe(Player actor, Observation frame, Room room, HashSet<IntVector2> seen, Rect view)
        {
            var step = Step;
            if (!launched || frame.grounded || receipt.inputTick == 0 || !ValidStep(step) ||
                step.kind != "JumpTo" || step.toSupport != "pipe" || receipt.stepIndex + 1 >= plan.steps.Length) return false;
            if (HasPendingRetreatWeapon && plan.retreatWeaponStepCount == receipt.stepIndex + 1) return false;
            var next = plan.steps[receipt.stepIndex + 1];
            if (!ValidStep(next) || next.kind != "EnterPipe" || next.takeoffTile[0] != step.landingTile[0] ||
                next.takeoffTile[1] != step.landingTile[1]) return false;
            var mouth = new IntVector2(next.takeoffTile[0], next.takeoffTile[1]);
            var headContact = actor.mainBodyChunk.ContactPoint;
            var rearContact = actor.bodyChunks[1].ContactPoint;
            return KnownOpen(room, mouth, seen, view) && headContact.x == 0 && rearContact.x == 0 &&
                headContact.y <= 0 && rearContact.y <= 0 && NearPipeMouth(actor, room.MiddleOfTile(mouth), frame.physics);
        }

        private void Advance(long tick, bool confirmedProgress = true)
        {
            if (confirmedProgress) ConfirmReplanProgress(controlledActor);
            if (receipt.stepIndex + 1 == plan.steps.Length && plan.status == "frontier")
            {
                var end = Step;
                if (!TrySpendReplan("observed_frontier", controlledActor, tick, end)) return;
                reachedFrontier = new IntVector2(end.landingTile[0], end.landingTile[1]);
                plan = null;
                receipt.stepIndex = 0;
                ResetStep(tick);
                receipt.phase = "frontier_replanning";
                return;
            }
            receipt.stepIndex++;
            if (AtRetreatWeaponWaypoint)
            {
                ResetStep(tick);
                retreatWeaponWaypointSupported = true;
                if (MovingThroughRetreatWeaponWaypoint) return;
                receipt.phase = "waiting_for_retreat_weapon_support";
                return;
            }
            if (receipt.stepIndex >= plan.steps.Length)
            {
                if (!pipeContinuation && ItemTarget)
                { receipt.stepIndex--; AwaitGrasp(tick); }
                else End("succeeded", pipeContinuation ? "native_pipe_settled" : "native_plan_completed", tick);
            }
            else ResetStep(tick);
        }

        private Command Continue(Player actor, Observation frame, Room room, HashSet<IntVector2> seen, Rect view, PrimitiveStep previous)
        {
            var next = Step;
            if (!Running || AtRetreatWeaponWaypoint && !MovingThroughRetreatWeaponWaypoint ||
                next == previous || !ValidStep(next)) return new Command();
            if (!PrimitiveRegistry.Supports(next.kind, frame, frame.physics, frame.heldItems) || !PrimitiveRegistry.ValidContext(next, frame.physics))
            { End("blocked", "primitive_precondition_changed", frame.tick); return new Command(); }
            receipt.kind = next.kind;
            return Execute(actor, frame, room, seen, view, next);
        }

        private bool Continuous(PrimitiveStep step)
        {
            if (receipt.stepIndex + 1 >= plan.steps.Length) return false;
            if (HasPendingRetreatWeapon && !FlatRetreatWeaponApproach &&
                plan.retreatWeaponStepCount == receipt.stepIndex + 1) return false;
            var next = plan.steps[receipt.stepIndex + 1];
            if (ValidStep(next) && step.kind == "CrawlCorridor" && next.kind == "EnterPipe" &&
                next.inward != null && next.inward.Length == 2 &&
                (Math.Abs(next.takeoffTile[0] - step.landingTile[0]) + Math.Abs(next.takeoffTile[1] - step.landingTile[1])) * 20f <=
                    plan.physics.bodyLength + Math.Max(plan.physics.headRadius, plan.physics.rearRadius))
                return Math.Sign(step.landingTile[0] - step.takeoffTile[0]) == next.inward[0] &&
                    Math.Sign(step.landingTile[1] - step.takeoffTile[1]) == next.inward[1];
            if (!ValidStep(next) || step.kind != next.kind ||
                step.kind != "Walk" && step.kind != "ClimbBeam" && step.kind != "CrawlCorridor") return false;
            int dx = step.landingTile[0] - step.takeoffTile[0], dy = step.landingTile[1] - step.takeoffTile[1];
            return next.takeoffTile[0] == step.landingTile[0] && next.takeoffTile[1] == step.landingTile[1] &&
                Math.Sign(next.landingTile[0] - next.takeoffTile[0]) == Math.Sign(dx) &&
                Math.Sign(next.landingTile[1] - next.takeoffTile[1]) == Math.Sign(dy);
        }

        private static bool Passed(Player actor, Observation frame, Room room, PrimitiveStep step)
        {
            var tile = new IntVector2(step.landingTile[0], step.landingTile[1]);
            var center = room.MiddleOfTile(tile);
            var head = actor.mainBodyChunk.pos; var rear = actor.bodyChunks[1].pos;
            if (!BodyNear(actor, frame, room, tile, step.toSupport, LandingTolerance(frame.physics)) || !Supported(actor, frame, room, tile, step.toSupport)) return false;
            int dx = Math.Sign(step.landingTile[0] - step.takeoffTile[0]);
            int dy = Math.Sign(step.landingTile[1] - step.takeoffTile[1]);
            float lead = Math.Max(frame.physics.headRadius, frame.physics.rearRadius) + frame.physics.bodyLength * .125f;
            return (dx == 0 || Math.Max((rear.x - center.x) * dx, (head.x - center.x) * dx) >= -lead) &&
                (dy == 0 || Math.Max((rear.y - center.y) * dy, (head.y - center.y) * dy) >= -lead);
        }

        private static NavigationTarget EgressTarget(Player actor, Room room)
        {
            var tile = room.GetTilePosition(actor.bodyChunks[1].pos);
            return new NavigationTarget { kind = "point", room = room.abstractRoom.name, x = tile.x, y = tile.y };
        }
    }
}
