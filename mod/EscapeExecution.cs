using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    public sealed partial class Plugin
    {
        private EscapeRun escapeRun { get { return CurrentRole.escape; } }

        private static bool EscapeSupported(Observation s)
        {
            return NativeMovement.EscapeSupported(s);
        }

        private static bool ShelterEscapeSupported(Observation s)
        {
            return EscapeSupported(s);
        }

        private bool UpdateEscape(Observation frame, EscapeRun run, Danger danger, bool authorized, Room current,
            HashSet<IntVector2> seen, bool returningToShelter = false, Control driver = null)
        {
            bool pipe = false;
            PrimitiveNavigationReceipt receipt = null;
            if (authorized && run.Active && driver != null)
            {
                pipe = driver.BeginEscapeHandoff(frame);
                receipt = driver.ReadPrimitiveNavigation(frame);
                run.History.Returning(frame, receipt, run.Threat);
                run.ObserveExitEntry(frame, receipt);
            }
            var timing = default(RetreatWindow);
            Observation previous = null;
            if (authorized && !pipe && frame.status == "ready" && current != null &&
                (run.Active || danger != null || frame.routeThreats != null && frame.routeThreats.Count > 0))
            {
                previous = driver == null ? null : driver.LastPublished;
                run.Previous = RetreatSample.From(frame, previous);
                timing = RetreatWindow.Measure(frame, run.Previous, 0, current.VisualContact);
                if (timing.closing && !DangerLevels.IsEmergency(danger) && EscapeSupported(frame))
                    timing.step = PrimitivePlanner.LocalEscapeTicks(frame, current, seen,
                        current == viewRoom ? playerView : new Rect(), run.PlanContext(frame, current, null, null));
            }
            bool screened = EscapeScreened(frame, run, current, seen);
            bool shelter = returningToShelter && run.HasShelterSupport;
            bool active = run.Update(frame, danger, authorized, EscapeSupported(frame), screened,
                shelter && screened && RoomTravel.EscapeScreened(current, seen, current == viewRoom ? playerView : new Rect(),
                    EscapeRun.Point(run.Threat), RouteHazards.Foot(frame)), shelter && ShelterEscapeSupported(frame),
                authorized && VerifyLostThreatScreen(frame, danger, run, current, seen),
                secondaryClear: EscapeScreenedFromOthers(frame, run, current, seen), timing: timing, trustedPipe: pipe, segment: receipt,
                centersRecovered: receipt != null && run.CentersRecovered(frame, previous, receipt, current,
                    seen, current == viewRoom ? playerView : new Rect()),
                yieldMovement: driver == null ? (Func<bool>)null : () => driver.YieldRetreat(frame, run),
                passiveGuard: driver != null && EscapeRun.NeedsPassiveGuard(frame, danger) && driver.IsExecutorWaiting(frame),
                counterUnarmed: driver != null && driver.CounterUnarmedThreat(frame, run.IgnoreCounterThroughTick),
                counterSafe: frame.encounterThreat != null && run.Threat != null &&
                    ItemId(frame.encounterThreat) == run.Threat.creatureId &&
                    (frame.encounterThreat.dead || !frame.encounterThreat.Consious));
            frame.defenseActive = active;
            return active;
        }

        private bool EscapeScreened(Observation s, EscapeRun run, Room current,
            HashSet<IntVector2> seen)
        {
            if (!run.Active || !run.HasVerifiedSupport || current == null) return false;
            var view = current == viewRoom ? playerView : new Rect();
            return RoomTravel.EscapeScreened(current, seen, view, EscapeRun.Point(run.Threat), RouteHazards.Head(s));
        }

        private bool EscapeScreenedFromOthers(Observation frame, EscapeRun run, Room current, HashSet<IntVector2> seen)
        {
            if (!run.Active || frame.routeThreats == null || current == null) return true;
            var view = current == viewRoom ? playerView : new Rect();
            var head = RouteHazards.Head(frame);
            var foot = RouteHazards.Foot(frame);
            foreach (var threat in frame.routeThreats)
                if (threat.id != run.Threat.creatureId &&
                    Math.Min((head - threat.position).sqrMagnitude, (foot - threat.position).sqrMagnitude) < 150f * 150f &&
                    (!RoomTravel.EscapeScreened(current, seen, view, threat.position, head) ||
                    !RoomTravel.EscapeScreened(current, seen, view, threat.position, foot))) return false;
            return true;
        }

        private bool VerifyLostThreatScreen(Observation s, Danger observed, EscapeRun run, Room current,
            HashSet<IntVector2> seen)
        {
            var head = new Vector2(s.x, s.y);
            var foot = new Vector2(s.footX, s.footY);
            if (current == null || current != viewRoom || !playerView.Contains(head) || !playerView.Contains(foot) ||
                !run.CanSettleAfterLoss(s, observed)) return false;
            var lastPosition = EscapeRun.Point(run.Threat);
            return RoomTravel.EscapeScreened(current, seen, playerView, lastPosition, head) &&
                RoomTravel.EscapeScreened(current, seen, playerView, lastPosition, foot);
        }

        private bool ContinueEscape(Observation s, EscapeRun run, Room current, HashSet<IntVector2> seen,
            ShelterReturnHint shelter = null, Danger observed = null, Control routeControl = null)
        {
            if (routeControl == null || !run.Active) return false;
            bool trustedPipe = routeControl.BeginEscapeHandoff(s);
            var receipt = routeControl.ReadPrimitiveNavigation(s);
            run.ObserveNavigation(s, receipt);
            if (!run.Active)
            {
                s.defenseActive = false;
                s.danger = observed;
                run.Publish(s, null, null);
                return false;
            }
            s.nativeEscapeRun = run;
            s.retreatPickupEnabled = routeControl.RetreatPickupEnabled(s);
            string bias = routeControl.RetreatBias(s);
            s.nativeDefensePlan = run.PlanContext(s, current, shelter, bias,
                bias == "stay_near_ally" && s.combat != null && s.combat.partnerHeld == true &&
                routeControl.ExplicitRescueEnabled(s),
                neighborPenalty: mark =>
                {
                    var memory = CurrentRole.memory;
                    var dest = memory == null ? null : memory.DestinationRoom(s.room, mark.tileX, mark.tileY);
                    return dest == null ? 0f : CurrentRole.roomHazards.Penalty(dest, s.tick);
                },
                originRoomSafe: origin => !CurrentRole.roomHazards.HasRecent(origin, s.tick));
            s.nativeShelterReturn = shelter;
            s.nativeEscapeStartedTick = run.StartedTick;
            if (trustedPipe)
            {
                run.Publish(s, "executing", "waiting_for_pipe_handoff");
                return true;
            }
            if (run.Guarding || run.HoldValid && !DangerLevels.IsEmergency(observed) &&
                (observed == null || !observed.beamExitBlocked && !observed.blocksRoute) &&
                RetreatWindow.Stable(s, EscapeSupported(s)))
            {
                s.navigation = "danger_hold";
                run.Publish(s, run.Guarding ? "guard" : "verifying", "safe_hold");
                return true;
            }
            if (!DangerLevels.IsEmergency(s.danger) && !run.Committed && run.HasVerifiedSupport &&
                run.CanSettle(s, EscapeSupported(s), EscapeScreened(s, run, current, seen)))
            {
                run.Publish(s, "verifying", "waiting_for_supported_separation");
                return true;
            }
            if (run.NavigationFailure != null)
            {
                run.Publish(s, "blocked", run.NavigationFailure);
                return false;
            }
            s.nativeDefenseRequestedTick = run.RequestNavigation(s);
            routeControl.SetNativeNavigation(s, new NavigationTarget { kind = "retreat", room = s.room, stability = .6f },
                "defense", true);
            s.navigation = "danger_retreat";
            var wait = run.NavigationWaitPhase;
            run.Publish(s, wait != null ? "verifying" : "executing", wait ?? "following_primitive_plan");
            return true;
        }
    }
}
