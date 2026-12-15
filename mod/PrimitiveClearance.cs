using System;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal sealed partial class PrimitiveGrid
    {
        // Only a captured grid owns an immutable view of remembered terrain.
        // Direct live-room fixtures still read their mutable source on each query.
        private const byte OpenCell = 1, OneWay = 2, Obstructed = 4;
        private readonly byte[] clearanceCells;
        private readonly int width, height;
        internal long clearSweeps;

        private void RefreshCell(IntVector2 tile)
        {
            var t = observedTiles[tile.x, tile.y];
            clearanceCells[tile.y * width + tile.x] = t == null ? (byte)0 :
                !OpenTile(t) ? Obstructed :
                t.Terrain == Room.Tile.TerrainType.Floor ? OneWay : OpenCell;
        }

        private bool ClearCenter(IntVector2 tile)
        {
            Read(tile);
            return (uint)tile.x < width && (uint)tile.y < height &&
                (clearanceCells[tile.y * width + tile.x] & (OpenCell | OneWay)) != 0;
        }

        private bool OpenRectangle(int left, int bottom, int right, int top)
        {
            // Even an unknown or blocked rectangle is a cache dependency.
            if (recordingReads)
            {
                reads.left = Math.Min(reads.left, left);
                reads.right = Math.Max(reads.right, right);
                reads.bottom = Math.Min(reads.bottom, bottom);
                reads.top = Math.Max(reads.top, top);
            }
            if (left < 0 || bottom < 0 || right >= width || top >= height || left > right || bottom > top)
                return false;
            for (int y = bottom; y <= top; y++)
            {
                int row = y * width;
                for (int i = row + left; i <= row + right; i++)
                    if (clearanceCells[i] != OpenCell) return false;
            }
            return true;
        }

        private bool OpenSweep(Vector2 oldHead, Vector2 head, Vector2 oldRear, Vector2 rear)
        {
            // Both center paths are linear. Round outwards past the exact sample
            // radius so a grazing corner or a one-way platform gets the full test.
            float radius = Math.Max(1.5f, Math.Max(physics.headRadius, physics.rearRadius));
            float left = Math.Min(Math.Min(oldHead.x, head.x), Math.Min(oldRear.x, rear.x));
            float right = Math.Max(Math.Max(oldHead.x, head.x), Math.Max(oldRear.x, rear.x));
            float bottom = Math.Min(Math.Min(oldHead.y, head.y), Math.Min(oldRear.y, rear.y));
            float top = Math.Max(Math.Max(oldHead.y, head.y), Math.Max(oldRear.y, rear.y));
            if (!OpenRectangle(Mathf.FloorToInt((left - radius) / 20f), Mathf.FloorToInt((bottom - radius) / 20f),
                Mathf.FloorToInt((right + radius) / 20f), Mathf.FloorToInt((top + radius) / 20f))) return false;
            clearSweeps++;
            return true;
        }
    }
}
