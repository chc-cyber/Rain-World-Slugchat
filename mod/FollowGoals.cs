using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    public sealed partial class Observation
    {
        public string followWaitReason;
    }

    internal sealed partial class Control
    {
        internal static bool ActorAirborne(Observation state)
        {
            return state != null && !state.grounded && !NativeMovement.EscapeSupported(state) &&
                state.bodyMode != "CorridorClimb";
        }

        internal NavigationTarget CommittedFollowPoint(Observation state)
        {
            lock (gate)
            {
                bool airborneFollow = primitiveExecutor.Running && ActorAirborne(state);
                if (intent != "follow" || primitiveExecutor.Source != "follow" ||
                    (!primitiveExecutor.CommittedFlight && !airborneFollow))
                    return null;
                var route = primitiveExecutor.Read();
                if (route.epoch != state.epoch || route.room != state.room || route.storySession != state.storySession ||
                    route.slot != state.slot || route.actionRevision != actionRevision || route.generation != latest.dangerGeneration)
                    return null;
                var target = route.target;
                return target != null && target.kind == "point" ? target : null;
            }
        }
    }

    public sealed partial class Plugin
    {
        internal static bool CanApproachWallPartner(float gap, int side, float vx, float partnerVx)
        {
            return Math.Abs(partnerVx) < .5f && gap > 56f + 4f * Math.Max(0, side * (vx - partnerVx));
        }

        private void FollowVisiblePartner(Observation state, Observation previous, Player actor, Player partner,
            Room current, HashSet<IntVector2> observed, FollowTrack follow)
        {
            var goals = follow.goals;
            var route = control.ReadPrimitiveNavigation(state);
            if (route != null && (route.slot != state.slot || route.storySession != state.storySession ||
                route.actionRevision != previous.actionRevision || route.epoch != state.epoch ||
                route.room != state.room || route.generation != previous.dangerGeneration)) route = null;
            var head = partner.mainBodyChunk;
            var rear = partner.bodyChunks[1];
            goals.Collect(state, current, actorView, observed, follow.trail, head.pos, rear.pos,
                (head.vel + rear.vel) * .5f);
            if (goals.NearSupport)
            { follow.Hold("follow_hold", state); return; }
            IntVector2 target;
            PrimitivePlan plan = null;
            if (!goals.Retain(route, out target))
            {
                plan = goals.Choose(state, current, observed, playerView, out target);
                if (plan == null || plan.status != "complete")
                {
                    follow.WaitForGoal(state, plan == null ? goals.NoRouteReason : plan.reason,
                        plan != null && plan.status == "waiting");
                    return;
                }
            }
            follow.approaching = FollowToward(state, actor, partner, current, observed, follow, target, "following");
            if (follow.approaching && state.nativeNavigationSource == "follow") state.nativeNavigationPlan = plan;
        }
    }

    // One bounded set per role. Only support and spacing are estimated here;
    // the existing primitive graph decides reachability and prices travel and risk.
    internal sealed class FollowGoals
    {
        private readonly Dictionary<IntVector2, float> penalties = new Dictionary<IntVector2, float>(72, TileComparer.Instance);
        private readonly HashSet<IntVector2> transit = new HashSet<IntVector2>(TileComparer.Instance);
        private bool separated;
        private PrimitivePlanner.Session pending;
        private IntVector2 origin, partnerTile, selectedPartner;
        private bool selectedTransit;
        private IntVector2? selected;
        private float selectedDisadvantage, selectedCost;
        private long retryAt;
        internal int Count { get { return penalties.Count; } }

        internal bool NearSupport { get; private set; }
        internal string NoRouteReason { get; private set; }

        internal void Reset()
        {
            pending = null;
            retryAt = 0;
            selected = null;
            NoRouteReason = null;
            NearSupport = false;
            penalties.Clear();
            transit.Clear();
        }

        // This checks local spacing only. It never authorizes movement. A solid
        // riser beside a ledge is continuous; a gap, overhang or wall is not.
        internal static bool SharedSupport(Room room, ActorView view, Vector2 a, Vector2 b)
        {
            var from = room.GetTilePosition(a);
            var to = room.GetTilePosition(b);
            int low = Math.Min(from.y, to.y), high = Math.Max(from.y, to.y);
            if (low < 1 || high - low > 2 || Math.Abs(from.x - to.x) > 6) return false;
            int step = from.x <= to.x ? 1 : -1;
            int height = from.y;
            for (int x = from.x; ; x += step)
            {
                int surface = -1;
                for (int y = high; y >= low; --y)
                {
                    var point = new IntVector2(x, y);
                    var below = new IntVector2(x, y - 1);
                    if (!view.Contains(room, room.MiddleOfTile(point)) ||
                        !view.Contains(room, room.MiddleOfTile(below))) return false;
                    var cell = room.GetTile(point);
                    if (cell.Solid || cell.AnyWater || cell.wormGrass ||
                        cell.Terrain == Room.Tile.TerrainType.ShortcutEntrance) return false;
                    if (cell.AnyBeam || cell.Terrain == Room.Tile.TerrainType.Slope || NativeMovement.Floor(room, below))
                    { surface = y; break; }
                }
                if (surface < 0 || x == from.x && surface != from.y ||
                    (surface - height) * (to.y - from.y) < 0) return false;
                if (x == to.x) return surface == to.y;
                height = surface;
            }
        }

        private static bool SharedPole(Room room, ActorView view, IntVector2 a, IntVector2 b)
        {
            if (a.x != b.x) return false;
            for (int y = Math.Min(a.y, b.y); y <= Math.Max(a.y, b.y); ++y)
            {
                var grip = new IntVector2(a.x, y);
                if (!view.Contains(room, room.MiddleOfTile(grip))) return false;
                var cell = room.GetTile(grip);
                if (!cell.verticalBeam || cell.Solid || cell.wormGrass) return false;
            }
            return true;
        }

        internal void Collect(Observation frame, Room room, ActorView view, HashSet<IntVector2> known,
            List<IntVector2> trail, Vector2 head, Vector2 rear, Vector2 velocity)
        {
            penalties.Clear();
            transit.Clear();
            bool onHBeam = NativeMovement.OnHorizontalBeam(frame);
            var anchor = onHBeam ? new Vector2(frame.x, frame.y) : new Vector2(frame.footX, frame.footY);
            var own = room.GetTilePosition(anchor);
            var center = room.GetTilePosition(rear);
            float distance = Vector2.Distance(anchor, rear);
            bool samePole = distance <= 60f && SharedPole(room, view, own, center);
            separated = distance <= 110f && !samePole && !SharedSupport(room, view, anchor, rear);
            bool settlingGrip = samePole && selected.HasValue && selected.Value == own;
            NearSupport = !settlingGrip && !separated && distance <= 60f &&
                (samePole || Math.Abs(anchor.y - rear.y) > 23f);
            if (NearSupport) return;
            if (center != partnerTile || origin != own) retryAt = 0;
            partnerTile = center;
            origin = own;
            var predicted = rear + Vector2.ClampMagnitude(velocity * 6f, 20f);
            if (!SharedSupport(room, view, rear, predicted)) predicted = rear;
            int side = Math.Sign(head.x - frame.x);
            for (int y = -3; y <= 3; y++)
            for (int x = -4; x <= 4; x++)
                Add(frame, room, view, known, center + new IntVector2(x, y), head, rear, predicted, side, -1, anchor);
            for (int i = trail.Count - 1; i >= 0; i--)
                Add(frame, room, view, known, trail[i], head, rear, predicted, side, trail.Count - 1 - i, anchor);
            if (penalties.Count == 0 && !settlingGrip && !separated && onHBeam && distance <= 72f &&
                SharedSupport(room, view, anchor, rear))
                NearSupport = true;
        }

        private void Add(Observation frame, Room room, ActorView view, HashSet<IntVector2> known,
            IntVector2 tile, Vector2 head, Vector2 rear, Vector2 predicted, int side, int age, Vector2 anchor)
        {
            // Keep the selected grip eligible while the trailing chunk enters
            // its cell. FollowPlan still excludes the start as a new goal.
            bool arriving = tile == origin && selected.HasValue && selected.Value == tile;
            if (tile == origin && !arriving || penalties.ContainsKey(tile) || tile.x < 0 || tile.y < 0 ||
                tile.x >= room.TileWidth || tile.y >= room.TileHeight) return;
            var point = room.MiddleOfTile(tile);
            bool trail = age >= 0;
            if (!view.Contains(room, point) && !(trail && known.Contains(tile))) return;
            // Never target the partner, walk through it to the far side, or
            // inch backwards when a level partner is already within reach.
            if (Vector2.Distance(point, head) < 46f || Vector2.Distance(point, rear) < 46f) return;
            var cell = room.GetTile(tile);
            if (arriving && !cell.verticalBeam) return;
            // A pole fixes the grip column. A partner leaning a few pixels
            // off its center still leaves vertically separated grips usable.
            bool samePoleColumn = cell.verticalBeam && SharedPole(room, view, tile, partnerTile);
            if (!trail && !separated && side != 0 && (!samePoleColumn && (point.x - rear.x) * side > 0 ||
                !arriving && (point.x - frame.x) * side <= 4f && Math.Abs(point.y - rear.y) >= Math.Abs(anchor.y - rear.y) - 4f)) return;
            if (cell.Solid || cell.AnyWater || cell.wormGrass || cell.Terrain == Room.Tile.TerrainType.ShortcutEntrance) return;
            var below = tile + new IntVector2(0, -1);
            if (!cell.AnyBeam && cell.Terrain != Room.Tile.TerrainType.Slope &&
                (!(known.Contains(below) || view.Contains(room, room.MiddleOfTile(below))) || !NativeMovement.Floor(room, below))) return;

            float spacing = Vector2.Distance(point, predicted);
            float cost = .55f * Math.Abs(spacing - 60f) + .24f * Math.Abs(point.y - predicted.y);
            if (trail || !samePoleColumn && !SharedSupport(room, view, point, rear))
            {
                if (separated || Vector2.Distance(point, rear) >= Vector2.Distance(anchor, rear) - 8f) return;
                transit.Add(tile);
                cost += Math.Max(0, age);
            }
            if (spacing < 46f || Math.Abs(point.x - predicted.x) < 24f) cost += 24f;
            var memory = frame.threatMemory;
            if (memory != null && memory.room == frame.room && memory.untilTick >= frame.tick && memory.threats != null)
                cost += 6f * memory.Cost(tile);
            penalties.Add(tile, cost);
        }

        private float Disadvantage(float cost)
        {
            float best = cost;
            foreach (var other in penalties)
                if (!transit.Contains(other.Key)) best = Math.Min(best, other.Value);
            return cost - best;
        }

        internal bool Retain(PrimitiveNavigationReceipt route, out IntVector2 tile)
        {
            tile = default(IntVector2);
            if (route == null || route.source != "follow" || route.status != "running" ||
                route.target == null || route.target.kind != "point") return false;
            tile = new IntVector2(route.target.x, route.target.y);
            float current;
            if (!penalties.TryGetValue(tile, out current)) return false;
            if (transit.Contains(tile) && transit.Count < penalties.Count &&
                (!selectedTransit || !selected.HasValue || selected.Value != tile || partnerTile != selectedPartner)) return false;
            // A cheap-looking but unreachable rival was already priced by
            // the search. Only a new advantage can displace its winner.
            float prior = selected.HasValue && selected.Value == tile ? selectedDisadvantage : 0f;
            // Crossing the pole center can reverse the approach side and
            // reveal cheaper rivals. Still recheck occupation and threat cost.
            bool settling = route.kind == "ClimbBeam" && tile == origin && selected.HasValue &&
                selected.Value == tile && current <= selectedCost;
            if (!settling && Disadvantage(current) > prior + 14f) return false;
            pending = null;
            return true;
        }

        internal PrimitivePlan Choose(Observation frame, Room room, HashSet<IntVector2> known, Rect view,
            out IntVector2 tile)
        {
            tile = default(IntVector2);
            if (penalties.Count == 0)
            {
                pending = null;
                retryAt = 0;
                NoRouteReason = "no_follow_spacing_support";
                return null;
            }
            if (frame.tick < retryAt) return null;
            var plan = PrimitivePlanner.FollowPlan(ref pending, frame, room, known, view, penalties, out tile, transit);
            if (plan.status == "complete")
            {
                selected = tile;
                selectedPartner = partnerTile;
                selectedTransit = transit.Contains(tile);
                selectedCost = penalties[tile];
                selectedDisadvantage = Disadvantage(selectedCost);
            }
            if (plan.status == "unresolved")
            {
                NoRouteReason = plan.reason;
                retryAt = frame.tick + 12;
            }
            return plan;
        }
    }

    internal static partial class PrimitivePlanner
    {
        private const int FollowUpdateLimit = 256;

        internal static PrimitivePlan FollowPlan(ref Session pending, Observation frame, Room room,
            HashSet<IntVector2> known, Rect view, Dictionary<IntVector2, float> penalties, out IntVector2 tile,
            HashSet<IntVector2> transit = null)
        {
            tile = default(IntVector2);
            var clock = NavigationBudget.Current;
            if (clock != null) clock.PrepareTarget(frame.slot);
            var fresh = BeginBatch(frame, room, known, view);
            var job = fresh.Resume(pending, clock, true);
            if (clock != null) clock.Finish();
            pending = null;
            try
            {
                if (job.errorReason != null) return Empty(frame.physics, job.errorStatus, job.errorReason);
                // One Dijkstra queue for both tiers. A cheap footprint must not
                // terminate the search before a reachable primary goal settles.
                bool onlyTransit = transit != null && transit.Count == penalties.Count;
                float best = float.PositiveInfinity;
                float fallback = float.PositiveInfinity;
                IntVector2 winner = default(IntVector2);
                Func<PrimitiveNode, bool> consider = node =>
                {
                    float path = job.costs[node];
                    if (path >= best || onlyTransit && path >= fallback) return true;
                    float terminal;
                    if (!node.Equals(job.start) && penalties.TryGetValue(node.tile, out terminal) &&
                        !job.Reserved(node.tile) && path + terminal < best)
                    {
                        if (transit != null && transit.Contains(node.tile))
                        {
                            if (!float.IsPositiveInfinity(best) || path + terminal >= fallback) return false;
                            fallback = path + terminal;
                        }
                        else best = path + terminal;
                        winner = node.tile;
                    }
                    return false;
                };
                bool done = false;
                foreach (var prior in job.visited)
                    if (consider(prior)) { done = true; break; }
                if (!done) job.Search(new IntVector2(-1, -1), null, false, consider, FollowUpdateLimit);
                if (job.paused)
                {
                    pending = job;
                    return Empty(frame.physics, "waiting", "waiting_for_planner");
                }
                if (float.IsPositiveInfinity(best) && float.IsPositiveInfinity(fallback))
                    return Empty(frame.physics, "unresolved", job.updates >= FollowUpdateLimit ?
                        "follow_search_budget" : "no_reachable_follow_support");
                tile = winner;
                var plan = job.Plan(new NavigationTarget { kind = "point", x = tile.x, y = tile.y });
                if (job.paused) pending = job;
                return plan;
            }
            finally { if (clock != null) clock.EndTarget(); }
        }
    }
}
