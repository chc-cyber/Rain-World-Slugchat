using System.Collections.Generic;
namespace Slugchat
{
    public sealed class NavigationDebugPath
    {
        public string finish, evidence;
        public bool fromFoot;
        public int[][] tiles;
        public int[] tunnelEdges, relayEdges, breakEdges;

        internal static DebugRoute FromPrimitive(PrimitivePlan plan, NavigationTarget target, string source)
        {
            var steps = plan.steps ?? new PrimitiveStep[0];
            var segments = new DebugRouteSegment[steps.Length];
            for (int i = 0; i < steps.Length; i++)
                segments[i] = new DebugRouteSegment { kind = steps[i].kind, points = new[] {
                    Point(steps[i].takeoffTile), Point(steps[i].landingTile) } };
            bool frontier = plan.reason == "observed_frontier" || plan.status == "frontier";
            return new DebugRoute { source = frontier ? "frontier" : source,
                label = frontier ? "observed_frontier" : source == "retreat" ? "L0 retreat" : "navigation",
                target = target == null ? null : target.id ?? target.kind,
                destination = steps.Length > 0 ? Point(steps[steps.Length - 1].landingTile) :
                    target == null ? null : Point(new[] { target.x, target.y }), segments = segments };
        }

        private static DebugRoutePoint Point(int[] tile)
        { return new DebugRoutePoint { x = tile[0] * 20f + 10f, y = tile[1] * 20f + 10f }; }
    }
    internal sealed partial class RoomTravel
    {
        private NavigationDebugPath Trace(PrimitivePlan plan)
        {
            if (plan == null || plan.steps == null) return null;
            var cells = new List<int[]> { new[] { start.x, start.y } };
            var tunnels = new List<int>();
            var air = new List<int>();
            foreach (var step in plan.steps)
            {
                if (step.kind == "EnterPipe") tunnels.Add(cells.Count - 1);
                else if (step.kind == "JumpTo" || step.kind == "PounceTo" || step.kind == "DropFromBeam") air.Add(cells.Count - 1);
                cells.Add(step.landingTile);
            }
            return new NavigationDebugPath { finish = plan.status == "complete" ? "goal_tile" : "frontier", evidence = "primitive_graph", tiles = cells.ToArray(), tunnelEdges = tunnels.ToArray(), relayEdges = air.ToArray() };
        }
    }
}
