using RWCustom;
namespace Slugchat
{
    internal sealed class NativeSegmentBudget
    {
        internal int queriesLeft = 2;
    }
    internal sealed partial class RoomTravel
    {
        internal NativeSegmentHint QueryNativeSegment(IntVector2 goal, NativeSegmentBudget budget)
        {
            // A supplied observation batch already owns the single-source
            // search. Reading further cached paths spends no search slice.
            if (navigation == null && budget != null && budget.queriesLeft <= 0) return new NativeSegmentHint { status = "insufficient", reason = "pending" };
            if (navigation == null && budget != null) budget.queriesLeft--;
            return Segment(Query(goal));
        }
        private NativeSegmentHint Segment(PrimitivePlan plan)
        {
            var hint = new NativeSegmentHint { status = plan.status == "complete" ? "direct" : plan.status == "frontier" ? "relay" : "insufficient", reason = plan.reason, cost = plan.cost, debugRoute = Trace(plan) };
            if (plan.steps.Length == 0) return hint;
            var edge = plan.steps[0];
            hint.firstAction = edge.kind;
            hint.from = edge.takeoffTile;
            hint.to = edge.landingTile;
            hint.fromSupport = edge.takeoffTile;
            hint.toSupport = edge.landingTile;
            hint.completion = edge.kind == "EnterPipe" ? "tunnel_arrival" : edge.toSupport == "floor" ? "floor_contact" : "support_contact";
            if (edge.kind == "EnterPipe")
            {
                hint.via = edge.takeoffTile;
                hint.arrival = edge.landingTile;
            }
            return hint;
        }
    }
}
