using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Slugchat
{
    public sealed class DebugRoutePoint
    {
        public float x, y;
    }

    public sealed class DebugRouteSegment
    {
        public string kind;
        public DebugRoutePoint[] points;
    }

    public sealed class DebugRoute
    {
        public string target, label;
        public string source;
        public int stepIndex;
        public DebugRouteSegment[] segments;
        public DebugRoutePoint destination;

        internal bool ValidFor(Observation state)
        {
            if (state.status != "ready" || state.room != state.viewRoom ||
                !state.viewLeft.HasValue || !state.viewRight.HasValue ||
                !state.viewBottom.HasValue || !state.viewTop.HasValue ||
                !ValidLabel(label) || target != null && !ValidLabel(target) ||
                segments == null || segments.Length > 192)
                return false;
            if (destination != null && !OnScreen(destination, state)) return false;
            int points = 0;
            foreach (var segment in segments)
            {
                if (segment == null ||
                    segment.kind != "native" && segment.kind != "planned" && segment.kind != "tunnel" ||
                    segment.points == null || segment.points.Length < 2 || segment.points.Length > 193)
                    return false;
                points += segment.points.Length;
                if (points > 384) return false;
                foreach (var point in segment.points)
                    if (!OnScreen(point, state)) return false;
            }
            return true;
        }

        private static bool ValidLabel(string value)
        {
            return !String.IsNullOrWhiteSpace(value) && value.Length <= 96 &&
                !Array.Exists(value.ToCharArray(), Char.IsControl);
        }

        private static bool OnScreen(DebugRoutePoint point, Observation state)
        {
            return point != null && point.x >= state.viewLeft.Value && point.x <= state.viewRight.Value &&
                point.y >= state.viewBottom.Value && point.y <= state.viewTop.Value;
        }
    }

    internal sealed class DebugDecision
    {
        internal long id, epoch, tick;
        internal string room, summary;
        internal Command input;
        internal DebugRoute route;
        internal bool applied, ended;
        internal bool nativePlan;
    }

    internal sealed class DebugAgent
    {
        internal string id;
        internal long lastSeen;
        internal DebugDecision decision;
    }

    internal sealed partial class Control
    {
        internal bool TraceDecisions { get; set; }
        internal bool TraceRoutes { get; set; }
        private DebugDecision debugDecision;
        private PrimitivePlan debugPrimitivePlan;
        private DebugDecision debugPrimitiveDecision;
        private static readonly DebugAgent[] noDebugAgents = new DebugAgent[0];
        private readonly SortedDictionary<string, DebugAgent> debugAgents = new SortedDictionary<string, DebugAgent>(StringComparer.Ordinal);
        internal DebugDecision LatestDecision { get { lock (gate) return debugDecision; } }

        internal Observation ReadDebugState(out DebugDecision decision, out DebugAgent[] agents)
        {
            lock (gate)
            {
                var connected = new List<DebugAgent>();
                long expiration = Stopwatch.GetTimestamp() - 8 * Stopwatch.Frequency;
                foreach (var agent in debugAgents.Values)
                    if (agent.lastSeen >= expiration) connected.Add(agent);
                decision = ReadPrimitiveDebug() ?? debugDecision;
                agents = connected.Count == 0 ? noDebugAgents : connected.ToArray();
                return latest;
            }
        }

        private DebugDecision ReadPrimitiveDebug()
        {
            // Chat also reads this method. Disabled route tracing must not read/copy a plan or receipt.
            if (!TraceRoutes || latest == null || !latest.debugRouteEnabled) return null;
            PrimitivePlan plan; int index; string source; bool retreat;
            if (!primitiveExecutor.TryReadPlan(out plan, out index, out source, out retreat)) return null;
            var receipt = primitiveExecutor.Read();
            if (receipt == null || receipt.room != latest.room || receipt.slot != latest.slot ||
                receipt.epoch != latest.epoch || receipt.storySession != latest.storySession ||
                receipt.generation != latest.dangerGeneration || receipt.actionRevision != latest.actionRevision) return null;
            if (!ReferenceEquals(plan, debugPrimitivePlan) || debugPrimitiveDecision == null || debugPrimitiveDecision.id != receipt.id)
            {
                debugPrimitivePlan = plan;
                debugPrimitiveDecision = new DebugDecision { nativePlan = true,
                    route = NavigationDebugPath.FromPrimitive(plan, receipt.target, retreat ? "retreat" : source) };
            }
            var result = debugPrimitiveDecision;
            result.id = receipt.id; result.room = receipt.room; result.epoch = receipt.epoch;
            result.tick = latest.tick; result.applied = receipt.inputTick > 0; result.ended = false;
            result.route.stepIndex = index;
            result.input = consumed ?? Neutral;
            result.summary = result.route.label + " " + index + " " + receipt.kind;
            return result;
        }

        private DebugAgent UpdateDebugAgent(string id)
        {
            Guid session;
            if (!TraceDecisions || id == null || !Guid.TryParseExact(id, "N", out session)) return null;
            long now = Stopwatch.GetTimestamp();
            var expired = new List<string>();
            foreach (var agent in debugAgents.Values)
                if (now - agent.lastSeen > 8 * Stopwatch.Frequency) expired.Add(agent.id);
            foreach (string oldId in expired) debugAgents.Remove(oldId);
            DebugAgent connected;
            if (!debugAgents.TryGetValue(id, out connected))
            {
                connected = new DebugAgent { id = id };
                debugAgents.Add(id, connected);
            }
            connected.lastSeen = now;
            return connected;
        }
    }
}
