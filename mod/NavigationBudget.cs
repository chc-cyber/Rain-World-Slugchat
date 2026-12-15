using System;
using System.Diagnostics;

namespace Slugchat
{
    // Game thread only. Each search returns unused time to the shared tick.
    internal sealed class NavigationBudget
    {
        // One clock for all slots. Controller inputs run inside orig(game),
        // before Survey; only foreground work can use the extra two milliseconds.
        internal static NavigationBudget Current;
        private readonly long slotBudget;
        private readonly long[] spent;
        private int slot;
        private long available;
        private bool startedTarget;
        internal double ElapsedMs { get { return (initial - remaining) * 1000d / Stopwatch.Frequency; } }
        private readonly long initial;
        private readonly long reserve;
        internal static long yields, resumes;
        private long remaining, started;
        private int nodes;
        internal NavigationBudget(double milliseconds, int nodeLimit = int.MaxValue, double foregroundExtra = 0, int actors = 1)
        {
            initial = remaining = (long)(Stopwatch.Frequency * milliseconds / 1000d);
            if (actors > 1)
            {
                spent = new long[5];
                slotBudget = remaining / Math.Min(4, actors);
            }
            nodes = nodeLimit;
            reserve = (long)(Stopwatch.Frequency * foregroundExtra / 1000d);
        }

        // Include the live start and geometry capture in the same tick. Leave
        // some room for the final indivisible node and reconstruction.
        internal void PrepareTarget(int actor)
        {
            Begin(true, actor);
            startedTarget = available > 0;
        }

        internal void Begin(bool foreground, int actor)
        {
            started = Stopwatch.GetTimestamp();
            available = remaining + (foreground ? reserve : 0);
            slot = actor >= 1 && actor <= 4 ? actor : 0;
            if (spent != null)
                available = Math.Min(available, slotBudget + (foreground ? reserve : 0) - spent[slot]);
            if (foreground) available -= 3 * Stopwatch.Frequency / 4000; // 0.75 ms, about one P95 expansion.
        }
        internal bool Take()
        {
            if (nodes <= 0 || !startedTarget && Stopwatch.GetTimestamp() - started >= available) return false;
            startedTarget = false;
            nodes--;
            return true;
        }
        internal void EndTarget() { startedTarget = false; }
        internal void Finish()
        {
            long elapsed = Stopwatch.GetTimestamp() - started;
            remaining -= elapsed;
            if (spent != null) spent[slot] += elapsed;
        }
    }
}
