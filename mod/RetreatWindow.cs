using System;
using UnityEngine;

namespace Slugchat
{
    public sealed partial class Observation
    {
        internal bool settledStand;
    }

    // Do not retain a chain of previous observations through nativeDefensePlan.
    internal struct RetreatSample
    {
        internal Vector2 head, foot;
        internal System.Collections.Generic.List<RouteThreat> threats;
        internal bool available, adjacent;

        internal static RetreatSample From(Observation s, Observation previous)
        {
            s.settledStand = false;
            var sample = new RetreatSample { available = previous != null };
            if (previous == null || previous.tick + 1 != s.tick || previous.room != s.room ||
                previous.slot != s.slot || previous.epoch != s.epoch || previous.status != "ready" ||
                previous.storySession != s.storySession || previous.sandboxSessionId != s.sandboxSessionId) return sample;
            sample.adjacent = true;
            sample.head = RouteHazards.Head(previous);
            sample.foot = RouteHazards.Foot(previous);
            sample.threats = previous.routeThreats;
            // Stand applies downward force even at rest. Require consecutive actual rear contacts.
            s.settledStand = s.bodyMode == "Stand" && previous.bodyMode == "Stand" &&
                s.footContactY < 0 && previous.footContactY < 0 &&
                (sample.head - RouteHazards.Head(s)).sqrMagnitude <= .01f &&
                (sample.foot - RouteHazards.Foot(s)).sqrMagnitude <= .01f;
            return sample;
        }
    }

    // One physical escape step, independent of graph weights and the remaining route.
    internal struct RetreatWindow
    {
        internal int step;
        internal float? contact;
        internal RouteThreat? source;
        internal float exposure;
        internal bool near, closing;
        internal float? Margin { get { return step > 0 ? contact - step : null; } }
        internal bool Urgent { get { return near || Margin <= 0f; } }
        internal bool CanConfirm { get { return !near && (!Margin.HasValue || Margin >= 1f); } }

        internal static bool Stable(Observation s, bool supported)
        {
            bool planted = supported && s.settledStand && s.grounded && s.status == "ready" && !s.carried &&
                !s.breathSurfacing && s.submersion <= .12f;
            return (planted || NativeMovement.DryStableSupport(s, supported)) && s.animation != "GetUpOnBeam" &&
                s.animation != "GetUpToBeamTip" && !s.breathControl;
        }

        internal static RetreatWindow Measure(Observation s, RetreatSample previous, int ticks,
            Func<Vector2, Vector2, bool> clear)
        {
            var result = new RetreatWindow { step = ticks };
            bool found = false;
            var d = s.danger;
            if (s.routeThreats != null)
                foreach (var t in s.routeThreats)
                {
                    bool primary = d != null && t.id == d.creatureId;
                    found |= primary;
                    result.Sample(s, previous, t, primary ? d : null, clear);
                }
            if (!found && d != null && d.visible)
                result.Sample(s, previous, new RouteThreat(d.creatureId, EscapeRun.Point(d), Vector2.zero), d, clear);
            return result;
        }

        private void Sample(Observation s, RetreatSample previous, RouteThreat t, Danger d, Func<Vector2, Vector2, bool> clear)
        {
            Vector2? old = null;
            if (previous.adjacent && previous.threats != null)
                foreach (var other in previous.threats)
                    if (other.id == t.id) { old = other.position; break; }
            for (int i = 0; i < 2; i++)
            {
                var point = i == 0 ? RouteHazards.Head(s) : RouteHazards.Foot(s);
                if (!clear(point, t.position)) continue;
                var delta = point - t.position;
                float distance = delta.magnitude;
                if (distance <= 27f) { near = true; contact = 0f; source = t; continue; }
                float speed = 0f;
                if (old.HasValue)
                {
                    var before = i == 0 ? previous.head : previous.foot;
                    speed = Math.Min(Vector2.Dot(t.velocity, delta) / distance, Vector2.Distance(before, old.Value) - distance);
                }
                else if (!previous.available && d != null && d.visible)
                    speed = Math.Min(d.approach, d.witnessedApproach);
                if (speed <= 0f) continue;
                closing = true;
                float time = (distance - 27f) / speed;
                if (!contact.HasValue || time < contact) { contact = time; source = t; }
                exposure = Math.Max(exposure, Math.Min(distance, speed * step));
            }
        }
    }
}
