namespace Slugchat
{
    internal static partial class PrimitivePlanner
    {
        internal sealed partial class Session
        {
            internal bool checkRetreatFirstStep;

            internal bool FirstStepAllowed(PrimitiveNode node, PrimitiveEdge edge)
            {
                return !checkRetreatFirstStep || !node.Equals(start) || FirstStepClear(edge.step);
            }

            internal bool FirstStepClear(PrimitiveStep step)
            {
                // The soft cost snapshot can span ticks. Re-read the latest body,
                // view and hostiles both on expansion and before publishing a slice.
                if (!checkRetreatFirstStep || latest.routeThreats == null || latest.routeThreats.Count == 0)
                    return true;
                var route = RouteHazards.PrimitiveRoute(latest, step, true);
                bool clear = RouteHazards.FindObserved(route, latest, room, view, true) == null;
#if SLUGCHAT_QA
                QaRetreatRisk.Record(latest, step, clear, room, view);
#endif
                return clear;
            }
        }
    }
}
