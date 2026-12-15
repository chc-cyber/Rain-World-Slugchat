using System;
using System.Collections.Generic;
using RWCustom;
using Metric = Slugchat.FrameProfile.NavCount;
using UnityEngine;

namespace Slugchat
{
    public sealed partial class Observation
    {
        // Capture the values used by edge scoring. No mutable actor or tick
        // object should advance the search's reference position during a pause.
        internal Observation SearchSnapshot()
        {
            var copy = (Observation)MemberwiseClone();
            if (danger != null) copy.danger = danger.SearchSnapshot();
            if (routeThreats != null) copy.routeThreats = new List<RouteThreat>(routeThreats);
            return copy;
        }
    }

    internal static partial class PrimitivePlanner
    {
        internal sealed partial class Session
        {
            private const float RepriceDistance = 30f;
            // Equivalent to closing 30 px at the base distance weight in ThreatCost.
            private const float MaterialIncrease = RepriceDistance * .15f;
            internal bool obsolete;
            private bool reviewRisk, repriced;
            internal static long riskRestarts;

            // A track's hypotheses only decay or disappear until a new sighting.
            // Rebuilding the observation DTO each tick does not constitute new evidence.
            private static bool NewMemory(Observation a, Observation b)
            {
                var now = b.threatMemory;
                if (now == null || now.room != b.room || now.untilTick < b.tick) return false;
                var old = a.threatMemory;
                if (old != null && (old.room != a.room || old.untilTick < a.tick)) old = null;
                if (now.latestEmergence > (old == null ? 0 : old.latestEmergence)) return true;
                if (now.threats == null) return false;
                foreach (var track in now.threats)
                {
                    bool known = false;
                    if (old != null && old.threats != null)
                        foreach (var seen in old.threats)
                            if (seen.creatureId == track.creatureId && seen.lastSeenTick == track.lastSeenTick)
                            { known = true; break; }
                    if (!known) return true;
                }
                return false;
            }

            private static bool Significant(Observation a, Observation b)
            {
                if (NewMemory(a, b)) return true;
                var old = a.danger;
                var now = b.danger;
                if ((old == null) != (now == null)) return true;
                if (old != null && (old.visible != now.visible || old.creatureId != now.creatureId ||
                    new Vector2(old.x - now.x, old.y - now.y).sqrMagnitude >= RepriceDistance * RepriceDistance))
                    return true;
                var previous = a.routeThreats;
                var current = b.routeThreats;
                if (previous == null || current == null) return previous != current;
                if (previous.Count != current.Count) return true;
                foreach (var before in previous)
                {
                    bool found = false;
                    foreach (var after in current)
                    {
                        if (before.id != after.id) continue;
                        if ((before.position - after.position).sqrMagnitude >= RepriceDistance * RepriceDistance)
                            return true;
                        found = true;
                        break;
                    }
                    if (!found) return true;
                }
                return false;
            }

            // Check only the chosen unmerged path. A distant moving creature
            // must not restart an otherwise ready search. Live input safety
            // remains independent of this scoring threshold.
            internal bool NeedsFreshSearch(PrimitiveNode end)
            {
                if (obsolete) return true;
                if (ReferenceEquals(state, latest) && ReferenceEquals(latestDefense, defense)) return false;
                Dictionary<IntVector2, float> current = null;
                bool increased = false;
                for (var node = end; !node.Equals(start); node = parents[node])
                {
                    var parent = parents[node];
                    var step = incoming[node];
                    List<PrimitiveEdge> outgoing;
                    PrimitiveEdge edge = null;
                    if (grid.edges.TryGetValue(parent, out outgoing))
                        foreach (var candidate in outgoing)
                            if (ReferenceEquals(candidate.step, step)) { edge = candidate; break; }
                    if (edge == null) return Invalidate(batch ? Metric.BatchMissingEdge : Metric.ActiveMissingEdge);
                    if (!UsableEdge(parent, edge, true))
                        return Invalidate(batch ? Metric.BatchDisallowed : Metric.ActiveDisallowed);
                    // Finish every hard check even when this path qualifies for repricing.
                    if (!reviewRisk || increased) continue;
                    if (current == null) current = new Dictionary<IntVector2, float>(TileComparer.Instance);
                    float before = EdgeThreatCost(state, grid, parent.tile, edge, defense, threatCosts);
                    float after = EdgeThreatCost(latest, grid, parent.tile, edge, defense == null ? null : latestDefense, current);
                    increased = after - before >= MaterialIncrease;
                }
                if (increased)
                {
                    repriced = true;
                    return Invalidate(batch ? Metric.BatchRiskCost : Metric.ActiveRiskCost);
                }
                return false;
            }

            private bool Invalidate(Metric cause)
            {
                FrameProfile.Count(state.slot, cause);
                riskRestarts++;
                obsolete = paused = incomplete = true;
                return true;
            }
        }
    }
}
