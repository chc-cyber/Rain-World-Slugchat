using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal sealed class PrimitiveDefinition
    {
        internal readonly string id, executorId;
        internal readonly MotionContract contract;
        internal readonly Func<Observation, PhysicsProfile, HeldItem[], bool> precondition;
        internal readonly Func<PrimitiveGrid, PrimitiveNode, IEnumerable<PrimitiveEdge>> generateEdges;
        internal readonly Func<PrimitiveStep, PhysicsProfile, bool> validContext;
        internal PrimitiveDefinition(string id, MotionContract contract, Func<PrimitiveGrid, PrimitiveNode, IEnumerable<PrimitiveEdge>> generate,
            Func<PhysicsProfile, bool> ability = null)
        {
            this.id = executorId = id;
            this.contract = contract;
            precondition = (state, p, inventory) => p != null && p.Usable && p.roomGravity > .15f &&
                (ability == null || ability(p)) && (state == null || !state.carried && !state.breathControl &&
                !state.breathSurfacing && state.submersion <= .15f && state.bodyMode != "Stunned");
            generateEdges = generate;
            validContext = (s, p) => precondition(null, p, null) && p.roomGravity >= s.minGravity && p.roomGravity <= s.maxGravity;
        }
    }

    internal static class PrimitiveRegistry
    {
        private static readonly PrimitiveDefinition[] catalog =
        {
            new PrimitiveDefinition("Walk", MotionContract.Walk, (g, n) => g.Walk(n)),
            new PrimitiveDefinition("JumpTo", MotionContract.Jump, (g, n) => g.Air(n, false)),
            new PrimitiveDefinition("PounceTo", MotionContract.Pounce, (g, n) => g.Pounce(n), p => p.PounceUsable),
            new PrimitiveDefinition("ClimbBeam", MotionContract.Climb, (g, n) => g.Climb(n)),
            new PrimitiveDefinition("DropFromBeam", MotionContract.Drop, (g, n) => g.Air(n, true)),
            new PrimitiveDefinition("EnterPipe", MotionContract.Pipe, (g, n) => g.Pipes(n)),
            new PrimitiveDefinition("CrawlCorridor", MotionContract.Crawl, (g, n) => g.Crawl(n))
        };
        internal static IEnumerable<PrimitiveDefinition> Definitions
        {
            get { foreach (var definition in catalog) yield return definition; }
        }

        internal static MotionContract Contract(string kind)
        {
            foreach (var item in catalog)
                if (item.id == kind) return item.contract;
            return null;
        }

        internal static bool Supports(string kind, PhysicsProfile physics)
        {
            return Supports(kind, null, physics, null);
        }

        internal static bool Supports(string kind, Observation state, PhysicsProfile physics, HeldItem[] inventory)
        {
            foreach (var item in catalog)
                if (item.id == kind)
                    return item.precondition(state, physics, inventory);
            return false;
        }

        internal static bool ValidContext(PrimitiveStep step, PhysicsProfile physics)
        {
            if (step == null)
                return false;
            foreach (var item in catalog)
                if (item.id == step.kind)
                    return item.validContext(step, physics);
            return false;
        }

        internal static IEnumerable<PrimitiveEdge> Edges(PrimitiveGrid grid, PrimitiveNode node)
        {
            foreach (var item in catalog)
                if (item.precondition(grid.state, grid.physics, grid.state == null ? null : grid.state.heldItems))
                    foreach (var edge in item.generateEdges(grid, node))
                        if (edge.step.kind == item.executorId && item.contract.AcceptsEdge(edge.step) &&
                            item.validContext(edge.step, grid.physics))
                            yield return edge;
        }
    }

    internal sealed class TileComparer : IEqualityComparer<IntVector2>
    {
        internal static readonly TileComparer Instance = new TileComparer();
        public bool Equals(IntVector2 a, IntVector2 b) { return a.x == b.x && a.y == b.y; }
        public int GetHashCode(IntVector2 tile) { return unchecked(tile.x * 397 ^ tile.y); }
    }

    internal struct PrimitiveNode : IEquatable<PrimitiveNode>
    {
        internal IntVector2 tile;
        internal string support;
        internal PrimitiveNode(IntVector2 tile, string support)
        {
            this.tile = tile;
            this.support = support;
        }

        public bool Equals(PrimitiveNode other)
        {
            return tile == other.tile && support == other.support;
        }

        public override bool Equals(object other)
        {
            return other is PrimitiveNode && Equals((PrimitiveNode)other);
        }

        public override int GetHashCode()
        {
            return unchecked(TileComparer.Instance.GetHashCode(tile) * 397 ^ support.GetHashCode());
        }
    }

    internal sealed class PrimitiveEdge
    {
        internal PrimitiveNode to;
        internal PrimitiveStep step;
        internal IntVector2[] threatSamples;
    }

    // Geometry is restricted to the actor's observed tiles. Unknown space is never open space.
    internal sealed partial class PrimitiveGrid
    {
        internal readonly Room room;
        internal PhysicsProfile physics;
        internal Observation state;
        internal readonly NavigationEntities entities = new NavigationEntities();
        private readonly HashSet<IntVector2> known;
        private readonly Room.Tile[,] observedTiles;
        private readonly Func<IntVector2, Room.Tile> readTile;
        private readonly Func<IntVector2, bool> knownTile;
        private static readonly Room.Tile unknownTile = new Room.Tile(0, 0, Room.Tile.TerrainType.Solid, false, false, false, 0, 0);
        private readonly Dictionary<IntVector2, List<PrimitiveNode>> supports = new Dictionary<IntVector2, List<PrimitiveNode>>(TileComparer.Instance);
        internal readonly List<PrimitiveNode> nodes = new List<PrimitiveNode>();
        internal readonly Dictionary<PrimitiveNode, List<PrimitiveEdge>> edges = new Dictionary<PrimitiveNode, List<PrimitiveEdge>>();
        private readonly Dictionary<PrimitiveNode, List<PrimitiveEdge>> prunedEdges = new Dictionary<PrimitiveNode, List<PrimitiveEdge>>();
        private readonly Dictionary<PrimitiveNode, ReadBounds> edgeReads = new Dictionary<PrimitiveNode, ReadBounds>();
        private readonly Dictionary<int, float[]> flights = new Dictionary<int, float[]>();
        private readonly Dictionary<int, float> flightPeaks = new Dictionary<int, float>();
        private readonly Dictionary<long, int> flightTimes = new Dictionary<long, int>();
        private static readonly List<PrimitiveNode> emptyNodes = new List<PrimitiveNode>();
        // Deterministic work counters are also used by the native performance fixture.
        internal long airCandidates, trajectoryChecks, sweepSamples, cacheInvalidations;
        internal long geometryVersion, edgeEpoch;
        internal long edgeInvalidations;
        private struct ReadBounds
        {
            internal int left, right, bottom, top;
            internal void Include(IntVector2 tile)
            {
                left = Math.Min(left, tile.x); right = Math.Max(right, tile.x);
                bottom = Math.Min(bottom, tile.y); top = Math.Max(top, tile.y);
            }
            internal bool Intersects(ReadBounds other)
            { return left <= other.right && right >= other.left && bottom <= other.top && top >= other.bottom; }
        }
        private bool recordingReads;
        private ReadBounds reads;
        private bool pruneWalkableJumps;

        internal void SetSearchPolicy(bool prune)
        {
            pruneWalkableJumps = prune;
        }

        internal void ClearEdges()
        {
            edgeEpoch++;
            edges.Clear();
            prunedEdges.Clear();
            edgeReads.Clear();
        }

        private bool WalkDominates(PrimitiveNode from, PrimitiveNode to)
        {
            if (from.support != "floor" || to.support != "floor" || from.tile.y != to.tile.y) return false;
            int direction = Math.Sign(to.tile.x - from.tile.x);
            if (direction == 0) return false;
            var previous = from.tile;
            for (int x = from.tile.x + direction; x != to.tile.x + direction; x += direction)
            {
                var tile = new IntVector2(x, from.tile.y);
                if (!ContinuousFloor(previous, tile)) return false;
                if (x != to.tile.x)
                {
                    bool floor = false;
                    foreach (var support in At(tile)) if (support.support == "floor") { floor = true; break; }
                    if (!floor) return false;
                }
                previous = tile;
            }
            // With no threat/cost/filter, the verified Walk chain costs exactly
            // horizontal distance / runSpeed. Any Jump needs at least that flight
            // time plus its positive launch cost, so it cannot improve this tree.
            return true;
        }

        internal List<PrimitiveEdge> Outgoing(PrimitiveNode node)
        { return Outgoing(node, pruneWalkableJumps); }

        internal List<PrimitiveEdge> Outgoing(PrimitiveNode node, bool prune)
        {
            List<PrimitiveEdge> result;
            if (!edges.TryGetValue(node, out result))
            {
                NavigationGeometry.edgeMisses++;
                reads = new ReadBounds { left = node.tile.x, right = node.tile.x, bottom = node.tile.y, top = node.tile.y };
                recordingReads = true;
                try { result = new List<PrimitiveEdge>(PrimitiveRegistry.Edges(this, node)); }
                finally { recordingReads = false; }
                edges[node] = result;
                edgeReads[node] = reads;
            }
            else NavigationGeometry.edgeHits++;
            if (!prune || node.support != "floor") return result;

            // Threats change which edges may be skipped, not the underlying physics.
            // Include the walk chain in the dependency bounds of both views.
            List<PrimitiveEdge> filtered;
            if (prunedEdges.TryGetValue(node, out filtered)) return filtered;
            reads = edgeReads[node];
            recordingReads = true;
            try
            {
                filtered = result.FindAll(edge => edge.step.kind != "JumpTo" || !WalkDominates(node, edge.to));
            }
            finally { recordingReads = false; }
            edgeReads[node] = reads;
            prunedEdges[node] = filtered;
            return filtered;
        }
        private void Read(IntVector2 tile)
        { if (recordingReads) reads.Include(tile); }
        internal void UpdateContext(Observation frame, PhysicsProfile current)
        {
            entities.Update(frame.habitat == null ? null : frame.habitat.visible);
            bool eligibility = PrimitiveRegistry.Supports("Walk", state, physics, state == null ? null : state.heldItems) != PrimitiveRegistry.Supports("Walk", frame, current, frame == null ? null : frame.heldItems);
            if (eligibility)
                ClearEdges();
            if (!PhysicsProfile.SameCapabilities(physics, current))
            {
                ClearEdges();
                flights.Clear();
                flightPeaks.Clear();
                flightTimes.Clear();
                flightTemplates.Clear();
                cacheInvalidations++;
            }

            state = frame;
            physics = current;
        }

        internal PrimitiveGrid(Room room, PhysicsProfile physics, HashSet<IntVector2> known, Room.Tile[,] observedTiles = null)
        {
            this.room = room;
            this.physics = physics;
            this.known = known;
            this.observedTiles = observedTiles;
            width = room.TileWidth;
            height = room.TileHeight;
            if (observedTiles != null)
            {
                clearanceCells = new byte[width * height];
                foreach (var tile in known) RefreshCell(tile);
            }
            readTile = Tile;
            knownTile = Known;
            foreach (var p in known)
                AddSupports(p);
        }

        private void AddSupports(IntVector2 p)
        {
            if (!Open(p))
                return;
            var tile = Tile(p);
            if (tile.Terrain == Room.Tile.TerrainType.ShortcutEntrance)
            {
                Add(p, "pipe");
                return;
            }

            if (Floor(p))
                Add(p, HeadClear(p) ? "floor" : "corridor");
            if (tile.verticalBeam)
                Add(p, "beam");
            if (tile.horizontalBeam)
                Add(p, "horizontalBeam");
            if (Corridor(p))
                Add(p, "corridor");
        }

        internal void RefreshGeometry(IEnumerable<IntVector2> changed)
        {
            entities.GeometryChanged();
            var affected = new HashSet<IntVector2>(TileComparer.Instance);
            var changeBounds = new ReadBounds { left = Int32.MaxValue, right = Int32.MinValue, bottom = Int32.MaxValue, top = Int32.MinValue };
            int clearance = Math.Max(2, Mathf.CeilToInt((physics.bodyLength + physics.headRadius) / 20f));
            foreach (var tile in changed)
            {
                if (clearanceCells != null) RefreshCell(tile);
                for (int dx = -2; dx <= 2; dx++)
                    for (int dy = -clearance; dy <= 2; dy++)
                        affected.Add(tile + new IntVector2(dx, dy));
            }
            nodes.RemoveAll(node => affected.Contains(node.tile));
            foreach (var tile in affected)
            {
                changeBounds.Include(tile);
                supports.Remove(tile);
                corridorEntries.Remove(tile);
            }
            foreach (var tile in affected)
                if (Known(tile))
                    AddSupports(tile);
            var invalid = new List<PrimitiveNode>();
            foreach (var cached in edges)
            {
                ReadBounds bounds;
                if (!edgeReads.TryGetValue(cached.Key, out bounds) || bounds.Intersects(changeBounds)) invalid.Add(cached.Key);
            }
            foreach (var node in invalid) { edges.Remove(node); prunedEdges.Remove(node); edgeReads.Remove(node); }
            edgeInvalidations += invalid.Count;
        }

        private void Add(IntVector2 p, string support)
        {
            List<PrimitiveNode> values;
            if (!supports.TryGetValue(p, out values))
                supports[p] = values = new List<PrimitiveNode>();
            var node = new PrimitiveNode(p, support);
            if (!values.Contains(node))
            {
                values.Add(node);
                nodes.Add(node);
                if (support == "corridor" && observedTiles != null)
                    corridorEntries[p] = DescribeEntry(p);
            }
        }

        internal Room.Tile Tile(IntVector2 p)
        {
            Read(p);
            if (observedTiles == null) return room.GetTile(p);
            return p.x >= 0 && p.y >= 0 && p.x < room.TileWidth && p.y < room.TileHeight ?
                observedTiles[p.x,p.y] ?? unknownTile : unknownTile;
        }
        internal bool VisualContact(Vector2 from, Vector2 to)
        {
            int samples = Math.Max(1, Mathf.CeilToInt(Vector2.Distance(from, to) / 4f));
            for (int i = 0; i <= samples; i++)
            {
                var tile = room.GetTilePosition(Vector2.Lerp(from, to, i / (float)samples));
                if (!Known(tile) || Tile(tile).Solid)
                    return false;
            }

            return true;
        }
        internal IntVector2 ShortcutDirection(IntVector2 mouth)
        {
            if (state != null && state.habitat != null && state.habitat.visible != null)
                foreach (var mark in state.habitat.visible)
                    if ((mark.kind == "exit" || mark.kind == "tunnel") && mark.tileX == mouth.x && mark.tileY == mouth.y &&
                        Math.Abs(mark.inwardX) + Math.Abs(mark.inwardY) == 1)
                        return new IntVector2(-mark.inwardX, -mark.inwardY);
            // Native Room.ShorcutEntranceHoleDirection chooses the first
            // non-solid fourDirections neighbor. Use observed values in that
            // exact order; an unknown earlier neighbor cannot be guessed solid.
            foreach (var direction in Custom.fourDirections)
            {
                var neighbor = mouth + direction;
                if (!Known(neighbor)) return new IntVector2(0, 0);
                if (Tile(neighbor).Terrain != Room.Tile.TerrainType.Solid) return direction;
            }
            return new IntVector2(0, 0);
        }

        internal List<PrimitiveNode> At(IntVector2 p)
        {
            Read(p);
            List<PrimitiveNode> values;
            return supports.TryGetValue(p, out values) ? values : emptyNodes;
        }

        internal PrimitiveNode CorridorStart(IntVector2 tile)
        {
            return new PrimitiveNode(tile, "corridor");
        }

        internal bool FullyObserved { get { return known.Count == room.TileWidth * room.TileHeight; } }

        internal bool Known(IntVector2 p)
        {
            Read(p);
            return observedTiles == null ? known.Contains(p) : p.x >= 0 && p.y >= 0 && p.x < room.TileWidth && p.y < room.TileHeight && observedTiles[p.x,p.y] != null;
        }

        internal bool Open(IntVector2 p)
        {
            if (!Known(p) || p.x < 0 || p.y < 0 || p.x >= room.TileWidth || p.y >= room.TileHeight)
                return false;
            var tile = Tile(p);
            return OpenTile(tile);
        }
        private static bool OpenTile(Room.Tile tile)
        { return TerrainContact.DryOpen(tile); }

        internal bool Floor(IntVector2 p)
        {
            var below = p + new IntVector2(0, -1);
            if (!Known(below))
                return false;
            var t = Tile(below);
            if (t.wormGrass)
                return false;
            return TerrainContact.FlatSupport(t) || FloorSlope(below) || FloorSlope(p);
        }

        internal bool HeadFloorStart(Vector2 head, Vector2 rear)
        {
            if (!Open(room.GetTilePosition(head)) || !Open(room.GetTilePosition(rear)))
                return false;
            return Floor(room.GetTilePosition(head));
        }

        internal bool SlopeStart(Vector2 contact, Vector2 other, float radius, int? contactY,
            int? onSlope, out PrimitiveNode start)
        {
            start = default(PrimitiveNode);
            if (!Open(room.GetTilePosition(contact)) || !Open(room.GetTilePosition(other)))
                return false;
            IntVector2 slope;
            float plane;
            if (!NativeMovement.TryFloorSlopeContact(room, contact, radius, contactY, onSlope,
                knownTile, out slope, out plane, readTile)) return false;
            // Either center can occupy the air cell beside a native slope.
            foreach (var node in At(slope))
                if (node.support == "floor")
                {
                    start = node;
                    return true;
                }
            return false;
        }

        private bool FloorSlope(IntVector2 p)
        {
            if (!Known(p) || Tile(p).Terrain != Room.Tile.TerrainType.Slope)
                return false;
            // A floor always needs solid support below. Preserve this early
            // rejection before requesting side cells for the slope direction.
            var down = p + new IntVector2(0, -1);
            if (!Known(down) || Tile(down).Terrain != Room.Tile.TerrainType.Solid) return false;
            return new TerrainContact(room, knownTile, readTile).HasFloorSlope(p);
        }

        internal bool LowCorridorStart(IntVector2 p)
        {
            if (Corridor(p))
                return true;
            if (!Floor(p))
                return false;
            int top = Mathf.FloorToInt((p.y * 20f + 10f + physics.bodyLength + physics.headRadius - 1f) / 20f);
            bool roof = false;
            for (int y = p.y; y <= top; y++)
            {
                var t = new IntVector2(p.x, y);
                if (!Known(t))
                    return false;
                var tile = Tile(t);
                roof |= tile.Solid || tile.Terrain == Room.Tile.TerrainType.Slope;
            }

            return roof;
        }

        internal bool HeadClear(IntVector2 p)
        {
            int top = Mathf.FloorToInt((p.y * 20f + 10f + physics.bodyLength + physics.headRadius - 1f) / 20f);
            for (int y = p.y; y <= top; y++)
                if (!Open(new IntVector2(p.x, y)))
                    return false;
            return true;
        }

        // Keep real beam starts and their exits. Inside a one-tile shaft the
        // native controller takes over as CorridorClimb before a pole/bar
        // landing can settle. Only exclude incoming grips between solid walls.
        internal bool ConfinedBeamLanding(PrimitiveNode node)
        {
            if (node.support != "beam" && node.support != "horizontalBeam") return false;
            var across = node.support == "beam" ? new IntVector2(1, 0) : new IntVector2(0, 1);
            var a = node.tile - across;
            var b = node.tile + across;
            return Known(a) && Known(b) && Tile(a).Solid && Tile(b).Solid;
        }

        internal bool Corridor(IntVector2 p)
        {
            return CorridorContact(room, p, Known, readTile);
        }

        // One-cell junctions are proved from their immediately adjacent straight
        // passage branches. Never flood-fill: an open room beside a passage is
        // not itself a corridor and cannot propagate that classification.
        internal static bool CorridorContact(Room room, IntVector2 p, Func<IntVector2, bool> observed, Func<IntVector2, Room.Tile> read = null)
        {
            if (!PassageOpen(room, p, observed, read))
                return false;
            if (StraightCorridor(room, p, observed, read))
                return true;
            int branches = 0;
            bool horizontal = false, vertical = false;
            foreach (var d in new[]
            {
                new IntVector2(-1, 0),
                new IntVector2(1, 0),
                new IntVector2(0, -1),
                new IntVector2(0, 1)
            }

            )
            {
                var next = p + d;
                if (!observed(next))
                    return false;
                if ((read == null ? room.GetTile(next) : read(next)).Solid)
                    continue;
                if (!PassageOpen(room, next, observed, read) || !StraightCorridor(room, next, observed, read))
                    return false;
                branches++;
                horizontal |= d.x != 0;
                vertical |= d.y != 0;
            }

            return branches >= 2 && horizontal && vertical;
        }

        private static bool PassageOpen(Room room, IntVector2 p, Func<IntVector2, bool> observed, Func<IntVector2, Room.Tile> read)
        {
            if (room == null || observed == null || p.x < 0 || p.y < 0 || p.x >= room.TileWidth || p.y >= room.TileHeight || !observed(p))
                return false;
            var t = (read == null ? room.GetTile(p) : read(p));
            return !t.Solid && !t.wormGrass && !t.AnyWater;
        }

        private static bool StraightCorridor(Room room, IntVector2 p, Func<IntVector2, bool> observed, Func<IntVector2, Room.Tile> read)
        {
            if (!PassageOpen(room, p, observed, read))
                return false;
            var left = p + new IntVector2(-1, 0);
            var right = p + new IntVector2(1, 0);
            var up = p + new IntVector2(0, 1);
            var down = p + new IntVector2(0, -1);
            return observed(left) && observed(right) && (read == null ? room.GetTile(left) : read(left)).Solid && (read == null ? room.GetTile(right) : read(right)).Solid || observed(up) && observed(down) && (read == null ? room.GetTile(up) : read(up)).Solid && ((read == null ? room.GetTile(down) : read(down)).Solid || (read == null ? room.GetTile(down) : read(down)).Terrain == Room.Tile.TerrainType.Floor);
        }

        private PrimitiveEdge Edge(string kind, PrimitiveNode from, PrimitiveNode to, float cost, int flight = 0, int hold = 0)
        {
            // A cache bucket is only a reuse key. Each edge carries a narrower continuous execution context.
            float margin = Math.Max(.025f, physics.roomGravity * .08f);
            return new PrimitiveEdge
            {
                to = to,
                step = new PrimitiveStep
                {
                    kind = kind,
                    takeoffTile = new[] { from.tile.x, from.tile.y },
                    landingTile = new[] { to.tile.x, to.tile.y },
                    fromSupport = from.support,
                    toSupport = to.support,
                    cost = cost,
                    flightTicks = flight,
                    holdFrames = hold,
                    minGravity = Math.Max(.15001f, physics.roomGravity - margin),
                    maxGravity = physics.roomGravity + margin
                }
            };
        }

        internal IEnumerable<PrimitiveEdge> Walk(PrimitiveNode from)
        {
            if (from.support != "floor") yield break;
            for (int d = -1; d <= 1; d += 2)
            {
                var descent = RunningDescentEdge(from, d);
                if (descent != null) yield return descent;
                foreach (var to in At(from.tile + new IntVector2(d, 0)))
                    if (to.support == "floor" && ContinuousFloor(from.tile, to.tile))
                        yield return Edge("Walk", from, to, 20f / physics.runSpeed);
                // A continuous native floor slope is walking, a discrete wall/platform is jumping.
                for (int dy = -1; dy <= 1; dy += 2)
                {
                    var end = from.tile + new IntVector2(d, dy);
                    if (!Open(end)) continue;
                    foreach (var to in At(end))
                        if (to.support == "floor" && ContinuousFloor(from.tile, to.tile))
                            yield return Edge("Walk", from, to, 28f / physics.runSpeed);
                }
            }
        }

        private bool ContinuousFloor(IntVector2 from, IntVector2 to)
        {
            return NativeMovement.ContinuousFloor(room, from, to, knownTile, readTile);
        }

        internal IEnumerable<PrimitiveEdge> Crawl(PrimitiveNode from)
        {
            bool beam=from.support=="beam"||from.support=="horizontalBeam";
            if (from.support != "corridor" && from.support != "floor" && from.support != "pipe" && !beam) yield break;
            foreach(var turn in ShaftTurns(from)) yield return turn;
            if(beam&&Corridor(from.tile))foreach(var same in At(from.tile))
                if(same.support=="corridor")yield return Edge("CrawlCorridor",from,same,2f);
            foreach (var delta in new[] { new IntVector2(1, 0), new IntVector2(-1, 0), new IntVector2(0, 1), new IntVector2(0, -1) })
                foreach (var to in At(from.tile + delta))
                {
                    if (to.support != "corridor" && to.support != "floor" &&
                        !(from.support == "corridor" && (to.support == "beam" || to.support == "horizontalBeam"))) continue;
                    if (from.support != "corridor" && from.support != "pipe" && to.support != "corridor") continue;
                    if (delta.x == 0 && !Corridor(from.tile) && !Corridor(to.tile)) continue;
                    yield return Edge("CrawlCorridor", from, to, 30f / physics.runSpeed);
                }
        }

        internal IEnumerable<PrimitiveEdge> Climb(PrimitiveNode from)
        {
            if (from.support != "beam" && from.support != "horizontalBeam") yield break;
            foreach (var to in At(from.tile))
                if (!to.Equals(from) && (to.support == "beam" || to.support == "horizontalBeam" || to.support == "corridor" ||
                    from.support == "beam" && to.support == "floor" && StandingFloorClear(to.tile)))
                    yield return Edge("ClimbBeam", from, to, 2f);
            for (int d = -1; d <= 1; d += 2)
            {
                var delta = from.support == "beam" ? new IntVector2(0, d) : new IntVector2(d, 0);
                foreach (var to in At(from.tile + delta))
                    if (to.support == from.support || to.support == "floor" || to.support=="corridor") yield return Edge("ClimbBeam", from, to, 7f);
            }
        }

        private bool StandingFloorClear(IntVector2 tile)
        {
            float plane;
            float x = room.MiddleOfTile(tile).x;
            if (!NativeMovement.TryFloorBoundary(room, tile, x, knownTile, out plane, readTile)) return false;
            // This is a support change at the pole, not an air trajectory. Check
            // the native standing endpoint; the executor still requires actual
            // floor contact and rear clearance before advancing to Walk.
            bool slope = FloorSlope(tile) || FloorSlope(tile + new IntVector2(0, -1));
            var rear = new Vector2(x, plane + physics.rearRadius * (slope ? 2f : 1f));
            return ChunkClear(rear, physics.rearRadius, false) &&
                ChunkClear(rear + new Vector2(0, physics.bodyLength), physics.headRadius, false);
        }

        internal IEnumerable<PrimitiveEdge> Pounce(PrimitiveNode from)
        {
            if (from.support != "floor") yield break;
            for (int direction = -1; direction <= 1; direction += 2)
            {
                var dx = new IntVector2(direction, 0);
                var gap = from.tile + dx;
                var belowGap = gap + new IntVector2(0, -1);
                bool gapAir = Open(gap) && Tile(gap).Terrain == Room.Tile.TerrainType.Air;
                bool belowOk = Known(belowGap) && !Tile(belowGap).AnyWater && !Tile(belowGap).wormGrass &&
                    (Tile(belowGap).Terrain == Room.Tile.TerrainType.Air || Tile(belowGap).Terrain == Room.Tile.TerrainType.Slope);
                if (!gapAir || !belowOk) continue;
                if (!PounceFloor(from.tile) || !PounceFloor(from.tile - dx)) continue;

                float center = room.MiddleOfTile(from.tile).x;
                var pole = new PrimitiveNode(from.tile + new IntVector2(7 * direction, 0), "beam");
                if (At(pole.tile).Contains(pole) &&
                    PolePounce.Failure(physics, from.tile, pole.tile, knownTile, readTile) == null)
                {
                    var grip = Edge("PounceTo", from, pole, PhysicsProfile.PounceCharge + 28, 16, PhysicsProfile.PounceCharge);
                    grip.step.inward = new[] { direction, 0 };
                    grip.step.launchMode = PolePounce.Mode;
                    grip.step.pounceTakeoffX = center + direction * 5.5f;
                    yield return grip;
                }
                // Native crouching can lean forward before both chunks settle.
                // Test a second alignment when the centered launch falls short.
                float forward = center + direction * 10f;
                var edge = PounceEdge(from, direction, center) ?? PounceEdge(from, direction, forward);
                // A broad window can straddle two different native contacts.
                // Keep every sweep and try a narrower, supported crouch instead.
                if (edge == null && OrdinaryJump.VerticalProfile(physics) && physics.pounceImpulse == 9f &&
                    physics.pounceAirSpeed == 4f)
                    edge = PounceEdge(from, direction, center + direction * 5.5f, true);
                if (edge != null) yield return edge;
            }
        }

        internal const float LipTolerance = 1.875f;
        private PrimitiveEdge PounceEdge(PrimitiveNode from, int direction, float x, bool precise = false)
        {
            var reserved = new HashSet<IntVector2>(TileComparer.Instance);
            var bank = new IntVector2();
            int flight = 0;
            RisingBank ramp = null;
            var dx = new IntVector2(direction, 0);
            int samples = precise ? 5 : 2;
            for (int sample = -samples; sample <= samples; sample++)
            {
                float offset = sample * ((precise ? LipTolerance : PhysicsProfile.PounceTakeoffTolerance) / samples);
                IntVector2 contact;
                RisingBank approach;
                int ticks = PounceLanding(from, direction, x + offset, reserved, out contact, out approach);
                if (precise && (approach != null || (contact.x - from.tile.x) * direction != 9 ||
                    from.tile.y - contact.y != 1)) return null;
                if (flight == 0) ramp = approach;
                else if ((ramp == null) != (approach == null) || ramp != null && ramp.low != approach.low) return null;
                if (ticks == 0 || flight > 0 && (contact.y != bank.y || Math.Abs(contact.x - bank.x) > 1)) return null;
                if (flight == 0 || (contact.x - bank.x) * direction < 0) bank = contact;
                flight = Math.Max(flight, ticks);
            }
            if ((bank.x - from.tile.x) * direction < 2 || !PounceFloor(bank + dx) || !PounceFloor(bank + dx + dx)) return null;

            var edge = Edge("PounceTo", from, new PrimitiveNode(bank, "floor"),
                flight + PhysicsProfile.PounceCharge + 12, flight, PhysicsProfile.PounceCharge);
            edge.step.inward = new[] { direction, 0 };
            if (precise) edge.step.launchMode = "lip_pounce";
            edge.step.pounceTakeoffX = x;
            edge.step.risingBank = ramp;
            edge.step.pounceClearance = new List<IntVector2>(reserved).ToArray();
            return edge;
        }

        private bool PounceFloor(IntVector2 p)
        {
            var below = p + new IntVector2(0, -1);
            return Open(p) && Known(below) && NativeMovement.DryRunway(Tile(p), Tile(below)) && HeadClear(p);
        }

        private int PounceLanding(PrimitiveNode from, int direction, float midpoint, HashSet<IntVector2> reserved, out IntVector2 bank, out RisingBank ramp)
        {
            ramp = null;
            trajectoryChecks++;
            bank = new IntVector2();
            float floor = from.tile.y * 20f;
            float radiusDelta = physics.headRadius - physics.rearRadius;
            float horizontalHalf = Mathf.Sqrt(Math.Max(0f, physics.bodyLength * physics.bodyLength - radiusDelta * radiusDelta)) * .5f;
            if (horizontalHalf <= 5f) return 0;
            var head = new Vector2(midpoint + direction * horizontalHalf, floor + physics.headRadius);
            var rear = new Vector2(midpoint - direction * horizontalHalf, floor + physics.rearRadius);
            var flight = physics.BeginPounce(head, rear, direction);
            if (!SweepChunks(head, flight.head, rear, flight.rear, reserved)) return 0;

            bool clear = true;
            IntVector2? headSupport = null, rearSupport = null, landed = null;
            Action<PhysicsProfile.FlightState, bool> resolve = (current, afterConnection) =>
            {
                if (afterConnection) return;
                headSupport = PounceContact(ref current.head, ref current.headVelocity, physics.headRadius, current.previousHead);
                rearSupport = PounceContact(ref current.rear, ref current.rearVelocity, physics.rearRadius, current.previousRear);
                current.headContactY = headSupport.HasValue ? -1 : 0;
                current.rearContactY = rearSupport.HasValue ? -1 : 0;
                // BodyChunk resolves vertical terrain first. At the flat lip the
                // advancing chunk can already be lower than its resolved rest
                // height. Sweep that floor correction before sweeping across.
                var headLift = PounceContactLift(current.previousHead, current.head, headSupport);
                var rearLift = PounceContactLift(current.previousRear, current.rear, rearSupport);
                bool lifted = headLift.y != current.previousHead.y || rearLift.y != current.previousRear.y;
                clear = (!lifted || SweepChunks(current.previousHead, headLift, current.previousRear, rearLift, reserved)) &&
                    SweepChunks(headLift, current.head, rearLift, current.rear, reserved);
            };
            int budget = physics.FlightBudget(flight);
            for (int tick = 1; tick <= budget; tick++)
            {
                physics.AdvanceFlight(flight, PhysicsProfile.PounceNativeHold, resolve);
                if (!clear)
                {
                    // Only hand off descending flight to a verified uphill run.
                    // Re-sweep the failed interval with just that surface authorized.
                    ramp = RisingApproach(flight, direction, reserved);
                    if (ramp == null) return 0;
                    bank = ramp.landing;
                    return tick + Mathf.CeilToInt(Math.Abs(room.MiddleOfTile(bank).x - flight.rear.x) / physics.runSpeed);
                }
                if (headSupport.HasValue)
                {
                    if (landed.HasValue && landed.Value.y != headSupport.Value.y) return 0;
                    landed = headSupport;
                }
                if (rearSupport.HasValue && landed.HasValue && landed.Value.y == rearSupport.Value.y)
                {
                    bank = rearSupport.Value;
                    return tick;
                }
                if (!SweepChunks(flight.preConnectionHead, flight.head, flight.preConnectionRear, flight.rear, reserved)) return 0;
            }
            return 0;
        }

        private RisingBank RisingApproach(PhysicsProfile.FlightState f, int direction, HashSet<IntVector2> reserved)
        {
            if (f.headVelocity.y >= 0 || f.headVelocity.x * direction <= 0 ||
                f.headContactY != 0 || f.rearContactY != 0 || physics.runSpeed <= 0) return null;
            var headTile = room.GetTilePosition(f.preConnectionHead);
            var entry = Known(headTile) && Tile(headTile).Terrain == Room.Tile.TerrainType.Slope ?
                headTile : headTile + new IntVector2(0, -1);
            if (!Known(entry) || Tile(entry).Terrain != Room.Tile.TerrainType.Slope) return null;
            var ramp = new RisingBank(entry, direction);
            if (!ramp.Matches(room, Known, Tile)) return null;
            // The leading chunk must approach from above and intersect the
            // rising support plane within the next integration step.
            float plane = NativeMovement.FloorSlopePlane(entry, direction > 0 ?
                Room.SlopeDirection.UpLeft : Room.SlopeDirection.UpRight, f.preConnectionHead.x);
            float gap = f.preConnectionHead.y - plane;
            if (gap < 0 || f.preConnectionHead.y - entry.y * 20f >= 20f + physics.headRadius ||
                gap > physics.headRadius * 2 + direction * f.headVelocity.x - f.headVelocity.y)
                return null;
            // Native slope lift precedes the body connection. Sweeping the
            // uncorrected head would clip the solid backing the next slope.
            var head = f.preConnectionHead;
            head.y = Math.Max(head.y, plane + physics.headRadius * 2f);
            var rear = f.preConnectionRear;
            var correction = physics.ConnectionCorrection(head, rear);
            if (!SweepChunks(f.previousHead, head, f.previousRear, rear, reserved, ramp) ||
                !SweepChunks(head, head - correction * physics.connectionWeightSymmetry,
                    rear, rear + correction * (1f - physics.connectionWeightSymmetry), reserved, ramp)) return null;
            return ramp;
        }

        private static Vector2 PounceContactLift(Vector2 previous, Vector2 resolved, IntVector2? support)
        {
            return support.HasValue && resolved.y > previous.y ? new Vector2(previous.x, resolved.y) : previous;
        }

        private IntVector2? PounceContact(ref Vector2 position, ref Vector2 velocity, float radius, Vector2 previous)
        {
            if (position.y >= previous.y) return null;
            // The native BodyChunk vertical query checks columns across
            // TerrainRad minus one unit. The center can still be over the gap
            // when the forward lip already carries one or both chunks.
            int left = Mathf.FloorToInt((position.x - radius + 1f) / 20f);
            int right = Mathf.FloorToInt((position.x + radius - 1f) / 20f);
            int high = Mathf.FloorToInt((previous.y - radius) / 20f);
            int low = Mathf.FloorToInt((position.y - radius - .01f) / 20f);
            for (int y = high; y >= low; y--)
                for (int x = left; x <= right; x++)
                {
                    var support = new IntVector2(x, y + 1);
                    if (!PounceFloor(support)) continue;
                    position.y = (y + 1) * 20f + radius;
                    velocity.y = 0f;
                    velocity.x *= Mathf.Clamp01(physics.surfaceFriction * 2f);
                    return support;
                }
            return null;
        }

        internal IEnumerable<PrimitiveEdge> Air(PrimitiveNode from, bool drop)
        {
            if (drop && from.support == "floor")
            {
                if (OrdinaryJump.Profile(physics))
                {
                    var recess=Recess(from);
                    if (recess!=null) yield return recess;
                    var passage=PassageTransfer(from,false);
                    if (passage!=null) yield return passage;
                }
                var descent = PlatformDescent(from);
                if (descent != null) yield return descent;
                yield break;
            }
            bool beam = from.support == "beam" || from.support == "horizontalBeam";
            bool mouth = from.support == "corridor" || from.support == "pipe";
            if (drop ? !beam && !mouth : from.support != "floor" && !beam) yield break;
            bool confinedMouth = mouth && (Corridor(from.tile) ||
                Tile(from.tile).Terrain == Room.Tile.TerrainType.ShortcutEntrance);
            if (!drop && !HeadClear(from.tile)) yield break;
            if (!drop && (from.support=="floor" || from.support=="horizontalBeam") && OrdinaryJump.Profile(physics))
            {
                var shelf=ShelfJump(from);
                if (shelf!=null) yield return shelf;
            }
            if (!drop && from.support=="horizontalBeam" && OrdinaryJump.Profile(physics))
            {
                var passage=PassageTransfer(from,true);
                if (passage!=null) yield return passage;
            }
            if (!drop && (from.support=="floor" || from.support=="horizontalBeam") &&
                OrdinaryJump.VerticalProfile(physics) && BarRise.Clear(from.tile,from.support=="floor",knownTile,readTile))
            {
                var high=new PrimitiveNode(from.tile+new IntVector2(0,3),"horizontalBeam");
                if (At(high.tile).Contains(high))
                {
                    var rise=Edge("JumpTo",from,high,20,12,6);
                    rise.step.launchMode="bar_rise";
                    yield return rise;
                }
            }
            if (!drop && from.support == "floor" && OrdinaryJump.VerticalProfile(physics))
                for (int side = -1; side <= 1; side += 2)
                {
                    if(ShaftTurn.NarrowDrop(from.tile,side,knownTile,readTile))
                    {
                        var lower=new PrimitiveNode(from.tile+new IntVector2(side,-3),"floor");
                        if(At(lower.tile).Contains(lower))
                        {
                            var stepDown=Edge("JumpTo",from,lower,32,22,2);
                            stepDown.step.launchMode="short_drop";
                            yield return stepDown;
                        }
                    }
                    if (OrdinaryJump.Profile(physics))
                    {
                        var running = RunningJump(from, side);
                        if (running != null) yield return running;
                        foreach (var rl in RunningLedge(from, side)) yield return rl;
                    }
                    var raised = RaisedMouthJump(from, side);
                    if (raised != null && (Math.Abs(raised.step.landingTile[0] - from.tile.x) == 2 || OrdinaryJump.Profile(physics)))
                        yield return raised;
                }
            if (!drop && from.support == "beam")
            {
                foreach (var edge in PoleSideJumps(from)) yield return edge;
                if (OrdinaryJump.Profile(physics))
                    for (int side = -1; side <= 1; side += 2)
                    {
                        var bank = RelayJump(from, side, false);
                        if (bank != null) yield return bank;
                        var pole = RelayJump(from, side, true);
                        if (pole != null) yield return pole;
                    }
            }
            int hold = drop || from.support == "beam" ? 0 : Math.Max(1, Mathf.CeilToInt(physics.jumpHoldBoost / physics.jumpBoostDecay));
            int curveKind = from.support == "beam" ? 2 : drop ? 1 : 0;
            var curve = FlightCurve(curveKind, hold);
            float apex = 0f;
            foreach (float height in curve) apex = Math.Max(apex, height);
            // The same integrated native envelope bounds both search and collision
            // checks; low gravity and ability gains enlarge it automatically.
            int minY = Math.Max(0, from.tile.y + Mathf.FloorToInt(curve[curve.Length - 1] / 20f));
            // Native HangUnderVerticalBeam probes one tile (20) above the
            // head, measured from the rear tile center (10 above its bottom).
            // This widens only candidate lookup; every edge still sweeps both
            // native-radius chunks and the actual attachment snap below.
            int maxY = Math.Min(room.TileHeight - 1, from.tile.y + Mathf.CeilToInt((apex + physics.bodyLength + 20f + 10f) / 20f));
            for (int y = minY; y <= maxY; y++)
            {
                int dy = y - from.tile.y;
                int time = Math.Max(FlightTime(dy, false, curve, curveKind, hold), drop ? 0 : FlightTime(dy, true, curve, curveKind, hold));
                if(!drop)time=Math.Max(time,DescendingTime(dy*20f-20f-10f-physics.bodyLength,curve));
                if (time == 0) continue;
                float captureReach = !drop && dy > 0 ? 10f + physics.headRadius : 0f;
                int maxX = Mathf.FloorToInt((physics.runSpeed * time + captureReach) / 20f) + (confinedMouth ? 1 : 0);
                for (int x = Math.Max(0, from.tile.x - maxX); x <= Math.Min(room.TileWidth - 1, from.tile.x + maxX); x++)
                foreach (var to in At(new IntVector2(x, y)))
                {
                    airCandidates++;
                    if (to.Equals(from)) continue;
                    if (to.support == "pipe" && !PlayerMouth(to.tile)) continue;
                    if (!recordingReads && pruneWalkableJumps && !drop && WalkDominates(from, to)) continue;
                    if (!drop && from.support == "beam" && to.tile.x == from.tile.x) continue;
                    if (drop && (to.tile.y >= from.tile.y || to.support != "floor")) continue;
                    if (!drop && Math.Abs(to.tile.x - from.tile.x) <= 1 && to.tile.y == from.tile.y && to.support == from.support &&
                        (from.support != "floor" || ContinuousFloor(from.tile, to.tile))) continue;
                    int flight = 0, chosenHold = hold;
                    IntVector2 captureAxis = new IntVector2(0,0);
                    bool captured = false;
                    bool tryLip = false;
                    bool closedLanding = false;
                    if (to.support == "corridor")
                    {
                        var entry = EntryAt(to.tile);
                        var delta = to.tile - from.tile;
                        tryLip = from.support == "floor" && entry.CanCapture(delta);
                        if (from.support == "floor" && !tryLip) skippedCorridorCaptures++;
                        closedLanding = entry.BlockedLanding(delta, physics);
                    }
                    if (!drop && to.support == "pipe" && beam)
                        captured = CaptureTrajectory(from, to, chosenHold, out flight, out captureAxis);
                    else if (!drop && from.support == "floor" && (tryLip || to.support == "pipe" || to.support=="beam" || Ledge(from, to)))
                        for (chosenHold = hold; chosenHold >= 1; chosenHold--)
                            if (to.support=="beam" ? BeamCaptureTrajectory(from,to,chosenHold,out flight,out captureAxis) :
                                CaptureTrajectory(from,to,chosenHold,out flight,out captureAxis)) { captured=true;break; }
                    // A low, roofed aperture can be contacted on the first
                    // tick. Once acquisition is predicted, continued boost
                    // lifts the head above its one-cell entry window.
                    if (captured && to.support == "corridor" && captureAxis.x != 0 && flight < chosenHold &&
                        Known(to.tile + new IntVector2(0, 1)) && Tile(to.tile + new IntVector2(0, 1)).Solid)
                        chosenHold = flight;
                    if (!captured && closedLanding)
                    {
                        skippedCorridorLandings++;
                        continue;
                    }
                    if (!captured) chosenHold = hold;
                    // Raised poles use native head-cell acquisition and the
                    // controlled two-chunk X trajectory. The generic landing
                    // arc must not resurrect an unattached beam destination.
                    bool floorToBeam = !drop && from.support == "floor" && to.support == "beam";
                    bool possible = captured || !floorToBeam && to.support != "pipe" && Trajectory(from, to, drop, chosenHold, out flight);
                    if (!possible && !drop && hold > 1 && to.support == "corridor")
                        // A lower native jump arc can capture a low aperture without
                        // striking its roof. Do not relax the collision envelope.
                        for (chosenHold = hold - 1; chosenHold >= 1; chosenHold--)
                            if (Trajectory(from, to, false, chosenHold, out flight)) { possible = true; break; }
                    if (!possible) continue;
                    var edge = Edge(drop ? "DropFromBeam" : "JumpTo", from, to, flight + (drop ? 3 : 8), flight, chosenHold);
                    if (!drop) edge.step.launchMode = edge.step.InferredLaunchMode();
                    if (captured) edge.step.inward = new[] { captureAxis.x, captureAxis.y };
                    if (drop && mouth)
                    {
                        IntVector2 release;
                        MouthRelease(from, to, out release);
                        if (release.x != 0 || release.y != 0) edge.step.inward = new[] { release.x, release.y };
                        else if (Tile(from.tile).Terrain == Room.Tile.TerrainType.ShortcutEntrance && room.shortCutsReady)
                        { var outward = ShortcutDirection(from.tile); edge.step.inward = new[] { outward.x, outward.y }; }
                        else edge.step.inward = new[] { Math.Sign(to.tile.x - from.tile.x), -1 };
                    }
                    yield return edge;
                }
            }
        }

        private bool Ledge(PrimitiveNode from, PrimitiveNode to)
        {
            int side = Math.Sign(to.tile.x - from.tile.x);
            if (to.support != "floor" || side == 0 || to.tile.y <= from.tile.y) return false;
            var outside = to.tile + new IntVector2(-side,0);
            var wall = to.tile + new IntVector2(0,-1);
            // Native LedgeCrawl needs an open head-forward tile, a real wall in
            // front of the lower rear, and a known open approach to that wall.
            return Open(to.tile) && Open(outside) && Open(outside + new IntVector2(0,-1)) &&
                Known(wall) && Tile(wall).Solid;
        }

        private bool CaptureTrajectory(PrimitiveNode from, PrimitiveNode to, int hold, out int flight, out IntVector2 captureAxis)
        {
            trajectoryChecks++;
            flight = 0;
            captureAxis = new IntVector2(0, 0);
            bool narrow = to.support == "corridor" || to.support == "pipe";
            if (!narrow)
                return ContactLedgeTrajectory(from, to, hold, out flight, out captureAxis);
            Vector2 axis = NarrowAxis(to, from.tile, true);
            if (axis.sqrMagnitude == 0f)
                return false;
            if (to.support != "pipe" && axis.x != 0 && !Ledge(from, new PrimitiveNode(to.tile, "floor")))
                return false;
            bool sideJump = from.support == "beam";
            var curve = FlightCurve(sideJump ? 2 : 0, hold);
            var headCurve = FlightCurve(sideJump ? 3 : 5, hold);
            var preHeadCurve = sideJump ? null : FlightCurve(7, hold);
            var preRearCurve = sideJump ? null : FlightCurve(8, hold);
            var origin = room.MiddleOfTile(from.tile);
            var destination = room.MiddleOfTile(to.tile);
            float epsilon = CaptureEpsilon, side = axis.x, face = destination.x - side * 10f, top = to.tile.y * 20f;
            float maximumHead = origin.y + physics.bodyLength + Math.Max(FlightPeak(sideJump ? 2 : 0, hold), FlightPeak(sideJump ? 3 : 5, hold));
            if (maximumHead < top + physics.headRadius - epsilon)
                return false;
            float span = destination.x - origin.x;
            var previousRear = origin;
            var previousHead = origin + Vector2.up * physics.bodyLength;
            for (int tick = 1; tick < curve.Length; tick++)
            {
                float x = origin.x + Math.Sign(span) * Math.Min(Math.Abs(span), physics.runSpeed * tick);
                var rear = new Vector2(x, origin.y + curve[tick]);
                var head = new Vector2(x, origin.y + physics.bodyLength + headCurve[tick]);
                if (side != 0 && to.support != "pipe")
                {
                    rear = LedgeWallContact(rear, physics.rearRadius, to.tile.x, face, side);
                    head = LedgeWallContact(head, physics.headRadius, to.tile.x, face, side);
                    float lean = head.x - rear.x;
                    if (Math.Abs(lean) > physics.bodyLength)
                        return false;
                    head.y = rear.y + Mathf.Sqrt(Math.Max(0f, physics.bodyLength * physics.bodyLength - lean * lean));
                }

                if (!sideJump && curve[tick] >= curve[tick - 1])
                {
                    var preRear = new Vector2(x, origin.y + preRearCurve[tick]);
                    var preHead = new Vector2(x, origin.y + physics.bodyLength + preHeadCurve[tick]);
                    if (side != 0 && to.support != "pipe")
                    {
                        preRear = LedgeWallContact(preRear, physics.rearRadius, to.tile.x, face, side);
                        preHead = LedgeWallContact(preHead, physics.headRadius, to.tile.x, face, side);
                    }

                    if (!SweepChunks(previousHead, preHead, previousRear, preRear) || !SweepChunks(preHead, head, preRear, rear))
                        return false;
                }
                else if (!SweepChunks(previousHead, head, previousRear, rear))
                    return false;
                // Acquisition runs on native post-connection centers. The two
                // physical phase sweeps already sample the full prefix; do not
                // resweep an invented straight post-to-post interpolation.
                bool high = head.y >= top + physics.headRadius - epsilon && head.y <= top + 20f - physics.headRadius + epsilon;
                bool touching = side != 0 ? (head.x + side * physics.headRadius - face) * side >= -epsilon && (head.x - face) * side <= physics.headRadius && rear.y < top && Math.Abs(rear.x - (face - side * physics.rearRadius)) <= epsilon : Math.Abs(head.x - destination.x) <= 10f - physics.headRadius + epsilon;
                bool acquired;
                if (to.support == "pipe")
                {
                    var remaining = destination - head;
                    float inward = Vector2.Dot(remaining, axis);
                    float across = Math.Abs(remaining.x * axis.y - remaining.y * axis.x);
                    float previousInward = Vector2.Dot(destination - previousHead, axis);
                    acquired = previousInward > 0f && inward >= 0f && inward <= previousInward &&
                        inward <= 10f + physics.headRadius &&
                        across + physics.headRadius <= 10f + epsilon && CapturePose(head, rear, axis) &&
                        SweepChunks(head, destination, head - axis * physics.bodyLength, destination - axis * physics.bodyLength);
                }
                else
                {
                    acquired = high && touching && CapturePose(head, rear, axis);
                    // A full-size head can clear a one-cell opening for less
                    // than one tick on the descending arc. Test the crossed
                    // center plane against the same observed lip and sweep.
                    if (!acquired && side != 0 && previousHead.y > destination.y && head.y < destination.y)
                    {
                        float fraction = (previousHead.y - destination.y) / (previousHead.y - head.y);
                        var midHead = Vector2.Lerp(previousHead, new Vector2(x,head.y), fraction);
                        var midRear = Vector2.Lerp(previousRear, new Vector2(x,rear.y), fraction);
                        midHead = LedgeWallContact(midHead, physics.headRadius, to.tile.x, face, side);
                        midRear = LedgeWallContact(midRear, physics.rearRadius, to.tile.x, face, side);
                        acquired = (midHead.x + side * physics.headRadius - face) * side >= -epsilon &&
                            midRear.y < top && Math.Abs(midRear.x - (face - side * physics.rearRadius)) <= epsilon &&
                            SweepChunks(previousHead,midHead,previousRear,midRear) && CapturePose(midHead,midRear,axis) &&
                            SweepChunks(midHead,destination,midHead-axis*physics.bodyLength,destination-axis*physics.bodyLength);
                    }
                }
                if (acquired)
                {
                    flight = tick;
                    captureAxis = new IntVector2(Mathf.RoundToInt(axis.x), Mathf.RoundToInt(axis.y));
                    return true;
                }

                previousHead = head;
                previousRear = rear;
                if (curve[tick] < 0 && curve[tick] < curve[tick - 1] && origin.y + curve[tick] + physics.bodyLength < top)
                    break;
            }

            return false;
        }

        private Vector2 LedgeWallContact(Vector2 chunk,float radius,int column,float face,float side)
        {
            if((chunk.x+side*radius-face)*side<=0f)return chunk;
            int bottom=Mathf.FloorToInt((chunk.y-radius)/20f),upper=Mathf.FloorToInt((chunk.y+radius)/20f);
            for(int y=bottom;y<=upper;y++)
            {
                var wall=new IntVector2(column,y);
                if(!Known(wall)||!Tile(wall).Solid)continue;
                // Resolve real contact anywhere along the observed wall face,
                // including the low approach. Restricting it to the final lip
                // row makes the first rear collision look like tunnelling.
                chunk.x=face-side*radius;
                break;
            }
            return chunk;
        }

        private bool ContactLedgeTrajectory(PrimitiveNode from,PrimitiveNode to,int hold,out int flight,out IntVector2 captureAxis)
        {
            return ContactLedgeTrajectory(from, to, hold, out flight, out captureAxis, null, false);
        }

        private bool ContactLedgeTrajectory(PrimitiveNode from,PrimitiveNode to,int hold,out int flight,out IntVector2 captureAxis,
            Vector2? originOverride,bool running)
        {
            flight=0;captureAxis=new IntVector2(0,0);
            int side=Math.Sign(to.tile.x-from.tile.x);
            if(side==0||!Ledge(from,to))return false;
            float face=room.MiddleOfTile(to.tile).x-side*10f;
            var startRear=originOverride??room.MiddleOfTile(from.tile);
            var state=running?physics.BeginRunningJump(startRear,side):physics.BeginFlight(0,startRear,side,0f);
            bool clear=true;
            Action<PhysicsProfile.FlightState,bool> resolve=(current,afterConnection)=> {
                if(!afterConnection)
                {
                    ResolveLedgeChunk(ref current.head,ref current.headVelocity,physics.headRadius,current.previousHead,
                        to.tile.x,face,side,out current.headContactX,out current.headContactY);
                    ResolveLedgeChunk(ref current.rear,ref current.rearVelocity,physics.rearRadius,current.previousRear,
                        to.tile.x,face,side,out current.rearContactX,out current.rearContactY);
                    clear &= SweepChunks(current.previousHead,current.head,current.previousRear,current.rear);
                }
                else
                {
                    var headTile=room.GetTilePosition(current.head);
                    var headForward=headTile+new IntVector2(side,0);
                    var rearForward=room.GetTilePosition(current.rear)+new IntVector2(side,0);
                    var rearAbove=room.GetTilePosition(current.rear)+new IntVector2(0,1);
                    var headReverse=headTile+new IntVector2(-side,0);
                    var headDownTwo=headTile+new IntVector2(0,-2);
                    var headForwardAbove=headForward+new IntVector2(0,1);
                    clear &= Known(headForward)&&Known(rearForward)&&Known(rearAbove)&&Known(headReverse)&&Known(headDownTwo)&&Known(headForwardAbove);
                    current.headForwardSolid=Known(headForward)&&Tile(headForward).Solid;
                    current.rearForwardSolid=Known(rearForward)&&Tile(rearForward).Solid;
                    current.rearAboveSolid=Known(rearAbove)&&Tile(rearAbove).Solid;
                    current.headTileCenter=room.MiddleOfTile(headTile);
                    current.headReverseSolid=Known(headReverse)&&Tile(headReverse).Solid;
                    current.headDownTwoSolid=Known(headDownTwo)&&Tile(headDownTwo).Solid;
                    current.headForwardAboveSolid=Known(headForwardAbove)&&Tile(headForwardAbove).Solid;
                }
            };
            int budget=FlightCurve(0,hold).Length;
            int grabbedAt=0;
            for(int tick=1;tick<budget;tick++)
            {
                physics.AdvanceFlight(state,hold,resolve);
                if (running && state.ledgeGrabbed)
                    state.head = LedgeWallContact(state.head, physics.headRadius, to.tile.x, face, side);
                if(!clear||!SweepChunks(state.preConnectionHead,state.head,state.preConnectionRear,state.rear))return false;
                if(state.ledgeCaptured&&room.GetTilePosition(state.head).y==to.tile.y&&CapturePose(state.head,state.rear,new Vector2(side,0)))
                {flight=grabbedAt>0?grabbedAt:tick;captureAxis=new IntVector2(side,0);return true;}
                if(state.ledgeGrabbed&&room.GetTilePosition(state.head)+new IntVector2(side,1)==to.tile)
                    if(grabbedAt==0)grabbedAt=tick;
                if(state.rear.y<startRear.y&&state.rearVelocity.y<0f&&state.head.y<to.tile.y*20f)break;
            }
            return false;
        }

        private void ResolveLedgeChunk(ref Vector2 position,ref Vector2 velocity,float radius,Vector2 previous,
            int column,float face,int side,out int contactX,out int contactY)
        {
            contactX=contactY=0;
            var probe=position+Vector2.right*side*CaptureEpsilon;
            var contact=LedgeWallContact(probe,radius,column,face,side);
            if((contact.x-probe.x)*side<0f)
            {position.x=contact.x;velocity.x=0f;contactX=side;}
            if(position.y>=previous.y)return;
            int low=Mathf.FloorToInt((position.y-radius)/20f),high=Mathf.FloorToInt((previous.y-radius)/20f);
            int x=Mathf.FloorToInt(position.x/20f);
            for(int y=high;y>=low;y--)
            {
                var below=new IntVector2(x,y);
                if(!Known(below))continue;
                var terrain=Tile(below);
                if(!terrain.Solid&&terrain.Terrain!=Room.Tile.TerrainType.Floor)continue;
                float top=(y+1)*20f;
                if(previous.y-radius>=top&&position.y-radius<top)
                {position.y=top+radius;velocity.y=0f;contactY=-1;break;}
            }
        }

        internal static bool SameVerticalPole(Room room, IntVector2 hit, IntVector2 target, Func<IntVector2, bool> knownOpen)
        {
            if (hit.x != target.x) return false;
            int low = Math.Min(hit.y, target.y);
            int high = Math.Max(hit.y, target.y);
            for (int y = low; y <= high; y++)
            {
                var tile = new IntVector2(target.x, y);
                if (!knownOpen(tile) || !room.GetTile(tile).verticalBeam) return false;
            }
            return true;
        }

        internal static bool SameVerticalPoleOrUnder(Room room, IntVector2 headTile, IntVector2 target,
            Func<IntVector2, bool> knownOpen, Func<IntVector2, bool> canHangUnder)
        {
            return SameVerticalPole(room, headTile, target, knownOpen) ||
                headTile.x == target.x && canHangUnder(headTile) &&
                SameVerticalPole(room, headTile + new IntVector2(0, 1), target, knownOpen);
        }

        private bool BeamCaptureTrajectory(PrimitiveNode from, PrimitiveNode to, int hold, out int flight, out IntVector2 captureAxis)
        {
            trajectoryChecks++;
            flight = 0;
            captureAxis = new IntVector2(0, 0);
            if (to.support != "beam" || !Known(to.tile) || !Tile(to.tile).verticalBeam)
                return false;
            var origin = room.MiddleOfTile(from.tile);
            var below = from.tile + new IntVector2(0, -1);
            if (Known(below) && (Tile(below).Solid || Tile(below).Terrain == Room.Tile.TerrainType.Floor))
                origin.y = from.tile.y * 20f + physics.rearRadius;
            var destination = room.MiddleOfTile(to.tile);
            if (origin.y + physics.bodyLength + FlightPeak(5, hold) < (to.tile.y - 1) * 20f)
                return false;
            var state = physics.BeginBeamJump(origin, Math.Sign(destination.x - origin.x));
            bool risingGrip = OrdinaryJump.VerticalProfile(physics) && to.tile.y > from.tile.y;
            flight = PredictBeamGrip(physics, room, to.tile, state, hold, physics.FlightBudget(state),
                p => Known(p) && !Tile(p).verticalBeam,
                (h0, h1, r0, r1) => SweepChunks(h0, h1, r0, r1, risingGrip: risingGrip),
                Open, false);
            if (flight > 0) captureAxis = new IntVector2(0, 1);
            return flight > 0;
        }

        internal static int ResolveBeamHold(PhysicsProfile physics, Room room, IntVector2 target,
            Func<PhysicsProfile.FlightState> startState, int maxHold,
            Func<IntVector2, bool> canHangUnder, Func<Vector2, Vector2, Vector2, Vector2, bool> clear,
            out int chosenHold, Func<IntVector2, bool> canOpen = null, bool allowSamePole = false)
        {
            for (int h = Math.Max(1, maxHold); h >= 1; h--)
            {
                var state = startState();
                int flight = PredictBeamGrip(physics, room, target, state, h, physics.FlightBudget(state),
                    canHangUnder, clear, canOpen, allowSamePole);
                if (flight > 0)
                {
                    chosenHold = h;
                    return flight;
                }
            }
            chosenHold = 0;
            return 0;
        }

        internal static int PredictBeamGrip(PhysicsProfile physics, Room room, IntVector2 target,
            PhysicsProfile.FlightState state, int hold, int budget, Func<IntVector2, bool> canHangUnder,
            Func<Vector2, Vector2, Vector2, Vector2, bool> clear,
            Func<IntVector2, bool> canOpen = null, bool allowSamePole = false)
        {
            var destination = room.MiddleOfTile(target);
            int poleBottomY = target.y;
            if (allowSamePole && canOpen != null)
                while (poleBottomY > 0 && canOpen(new IntVector2(target.x, poleBottomY - 1)) &&
                    room.GetTile(target.x, poleBottomY - 1).verticalBeam)
                    poleBottomY--;
            float lowerBoundY = (poleBottomY - 1) * 20f;
            for (int tick = 1; tick <= budget; tick++)
            {
                // Native vertical-beam attachment is available throughout
                // rising, apex and falling phases whenever wantToGrab > 0.
                physics.AdvanceFlight(state, hold, null);
                if (state.headVelocity.y <= 0f && state.head.y < lowerBoundY)
                    break;
                if (!clear(state.previousHead, state.preConnectionHead, state.previousRear, state.preConnectionRear) ||
                    !clear(state.preConnectionHead, state.head, state.preConnectionRear, state.rear))
                    return 0;
                var head = state.head;
                var rear = state.rear;
                var headTile = room.GetTilePosition(head);
                bool direct = allowSamePole && canOpen != null
                    ? SameVerticalPole(room, headTile, target, canOpen)
                    : headTile == target;
                bool under = !direct && (allowSamePole && canOpen != null
                    ? headTile.x == target.x && canHangUnder(headTile) && SameVerticalPole(room, headTile + new IntVector2(0, 1), target, canOpen)
                    : headTile == target + new IntVector2(0, -1) && canHangUnder(headTile));
                if (direct || under)
                {
                    var attached = under ? room.MiddleOfTile(headTile) + Vector2.up * 5f : new Vector2(destination.x, head.y);
                    if (!clear(head, attached, rear, rear))
                        return 0;
                    return tick;
                }

                state.direction = physics.BeamSteer((head.x + rear.x) * .5f,
                    (state.headVelocity.x + state.rearVelocity.x) * .5f, destination.x, true);
            }

            return 0;
        }

        private bool CapturePose(Vector2 head, Vector2 rear, Vector2 axis)
        {
            Vector2 finalRear=head-axis*physics.bodyLength;
            int samples=CaptureSamples(physics.bodyLength);
            if(samples==0) return false;
            float epsilon=CaptureEpsilon;
            var oldRear=rear;
            for(int i=1;i<=samples;i++)
            {
                Vector2 offset=Vector2.Lerp(rear-head,finalRear-head,i/(float)samples);
                var next=head+(offset.sqrMagnitude>epsilon*epsilon?offset.normalized*physics.bodyLength:finalRear-head);
                if(!SweepChunks(head,head,oldRear,next)) return false;
                oldRear=next;
            }
            return true;
        }

        internal bool SweepChunks(Vector2 oldHead,Vector2 head,Vector2 oldRear,Vector2 rear, HashSet<IntVector2> pounceClearance = null, RisingBank ramp = null, bool risingGrip = false)
        {
            int samples=CaptureSamples(Math.Max(Vector2.Distance(oldHead,head),Vector2.Distance(oldRear,rear)));
            if(samples==0) return false;
            if (clearanceCells != null && pounceClearance == null && OpenSweep(oldHead, head, oldRear, rear))
                return true;
            for(int i=1;i<=samples;i++)
            {
                sweepSamples++;
                if(!ChunkClear(Vector2.Lerp(oldHead,head,i/(float)samples),physics.headRadius,head.y<oldHead.y,pounceClearance,ramp,risingGrip ? oldHead.y - (physics.headRadius - .5f) : float.PositiveInfinity) ||
                    !ChunkClear(Vector2.Lerp(oldRear,rear,i/(float)samples),physics.rearRadius,rear.y<oldRear.y,pounceClearance,ramp,risingGrip ? oldRear.y - (physics.rearRadius - .5f) : float.PositiveInfinity)) return false;
            }
            return true;
        }

        private float CaptureEpsilon
        {
            get
            {
                float radius=Math.Min(physics.headRadius,physics.rearRadius);
                float epsilon=radius/16f;
                return epsilon>0f?epsilon:radius;
            }
        }

        private int CaptureSamples(float distance)
        {
            float radius=Math.Min(physics.headRadius,physics.rearRadius);
            float spacing=radius*.5f;
            if(!(spacing>0f)) spacing=radius;
            // This is a work budget, not a geometric reach limit. Refuse an
            // undersampled capture rather than overflow or skip thin obstacles.
            double count=Math.Ceiling((double)distance/spacing);
            return count>512?0:Math.Max(1,(int)count);
        }

        private bool Trajectory(PrimitiveNode from, PrimitiveNode to, bool drop, int hold, out int flight)
        {
            trajectoryChecks++;
            flight = 0;
            bool compactLanding = to.support == "corridor" || to.support == "pipe";
            bool compactStart = from.support == "corridor" || from.support == "pipe";
            IntVector2 release = new IntVector2(0, 0);
            if (drop && compactStart && !MouthRelease(from, to, out release)) return false;
            var departure = from.tile + release;
            float targetY = LandingHeight(to.tile.y - departure.y, compactLanding);
            bool sideRelease = from.support == "beam" && to.tile.x != from.tile.x;
            bool downRelease = from.support == "beam" && to.tile.x == from.tile.x;
            int curveKind = sideRelease ? 2 : downRelease ? 6 : drop ? 1 : 0;
            var curve = FlightCurve(curveKind, hold);
            var headCurve = sideRelease ? FlightCurve(3, 0) : downRelease ? FlightCurve(4, 0) : drop ? curve : FlightCurve(5,hold);
            var preHeadCurve=curveKind==0?FlightCurve(7,hold):null;
            var preRearCurve=curveKind==0?FlightCurve(8,hold):null;
            flight = FlightTime(to.tile.y - departure.y, compactLanding, curve, curveKind, hold);
            float span = Math.Abs(to.tile.x - departure.x) * 20f;
            // Capture begins when the leading chunk center enters the aperture's
            // tile, rather than after it has traversed to the tile center.
            float captureInset = compactLanding && span > 0f ? ApertureInset : 0f;
            if (flight == 0 || span - captureInset > physics.runSpeed * flight) return false;
            if (!compactStart && !compactLanding && observedTiles != null)
            {
                bool? clear = TemplateClear(departure, to.tile, curveKind, hold, flight,
                    curve, headCurve, preRearCurve, preHeadCurve);
                if (clear.HasValue) return clear.Value;
            }
            float dx = (to.tile.x - departure.x) * 20f / flight;
            var mouth = room.MiddleOfTile(from.tile);
            var origin = room.MiddleOfTile(departure);
            Vector2 entryAxis = compactLanding ? NarrowAxis(to, from.tile, true) : Vector2.zero;
            Vector2 exitAxis = !compactStart ? Vector2.zero : release.x != 0 || release.y != 0 ?
                release.ToVector2() : NarrowAxis(from, to.tile, false);
            int exitTicks = Mathf.CeilToInt(Vector2.Distance(mouth, origin) / physics.runSpeed);
            if (exitTicks > 0 && !Sweep(mouth, origin, false, true, physics.bodyLength, physics.bodyLength, exitAxis)) return false;
            var previousFoot = origin;
            for (int tick = 1; tick <= flight; tick++)
            {
                float along = compactLanding ? Math.Sign(dx) * Math.Min(span, physics.runSpeed * tick) : dx * tick;
                var foot = origin + new Vector2(along, tick == flight ? targetY : curve[tick]);
                var destination = room.MiddleOfTile(to.tile);
                bool shrinking = compactLanding && Vector2.Distance(foot + new Vector2(0, physics.bodyLength), destination) <=
                    physics.bodyLength + Math.Max(physics.headRadius, physics.rearRadius);
                // Folding belongs only to the verified departure lip. Encountering
                // another narrow cell later in flight cannot restart that grace.
                bool emerging = compactStart && Vector2.Distance(foot, origin) <= physics.bodyLength;
                float previousHeadOffset = physics.bodyLength + headCurve[tick - 1] - curve[tick - 1];
                float headOffset = physics.bodyLength + headCurve[tick] - curve[tick];
                // Before native connection correction, Default standing briefly
                // extends the two chunks. Sweep this real ascent phase too;
                // the final descent uses the existing supported landing sweep.
                bool nativeAscent = curveKind == 0 && tick < flight && headCurve[tick] >= headCurve[tick - 1];
                if(nativeAscent)
                {
                    var prefixRear=origin+new Vector2(along,preRearCurve[tick]);
                    var prefixHead=origin+new Vector2(along,physics.bodyLength+preHeadCurve[tick]);
                    if(!SweepChunks(previousFoot+Vector2.up*previousHeadOffset,prefixHead,previousFoot,prefixRear)||
                        !SweepChunks(prefixHead,foot+Vector2.up*headOffset,prefixRear,foot))return false;
                }
                if ((!nativeAscent || shrinking || emerging) && !Sweep(previousFoot, foot, shrinking, emerging, previousHeadOffset, headOffset,
                    shrinking ? entryAxis : exitAxis)) return false;
                previousFoot = foot;
            }
            flight += exitTicks;
            return true;
        }

        private bool MouthRelease(PrimitiveNode from, PrimitiveNode to, out IntVector2 direction)
        {
            direction = new IntVector2(0, 0);
            bool pipe = Tile(from.tile).Terrain == Room.Tile.TerrainType.ShortcutEntrance;
            if (pipe && !room.shortCutsReady) return false;
            if (pipe)
                direction = ShortcutDirection(from.tile);
            else
            {
                if (!Corridor(from.tile)) return true;
                var above = from.tile + new IntVector2(0, 1);
                var below = from.tile + new IntVector2(0, -1);
                if (!Known(above) || !Known(below)) return false;
                // A downward shortcut can eject into a one-cell shaft. The next
                // cell must be open and unconfined; Trajectory sweeps both chunks.
                var left = from.tile + new IntVector2(-1, 0);
                var right = from.tile + new IntVector2(1, 0);
                if (Tile(above).Terrain == Room.Tile.TerrainType.ShortcutEntrance && PlayerMouth(above) &&
                    ShortcutDirection(above) == new IntVector2(0, -1) && Open(below) &&
                    Known(left) && Known(right) && Tile(left).Solid && Tile(right).Solid)
                    direction = new IntVector2(0, -1);
                else
                {
                    if (!Tile(above).Solid || !Floor(from.tile)) return false;
                    int side = Math.Sign(to.tile.x - from.tile.x);
                    if (side == 0) return false;
                    direction = new IntVector2(side, 0);
                }
            }
            var outside = from.tile + direction;
            return (direction.x != 0 || direction.y != 0) && Open(outside) && !Corridor(outside);
        }

        private Vector2 NarrowAxis(PrimitiveNode mouth, IntVector2 other, bool entering)
        {
            if (Tile(mouth.tile).Terrain == Room.Tile.TerrainType.ShortcutEntrance && room.shortCutsReady)
                return ShortcutDirection(mouth.tile).ToVector2() * (entering ? -1f : 1f);
            var delta = entering ? mouth.tile - other : other - mouth.tile;
            return EntryAt(mouth.tile).Axis(delta);
        }

        private float[] FlightCurve(int kind, int hold)
        {
            int key = kind * 1024 + hold;
            float[] cached;
            if (flights.TryGetValue(key, out cached)) return cached;
            return flights[key] = physics.FlightCurve(kind,hold);
        }

        private float FlightPeak(int kind, int hold)
        {
            int key = kind * 1024 + hold;
            float value;
            if (flightPeaks.TryGetValue(key, out value)) return value;
            value = 0f;
            foreach (float height in FlightCurve(kind, hold)) value = Math.Max(value, height);
            return flightPeaks[key] = value;
        }

        private static int DescendingTime(float target,float[] curve)
        {
            for(int tick=1;tick<curve.Length;tick++)
                if(curve[tick]<=curve[tick-1]&&curve[tick-1]>=target&&curve[tick]<=target)return tick;
            return 0;
        }

        private int FlightTime(int dy, bool compact, float[] curve, int kind, int hold)
        {
            long key = ((long)(kind * 1024 + hold) << 32) | (uint)(dy * 2 + (compact ? 1 : 0));
            int ticks;
            if (flightTimes.TryGetValue(key, out ticks)) return ticks;
            float target = LandingHeight(dy, compact);
            for (int tick = 1; tick < curve.Length; tick++)
                if (curve[tick] <= curve[tick - 1] && curve[tick - 1] >= target && curve[tick] <= target)
                    return flightTimes[key] = tick;
            return flightTimes[key] = 0;
        }

        private float LandingHeight(int dy, bool compact)
        {
            // A leading chunk captures anywhere inside the aperture, including
            // its lower clearance boundary; its center need not reach tile center.
            return dy * 20f - (compact ? physics.bodyLength + Math.Max(0f, 10f - physics.headRadius) : 0f);
        }

        private bool Sweep(Vector2 from, Vector2 to, bool shrinking, bool emerging, float previousHeadOffset, float headOffset, Vector2 axis)
        {
            if (clearanceCells != null && !shrinking && !emerging &&
                OpenSweep(new Vector2(from.x, from.y + previousHeadOffset),
                    new Vector2(to.x, to.y + headOffset), from, to)) return true;
            int samples = Math.Max(1, Mathf.CeilToInt(Vector2.Distance(from, to) / 4f));
            for (int i = 1; i <= samples; i++)
            {
                sweepSamples++;
                var foot = Vector2.Lerp(from, to, i / (float)samples);
                bool descending = to.y < from.y;
                if (shrinking || emerging)
                {
                    if (axis.sqrMagnitude < .5f) return false;
                    // Entry keeps the ballistic leading head as its anchor. Exit
                    // keeps the actual rear as its anchor. Both chunks must fit
                    // along the native passage axis, including the trailing tile.
                    Vector2 head = shrinking ? foot + new Vector2(0, physics.bodyLength) : foot + axis * physics.bodyLength;
                    Vector2 rear = shrinking ? head - axis * physics.bodyLength : foot;
                    if (!ChunkClear(head, physics.headRadius, descending) ||
                        !ChunkClear(rear, physics.rearRadius, descending)) return false;
                }
                else if (!ChunkClear(foot, physics.rearRadius, descending) ||
                    !ChunkClear(foot + new Vector2(0, Mathf.Lerp(previousHeadOffset, headOffset, i / (float)samples)), physics.headRadius, descending)) return false;
            }
            return true;
        }

        internal bool ChunkClear(Vector2 center, float radius, bool descending, HashSet<IntVector2> pounceClearance = null, RisingBank ramp = null, float previousBottom = float.PositiveInfinity)
        {
            float r = Math.Max(1f, radius - .5f);
            int minX = Mathf.FloorToInt((center.x - r) / 20f), maxX = Mathf.FloorToInt((center.x + r) / 20f);
            int minY = Mathf.FloorToInt((center.y - r) / 20f), maxY = Mathf.FloorToInt((center.y + r) / 20f);
            for (int x = minX; x <= maxX; x++) for (int y = minY; y <= maxY; y++)
            {
                var at = new IntVector2(x, y);
                var tile = observedTiles == null && !Known(at) ? unknownTile : Tile(at);
                // A body connection can nudge an ascending chunk downward while
                // both endpoints are still below the one-way platform top.
                bool floorContact = descending && tile.Terrain == Room.Tile.TerrainType.Floor &&
                    previousBottom >= (y + 1) * 20f && center.y - r < (y + 1) * 20f;
                bool open = OpenTile(tile) && !floorContact && (pounceClearance == null ||
                    tile.Terrain != Room.Tile.TerrainType.Slope && tile.Terrain != Room.Tile.TerrainType.ShortcutEntrance);
                if (open && pounceClearance == null) continue;
                // BodyChunk is circular. An AABB-only test invents collisions
                // against the lower/upper lip corners of a one-cell aperture.
                float nearestX = Mathf.Clamp(center.x, x * 20f, (x + 1) * 20f);
                float nearestY = Mathf.Clamp(center.y, y * 20f, (y + 1) * 20f);
                float dx = center.x - nearestX, dy = center.y - nearestY;
                if (dx * dx + dy * dy >= r * r) continue;
                if (!open)
                {
                    if (ramp != null && ramp.Contains(at)) continue;
                    if (pounceClearance != null && tile.Terrain == Room.Tile.TerrainType.Slope &&
                        !tile.AnyWater && !tile.wormGrass)
                    {
                        Room.SlopeDirection slopeDir;
                        if (NativeMovement.KnownSlopeDirection(room, at, knownTile, readTile, out slopeDir) &&
                            TerrainContact.Upward(slopeDir))
                        {
                            float x0 = Mathf.Clamp(center.x - r, x * 20f, (x + 1) * 20f);
                            float x1 = Mathf.Clamp(center.x + r, x * 20f, (x + 1) * 20f);
                            float maxPlane = Math.Max(NativeMovement.FloorSlopePlane(at, slopeDir, x0),
                                NativeMovement.FloorSlopePlane(at, slopeDir, x1));
                            if (center.y - r > maxPlane + 1f) continue;
                        }
                    }
                    return false;
                }
                pounceClearance.Add(at);
            }
            return true;
        }

        private bool PlayerMouth(IntVector2 tile)
        {
            if (!room.shortCutsReady || room.shortcuts == null) return false;
            foreach (var shortcut in room.shortcuts)
                if (shortcut.StartTile == tile)
                    return shortcut.shortCutType == ShortcutData.Type.Normal || shortcut.shortCutType == ShortcutData.Type.RoomExit;
            return false;
        }

        internal List<PrimitiveNode> PipeLandings(IntVector2 destination)
        {
            if (!Known(destination)) return emptyNodes;
            var outward = ShortcutDirection(destination);
            var landing = destination + outward;
            if ((outward.x == 0 && outward.y == 0) || !Open(landing)) return emptyNodes;
            var supported = At(landing);
            if (supported.Count > 0) return supported;
            // Only entrance tiles register a pipe node, never a midair floor.
            return Tile(destination).Terrain == Room.Tile.TerrainType.ShortcutEntrance ? At(destination) : emptyNodes;
        }

        internal IEnumerable<PrimitiveEdge> Pipes(PrimitiveNode from)
        {
            if (!room.shortCutsReady || room.shortcuts == null) yield break;
            foreach (var pipe in room.shortcuts)
            {
                if (pipe.shortCutType != ShortcutData.Type.Normal) continue;
                var mouth = pipe.StartTile;
                if (!Known(mouth)) continue;
                var inward = ShortcutDirection(mouth) * -1;
                if (inward.x == 0 && inward.y == 0) continue;
                var approach = mouth - inward;
                if (from.tile != mouth && from.tile != approach) continue;
                var destination = pipe.DestTile;
                foreach (var to in PipeLandings(destination))
                {
                    var edge = Edge("EnterPipe", from, to, 12f);
                    edge.step.takeoffTile = new[] { mouth.x, mouth.y };
                    edge.step.inward = new[] { inward.x, inward.y };
                    yield return edge;
                }
            }
        }
    }
}
