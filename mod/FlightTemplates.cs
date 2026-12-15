using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal sealed partial class PrimitiveGrid
    {
        // A template contains only relative positions. Neither visibility nor
        // collision results can follow it from one takeoff tile to another.
        private struct FlightSlice
        {
            internal int left, bottom, right, top;
            internal IntVector2 rear, head;
        }

        private readonly Dictionary<long, FlightSlice[]> flightTemplates = new Dictionary<long, FlightSlice[]>();
        internal long templateHits, templateDecisions;

        private bool? TemplateClear(IntVector2 from, IntVector2 to, int kind, int hold, int ticks,
            float[] rear, float[] head, float[] preRear, float[] preHead)
        {
            // Keep a one-pixel margin around translated float coordinates.
            // Extreme profiles and the capture sampler's work limit use the exact path.
            if (room.TileWidth > 16384 || room.TileHeight > 16384 || hold < 0 || hold > 255 ||
                physics.headRadius < 2 || physics.rearRadius < 2) return null;
            int dx = to.x - from.x, dy = to.y - from.y;
            long key = ((long)kind << 40) | ((long)hold << 32) | ((long)(ushort)dx << 16) | (ushort)dy;
            FlightSlice[] slices;
            if (!flightTemplates.TryGetValue(key, out slices))
            {
                slices = BuildTemplate(dx, dy, ticks, rear, head, preRear, preHead);
                flightTemplates.Add(key, slices);
            }
            else templateHits++;
            if (slices == null) return null;

            bool uncertain = false;
            foreach (var slice in slices)
            {
                // Every tick's final two centers are sampled by the exact sweep.
                if (!ClearCenter(from + slice.rear) || !ClearCenter(from + slice.head))
                {
                    templateDecisions++;
                    return false;
                }
                if (!uncertain)
                    uncertain = !OpenRectangle(from.x + slice.left, from.y + slice.bottom,
                        from.x + slice.right, from.y + slice.top);
            }
            if (uncertain) return null;
            templateDecisions++;
            return true;
        }

        private FlightSlice[] BuildTemplate(int dx, int dy, int ticks, float[] rear, float[] head,
            float[] preRear, float[] preHead)
        {
            var slices = new FlightSlice[ticks];
            float speed = dx * 20f / ticks;
            float radius = Math.Max(physics.headRadius, physics.rearRadius) + 1f;
            float lastX = 10, lastRear = 10, lastHead = 10 + physics.bodyLength + head[0] - rear[0];
            for (int t = 1; t <= ticks; t++)
            {
                float x = 10 + speed * t;
                float r = 10 + (t == ticks ? dy * 20f : rear[t]);
                float h = r + (physics.bodyLength + head[t] - rear[t]);
                float low = Math.Min(Math.Min(lastRear, lastHead), Math.Min(r, h));
                float high = Math.Max(Math.Max(lastRear, lastHead), Math.Max(r, h));
                if (preRear != null && t < ticks && head[t] >= head[t - 1])
                {
                    float a = 10 + preRear[t], b = 10 + physics.bodyLength + preHead[t];
                    low = Math.Min(low, Math.Min(a, b));
                    high = Math.Max(high, Math.Max(a, b));
                    if (CaptureSamples(high - low + Math.Abs(speed) + 2) == 0) return null;
                }
                if (!(low >= -327680 && high <= 327680)) return null;
                slices[t - 1] = new FlightSlice {
                    left = Mathf.FloorToInt((Math.Min(x, lastX) - radius) / 20f),
                    right = Mathf.FloorToInt((Math.Max(x, lastX) + radius) / 20f),
                    bottom = Mathf.FloorToInt((low - radius) / 20f),
                    top = Mathf.FloorToInt((high + radius) / 20f),
                    rear = new IntVector2(Mathf.FloorToInt(x / 20f), Mathf.FloorToInt(r / 20f)),
                    head = new IntVector2(Mathf.FloorToInt(x / 20f), Mathf.FloorToInt(h / 20f))
                };
                lastX = x;
                lastRear = r;
                lastHead = h;
            }
            return slices;
        }
    }
}
