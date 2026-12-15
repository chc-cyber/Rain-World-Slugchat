using System;
using System.Collections.Generic;
using RWCustom;
using Metric = Slugchat.FrameProfile.NavCount;
using UnityEngine;

namespace Slugchat
{
    internal static partial class PrimitivePlanner
    {
        internal static long searches, expandedNodes;
        // Exactly one observation and one edge policy own a session. Single-target
        // and batch plans run the same search, normalization and reconstruction.
        internal sealed partial class Session
        {
            internal readonly Observation state;
            internal Observation latest;
            internal readonly long version, edgeEpoch;
            internal bool incomplete;
            internal readonly PhysicsProfile physics;
            internal readonly Room room;
            internal readonly PrimitiveGrid grid;
            internal readonly PrimitiveNode start;
            internal readonly string errorStatus, errorReason;
            internal readonly bool batch, allowPipes;
            internal readonly Func<IntVector2, IntVector2, bool> allowed;
            internal readonly Func<IntVector2, int> extraCost;
            internal readonly DefensePlanContext defense;
            internal DefensePlanContext latestDefense;
            private readonly NavigationEdge[] avoidEdges;
            private readonly float stability;
            private readonly HashSet<IntVector2> seen;
            private Rect view;
            internal bool RoomInView { get { return view.Contains(room.MiddleOfTile(0, 0)) &&
                view.Contains(room.MiddleOfTile(room.TileWidth - 1, room.TileHeight - 1)); } }
            internal readonly Dictionary<PrimitiveNode, float> costs = new Dictionary<PrimitiveNode, float>();
            internal readonly Dictionary<PrimitiveNode, float> exposure;
            internal readonly Dictionary<PrimitiveNode, float> travelCosts = new Dictionary<PrimitiveNode, float>();
            internal readonly Dictionary<PrimitiveNode, PrimitiveNode> parents = new Dictionary<PrimitiveNode, PrimitiveNode>();
            internal readonly Dictionary<PrimitiveNode, PrimitiveStep> incoming = new Dictionary<PrimitiveNode, PrimitiveStep>();
            internal readonly List<PrimitiveNode> visited = new List<PrimitiveNode>();
            private readonly SortedDictionary<float, Queue<PrimitiveNode>> queue = new SortedDictionary<float, Queue<PrimitiveNode>>();
            internal int updates;
            internal bool prune, paused;
            internal NavigationBudget budget;
            private bool priority;
            internal List<PrimitiveEdge> Outgoing(PrimitiveNode node)
            {
                var edges = grid.Outgoing(node, prune);
                // A side exit from an arrival shaft is scoped to this egress
                // search. Do not publish it as an ordinary in-room crossing.
                if (!allowPipes && latestDefense == null && sourceApproach.HasValue &&
                    node.tile == sourceApproach.Value && sourceOutward.y == 1 && node.support == "corridor")
                    return grid.WithShaftExits(node, edges);
                return edges;
            }
            private bool searched;
            private PrimitiveNode? pending;
            private float pendingCost;
            private int expansionCount;
            private readonly HashSet<IntVector2> settledTiles = new HashSet<IntVector2>(TileComparer.Instance);
            private readonly HashSet<IntVector2> reserved = new HashSet<IntVector2>(TileComparer.Instance);
            // Scores belong to this search's threat snapshot, never to the physical graph.
            private readonly Dictionary<IntVector2, float> threatCosts = new Dictionary<IntVector2, float>(TileComparer.Instance);
            private IntVector2? sourceMouth, sourceApproach;
            private IntVector2 sourceOutward;
            internal Session(Observation state, Room room, HashSet<IntVector2> seen, Rect view, bool batch,
                Func<IntVector2, IntVector2, bool> allowed, Func<IntVector2, int> extraCost, bool allowPipes,
                NavigationEdge[] avoidEdges = null, DefensePlanContext defense = null, float stability = .5f)
            {
                latest = state;
                this.state = state == null || NavigationBudget.Current == null ? state : state.SearchSnapshot();
                this.room = room;
                this.batch = batch;
                this.allowed = allowed;
                this.extraCost = extraCost;
                this.allowPipes = allowPipes;
                this.defense = latestDefense = defense;
                this.avoidEdges = avoidEdges;
                this.stability = stability;
                this.seen = seen;
                this.view = view;
                physics = state == null ? null : state.physics;
                if (room == null || state == null || physics == null)
                {
                    errorStatus = "unresolved";
                    errorReason = "physics_unavailable";
                    return;
                }

                if (physics.roomGravity <= .15f)
                {
                    errorStatus = "unresolved";
                    errorReason = "unsupported_physics";
                    return;
                }

                if (!physics.Usable)
                {
                    errorStatus = "unresolved";
                    errorReason = "physics_unavailable";
                    return;
                }

                grid = NavigationGeometry.Capture(state, room, seen, view, batch);
                prune = (avoidEdges == null || avoidEdges.Length == 0) && allowed == null && extraCost == null && state.threatMemory == null && (state.routeThreats == null || state.routeThreats.Count == 0) && (state.danger == null || !state.danger.visible);
                grid.UpdateContext(state, physics);
                version = grid.geometryVersion;
                edgeEpoch = grid.edgeEpoch;
                PrimitiveNode source;
                if (!Start(state, grid, out source))
                {
                    errorStatus = "waiting";
                    errorReason = "waiting_for_support";
                    return;
                }

                start = source;
                costs[start] = travelCosts[start] = 0f;
                if (defense != null) exposure = new Dictionary<PrimitiveNode, float> { { start, 0f } };
                Enqueue(queue, start, 0f);
                if (room.shortCutsReady && room.shortcuts != null)
                    foreach (var pipe in room.shortcuts)
                    {
                        if (pipe.shortCutType != ShortcutData.Type.RoomExit || !grid.Known(pipe.StartTile))
                            continue;
                        var mouth = pipe.StartTile;
                        reserved.Add(mouth);
                        var outward = grid.ShortcutDirection(mouth);
                        var approach = mouth + outward;
                        if (start.tile == mouth)
                        {
                            sourceMouth = mouth;
                            sourceApproach = approach;
                            sourceOutward = outward;
                        }

                        var side = new IntVector2(-outward.y, outward.x);
                        if (outward != new IntVector2(0, 0) && grid.Known(approach + side) && grid.Known(approach - side) && grid.Tile(approach + side).Solid && grid.Tile(approach - side).Solid)
                            reserved.Add(approach);
                    }
            }

            // Report the first failed reuse condition. An obsolete tree was
            // already counted at the exact edge that invalidated it.
            private Metric? RestartCause(Session previous)
            {
                if (previous == null) return batch ? Metric.BatchStarts : Metric.ActiveStarts;
                if (errorReason != null || previous.errorReason != null)
                    return batch ? Metric.BatchInvalid : Metric.ActiveInvalid;
                if (grid != previous.grid || version != previous.version || edgeEpoch != previous.edgeEpoch)
                {
                    if (physics != null && previous.physics != null && !PhysicsProfile.SameCapabilities(physics, previous.physics))
                        return batch ? Metric.BatchPhysics : Metric.ActivePhysics;
                    return batch ? Metric.BatchGeometry : Metric.ActiveGeometry;
                }
                if (!start.Equals(previous.start)) return batch ? Metric.BatchOrigin : Metric.ActiveOrigin;
                if (DangerLevels.Rank(state.danger) > DangerLevels.Rank(previous.state.danger) ||
                    state.dangerGeneration != previous.state.dangerGeneration)
                    return batch ? Metric.BatchDanger : Metric.ActiveDanger;
                // A full tree stays valid when a fading threat makes jump pruning optional again.
                if (batch != previous.batch || allowPipes != previous.allowPipes || (previous.prune && !prune) ||
                    stability != previous.stability || (defense == null) != (previous.defense == null) ||
                    !PrimitiveExecutor.SameAvoidEdges(avoidEdges, previous.avoidEdges) ||
                    state.actionRevision != previous.state.actionRevision)
                    return batch ? Metric.BatchPolicy : Metric.ActivePolicy;
                if (!PhysicsProfile.SameCapabilities(physics, previous.physics))
                    return batch ? Metric.BatchPhysics : Metric.ActivePhysics;
                return null;
            }

            // Re-capture the native start and terrain before reusing the queue.
            // Tree costs stay frozen. Final decisions use latest and latestDefense.
            internal Session Resume(Session previous, NavigationBudget clock, bool foreground)
            {
                var job = this;
                var cause = clock == null ? (Metric?)null : RestartCause(previous);
                if (clock != null && !cause.HasValue && previous.obsolete)
                {
                    // Carry the soft retry only across replacement of the same search.
                    // Never resume an invalid queue or charge a new action for its predecessor.
                    repriced = previous.repriced;
                    cause = batch ? Metric.BatchStarts : Metric.ActiveStarts;
                }
                if (cause.HasValue && state != null) FrameProfile.Count(state.slot, cause.Value);
                if (clock != null && !cause.HasValue)
                {
                    job = previous;
                    job.latest = latest;
                    job.latestDefense = latestDefense;
                    job.view = view;
                    job.reviewRisk = !job.repriced && Significant(previous.state, latest);
                    NavigationBudget.resumes++;
                    FrameProfile.Count(state.slot, batch ? Metric.BatchResumes : Metric.ActiveResumes);
                }
                job.incomplete = job.paused = false;
                job.budget = clock;
                job.priority = foreground;
                return job;
            }

            private static readonly IntVector2[] outward = {
                new IntVector2(-1, 0), new IntVector2(1, 0), new IntVector2(0, 1), new IntVector2(0, -1)
            };
            private static readonly string[] directions = { "left", "right", "up", "down" };
            private static readonly RoomFrontier[] noFrontiers = new RoomFrontier[0];
            private bool frontierSearchAttempted;
            private int frontierLimit;

            private int UnknownDistance(IntVector2 tile, IntVector2 delta)
            {
                var at = tile;
                for (int distance = 1; distance <= 3; distance++)
                {
                    at += delta;
                    if (at.x < 0 || at.y < 0 || at.x >= room.TileWidth || at.y >= room.TileHeight)
                        break;
                    if (!grid.Known(at))
                        return distance == 1 || view.Contains(room.MiddleOfTile(tile)) &&
                            !view.Contains(room.MiddleOfTile(at)) ? distance : 0;
                    if (!grid.Open(at)) break;
                }
                return 0;
            }

            internal RoomFrontier[] Frontiers()
            {
                if (errorReason != null || grid.FullyObserved) return noFrontiers;
                var best = new PrimitiveNode?[outward.Length];
                var distances = new int[outward.Length];
                Func<PrimitiveNode, bool> consider = node =>
                {
                    if (node.tile == start.tile || node.support == "pipe" || Reserved(node.tile)) return false;
                    bool adjacent = false;
                    var offset = node.tile - start.tile;
                    for (int d = 0; d < outward.Length; d++)
                    {
                        if (offset.x * outward[d].x + offset.y * outward[d].y <= 0) continue;
                        int distance = UnknownDistance(node.tile, outward[d]);
                        if (distance == 0) continue;
                        adjacent |= distance == 1;
                        if (best[d].HasValue)
                        {
                            var previous = best[d].Value;
                            var advance = node.tile - previous.tile;
                            int progress = advance.x * outward[d].x + advance.y * outward[d].y;
                            if (progress < 0 || progress == 0 && (distance > distances[d] ||
                                distance == distances[d] && costs[node] >= costs[previous])) continue;
                        }
                        best[d] = node;
                        distances[d] = distance;
                    }
                    return adjacent;
                };
                foreach (var node in visited) consider(node);
                // A near-edge node found mid-slice is not the adjacent cell
                // that ends an already started frontier extension.
                if (!frontierSearchAttempted && (frontierLimit != 0 || !Array.Exists(best, node => node.HasValue)))
                {
                    if (frontierLimit == 0)
                        frontierLimit = Math.Min(4096, updates + 512 - (pending.HasValue ? 1 : 0));
                    Search(new IntVector2(-1, -1), null, false, consider, frontierLimit);
                    if (paused) return noFrontiers;
                    frontierSearchAttempted = true;
                }
                var result = new List<RoomFrontier>();
                for (int d = 0; d < best.Length; d++)
                {
                    if (!best[d].HasValue) continue;
                    var node = best[d].Value;
                    if (NeedsFreshSearch(node)) return noFrontiers;
                    int adjacent = 0;
                    foreach (var delta in outward)
                        if (UnknownDistance(node.tile, delta) == 1) adjacent++;
                    result.Add(new RoomFrontier { direction = directions[d], support = node.support,
                        tileX = node.tile.x, tileY = node.tile.y, unknownAdjacentCount = adjacent,
                        primitivePlan = new PrimitivePlan { status = "complete", physics = physics,
                            steps = StepsTo(node).ToArray(), cost = costs[node] } });
                }
                return result.ToArray();
            }

            internal List<PrimitiveStep> StepsTo(PrimitiveNode best)
            {
                int pickupAfter;
                return StepsTo(best, null, out pickupAfter);
            }

            internal List<PrimitiveStep> StepsTo(PrimitiveNode best, PrimitiveNode? pickup, out int pickupAfter)
            {
                var steps = new List<PrimitiveStep>();
                int suffixCount = 0;
                for (var node = best; !node.Equals(start); node = parents[node])
                {
                    if (pickup.HasValue && node.Equals(pickup.Value)) suffixCount = steps.Count;
                    steps.Add(incoming[node]);
                }
                steps.Reverse();
                pickupAfter = -1;
                bool keepFirst = checkRetreatFirstStep && latest.routeThreats != null && latest.routeThreats.Count > 0;
                if (!pickup.HasValue) return MergeRuns(steps, keepFirst);
                if (pickup.Value.Equals(start)) suffixCount = steps.Count;
                int prefixCount = steps.Count - suffixCount;
                var merged = MergeRuns(steps.GetRange(0, prefixCount), keepFirst);
                pickupAfter = merged.Count;
                // A merged walk must not erase the waypoint the executor needs to observe.
                merged.AddRange(MergeRuns(steps.GetRange(prefixCount, suffixCount), keepFirst && prefixCount == 0));
                return merged;
            }

            internal bool Reserved(IntVector2 tile)
            {
                return reserved.Contains(tile);
            }

            internal PrimitivePlan Plan(NavigationTarget target, bool retreat = false)
            {
                // The batch tree can only be reused for the same edge weights.
                if (target != null && (target.stability != stability || target.avoidEdges != null && target.avoidEdges.Length != 0))
                    return PrimitivePlanner.Plan(latest, room, seen, view, target, retreat, allowed, extraCost, null, allowPipes);
                return PlanUsing(this, target, retreat, null);
            }

            internal void Search(IntVector2 wanted, Func<IntVector2, bool> goalRegion, bool escaping,
                Func<PrimitiveNode, bool> frontierGoal = null, int updateLimit = 4096)
            {
                paused = false;
                if (budget != null) budget.Begin(priority, state.slot);
                int before = expansionCount;
                try { Advance(wanted, goalRegion, escaping, frontierGoal, updateLimit); }
                finally
                {
                    if (budget != null) budget.Finish();
                    if (paused) { incomplete = true; NavigationBudget.yields++; }
                    if (FrameProfile.Enabled)
                    {
                        FrameProfile.Count(state.slot, batch ? Metric.BatchExpanded : Metric.ActiveExpanded, expansionCount - before);
                        if (paused)
                        {
                            FrameProfile.Count(state.slot, batch ? Metric.BatchYields : Metric.ActiveYields);
                            if (expansionCount == before)
                                FrameProfile.Count(state.slot, batch ? Metric.BatchNoProgress : Metric.ActiveNoProgress);
                        }
                    }
                }
            }

            private void Advance(IntVector2 wanted, Func<IntVector2, bool> goalRegion, bool escaping,
                Func<PrimitiveNode, bool> frontierGoal, int updateLimit)
            {
                if (!searched)
                {
                    searches++;
                    searched = true;
                }

                if (!escaping && goalRegion == null && settledTiles.Contains(wanted))
                    return;
                if (pending.HasValue && updates < updateLimit)
                {
                    if (budget != null && !budget.Take()) { paused = true; return; }
                    Expand(pending.Value, pendingCost);
                    pending = null;
                }

                while (queue.Count > 0 && updates < updateLimit)
                {
                    // Never dequeue a node unless its complete expansion can run.
                    if (budget != null && !budget.Take()) { paused = true; return; }
                    updates++;
                    float cost;
                    var node = Take(queue, out cost);
                    if (costs[node] != cost)
                        continue;
                    visited.Add(node);
                    settledTiles.Add(node.tile);
                    expandedNodes++;
                    if (!escaping && (frontierGoal != null ? frontierGoal(node) :
                        goalRegion == null ? node.tile == wanted : goalRegion(node.tile)))
                    {
                        // Resume this same priority queue for a later target; no
                        // second search and no needless final-target expansion.
                        if (batch)
                        {
                            pending = node;
                            pendingCost = cost;
                        }

                        return;
                    }

                    Expand(node, cost);
                }
            }

            private void Expand(PrimitiveNode node, float cost)
            {
                expansionCount++;
                if (!CanExpandFrom(node)) return;
                foreach (var edge in Outgoing(node))
                {
                    if (!UsableEdge(node, edge)) continue;
                    float risk = EdgeThreatCost(state, grid, node.tile, edge, defense, threatCosts);
                    float next = cost + edge.step.cost + risk + (extraCost == null ? 0 : Math.Max(0, extraCost(edge.to.tile)));
                    if (edge.step.kind == "JumpTo" || edge.step.kind == "DropFromBeam" || edge.step.kind == "PounceTo")
                        next += .25f * stability * edge.step.flightTicks;
                    if (Avoided(node, edge.step)) next += 200f;
                    float old;
                    if (costs.TryGetValue(edge.to, out old) && old <= next)
                        continue;
                    costs[edge.to] = next;
                    parents[edge.to] = node;
                    incoming[edge.to] = edge.step;
                    travelCosts[edge.to] = travelCosts[node] + edge.step.cost;
                    // Integrate risk over nominal seconds, independently of graph segmentation and avoid penalties.
                    if (exposure != null) exposure[edge.to] = exposure[node] + risk * edge.step.cost / 40f;
                    Enqueue(queue, edge.to, next);
                }
            }

            internal IEnumerable<PrimitiveEdge> UsableEdges(PrimitiveNode node)
            {
                if (!CanExpandFrom(node)) yield break;
                foreach (var edge in Outgoing(node))
                    if (UsableEdge(node, edge, true)) yield return edge;
            }

            private bool CanExpandFrom(PrimitiveNode node)
            {
                // A real room exit is a terminal branch, never an in-room
                // shortcut. Native out-pipe starts may leave their support.
                return node.Equals(start) || !Reserved(node.tile) || sourceApproach.HasValue && node.tile == sourceApproach.Value;
            }

            private bool UsableEdge(PrimitiveNode node, PrimitiveEdge edge, bool live = false)
            {
                if (edge.step.launchMode == "platform_drop" && (defense != null || !allowPipes)) return false;
                if (grid.ConfinedBeamLanding(edge.to)) return false;
                if (sourceMouth.HasValue && node.tile == sourceMouth.Value && edge.to.tile != sourceApproach.Value &&
                    !(edge.step.kind == "DropFromBeam" && edge.step.inward != null && edge.step.inward[0] == sourceOutward.x &&
                        edge.step.inward[1] == sourceOutward.y)) return false;
                if (sourceApproach.HasValue && node.tile == sourceApproach.Value &&
                    (edge.to.tile.x - node.tile.x) * sourceOutward.x + (edge.to.tile.y - node.tile.y) * sourceOutward.y < 0)
                    return false;
                var sample = live ? latest : state;
                var policy = live ? latestDefense : defense;
                return (allowPipes || edge.step.kind != "EnterPipe") &&
                    PrimitiveRegistry.Supports(edge.step.kind, sample, sample.physics, sample.heldItems) &&
                    PrimitiveRegistry.ValidContext(edge.step, sample.physics) &&
                    (allowed == null || allowed(node.tile, edge.to.tile)) &&
                    (policy == null || policy.AllowEdge(node.tile, edge.to.tile)) && !Excluded(edge.step) && FirstStepAllowed(node, edge);
            }

            private bool Excluded(PrimitiveStep step)
            {
                if (avoidEdges != null && step.kind == "JumpTo")
                    foreach (var edge in avoidEdges)
                        if (edge.excluded && edge.Matches(step.kind, step.takeoffTile, step.landingTile)) return true;
                return false;
            }

            private bool Avoided(PrimitiveNode from, PrimitiveStep step)
            {
                if (avoidEdges == null) return false;
                foreach (var edge in avoidEdges)
                {
                    if (edge.excluded || edge.kind != step.kind || edge.landingTile[0] != step.landingTile[0] ||
                        edge.landingTile[1] != step.landingTile[1]) continue;
                    if (edge.Matches(step.kind, step.takeoffTile, step.landingTile)) return true;
                    // Execution reports merged surface runs. Match the actual run prefix in
                    // this search tree without penalizing a different approach to the same tile.
                    if (step.kind != "Walk" && step.kind != "ClimbBeam" && step.kind != "CrawlCorridor") continue;
                    var node = from;
                    var current = step;
                    int dx = Math.Sign(edge.landingTile[0] - edge.takeoffTile[0]);
                    int dy = Math.Sign(edge.landingTile[1] - edge.takeoffTile[1]);
                    while (current.kind == step.kind && current.fromSupport == step.toSupport &&
                        current.toSupport == step.toSupport &&
                        Math.Sign(current.landingTile[0] - current.takeoffTile[0]) == dx &&
                        Math.Sign(current.landingTile[1] - current.takeoffTile[1]) == dy)
                    {
                        if (current.takeoffTile[0] == edge.takeoffTile[0] && current.takeoffTile[1] == edge.takeoffTile[1])
                            return true;
                        if (!incoming.TryGetValue(node, out current)) break;
                        node = parents[node];
                    }
                }
                return false;
            }
        }

        internal static Session BeginBatch(Observation state, Room room, HashSet<IntVector2> seen, Rect view, Func<IntVector2, IntVector2, bool> allowed = null, Func<IntVector2, int> extraCost = null, bool allowPipes = true)
        {
            return new Session(state, room, seen, view, true, allowed, extraCost, allowPipes);
        }

        internal static PrimitivePlan Plan(Observation state, Room room, HashSet<IntVector2> seen, Rect view, NavigationTarget target, bool retreat = false)
        {
            return Plan(state, room, seen, view, target, retreat, null, null);
        }

        internal static PrimitivePlan Plan(Observation state, Room room, HashSet<IntVector2> seen, Rect view, NavigationTarget target, bool retreat, Func<IntVector2, IntVector2, bool> allowed, Func<IntVector2, int> extraCost, Func<IntVector2, bool> goalRegion = null, bool allowPipes = true)
        {
            return PlanUsing(new Session(state, room, seen, view, false, allowed, extraCost, allowPipes,
                target == null ? null : target.avoidEdges, stability: target == null ? .5f : target.stability), target, retreat, goalRegion);
        }

        internal static PrimitivePlan ActivePlan(ref Session previous, Observation state, Room room, HashSet<IntVector2> seen,
            Rect view, NavigationTarget target, bool egress, NavigationEdge[] avoid,
            bool retreat = false, DefensePlanContext defense = null)
        {
            var clock = NavigationBudget.Current;
            FrameProfile.Count(state.slot, Metric.ActivePrepare);
            if (clock != null) clock.PrepareTarget(state.slot);
            // Pipe egress uses the defensive allow-list without retreat scoring.
            Func<IntVector2, IntVector2, bool> allowed = egress && defense != null ?
                (Func<IntVector2, IntVector2, bool>)defense.AllowEdge : null;
            var fresh = new Session(state, room, seen, view, false, allowed, null, !egress, avoid,
                egress ? null : defense, egress ? .5f : target.stability);
            if (egress) fresh.latestDefense = defense;
            if (egress || retreat || target.kind == "retreat") fresh.prune = false;
            var job = fresh.Resume(previous, clock, true);
            if (clock != null) clock.Finish();
            try
            {
                var plan = egress ? Egress(job, state, room) : PlanUsing(job, target, retreat, null);
                previous = job.paused ? job : null;
                return plan;
            }
            finally { if (clock != null) clock.EndTarget(); }
        }

        internal static PrimitivePlan PlanDefense(Observation state, Room room, HashSet<IntVector2> seen, Rect view,
            NavigationTarget target, DefensePlanContext defense)
        {
            return PlanUsing(new Session(state, room, seen, view, false, null, null, true,
                target == null ? null : target.avoidEdges, defense, target == null ? .5f : target.stability), target, true, null);
        }

        private static PrimitivePlan PlanUsing(Session session, NavigationTarget target, bool retreat, Func<IntVector2, bool> goalRegion)
        {
            var state = session.latest;
            var physics = session.physics;
            var room = session.room;
            var grid = session.grid;
            var start = session.start;
            if (target == null)
                return Empty(physics, "unresolved", "physics_unavailable");
            if (session.obsolete) return Empty(physics, "waiting", "waiting_for_planner");
            if (session.errorReason != null)
                return Empty(physics, session.errorStatus, session.errorReason);
            var wanted = new IntVector2(target.x, target.y);
            Landmark mark = null;
            bool portal = target.kind == "portal" || target.kind == "exit" || target.kind == "tunnel";
            bool hiddenTarget = false;
            if (!retreat && target.kind != "retreat")
            {
                if (state.habitat != null && state.habitat.visible != null)
                    foreach (var candidate in state.habitat.visible)
                        if (portal ? candidate.tileX == target.x && candidate.tileY == target.y && (candidate.kind == "exit" || candidate.kind == "tunnel") : target.kind != "point" && target.kind != "gate" && !String.IsNullOrEmpty(target.id) && (candidate.itemId == target.id || candidate.creatureId == target.id))
                        {
                            mark = candidate;
                            break;
                        }

                if (!portal && target.kind != "point" && target.kind != "gate" && !String.IsNullOrEmpty(target.id) && mark == null)
                    return Empty(physics, "unresolved", "target_not_observed");
                if (mark != null)
                {
                    wanted = new IntVector2(mark.tileX, mark.tileY);
                    if (mark.foodApproach != null && mark.foodApproach.at != null)
                        wanted = new IntVector2(mark.foodApproach.at[0], mark.foodApproach.at[1]);
                    else if (!portal && mark.x.HasValue && mark.y.HasValue)
                        wanted = room.GetTilePosition(new Vector2(mark.x.Value, mark.y.Value));
                }

                hiddenTarget = goalRegion == null && !grid.Known(wanted);
                if (portal && mark == null && !hiddenTarget)
                    return Empty(physics, "unresolved", "pipe_unconfirmed");
                if (portal && !hiddenTarget)
                {
                    int ix = mark == null ? 0 : mark.inwardX, iy = mark == null ? 0 : mark.inwardY;
                    if (ix == 0 && iy == 0 && room.shortCutsReady)
                    {
                        var inward = grid.ShortcutDirection(wanted) * -1;
                        ix = inward.x;
                        iy = inward.y;
                    }

                    if (ix == 0 && iy == 0)
                        return Empty(physics, "unresolved", "pipe_unconfirmed");
                    var approach = wanted - new IntVector2(ix, iy);
                    if (grid.At(approach).Count != 0 || !grid.Open(approach))
                        wanted = approach;
                }

                if (!portal && mark != null && (mark.itemId != null || target.kind == "food" || target.kind == "item") && grid.At(wanted).Count == 0)
                {
                    // The pickup endpoint is a supported stance within native grasp range, not an airborne food tile.
                    wanted = grid.entities.PickupStance(grid, wanted);
                }
            }

            bool escaping = retreat || target.kind == "retreat";
            session.checkRetreatFirstStep = escaping && session.defense != null;
            if (escaping || goalRegion != null)
                session.prune = false;
            if (!escaping && !portal && (target.kind == "food" || target.kind == "item") && session.Reserved(wanted))
                return Empty(physics, "unresolved", "room_exit_reserved");
            session.Search(wanted, goalRegion, escaping);
            if (session.paused) return Empty(physics, "waiting", "waiting_for_planner");
            if (escaping)
                return RetreatPlan(session);
            var costs = session.costs;
            PrimitiveNode best = start;
            float bestDistance = Distance(start.tile, wanted);
            bool complete = !hiddenTarget && (goalRegion == null ? start.tile == wanted : goalRegion(start.tile));
            foreach (var node in session.visited)
            {
                if (!hiddenTarget && (goalRegion == null ? node.tile == wanted : goalRegion(node.tile)))
                {
                    best = node;
                    complete = true;
                    break;
                }

                if (Distance(node.tile, wanted) < bestDistance)
                {
                    best = node;
                    bestDistance = Distance(node.tile, wanted);
                }
            }

            int updates = session.updates;
            if (!complete && !hiddenTarget && updates < 4096 && portal && mark != null &&
                mark.kind == "exit" && state.habitat.shelter && state.habitat.doorOpening && !state.habitat.doorClosing)
                return Empty(physics, "waiting", "waiting_for_shelter_door");
            // Closing the distance to a disconnected exit cannot reveal any
            // new terrain in a fully observed room. Never spend the action on
            // such a frontier, or infer disconnection from a partial search.
            bool exhaustedExit = portal && mark != null && mark.kind == "exit" && !hiddenTarget &&
                goalRegion == null && updates < 4096 && grid.FullyObserved && session.defense == null &&
                session.allowed == null && session.allowPipes && session.prune;
            if (!complete && (best.Equals(start) || exhaustedExit))
            {
                if (updates >= 4096) return Empty(physics, "unresolved", "search_budget");
                var failed = Empty(physics, "unresolved", "no_path_in_current_graph");
                if (portal)
                    failed.failureDetail = hiddenTarget ? "portal_target_unseen" :
                        !grid.Known(wanted) ? "portal_approach_unseen" :
                        grid.At(wanted).Count == 0 ? "portal_approach_unsupported" :
                        session.visited.Count == 1 ? "portal_start_isolated" :
                        grid.FullyObserved ? "portal_disconnected_in_current_graph" : "portal_no_observed_progress";
                return failed;
            }
            if (session.NeedsFreshSearch(best)) return Empty(physics, "waiting", "waiting_for_planner");
            var steps = session.StepsTo(best);
            float terminalCost = 0f;
            if (complete && portal)
            {
                if (mark == null)
                    return Empty(physics, "unresolved", "pipe_unconfirmed");
                var step = PipeExit(state, grid, physics, mark);
                if (step == null)
                    return Empty(physics, "unresolved", "pipe_unconfirmed");
                steps.Add(step);
                terminalCost = step.cost;
            }

            if (steps.Count == 0 && !SettledAt(state, grid, best))
                return Empty(physics, "waiting", "waiting_for_support");
            return new PrimitivePlan
            {
                status = complete ? "complete" : "frontier",
                reason = complete ? null : "observed_frontier",
                physics = physics,
                steps = steps.ToArray(),
                cost = costs[best] + terminalCost
            };
        }

        private const float RetreatBiteRadius = 29f;
        private const float MinimumThreatSpeed = 4.2f;
        private const float RetreatPickupBufferTicks = 8f;

        internal static bool CanSeekRetreatWeapon(Observation state)
        {
            if (!state.retreatPickupEnabled || state.loadout == "light" || state.heldItems == null || state.carried ||
                state.breathControl || state.breathSurfacing || state.submersion > .12f) return false;
            var danger = state.danger;
            var profile = PredatorProfiles.Of(danger);
            if (danger == null || !danger.visible || danger.profile == "unstoppable_reach" ||
                profile.Name == "unstoppable_reach" || state.habitat != null &&
                (state.habitat.rainTicks > 0 || state.habitat.campaign != null) && state.habitat.rainTicks < 2200) return false;
            if (Array.Exists(state.heldItems, item => item.throwable && profile.Accepts(item.itemType))) return false;
            var head = RouteHazards.Head(state);
            var rear = RouteHazards.Foot(state);
            var primary = PrimaryThreat(state);
            float biteSquared = RetreatBiteRadius * RetreatBiteRadius;
            if ((head - primary.position).sqrMagnitude <= biteSquared || (rear - primary.position).sqrMagnitude <= biteSquared)
                return false;
            // Opposing visible hostiles in the local pursuit radius close the tactical window.
            var center = (head + rear) * .5f;
            float localRadius = profile.AlertRadius;
            if (state.routeThreats != null && (primary.position - center).sqrMagnitude <= localRadius * localRadius)
                foreach (var threat in state.routeThreats)
                    if (threat.id != primary.id && (threat.position - center).sqrMagnitude <= localRadius * localRadius &&
                        Vector2.Dot(threat.position - center, primary.position - center) <= 0f) return false;
            return true;
        }

        private static RouteThreat PrimaryThreat(Observation state)
        {
            var danger = state.danger;
            if (state.routeThreats != null)
                foreach (var threat in state.routeThreats)
                    if (threat.id == danger.creatureId) return threat;
            return new RouteThreat(danger.creatureId, new Vector2(danger.x, danger.y), Vector2.zero);
        }

        internal static bool CanReachRetreatWeaponBeforeThreat(Observation state, Vector2 weapon, float travelTicks)
        {
            if (state.danger == null || !state.danger.visible) return false;
            var threat = PrimaryThreat(state);
            float speed = Math.Max(MinimumThreatSpeed, Math.Max(threat.velocity.magnitude, state.danger.approach));
            float untilContact = (Vector2.Distance(threat.position, weapon) - RetreatBiteRadius) / speed;
            return travelTicks + RetreatPickupBufferTicks < untilContact;
        }

        private static Dictionary<IntVector2, List<Landmark>> RetreatWeapons(Session session)
        {
            var state = session.latest;
            if (session.latestDefense == null || state.nativeRetreatWeapons == null || state.nativeRetreatWeapons.Length == 0 ||
                !CanSeekRetreatWeapon(state)) return null;
            var weapons = new Dictionary<IntVector2, List<Landmark>>();
            var profile = PredatorProfiles.Of(state.danger);
            foreach (var weapon in state.nativeRetreatWeapons)
            {
                if (weapon == null || weapon.itemId == null || !weapon.x.HasValue || !weapon.y.HasValue ||
                    !profile.Accepts(weapon.itemType)) continue;
                var point = new Vector2(weapon.x.Value, weapon.y.Value);
                var tile = session.room.GetTilePosition(point);
                if (!CanReachRetreatWeaponBeforeThreat(state, point, 0f) || !session.grid.Open(tile) ||
                    session.grid.Tile(tile).Terrain == Room.Tile.TerrainType.ShortcutEntrance) continue;
                List<Landmark> at;
                if (!weapons.TryGetValue(tile, out at)) weapons.Add(tile, at = new List<Landmark>());
                at.Add(weapon);
            }
            return weapons.Count == 0 ? null : weapons;
        }

        private sealed class WeaponRouteSafety
        {
            private readonly Session session;
            private readonly RouteThreat primary;
            private readonly List<RouteThreat> threats;
            private readonly Observation probe = new Observation();
            private readonly RouteIntentSegment segment = new RouteIntentSegment();
            private readonly RouteIntent probeRoute;
            private readonly Func<Vector2, Vector2, bool> openLine;
            private readonly Dictionary<int, float[]> curves = new Dictionary<int, float[]>();
            private readonly Vector2 origin;
            private readonly bool allowApproach;

            internal WeaponRouteSafety(Session session, Vector2 origin)
            {
                this.session = session;
                this.origin = origin;
                probeRoute = new RouteIntent { segments = new[] { segment } };
                openLine = session.grid.VisualContact;
                var state = session.latest;
                primary = PrimaryThreat(state);
                threats = state.routeThreats == null ? new List<RouteThreat>() : new List<RouteThreat>(state.routeThreats);
                if (!threats.Exists(threat => threat.id == primary.id)) threats.Add(primary);
                allowApproach = RetreatCourage(state) >= 75;
            }

            internal bool CanPickUp(PrimitiveNode node, Vector2 point)
            {
                var center = session.room.MiddleOfTile(node.tile);
                return session.grid.VisualContact(center, point) &&
                    CanReachRetreatWeaponBeforeThreat(session.latest, point, session.travelCosts[node]) &&
                    (allowApproach || !GetsCloser(origin, point, primary.position)) && SafeSegment("landing", point, point);
            }

            internal bool CanTraverse(PrimitiveStep step, Vector2 from, Vector2 to)
            {
                return EdgeClear(step, from, to, allowApproach ? (Vector2?)null : origin);
            }

            internal bool LeadsAway(PrimitiveStep step, Vector2 from, Vector2 to)
            {
                return !GetsCloser(from, to, primary.position) && (step.kind != "EnterPipe" ||
                    !GetsCloser(from, RouteHazards.TileCenter(step.takeoffTile[0], step.takeoffTile[1]), primary.position));
            }

            private bool EdgeClear(PrimitiveStep step, Vector2 from, Vector2 to, Vector2? safeSide)
            {
                if (safeSide.HasValue && GetsCloser(safeSide.Value, to, primary.position)) return false;
                if (step.kind == "EnterPipe")
                {
                    var mouth = RouteHazards.TileCenter(step.takeoffTile[0], step.takeoffTile[1]);
                    return (!safeSide.HasValue || !GetsCloser(safeSide.Value, mouth, primary.position)) &&
                        SafeSegment("portal", from, mouth) && SafeSegment("landing", to, to);
                }
                bool flying = step.kind == "JumpTo" || step.kind == "DropFromBeam" || step.kind == "PounceTo";
                if (!flying) return SafeSegment(step.kind == "ClimbBeam" ? "climb" : "ground", from, to);
                return SafeFlight(step, from, to, safeSide) && SafeSegment("landing", to, to);
            }

            private bool SafeFlight(PrimitiveStep step, Vector2 from, Vector2 to, Vector2? safeSide)
            {
                bool beam = step.fromSupport == "beam" || step.fromSupport == "horizontalBeam" ||
                    step.fromSupport == "verticalBeam";
                int rearMode = beam ? step.takeoffTile[0] == step.landingTile[0] ? 6 : 2 : step.kind == "DropFromBeam" ? 1 : 0;
                int headMode = rearMode == 6 ? 4 : rearMode == 2 ? 3 : rearMode == 1 ? 1 : 5;
                int ticks = Math.Max(1, step.flightTicks);
                var rear = step.kind == "PounceTo" ? null : Curve(rearMode, step.holdFrames);
                var head = step.kind == "PounceTo" ? null : Curve(headMode, step.holdFrames);
                var flight = step.kind != "PounceTo" ? null : session.physics.BeginPounce(
                    from + session.physics.bodyLength * Vector2.up, from, Math.Sign(to.x - from.x));
                var previousRear = from;
                var previousHead = from + session.physics.bodyLength * Vector2.up;
                for (int tick = 1; tick <= ticks; tick++)
                {
                    float fraction = tick / (float)ticks;
                    var currentRear = Vector2.Lerp(from, to, fraction);
                    var currentHead = currentRear + session.physics.bodyLength * Vector2.up;
                    if (flight != null && tick < ticks)
                    {
                        session.physics.AdvanceFlight(flight, PhysicsProfile.PounceNativeHold, null);
                        currentRear = flight.rear;
                        currentHead = flight.head;
                    }
                    else if (rear != null && tick < ticks)
                    {
                        currentRear.y += FlightHeight(rear, tick, ticks, fraction);
                        currentHead.y += FlightHeight(head, tick, ticks, fraction);
                    }
                    if (safeSide.HasValue && GetsCloser(safeSide.Value, currentRear, primary.position) ||
                        !SafeSegment("air", previousRear, currentRear) || !SafeSegment("air", previousHead, currentHead)) return false;
                    previousRear = currentRear;
                    previousHead = currentHead;
                }
                return true;
            }

            private float[] Curve(int mode, int hold)
            {
                int key = mode * 512 + hold;
                float[] value;
                if (!curves.TryGetValue(key, out value)) curves[key] = value = session.physics.FlightCurve(mode, hold);
                return value;
            }

            private static float FlightHeight(float[] curve, int tick, int flight, float fraction)
            { return curve[Math.Min(tick, curve.Length - 1)] - fraction * curve[Math.Min(flight, curve.Length - 1)]; }

            private bool SafeSegment(string kind, Vector2 from, Vector2 to)
            {
                if (SegmentDistanceSquared(from, to, primary.position) <= RetreatBiteRadius * RetreatBiteRadius) return false;
                // Use this future edge's start so RouteHazards does not trim it against today's body.
                probe.x = probe.footX = from.x;
                probe.y = probe.footY = from.y;
                segment.kind = kind;
                segment.x0 = from.x; segment.y0 = from.y;
                segment.x1 = to.x; segment.y1 = to.y;
                return RouteHazards.Find(probeRoute, probe, threats, openLine) == null;
            }
        }

        private static float SegmentDistanceSquared(Vector2 from, Vector2 to, Vector2 threat)
        {
            var edge = to - from;
            float at = edge.sqrMagnitude > 0f ? Mathf.Clamp01(Vector2.Dot(threat - from, edge) / edge.sqrMagnitude) : 0f;
            return (from + edge * at - threat).sqrMagnitude;
        }

        private static bool GetsCloser(Vector2 origin, Vector2 end, Vector2 threat)
        { return SegmentDistanceSquared(origin, end, threat) + .01f < (origin - threat).sqrMagnitude; }

        private static int RetreatCourage(Observation state)
        { return (state.tactics == null ? state.courage : state.tactics.activeCourage).GetValueOrDefault(); }

        private static float WeaponValue(Observation state, Landmark weapon)
        {
            bool armed = state.loadout == "armed";
            float value = weapon.itemType == "Spear" ? 43f + (armed ? 17f + (RetreatCourage(state) >= 75 ? 45f : 0f) : 0f) :
                (weapon.itemType == "FlareBomb" ? 35f : 27f) + (state.loadout == "deter" ? 7f : 0f);
            return value + (state.escape != null && state.escape.postCounterBlocked ? 28f : 0f);
        }

        private struct PathWeapon
        {
            internal PrimitiveNode waypoint;
            internal string item;
            internal Vector2 point;
            internal float value;
        }

        private static bool TryExtendWeaponPath(Session session, WeaponRouteSafety safety, PrimitiveNode node,
            Dictionary<PrimitiveNode, PathWeapon> paths, Dictionary<IntVector2, List<Landmark>> weapons, Vector2 origin,
            out PathWeapon weapon)
        {
            weapon = default(PathWeapon);
            var at = node.Equals(session.start) ? origin : session.room.MiddleOfTile(node.tile);
            if (!node.Equals(session.start))
            {
                var parent = session.parents[node];
                PathWeapon prefix;
                if (!paths.TryGetValue(parent, out prefix)) return false;
                var from = parent.Equals(session.start) ? origin : session.room.MiddleOfTile(parent.tile);
                var step = session.incoming[node];
                if (!safety.CanTraverse(step, from, at)) return false;
                weapon = prefix;
            }

            List<Landmark> atTile;
            var local = default(PathWeapon);
            if (weapons.TryGetValue(node.tile, out atTile))
                foreach (var item in atTile)
                {
                    float value = WeaponValue(session.latest, item);
                    var point = new Vector2(item.x.Value, item.y.Value);
                    if (value > Math.Max(local.value, weapon.value) && safety.CanPickUp(node, point))
                        local = new PathWeapon { waypoint = node, item = item.itemId, point = point, value = value };
                }
            if (local.item != null && HasWeaponEscape(session, safety, node, at)) weapon = local;
            return true;
        }

        private static bool HasWeaponEscape(Session session, WeaponRouteSafety safety, PrimitiveNode node, Vector2 at)
        {
            foreach (var edge in session.UsableEdges(node))
            {
                var to = session.room.MiddleOfTile(edge.to.tile);
                if (edge.to.tile != node.tile && safety.LeadsAway(edge.step, at, to) && safety.CanTraverse(edge.step, at, to))
                    return true;
            }

            foreach (var mark in ExitsAt(session.latest, node.tile))
            {
                if (session.latestDefense.AvoidReturnMouth(mark)) continue;
                var step = RetreatExit(session, mark, at);
                var mouth = session.room.MiddleOfTile(mark.tileX, mark.tileY);
                if (step != null && safety.LeadsAway(step, at, mouth) && safety.CanTraverse(step, at, mouth)) return true;
            }
            return false;
        }

        private static PrimitiveStep RetreatExit(Session session, Landmark mark, Vector2? origin = null)
        {
            if (!session.allowPipes || !SafeExit(session.latest, session.grid, mark, session.latestDefense, origin)) return null;
            var mouth = new IntVector2(mark.tileX, mark.tileY);
            var approach = mouth - new IntVector2(mark.inwardX, mark.inwardY);
            if (session.latestDefense != null && !session.latestDefense.AllowEdge(approach, mouth)) return null;
            return PipeExit(session.latest, session.grid, session.physics, mark);
        }

        internal static int LocalEscapeTicks(Observation frame, Room room, HashSet<IntVector2> seen, Rect view,
            DefensePlanContext defense)
        {
            // Charge one local expansion. No budget means unknown timing, never a safe Hold.
            var clock = NavigationBudget.Current;
            if (clock != null) clock.Begin(true, frame.slot);
            try
            {
                if (clock != null && !clock.Take()) return 0;
                FrameProfile.Count(frame.slot, Metric.LocalEscape);
                var local = new Session(frame, room, seen, view, false, null, null, false, defense: defense);
                return local.errorReason == null ? EscapeTicks(local) : 0;
            }
            finally { if (clock != null) clock.Finish(); }
        }

        private static int EscapeTicks(Session session)
        {
            var s = session.latest;
            var grid = session.grid;
            var start = RouteHazards.Foot(s);
            float distance = ThreatDistance(s, session.latestDefense, start);
            int ticks = 0;
            foreach (var edge in session.UsableEdges(session.start))
            {
                if (edge.to.tile == session.start.tile || edge.step.kind == "EnterPipe") continue;
                var end = grid.room.MiddleOfTile(edge.to.tile);
                if (ThreatDistance(s, session.latestDefense, end) <= distance &&
                    (s.danger == null || !grid.VisualContact(start, EscapeRun.Point(s.danger)) ||
                    grid.VisualContact(end, EscapeRun.Point(s.danger)))) continue;
                if (!RouteHazards.ClearEscapeEdge(s.routeThreats, grid.room, session.start.tile, edge.to.tile,
                    grid.VisualContact, true)) continue;
                int cost = Mathf.CeilToInt(edge.step.cost);
                if (cost > 0 && (ticks == 0 || cost < ticks)) ticks = cost;
            }
            return ticks;
        }

        private static PrimitivePlan RetreatPlan(Session session)
        {
            var state = session.latest;
            var grid = session.grid;
            var defense = session.latestDefense;
            var start = session.start;
            var origin = new Vector2(state.footX, state.footY);
            var ally = defense == null ? null : defense.SafeAlly;
            var protection = defense == null ? null : defense.Protection;
            if (protection != null && protection.reason != "partner_clear") ally = null;
            string bias = defense == null ? null : defense.RetreatBias;
            if (bias == "stay_near_ally" && (!ally.HasValue ||
                !grid.Open(grid.room.GetTilePosition(ally.Value)) || ThreatDistance(state, defense, ally.Value) < 60f))
                bias = "leave_room";

            var best = start;
            float startDistance = ThreatDistance(state, defense, origin);
            float cover;
            float startSafety = Safety(state, session, start, 0f, null, defense, bias, ally, origin.y, startDistance, out cover);
            bool hold = defense != null && RetreatWindow.Stable(state, NativeMovement.EscapeSupported(state)) &&
                !DangerLevels.IsEmergency(state.danger) && !float.IsInfinity(startDistance);
            var window = hold ? RetreatWindow.Measure(state, defense.Previous, EscapeTicks(session), grid.VisualContact) :
                default(RetreatWindow);
            hold &= !window.Urgent && window.CanConfirm && !(window.closing && window.step == 0);
            float bestSafety = hold ? startSafety - window.exposure :
                defense == null ? startSafety : float.NegativeInfinity;
            float fallbackSafety = float.NegativeInfinity;
            var fallback = start;
            PrimitiveStep bestExit = null, fallbackExit = null;
            bool shelterExit = false;
            PathWeapon bestWeapon = default(PathWeapon), fallbackWeapon = default(PathWeapon);
            var weapons = hold ? null : RetreatWeapons(session);
            var weaponSafety = weapons == null ? null : new WeaponRouteSafety(session, origin);
            var paths = weapons == null ? null : new Dictionary<PrimitiveNode, PathWeapon>();
            bool comparePartner = protection != null && protection.active && !hold &&
                grid.Open(grid.room.GetTilePosition(protection.point));
            var support = start;
            float contactScore = float.NegativeInfinity;
            PathWeapon supportWeapon = default(PathWeapon);
            int crowdSide = protection == null ? 0 : protection.CrowdedSide(state);
            var crowded = crowdSide == 0 ? null : new HashSet<PrimitiveNode>();
            var clearSupport = start;
            float clearScore = float.NegativeInfinity;
            PathWeapon clearWeapon = default(PathWeapon);
            var refuge = start;
            float refugeScore = float.NegativeInfinity;
            float refugeValue = float.NegativeInfinity;
            float spacingWeight = bias == "leave_room" ? .85f : 1f;
            bool compareRefuge = defense != null && !hold && crowded == null && !comparePartner &&
                state.routeThreats != null && state.routeThreats.Count > 0;
            foreach (var node in session.visited)
            {
                // Inherit only the current first Walk, never blacklist the partner's tile.
                bool throughPartner = false;
                if (crowded != null && !node.Equals(start))
                {
                    var parent = session.parents[node];
                    throughPartner = parent.Equals(start) ?
                        session.incoming[node].kind == "Walk" && node.tile.y == start.tile.y &&
                            Math.Sign(node.tile.x - start.tile.x) == crowdSide : crowded.Contains(parent);
                    if (throughPartner) crowded.Add(node);
                }
                float cost = session.travelCosts[node];
                float riskPenalty = session.exposure == null ? 0f : Math.Min(90f, session.exposure[node]);
                var pathWeapon = default(PathWeapon);
                if (paths != null && TryExtendWeaponPath(session, weaponSafety, node, paths, weapons, origin, out pathWeapon))
                    paths.Add(node, pathWeapon);
                bool atExit = false;
                foreach (var mark in ExitsAt(state, node.tile))
                {
                    atExit = true;
                    var step = RetreatExit(session, mark);
                    if (step == null || node.Equals(start) && !session.FirstStepClear(step))
                        continue;
                    var exitWeapon = default(PathWeapon);
                    if (pathWeapon.item != null)
                    {
                        var at = node.Equals(start) ? origin : grid.room.MiddleOfTile(node.tile);
                        var mouth = grid.room.MiddleOfTile(mark.tileX, mark.tileY);
                        if (weaponSafety.CanTraverse(step, at, mouth)) exitWeapon = pathWeapon;
                    }
                    float? penalty = defense == null || defense.ReturnPenalty == null ? null : defense.ReturnPenalty(mark);
                    float score = Safety(state, session, node, cost, mark, defense, bias, ally, origin.y, startDistance,
                        out cover, penalty.HasValue) - riskPenalty + exitWeapon.value - penalty.GetValueOrDefault();
                    if (penalty > 0f || defense != null && defense.AvoidReturnMouth(mark))
                    {
                        if (score > fallbackSafety + 1f)
                        {
                            fallback = node;
                            fallbackSafety = score;
                            fallbackExit = step;
                            fallbackWeapon = exitWeapon;
                        }
                        continue;
                    }
                    if (score > bestSafety)
                    {
                        best = node;
                        bestSafety = score;
                        bestExit = step;
                        shelterExit = (comparePartner || crowded != null) && defense.MatchesShelter(mark, state.room);
                        bestWeapon = exitWeapon;
                    }
                }

                if (atExit || node.Equals(start) && pathWeapon.item == null) continue;
                float supportScore = Safety(state, session, node, cost, null, defense, bias, ally, origin.y, startDistance, out cover) -
                    riskPenalty + pathWeapon.value;
                if (compareRefuge && cover > 0f && (node.support == "beam" || node.support == "horizontalBeam") &&
                    riskPenalty <= 30f && pathWeapon.item == null && !node.Equals(start))
                {
                    float separation = ThreatDistance(state, defense, grid.room.MiddleOfTile(node.tile));
                    float value = supportScore - spacingWeight * SurplusDistance(separation);
                    if (separation >= 150f && value > refugeValue)
                    {
                        refuge = node;
                        refugeScore = supportScore;
                        refugeValue = value;
                    }
                }
                if (crowded != null && !throughPartner && !node.Equals(start) && node.support == "floor" &&
                    riskPenalty <= 30f && supportScore > clearScore &&
                    ThreatDistance(state, defense, grid.room.MiddleOfTile(node.tile)) >= protection.clearance)
                {
                    clearSupport = node;
                    clearWeapon = pathWeapon;
                    clearScore = supportScore;
                }
                if (comparePartner && !throughPartner)
                {
                    float contact = ProtectionScore(session, protection, node, supportScore, riskPenalty);
                    if (contact > contactScore)
                    {
                        contactScore = contact;
                        support = node;
                        supportWeapon = pathWeapon;
                    }
                }
                if (supportScore > bestSafety)
                {
                    best = node;
                    bestSafety = supportScore;
                    bestExit = null;
                    bestWeapon = pathWeapon;
                }
            }

            // Compare a reachable elevated grip against a distant ground run on
            // the same diminishing-distance scale. Leave exits and pickups alone.
            if (!refuge.Equals(start) && best.support == "floor" && bestExit == null && bestWeapon.item == null)
            {
                float ground = ThreatDistance(state, defense, grid.room.MiddleOfTile(best.tile));
                if (refugeValue > bestSafety - spacingWeight * SurplusDistance(ground) &&
                    ClearRefugePath(session, refuge))
                {
                    best = refuge;
                    bestSafety = refugeScore;
                }
            }
            if (crowded != null && crowded.Contains(best) && (bestExit == null || !shelterExit) &&
                (hold || !clearSupport.Equals(start)))
            {
                bool stay = hold && startSafety - window.exposure >= clearScore;
                best = stay ? start : clearSupport;
                bestSafety = stay ? startSafety - window.exposure : clearScore;
                bestWeapon = stay ? default(PathWeapon) : clearWeapon;
                bestExit = null;
            }
            if (best.Equals(start) && bestExit == null && bestWeapon.item == null)
            {
                if (session.updates >= 4096)
                    return Empty(session.physics, "unresolved", "search_budget");
                if (hold)
                {
                    var stationary = Empty(session.physics, "hold", "safe_hold");
                    stationary.retreatScore = bestSafety;
                    return stationary;
                }
                if (fallbackExit == null)
                    return Empty(session.physics, "unresolved", "no_safer_reachable_support");
                best = fallback;
                bestSafety = fallbackSafety;
                bestExit = fallbackExit;
                bestWeapon = fallbackWeapon;
            }

            bool protecting = false;
            if (!float.IsNegativeInfinity(contactScore) && !best.Equals(start) &&
                (bestExit == null || !shelterExit))
            {
                float distance = ThreatDistance(state, defense, grid.room.MiddleOfTile(best.tile));
                if (contactScore > bestSafety - SurplusDistance(distance))
                {
                    best = support;
                    bestSafety = contactScore;
                    bestWeapon = supportWeapon;
                    bestExit = null;
                    protecting = true;
                }
            }
            if (session.NeedsFreshSearch(best)) return Empty(session.physics, "waiting", "waiting_for_planner");
            int pickupAfter;
            bool hasWeapon = bestWeapon.item != null;
            var steps = session.StepsTo(best, hasWeapon ? bestWeapon.waypoint : (PrimitiveNode?)null, out pickupAfter);
            if (bestExit != null)
                steps.Add(bestExit);
            return new PrimitivePlan
            {
                status = "complete",
                physics = session.physics,
                steps = steps.ToArray(),
                retreatScore = bestSafety,
                protection = protection, protecting = protecting,
                retreatOpportunity = bestWeapon.value,
                retreatWeapon = bestWeapon.item,
                retreatWeaponPoint = hasWeapon ? bestWeapon.point : (Vector2?)null,
                retreatWeaponStepCount = pickupAfter,
                cost = session.costs[best] + (bestExit == null ? 0f : bestExit.cost)
            };
        }

        internal static PrimitivePlan PlanEgress(Observation state, Room room, HashSet<IntVector2> seen, Rect view,
            NavigationEdge[] avoidEdges = null)
        {
            return PlanDefenseEgress(state, room, seen, view, null, avoidEdges);
        }

        internal static PrimitivePlan PlanDefenseEgress(Observation state, Room room, HashSet<IntVector2> seen, Rect view,
            DefensePlanContext defense, NavigationEdge[] avoidEdges = null)
        {
            Func<IntVector2, IntVector2, bool> allowed = defense == null ? null :
                (Func<IntVector2, IntVector2, bool>)defense.AllowEdge;
            var session = new Session(state, room, seen, view, false, allowed, null, false, avoidEdges);
            return Egress(session, state, room);
        }

        private static PrimitivePlan Egress(Session session, Observation state, Room room)
        {
            if (session.errorReason != null)
                return Empty(session.physics, session.errorStatus, session.errorReason);
            var current = room.GetTilePosition(new Vector2(state.footX, state.footY));
            Func<IntVector2, bool> safeFloor = tile =>
            {
                if (!session.grid.Known(tile) || session.grid.Tile(tile).Terrain == Room.Tile.TerrainType.ShortcutEntrance)
                    return false;
                foreach (var node in session.grid.At(tile))
                    if (node.support == "floor")
                        return true;
                return false;
            };
            return PlanUsing(session, new NavigationTarget { kind = "point", room = state.room, x = current.x, y = current.y }, false, safeFloor);
        }

        private static PrimitiveStep PipeExit(Observation state, PrimitiveGrid grid, PhysicsProfile physics, Landmark mark)
        {
            var room = grid.room;
            var mouth = new IntVector2(mark.tileX, mark.tileY);
            if (!room.shortCutsReady || mark.inwardX == 0 && mark.inwardY == 0)
                return null;
            int[] landing = new[]
            {
                mouth.x,
                mouth.y
            };
            string landingSupport = "pipe";
            if (mark.kind == "tunnel")
            {
                var pipe = room.shortcutData(mouth);
                if (pipe.shortCutType != ShortcutData.Type.Normal)
                    return null;
                var landings = grid.PipeLandings(pipe.DestTile);
                if (landings.Count == 0)
                    return null;
                int index = landings.FindIndex(n => !grid.ConfinedBeamLanding(n));
                if (index < 0) return null;
                var end = landings[index].tile;
                landingSupport = landings[index].support;
                landing = new[]
                {
                    end.x,
                    end.y
                };
            }

            return new PrimitiveStep
            {
                kind = "EnterPipe",
                takeoffTile = new[]
                {
                    mouth.x,
                    mouth.y
                },
                landingTile = landing,
                inward = new[]
                {
                    mark.inwardX,
                    mark.inwardY
                },
                targetRoom = null,
                fromSupport = "pipe",
                toSupport = landingSupport,
                minGravity = Math.Max(.15001f, physics.roomGravity - .025f),
                maxGravity = physics.roomGravity + .025f,
                cost = 12f
            };
        }

        private static List<PrimitiveStep> MergeRuns(List<PrimitiveStep> steps, bool keepFirst)
        {
            var result = new List<PrimitiveStep>();
            foreach (var step in steps)
            {
                // Never lengthen the first segment after it passed the live hazard check.
                var last = result.Count <= (keepFirst ? 1 : 0) ? null : result[result.Count - 1];
                // Keep changes of support explicit: floor->corridor->floor must
                // retain the exit edge that waits for both chunks to clear it.
                if (last != null && step.kind == last.kind && (step.kind == "Walk" || step.kind == "ClimbBeam" || step.kind == "CrawlCorridor") && last.fromSupport == last.toSupport && step.fromSupport == step.toSupport && last.toSupport == step.fromSupport && last.landingTile[0] == step.takeoffTile[0] && last.landingTile[1] == step.takeoffTile[1] && Math.Sign(last.landingTile[0] - last.takeoffTile[0]) == Math.Sign(step.landingTile[0] - step.takeoffTile[0]) && Math.Sign(last.landingTile[1] - last.takeoffTile[1]) == Math.Sign(step.landingTile[1] - step.takeoffTile[1]))
                {
                    // Never mutate an edge cached in PrimitiveGrid.
                    result[result.Count - 1] = new PrimitiveStep
                    {
                        kind = last.kind,
                        takeoffTile = last.takeoffTile,
                        landingTile = step.landingTile,
                        fromSupport = last.fromSupport,
                        toSupport = step.toSupport,
                        cost = last.cost + step.cost,
                        minGravity = Math.Max(last.minGravity, step.minGravity),
                        maxGravity = Math.Min(last.maxGravity, step.maxGravity)
                    };
                }
                else
                    result.Add(step);
            }

            return result;
        }

        private static bool SettledAt(Observation state, PrimitiveGrid grid, PrimitiveNode node)
        {
            var foot = grid.room.GetTilePosition(new Vector2(state.footX, state.footY));
            if (foot != node.tile)
                return false;
            if (node.support == "floor" || node.support == "corridor")
            {
                var head = grid.room.GetTilePosition(new Vector2(state.x, state.y));
                var center = grid.room.MiddleOfTile(node.tile);
                return state.grounded && Math.Abs(state.footY - center.y) <= 10f && Math.Abs(state.footX - center.x) <= 10f && Math.Abs(state.x - center.x) <= 22f && Math.Abs(state.vx) <= 1.5f && Math.Abs(state.footVx) <= 1.5f && Math.Abs(state.vy) <= 2f && Math.Abs(state.footVy) <= 2f && grid.Floor(new IntVector2(head.x, node.tile.y)) && grid.Floor(foot);
            }

            return node.support == "beam" && NativeMovement.OnVerticalBeam(state) || node.support == "horizontalBeam" && NativeMovement.OnHorizontalBeam(state);
        }

        private static bool Start(Observation state, PrimitiveGrid grid, out PrimitiveNode start)
        {
            start = default(PrimitiveNode);
            var foot = grid.room.GetTilePosition(new Vector2(state.footX, state.footY));
            var head = grid.room.GetTilePosition(new Vector2(state.x, state.y));
            if (state.animation == "HangUnderVerticalBeam")
            {
                // MovementUpdate acquires the pole one tile ABOVE the head,
                // then snaps the head to its own tile center + (0,5). Neither
                // occupied chunk tile has to contain the actual native grip.
                var grip = head + new IntVector2(0, 1);
                if (!grid.Known(grip) || !grid.Open(grip) || !grid.Tile(grip).verticalBeam ||
                    !grid.Open(head) || !grid.Open(foot)) return false;
                foreach (var node in grid.At(grip))
                    if (node.support == "beam") { start = node; return true; }
                return false;
            }
            string kind = NativeMovement.OnVerticalBeam(state) ? "beam" : NativeMovement.OnHorizontalBeam(state) ? "horizontalBeam" : state.bodyMode == "CorridorClimb" ? "corridor" : "floor";
            if (kind == "floor" && !state.grounded)
                return false;
            // A suspended corridor can span a shortcut entrance and a narrow
            // approach. The leading chunk already occupies the mouth. Starting
            // from the trailing approach can force a fictitious jump over it.
            if (kind == "corridor" && head != foot && grid.Open(head) && grid.Open(foot) &&
                grid.Tile(head).Terrain == Room.Tile.TerrainType.ShortcutEntrance && grid.Corridor(foot))
            {
                start = new PrimitiveNode(head, "pipe");
                return true;
            }
            // A real head contact can become the leading support while the
            // rear still occupies the previous, higher step. Replanning from
            // that stale rear cell would steer back over the lip. Require the
            // sampled contact, the actual floor face, and both occupied cells.
            if (kind == "floor" && state.headContactY == -1 && head.y < foot.y)
            {
                var headPosition = new Vector2(state.x, state.y);
                var rearPosition = new Vector2(state.footX, state.footY);
                if (grid.HeadFloorStart(headPosition, rearPosition))
                    foreach (var node in grid.At(head))
                        if (node.support == "floor")
                        {
                            start = node;
                            return true;
                        }
                if (state.headTerrainRadius.HasValue && state.headOnSlope.HasValue &&
                    grid.SlopeStart(headPosition, rearPosition, state.headTerrainRadius.Value,
                        state.headContactY, state.headOnSlope, out start)) return true;
            }
            foreach (var tile in new[]
            {
                foot,
                head
            }

            )
                foreach (var node in grid.At(tile))
                    if (node.support == kind)
                    {
                        start = node;
                        return true;
                    }

            // Neither occupied cell has a floor node. Recover only a support
            // under the native rear contact, never a nearby free-standing tile.
            if (kind == "floor" && state.footContactY == -1 && state.footTerrainRadius.HasValue &&
                grid.Open(foot) && grid.Open(head))
            {
                float radius = state.footTerrainRadius.Value;
                if (grid.SlopeStart(new Vector2(state.footX, state.footY), new Vector2(state.x, state.y),
                    radius, state.footContactY, state.footOnSlope, out start)) return true;
                if (state.footOnSlope == 0 && radius >= 1f && radius < 20f)
                {
                    int left = Mathf.FloorToInt((state.footX - radius + 1f) / 20f);
                    int right = Mathf.FloorToInt((state.footX + radius - 1f) / 20f);
                    for (int x = left; x <= right; x++)
                    {
                        var below = new IntVector2(x, foot.y - 1);
                        if (x == foot.x || !grid.Known(below) || !grid.Tile(below).Solid) continue;
                        var lip = new IntVector2(x, foot.y);
                        if (!grid.Open(lip) || grid.Tile(lip).Terrain != Room.Tile.TerrainType.Air) continue;
                        foreach (var node in grid.At(lip))
                            if (node.support == "floor") { start = node; return true; }
                    }
                }
            }
            if (kind == "floor" && state.grounded && grid.Open(foot) && grid.Open(head))
                foreach (var tile in new[]
                {
                    foot,
                    head
                }

                )
                    foreach (var node in grid.At(tile))
                        if (node.support == "corridor" && grid.LowCorridorStart(tile))
                        {
                            start = node;
                            return true;
                        }

            if (kind == "corridor")
                foreach (var tile in new[]
                {
                    foot,
                    head
                }

                )
                    foreach (var node in grid.At(tile))
                        if (node.support == "pipe")
                        {
                            start = node;
                            return true;
                        }

            // Native CorridorClimb is itself contact evidence at a suspended
            // mouth, even when that cell has no floor or paired corridor walls.
            if (kind == "corridor")
                foreach (var tile in new[]
                {
                    foot,
                    head
                }

                )
                    if (grid.Open(tile))
                    {
                        start = grid.CorridorStart(tile);
                        return true;
                    }

            return false;
        }

        internal static bool IsKnownOpen(Room room, IntVector2 tile, HashSet<IntVector2> seen, Rect view)
        {
            return room != null && tile.x >= 0 && tile.y >= 0 && tile.x < room.TileWidth && tile.y < room.TileHeight && (seen != null && seen.Contains(tile) || view.Contains(room.MiddleOfTile(tile))) && !room.GetTile(tile).Solid && !room.GetTile(tile).wormGrass && !room.GetTile(tile).AnyWater;
        }

        private static float ThreatCost(Observation state, PrimitiveGrid grid, IntVector2 tile, DefensePlanContext defense)
        {
            var point = grid.room.MiddleOfTile(tile);
            float cost = 0f;
            if (state.threatMemory != null && state.threatMemory.room == state.room && state.threatMemory.untilTick >= state.tick && state.threatMemory.threats != null)
                cost += state.threatMemory.Cost(tile);
            if (state.routeThreats != null)
                foreach (var threat in state.routeThreats)
                {
                    var toward = point - (defense == null ? threat.position : defense.ThreatPoint(threat, point));
                    float distance = toward.magnitude;
                    float heading = toward.sqrMagnitude > 0f ? Math.Max(0f, Vector2.Dot(threat.velocity, toward.normalized)) : 0f;
                    cost += Math.Max(0f, 180f - distance) * (.15f + Math.Min(heading, 8f) * .02f);
                }
            if ((defense != null || state.routeThreats == null) && SeparatePrimaryThreat(state, defense))
                cost += Math.Max(0f, 180f - Vector2.Distance(new Vector2(state.danger.x, state.danger.y), point)) * .15f;
            return cost;
        }

        private static float EdgeThreatCost(Observation state, PrimitiveGrid grid, IntVector2 from, PrimitiveEdge edge,
            DefensePlanContext defense, Dictionary<IntVector2, float> scores)
        {
            if (state.threatMemory == null && (state.routeThreats == null || state.routeThreats.Count == 0) && (state.danger == null || !state.danger.visible))
                return 0f;
            if (edge.threatSamples == null)
            {
                var to = edge.to.tile;
                int samples = Math.Max(1, Distance(from, to));
                var points = new IntVector2[samples + 1];
                for (int i = 0; i <= samples; i++)
                    points[i] = new IntVector2(Mathf.RoundToInt(Mathf.Lerp(from.x, to.x, i / (float)samples)),
                        Mathf.RoundToInt(Mathf.Lerp(from.y, to.y, i / (float)samples)));
                edge.threatSamples = points;
            }
            float peak = 0f;
            foreach (var point in edge.threatSamples)
            {
                float score;
                if (!scores.TryGetValue(point, out score))
                    scores[point] = score = ThreatCost(state, grid, point, defense);
                peak = Math.Max(peak, score);
            }

            return peak;
        }

        private static float ThreatDistance(Observation state, DefensePlanContext defense, Vector2 point)
        {
            float distance = SeparatePrimaryThreat(state, defense) ?
                Vector2.Distance(point, new Vector2(state.danger.x, state.danger.y)) : float.PositiveInfinity;
            if (state.routeThreats != null)
                foreach (var threat in state.routeThreats)
                    distance = Math.Min(distance, Vector2.Distance(point,
                        defense == null ? threat.position : defense.ThreatPoint(threat, point)));
            return distance;
        }

        private static bool SeparatePrimaryThreat(Observation state, DefensePlanContext defense)
        {
            if (state.danger == null || !state.danger.visible)
                return false;
            return defense == null || String.IsNullOrEmpty(state.danger.creatureId) || state.routeThreats == null ||
                !state.routeThreats.Exists(threat => threat.id == state.danger.creatureId);
        }

        private static readonly IntVector2[] adjacent = {
            new IntVector2(-1, 0), new IntVector2(1, 0), new IntVector2(0, 1), new IntVector2(0, -1)
        };

        private static float Safety(Observation state, Session session, PrimitiveNode node, float cost, Landmark exit,
            DefensePlanContext defense, string bias, Vector2? ally, float startHeight, float startDistance,
            out float cover, bool sameRoom = false)
        {
            cover = 0f;
            if (defense == null && (state.danger == null || !state.danger.visible))
                return -cost;
            var grid = session.grid;
            var point = cost == 0f && exit == null ? RouteHazards.Foot(state) : grid.room.MiddleOfTile(node.tile);
            float distance = ThreatDistance(state, defense, point);
            if (float.IsPositiveInfinity(distance))
                return -cost;
            int exits = 0;
            foreach (var offset in adjacent)
                if (grid.At(node.tile + offset).Count > 0)
                    exits++;
            float refuge = exit == null ? exits <= 1 ? -60f : 0f :
                sameRoom ? 0f : ExitReward(bias, defense != null && defense.MatchesShelter(exit, state.room));
            float score = distance * (bias == "leave_room" ? .85f : 1f) + refuge +
                (node.support == "beam" ? 15f : 0f) - cost * .7f;
            if (exit != null)
                return score;
            if (defense != null && !SeparatePrimaryThreat(state, defense))
            {
                cover = RefugeBonus(state, grid, node, point, session.RoomInView);
                score += cover;
            }
            if (distance < startDistance)
                return score;
            if (bias == "high_ground")
                return score + Mathf.Clamp((point.y - startHeight) * 1.2f, 0f, 120f) +
                    (node.support == "beam" && point.y >= startHeight + 20f ? 75f : 0f);
            if (bias == "stay_near_ally" && ally.HasValue && grid.VisualContact(point, ally.Value) &&
                !InAllyThrowLine(state, point, ally.Value))
            {
                float separation = Vector2.Distance(point, ally.Value);
                if (separation >= 40f)
                    return score + Mathf.Max(0f, 150f - Math.Abs(separation - 65f) * 2f);
            }
            return score;
        }

        internal static float ExitReward(string bias, bool shelter)
        { return 90f + (bias == "leave_room" ? 50f : 0f) + (shelter ? 60f : 0f); }

        private static bool InAllyThrowLine(Observation state, Vector2 point, Vector2 ally)
        {
            if (state.danger == null || !state.danger.visible)
                return false;
            var line = new Vector2(state.danger.x, state.danger.y) - ally;
            float fraction = line.sqrMagnitude > 0f ? Vector2.Dot(point - ally, line) / line.sqrMagnitude : 0f;
            return fraction > 0f && fraction < 1f && (point - (ally + fraction * line)).sqrMagnitude < 20f * 20f;
        }

        private static IEnumerable<Landmark> ExitsAt(Observation state, IntVector2 at)
        {
            if (state.habitat == null || state.habitat.visible == null)
                yield break;
            foreach (var mark in state.habitat.visible)
                if (mark.kind == "exit" && (mark.tileX == at.x && mark.tileY == at.y || mark.tileX - mark.inwardX == at.x && mark.tileY - mark.inwardY == at.y) && (mark.inwardX != 0 || mark.inwardY != 0))
                    yield return mark;
        }

        private static bool SafeExit(Observation state, PrimitiveGrid grid, Landmark mark, DefensePlanContext defense,
            Vector2? origin = null)
        {
            var tile = new IntVector2(mark.tileX, mark.tileY);
            if (defense != null && !grid.Open(tile))
                return false;
            var mouth = grid.room.MiddleOfTile(tile);
            var current = origin ?? new Vector2(state.footX, state.footY);
            var inward = new Vector2(mark.inwardX, mark.inwardY);
            if (state.routeThreats != null)
                foreach (var threat in state.routeThreats)
                    if (ThreatBlocksExit(mouth, current, inward, defense == null ? null : grid,
                        defense == null ? threat.position : defense.ThreatPoint(threat, mouth),
                        defense == null ? threat.position : defense.ThreatPoint(threat, current)))
                        return false;
            if (SeparatePrimaryThreat(state, defense))
            {
                var threat = new Vector2(state.danger.x, state.danger.y);
                if (ThreatBlocksExit(mouth, current, inward, defense == null ? null : grid, threat, threat))
                    return false;
            }

            return ThreatCost(state, grid, tile, defense) <= ThreatCost(state, grid, grid.room.GetTilePosition(current), defense) + .01f;
        }

        private static bool ThreatBlocksExit(Vector2 mouth, Vector2 current, Vector2 inward, PrimitiveGrid grid,
            Vector2 nearMouth, Vector2 nearCurrent)
        {
            float distance = Vector2.Distance(mouth, nearMouth);
            return distance + 1f < Vector2.Distance(current, nearCurrent) || Vector2.Dot(nearMouth - mouth, inward) > 0f ||
                grid != null && distance <= RouteHazards.PortalContactRadius && grid.VisualContact(mouth, nearMouth);
        }

        private static int Distance(IntVector2 a, IntVector2 b)
        {
            return Math.Abs(a.x - b.x) + Math.Abs(a.y - b.y);
        }

        private static PrimitivePlan Empty(PhysicsProfile p, string status, string reason)
        {
            return new PrimitivePlan
            {
                physics = p,
                status = status,
                reason = reason,
                steps = new PrimitiveStep[0]
            };
        }

        private static void Enqueue(SortedDictionary<float, Queue<PrimitiveNode>> queue, PrimitiveNode node, float cost)
        {
            Queue<PrimitiveNode> bucket;
            if (!queue.TryGetValue(cost, out bucket))
                queue[cost] = bucket = new Queue<PrimitiveNode>();
            bucket.Enqueue(node);
        }

        private static PrimitiveNode Take(SortedDictionary<float, Queue<PrimitiveNode>> queue, out float cost)
        {
            Queue<PrimitiveNode> bucket;
            using (var iterator = queue.GetEnumerator())
            {
                iterator.MoveNext();
                cost = iterator.Current.Key;
                bucket = iterator.Current.Value;
            }

            var node = bucket.Dequeue();
            if (bucket.Count == 0)
                queue.Remove(cost);
            return node;
        }
    }
}
