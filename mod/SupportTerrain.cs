using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    public sealed class SupportTerrain
    {
        public int minX, maxY;
        public string[] rows;
        public int[][] beamFloors;
        public int[][] horizontalBeams, verticalBeams, slopes, waterSurface, wormGrass;
        public bool waterInverted, waterLethal, waterBrine;

        internal static SupportTerrain Read(Room room, Rect view)
        {
            int minX = Mathf.Max(0, Mathf.CeilToInt((view.xMin - 10f) / 20f));
            int maxX = Mathf.Min(room.TileWidth - 1, Mathf.CeilToInt((view.xMax - 10f) / 20f) - 1);
            int minY = Mathf.Max(0, Mathf.CeilToInt((view.yMin - 10f) / 20f));
            int maxY = Mathf.Min(room.TileHeight - 1, Mathf.CeilToInt((view.yMax - 10f) / 20f) - 1);
            int width = maxX - minX + 1, height = maxY - minY + 1;
            if (width <= 0 || height <= 0 || (long)width * height > 4096) return null;
            return ReadTiles(room, minX, minY, maxX, maxY, null, null);
        }

        internal static SupportTerrain ReadRoom(Room room, HashSet<IntVector2> playerMouths, HashSet<IntVector2> otherMouths)
        {
            return ReadTiles(room, 0, 0, room.TileWidth - 1, room.TileHeight - 1, playerMouths, otherMouths);
        }

        private static SupportTerrain ReadTiles(Room room, int minX, int minY, int maxX, int maxY,
            HashSet<IntVector2> playerMouths, HashSet<IntVector2> otherMouths)
        {
            int width = maxX - minX + 1, height = maxY - minY + 1;
            var rows = new string[height];
            var row = new char[width];
            List<int[]> beamFloors = null, horizontalBeams = null, verticalBeams = null;
            List<int[]> slopes = null, waterSurface = null, wormGrass = null;
            for (int y = maxY; y >= minY; y--)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    var tile = room.GetTile(x, y);
                    var terrain = tile.Terrain;
                    if (terrain == Room.Tile.TerrainType.Floor && tile.AnyBeam && !tile.AnyWater)
                        Add(ref beamFloors, new[] { x, y });
                    if (!tile.Solid && tile.horizontalBeam) Add(ref horizontalBeams, new[] { x, y });
                    if (!tile.Solid && tile.verticalBeam) Add(ref verticalBeams, new[] { x, y });
                    if (terrain == Room.Tile.TerrainType.Slope)
                        Add(ref slopes, new[] { x, y, SlopeCode(room.IdentifySlope(x, y)) });
                    if (!tile.Solid && tile.WaterSurface) Add(ref waterSurface, new[] { x, y });
                    if (tile.wormGrass) Add(ref wormGrass, new[] { x, y });
                    row[x - minX] = TileGlyph(tile, new IntVector2(x, y), playerMouths, otherMouths, true);
                }
                rows[maxY - y] = new string(row);
            }
            return new SupportTerrain { minX = minX, maxY = maxY, rows = rows,
                beamFloors = ToArray(beamFloors), horizontalBeams = ToArray(horizontalBeams),
                verticalBeams = ToArray(verticalBeams), slopes = ToArray(slopes),
                waterSurface = ToArray(waterSurface), wormGrass = ToArray(wormGrass),
                waterInverted = room.waterInverted,
                waterLethal = room.waterObject != null && room.waterObject.WaterIsLethal,
                waterBrine = room.waterObject != null && room.waterObject.WaterIsBrine };
        }

        internal static char TileGlyph(Room.Tile tile, IntVector2 point, HashSet<IntVector2> playerMouths,
            HashSet<IntVector2> otherMouths, bool supportGeometry)
        {
            var terrain = tile.Terrain;
            if (tile.Solid) return '#';
            if (terrain == Room.Tile.TerrainType.ShortcutEntrance)
                return playerMouths != null && playerMouths.Contains(point) ? 'O' :
                    otherMouths != null && otherMouths.Contains(point) ? 'X' : 'U';
            if (supportGeometry && tile.AnyWater) return '~';
            if (supportGeometry && terrain == Room.Tile.TerrainType.Slope) return '/';
            if (tile.verticalBeam) return '|';
            if (tile.horizontalBeam) return '-';
            if (tile.AnyWater) return '~';
            return terrain == Room.Tile.TerrainType.Floor ? '=' : '.';
        }

        internal static char GlyphAt(string[] grid, int column, int row, char outside = '?')
        {
            return grid != null && row >= 0 && row < grid.Length && grid[row] != null &&
                column >= 0 && column < grid[row].Length ? grid[row][column] : outside;
        }

        internal static bool HasPoint(int[][] points, int x, int y)
        {
            if (points != null)
                foreach (var point in points)
                    if (point[0] == x && point[1] == y) return true;
            return false;
        }

        private static void Add(ref List<int[]> cells, int[] cell)
        {
            if (cells == null) cells = new List<int[]>();
            cells.Add(cell);
        }

        private static int[][] ToArray(List<int[]> cells)
        {
            return cells == null ? null : cells.ToArray();
        }

        private static int SlopeCode(Room.SlopeDirection direction)
        {
            // The sign gives the change in world y with increasing world x.
            // Magnitude 1 is floor contact and 2 is ceiling contact.
            if (direction == Room.SlopeDirection.UpLeft) return 1;
            if (direction == Room.SlopeDirection.UpRight) return -1;
            if (direction == Room.SlopeDirection.DownRight) return 2;
            if (direction == Room.SlopeDirection.DownLeft) return -2;
            return 0;
        }
    }
}
