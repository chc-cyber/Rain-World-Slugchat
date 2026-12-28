using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    public sealed partial class Plugin
    {
        private const int GroundFoodApproaches = 5, AirFoodApproaches = 3;

        private struct ScoredFoodApproach
        {
            internal FoodApproachHint hint;
            internal float score;
            internal int order;
        }

        private static void AddFoodApproach(List<ScoredFoodApproach> candidates, FoodApproachHint hint, float score)
        {
            candidates.Add(new ScoredFoodApproach { hint = hint, score = score, order = candidates.Count });
        }

        private static bool SameFoodApproachGroup(FoodApproachHint left, FoodApproachHint right)
        {
            if (left.finish != right.finish || left.at[1] != right.at[1]) return false;
            if (left.beam == null || right.beam == null) return left.beam == right.beam;
            return left.beam[0] == right.beam[0] && left.beam[2] == right.beam[2];
        }

        private static FoodApproachHint RankFoodApproaches(List<ScoredFoodApproach> candidates, int limit)
        {
            if (candidates.Count == 0) return null;
            candidates.Sort((left, right) => left.score == right.score ? left.order.CompareTo(right.order) :
                left.score.CompareTo(right.score));
            var options = new List<FoodApproachHint> { candidates[0].hint };
            // Preserve the incumbent for old readers and keep different levels
            // and rods ahead of adjacent stances serving the same action.
            foreach (var candidate in candidates)
            {
                if (options.Count >= limit) break;
                if (!options.Exists(hint => SameFoodApproachGroup(hint, candidate.hint))) options.Add(candidate.hint);
            }
            foreach (var candidate in candidates)
            {
                if (options.Count >= limit) break;
                if (!options.Contains(candidate.hint)) options.Add(candidate.hint);
            }
            var primary = options[0];
            if (options.Count > 1) primary.alternatives = options.GetRange(1, options.Count - 1).ToArray();
            return primary;
        }

        private bool FoodTileVisible(Room room, IntVector2 at)
        {
            return at.x >= 0 && at.y >= 0 && at.x < room.TileWidth && at.y < room.TileHeight &&
                Visible(room, room.MiddleOfTile(at));
        }

        private bool FoodApproachClear(Room room, IntVector2 at)
        {
            if (!FoodTileVisible(room, at)) return false;
            var tile = room.GetTile(at);
            return !tile.Solid && !tile.wormGrass && !tile.AnyWater && tile.Terrain != Room.Tile.TerrainType.ShortcutEntrance;
        }

        private bool FoodApproachFloor(Room room, IntVector2 at)
        {
            var floor = at + new IntVector2(0, -1);
            if (!FoodApproachClear(room, at) || !FoodTileVisible(room, floor)) return false;
            var tile = room.GetTile(floor);
            return !tile.wormGrass && (tile.Solid || tile.Terrain == Room.Tile.TerrainType.Floor);
        }

        private FoodApproachHint FindFoodApproach(Room room, Landmark fruit)
        {
            if (!fruit.x.HasValue || !fruit.y.HasValue) return null;
            var candidates = new List<ScoredFoodApproach>();
            float range = NavigationEntities.GraspRange(fruit);
            var point = new Vector2(fruit.x.Value, fruit.y.Value);
            for (int col = fruit.tileX - 2; col <= fruit.tileX + 2; col++)
                for (int row = fruit.tileY - 8; row <= fruit.tileY + 1; row++)
                {
                    var at = new IntVector2(col, row);
                    if (!FoodApproachFloor(room, at)) continue;
                    float dx = Math.Abs(room.MiddleOfTile(at).x - fruit.x.Value);
                    float rise = fruit.y.Value - (row * 20f + 26f);
                    bool headroom = FoodApproachClear(room, at + new IntVector2(0, 1));
                    var head = new Vector2(room.MiddleOfTile(at).x, row * 20f + 26f);
                    string finish = dx * dx + rise * rise <= range * range && room.VisualContact(head, point) ? "pickup" :
                        headroom && rise >= 18 && rise <= 52 && dx <= 22 ? "jump" : null;
                    if (finish != null)
                    {
                        float score = dx + Math.Abs(rise) * .25f + (finish == "jump" ? 20f : 0f);
                        AddFoodApproach(candidates, new FoodApproachHint { at = new[] { col, row }, finish = finish }, score);
                    }
                    if (!headroom) continue;
                    for (int beamCol = col - 1; beamCol <= col + 1; beamCol++)
                    {
                        var beam = new IntVector2(beamCol, row);
                        if (!FoodApproachClear(room, beam) || !room.GetTile(beam).verticalBeam) continue;
                        var above = new IntVector2(0, 1);
                        var tip = beam;
                        while (FoodApproachClear(room, tip + above) && room.GetTile(tip + above).verticalBeam)
                            tip += above;
                        if (tip.y <= row || !FoodApproachClear(room, tip + above) ||
                            !FoodApproachClear(room, tip + above + above)) continue;
                        float beamRise = fruit.y.Value - (tip.y + 2) * 20f;
                        float beamDx = Math.Abs(room.MiddleOfTile(beam).x - fruit.x.Value);
                        if (beamRise < 18 || beamRise > 48 || beamDx > 28) continue;
                        float score = 55f + dx + beamDx + beamRise * .1f;
                        AddFoodApproach(candidates, new FoodApproachHint { at = new[] { col, row },
                            beam = new[] { beamCol, row, tip.y }, finish = "beam" }, score);
                    }
                }
            return RankFoodApproaches(candidates, GroundFoodApproaches);
        }

        private FoodApproachHint FindFoodAirApproach(Room room, Landmark fruit)
        {
            if (!fruit.x.HasValue || !fruit.y.HasValue) return null;
            var candidates = new List<ScoredFoodApproach>();
            // A rod can be several columns from an airborne pickup window.
            for (int column = fruit.tileX - 8; column <= fruit.tileX + 8; column++)
                for (int row = fruit.tileY - 7; row <= fruit.tileY + 3; row++)
                {
                    var tip = new IntVector2(column, row);
                    var above = new IntVector2(column, row + 1);
                    if (!FoodAirRod(room, tip) || !FoodApproachClear(room, above) ||
                        room.GetTile(above).verticalBeam || !FoodApproachClear(room, new IntVector2(column, row + 2)))
                        continue;
                    float offset = fruit.x.Value - room.MiddleOfTile(tip).x;
                    if (Math.Abs(offset) < 45f || Math.Abs(offset) > 165f) continue;
                    int direction = Math.Sign(offset);
                    var stances = FindFoodAirStances(room, tip, direction);
                    if (stances.Count == 0) continue;
                    int[] landing;
                    float score;
                    if (!PredictFoodAirPickup(room, fruit, tip, direction, out landing, out score)) continue;
                    foreach (var stance in stances)
                        AddFoodApproach(candidates, new FoodApproachHint { at = new[] { stance.x, stance.y },
                            beam = new[] { column, stance.y, row }, direction = direction, landing = landing,
                            finish = "air_pickup" }, score);
                }
            return RankFoodApproaches(candidates, AirFoodApproaches);
        }

        private bool FoodAirRod(Room room, IntVector2 tile)
        { return FoodApproachClear(room, tile) && room.GetTile(tile).verticalBeam; }

        private List<IntVector2> FindFoodAirStances(Room room, IntVector2 tip, int direction)
        {
            int bottom = tip.y;
            while (bottom > tip.y - 8 && FoodAirRod(room, new IntVector2(tip.x, bottom - 1))) bottom--;
            var stances = new List<IntVector2>();
            for (int row = bottom; row < tip.y; row++)
                for (int side = -1; side <= 1; side++)
                {
                    var stance = new IntVector2(tip.x + side * direction, row);
                    if (FoodApproachFloor(room, stance) && FoodApproachClear(room, new IntVector2(stance.x, row + 1)) &&
                        !room.GetTile(new IntVector2(stance.x, row - 1)).AnyWater)
                        stances.Add(stance);
                }
            return stances;
        }

        private bool FoodAirChunkClear(Room room, float x, float y, bool descending)
        {
            const float radius = 7f;
            for (int col = (int)Math.Floor((x - radius) / 20f); col <= (int)Math.Floor((x + radius) / 20f); col++)
                for (int row = (int)Math.Floor((y - radius) / 20f); row <= (int)Math.Floor((y + radius) / 20f); row++)
                {
                    var at = new IntVector2(col, row);
                    if (!FoodApproachClear(room, at)) return false;
                    var kind = room.GetTile(at).Terrain;
                    if (kind == Room.Tile.TerrainType.Slope || descending && kind == Room.Tile.TerrainType.Floor)
                        return false;
                }
            return true;
        }

        private bool FoodAirLanding(Room room, int column, int row)
        {
            var at = new IntVector2(column, row);
            if (!FoodApproachFloor(room, at)) return false;
            var floor = room.GetTile(new IntVector2(column, row - 1));
            float x = column * 20f + 10f, foot = row * 20f + 8f;
            return !floor.AnyWater && FoodAirChunkClear(room, x, foot, true) &&
                FoodAirChunkClear(room, x, foot + 17f, true);
        }

        private bool PredictFoodAirPickup(Room room, Landmark fruit, IntVector2 tip, int direction,
            out int[] landing, out float score)
        {
            landing = null;
            score = float.MaxValue;
            // Approximate ordinary BeamTip movement for ranking. Pickup and contact still require game receipts.
            float startX = tip.x * 20f + 10f - 3f * direction;
            float startHead = tip.y * 20f + 41f, previousX = startX, previousFoot = startHead - 17f;
            float range = NavigationEntities.GraspRange(fruit);
            var point = new Vector2(fruit.x.Value, fruit.y.Value);
            for (int step = 0; step <= 84; step++)
            {
                float t = step * .5f;
                float x = startX + 4.2f * t * direction;
                float head = startHead + (8.3f - .4f * t) * t;
                float foot = head - 17f;
                bool descending = foot < previousFoot;
                if (descending)
                {
                    int row = (int)Math.Floor((previousFoot - 8f) / 20f);
                    float contact = row * 20f + 8f;
                    if (foot <= contact)
                    {
                        float impact = previousX + (x - previousX) * (previousFoot - contact) / (previousFoot - foot);
                        int col = (int)Math.Floor(impact / 20f);
                        if (FoodAirLanding(room, col, row))
                        {
                            if (score > 1f || row > tip.y - 2 ||
                                !FoodAirChunkClear(room, impact, contact, true) ||
                                !FoodAirChunkClear(room, impact, contact + 17f, true)) return false;
                            int first = col, last = col;
                            for (int n = 0; n < 2 && FoodAirLanding(room, last + direction, row); n++) last += direction;
                            if (last == col) return false;
                            if (FoodAirLanding(room, first - direction, row)) first -= direction;
                            landing = new[] { Math.Min(first, last), Math.Max(first, last), row };
                            return true;
                        }
                    }
                }
                if (!FoodAirChunkClear(room, x, foot, descending) || !FoodAirChunkClear(room, x, head, descending))
                    return false;
                if (t >= 6f)
                {
                    var sample = new Vector2(x, head);
                    float distance = (point - sample).sqrMagnitude / (range * range);
                    if (distance < score && distance <= 1f && room.VisualContact(sample, point)) score = distance;
                }
                previousX = x;
                previousFoot = foot;
            }
            return false;
        }

        private NativeSegmentHint FoodSegment(RoomTravel paths, NativeSegmentBudget budget,
            Dictionary<IntVector2, NativeSegmentHint> queried, int[] support, ref bool queryAvailable)
        {
            var target = new IntVector2(support[0], support[1]);
            NativeSegmentHint segment;
            if (queried.TryGetValue(target, out segment)) return segment;
            if (!queryAvailable) return null;
            int slicesBefore = budget.queriesLeft;
            segment = paths.QueryNativeSegment(target, budget);
            queried.Add(target, segment);
            // A cached terminal result, including native_no_path, spends no slice.
            queryAvailable = budget.queriesLeft == slicesBefore;
            return segment;
        }

        private static float FoodStanceDistance(int[] at, Vector2 foot)
        {
            float x = at[0] * 20f + 10f - foot.x, y = at[1] * 20f + 10f - foot.y;
            return x * x + y * y;
        }

        private void SurveyFoodApproaches(Room room, Player actor, List<Landmark> marks,
            RoomTravel paths, NativeSegmentBudget budget, Dictionary<IntVector2, NativeSegmentHint> queried)
        {
            if (actor.FoodInStomach >= actor.MaxFoodInStomach) return;
            var candidates = new List<Landmark>();
            foreach (var mark in marks)
            {
                if (mark.kind != "food" || mark.itemType != "DangleFruit") continue;
                mark.foodApproach = FindFoodApproach(room, mark);
                mark.foodAirApproach = FindFoodAirApproach(room, mark);
                candidates.Add(mark);
            }
            candidates.Sort((a, b) => Vector2.Distance(new Vector2(a.x.Value, a.y.Value), actor.mainBodyChunk.pos)
                .CompareTo(Vector2.Distance(new Vector2(b.x.Value, b.y.Value), actor.mainBodyChunk.pos)));
            bool queryAvailable = true;
            var foot = actor.bodyChunks[1].pos;
            var footTile = room.GetTilePosition(foot);
            foreach (var mark in candidates)
            {
                var floor = mark.foodApproach == null ? null : mark.foodApproach.at;
                var air = mark.foodAirApproach == null ? null : mark.foodAirApproach.at;
                bool needsAirPath = air != null && (footTile.x != air[0] || footTile.y != air[1]);
                bool airFirst = needsAirPath && (floor == null || FoodStanceDistance(air, foot) < FoodStanceDistance(floor, foot));
                if (airFirst) mark.foodAirSegment = FoodSegment(paths, budget, queried, air, ref queryAvailable);
                if (floor != null) mark.nativeSegment = FoodSegment(paths, budget, queried, floor, ref queryAvailable);
                if (needsAirPath && !airFirst)
                    mark.foodAirSegment = FoodSegment(paths, budget, queried, air, ref queryAvailable);
            }
            foreach (var mark in candidates)
            {
                if (mark.nativeSegment != null && mark.nativeSegment.status != "insufficient" ||
                    mark.foodAirSegment != null && mark.foodAirSegment.status != "insufficient") continue;
                var at = mark.foodApproach == null ? new IntVector2(mark.tileX, mark.tileY) :
                    new IntVector2(mark.foodApproach.at[0], mark.foodApproach.at[1]);
                int slicesBefore = budget.queriesLeft;
                mark.foodRecovery = paths.FoodRecovery(at, budget, queryAvailable);
                queryAvailable &= budget.queriesLeft == slicesBefore;
            }
        }
    }
}
