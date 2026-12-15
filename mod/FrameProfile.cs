using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;

namespace Slugchat
{
    // Render frames, not game ticks or OnGUI events. A monotone queue keeps the exact
    // one-second maximum without rescanning the window or allocating each frame.
    internal sealed class FrameTiming
    {
        private struct Frame { internal double time, seconds; }
        private Frame[] window = new Frame[128];
        private int first, count, lastFrame = -1;
        private double lastTime, smoothed;
        internal double Fps { get { return smoothed > 0 ? 1 / smoothed : 0; } }
        internal double MaxMs { get { return count == 0 ? 0 : window[first].seconds * 1000; } }

        internal void Sample(int frame, double now, double seconds)
        {
            if (frame == lastFrame || seconds <= 0 || Double.IsNaN(seconds) || Double.IsInfinity(seconds) ||
                Double.IsNaN(now) || Double.IsInfinity(now)) return;
            if (now < lastTime) { first = count = 0; smoothed = 0; }
            lastFrame = frame; lastTime = now;
            smoothed = smoothed == 0 ? seconds : smoothed + (seconds - smoothed) * (1 - Math.Exp(-seconds / .5));
            while (count > 0 && window[first].time <= now - 1) { first = (first + 1) % window.Length; count--; }
            while (count > 0 && window[(first + count - 1) % window.Length].seconds <= seconds) count--;
            if (count == window.Length)
            {
                var grown = new Frame[window.Length * 2];
                for (int i = 0; i < count; i++) grown[i] = window[(first + i) % window.Length];
                window = grown; first = 0;
            }
            window[(first + count++) % window.Length] = new Frame { time = now, seconds = seconds };
        }
    }

    internal static class FrameProfile
    {
        internal enum Part { Game, Native, Survey, Portal, Geometry, NativeRoutes, Threat, Publish }
        private static readonly long[] totals = new long[8];
        private static readonly StringBuilder rows = new StringBuilder();
        private static string path;
        internal static bool Enabled { get { return path != null; } }

        // Per-tick counters, separate from the process totals. The same seat
        // may resume an active action and a survey during a single update.
        internal enum NavCount
        {
            Observe, ContinueSurvey, LocalEscape, RepeatedScans, InspectedTiles, ActivePrepare, ActiveInvalid, BatchInvalid,
            ActiveStarts, ActiveResumes, ActiveExpanded, ActiveYields, ActiveNoProgress,
            ActiveOrigin, ActiveGeometry, ActivePhysics, ActiveDanger, ActivePolicy,
            ActiveRiskCost, ActiveDisallowed, ActiveMissingEdge,
            BatchStarts, BatchResumes, BatchExpanded, BatchYields, BatchNoProgress,
            BatchOrigin, BatchGeometry, BatchPhysics, BatchDanger, BatchPolicy,
            BatchRiskCost, BatchDisallowed, BatchMissingEdge,
            QaObserve, QaContinueSurvey, PairedReuse
        }
        private static readonly string[] names = Enum.GetNames(typeof(NavCount));
        private static readonly long[] counts = new long[4 * names.Length];
        internal static void Count(int slot, NavCount metric, long amount = 1)
        {
            if (Enabled && slot >= 1 && slot <= 4)
                counts[(slot - 1) * names.Length + (int)metric] += amount;
        }
        internal static void AppendNavigation(StringBuilder output, bool header)
        {
            if (header)
            {
                output.Append(",capturesTotal,inspectedTilesTotal,reusedObservationsTotal,topologyUpdatesTotal");
                for (int slot = 1; slot <= 4; slot++)
                    foreach (var name in names) output.Append(",p").Append(slot).Append(name);
            }
            else
            {
                output.Append(',').Append(NavigationGeometry.captures).Append(',').Append(NavigationGeometry.inspectedTiles)
                    .Append(',').Append(NavigationGeometry.reusedObservations).Append(',').Append(NavigationGeometry.topologyUpdates);
                foreach (var count in counts) output.Append(',').Append(count);
                Array.Clear(counts, 0, counts.Length);
            }
        }

        internal static void Enable(string destination)
        {
            path = destination;
            var header = new StringBuilder("tick,room,frame,frameMs,gameMs,nativeMs,surveyMs,portalMs,geometryMs,nativeRoutesMs,threatMs,publishMs,pollsTotal,surveysTotal,activeSurveysTotal,landmarkPlansTotal,gridBuildsTotal,edgeHitsTotal,edgeMissesTotal,plannerYieldsTotal,plannerResumesTotal,riskRestartsTotal,searchMs");
            AppendNavigation(header, true);
            File.WriteAllText(path, header.Append('\n').ToString());
        }

        internal struct Sample : IDisposable
        {
            private readonly Part part;
            private readonly long time;
            internal Sample(Part part)
            {
                this.part = part;
                time = Enabled ? Stopwatch.GetTimestamp() : 0;
            }
            public void Dispose()
            {
                if (time != 0) totals[(int)part] += Stopwatch.GetTimestamp() - time;
            }
        }

        internal static Sample Measure(Part part) { return new Sample(part); }

        internal static void Write(long tick, string room)
        {
            if (!Enabled) return;
            rows.Append(tick).Append(',').Append(room).Append(',').Append(Time.frameCount).Append(',');
            rows.Append((Time.unscaledDeltaTime * 1000f).ToString("F3", CultureInfo.InvariantCulture));
            foreach (long value in totals)
                rows.Append(',').Append((1000d * value / Stopwatch.Frequency).ToString("F3", CultureInfo.InvariantCulture));
            rows.Append(',').Append(System.Threading.Interlocked.Read(ref NavigationGeometry.polls))
                .Append(',').Append(NavigationGeometry.surveys).Append(',').Append(NavigationGeometry.activeSurveys)
                .Append(',').Append(NavigationGeometry.landmarkPlans).Append(',').Append(NavigationGeometry.gridBuilds)
                .Append(',').Append(NavigationGeometry.edgeHits).Append(',').Append(NavigationGeometry.edgeMisses)
                .Append(',').Append(NavigationBudget.yields).Append(',').Append(NavigationBudget.resumes)
                .Append(',').Append(PrimitivePlanner.Session.riskRestarts).Append(',')
                .Append((NavigationBudget.Current == null ? 0 : NavigationBudget.Current.ElapsedMs).ToString("F3", CultureInfo.InvariantCulture));
            AppendNavigation(rows, false);
            rows.Append('\n');
            Array.Clear(totals, 0, totals.Length);
            if (tick % 80 == 0) Flush();
        }

        internal static void Flush()
        {
            if (!Enabled || rows.Length == 0) return;
            try { File.AppendAllText(path, rows.ToString()); }
            catch (IOException) { path = null; }
            catch (UnauthorizedAccessException) { path = null; }
            finally { rows.Length = 0; }
        }
    }
}
