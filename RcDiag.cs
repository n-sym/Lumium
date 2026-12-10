using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;

namespace RadianceCascadesTML;

/// <summary>
/// Rolling in-memory diagnostics, exported on demand (ExportDiagnostics keybind — unbound by
/// default, bindable in Settings -> Controls — or RCTML_DIAG=1).
///
/// WHY NOT A LOG FILE
///   The things this pipeline fails at are one-frame events: a reallocation storm, a GC hitch,
///   a layer pass that suddenly costs 11 ms. An average hides them and a log file only has them
///   if verbose logging was already on - which is exactly what must not be on by default on a
///   player's machine (one 10-minute session wrote 857 KB of which ~95% was the same three
///   lines repeated once a second).
///
///   So the numbers are kept in a fixed ring that costs one struct copy per frame, appends to
///   nothing, and survives until the next frame overwrites it. When something feels wrong the
///   player presses one key and the last ~30 s lands on disk with a summary above it.
///
/// The ring is deliberately numeric-only: no strings, no allocation, no formatting in the hot
/// path. Formatting happens once, inside <see cref="Export"/>.
/// </summary>
internal static class RcDiag
{
    /// <summary>One frame's numbers. 104 bytes (padded: 8-byte stamp + 22 floats + sbyte),
    /// so the whole 16384-entry ring is 16384 * 104 ≈ 1.7 MB.</summary>
    internal struct FrameSample
    {
        public long Stamp;           // Stopwatch.GetTimestamp() at the sample (sub-microsecond)
        public float FrameMs;        // high-precision frame interval from previous sample (0 if discontinuity)
        public float Fps;
        public float UpdateMs;       // Cpu_UpdateFrame (Main.Update)
        public float DrawMs;         // Cpu_TotalFrame (Main.DoDraw)
        public float RtFrameMs;      // world-RT block, whole frame
        public float RtVanillaMs;
        public float RtCaptureMs;
        public float RtUploadMs;
        public float GpuFrameMs;     // our GI block on the GPU
        public float RcMs;           // the cascade chain, the part that dominates it
        public float JfaMs;
        public float MergeMs;
        public float BlockMs;
        public float RelitMs;
        // Per-cascade GPU ms (c0..c6 exact; c7 holds c7+ if CascadeCount > 8).
        public float Rc0, Rc1, Rc2, Rc3, Rc4, Rc5, Rc6, Rc7;
        public sbyte RcTop;          // highest active cascade id (-1 if GPU timing off)
    }

    private static float GetRcLevel(in FrameSample f, int c) => c switch
    {
        0 => f.Rc0,
        1 => f.Rc1,
        2 => f.Rc2,
        3 => f.Rc3,
        4 => f.Rc4,
        5 => f.Rc5,
        6 => f.Rc6,
        _ => f.Rc7,
    };

    private const int Capacity = 16384;            // ~273 s at 60 fps, ~113 s at 144 fps (~1.7 MB)
    private static readonly FrameSample[] _ring = new FrameSample[Capacity];
    private static int _head;
    private static int _count;
    private static long _lastStamp;

    internal static int Count => _count;

    /// <summary>Push one frame. Called once per rendered frame after EndCpu(Cpu_TotalFrame); no allocation, no logging.</summary>
    internal static void Record()
    {
        long now = Stopwatch.GetTimestamp();
        long prev = _lastStamp;
        _lastStamp = now;

        float dtMs = 0f;
        if (prev != 0L)
        {
            double raw = (now - prev) * 1000.0 / Stopwatch.Frequency;
            if (raw > 0.05 && raw < 500.0)
                dtMs = (float)raw;
        }

        int rcTop = RcProfiler.LastRcTopCascade;
        float rc7Plus = RcProfiler.GetRcLevelLast(7);
        for (int c = 8; c < RcProfiler.MaxRcLevels; c++)
            rc7Plus += RcProfiler.GetRcLevelLast(c);

        var s = new FrameSample
        {
            Stamp = now,
            FrameMs = dtMs,
            Fps = dtMs > 0.01f ? (1000f / dtMs) : Main.frameRate,
            UpdateMs = RcProfiler.GetLast(ProfileMetric.Cpu_UpdateFrame),
            DrawMs = RcProfiler.GetLast(ProfileMetric.Cpu_TotalFrame),
            RtFrameMs = RcProfiler.GetLast(ProfileMetric.Cpu_RtFrameTotal),
            RtVanillaMs = RcProfiler.GetLast(ProfileMetric.Cpu_RtFrameVanilla),
            RtCaptureMs = RcProfiler.GetLast(ProfileMetric.Cpu_RtFrameCapture),
            RtUploadMs = RcProfiler.GetLast(ProfileMetric.Cpu_RtFrameUpload),
            GpuFrameMs = RcProfiler.GetLast(ProfileMetric.Gpu_TotalFrame),
            RcMs = RcProfiler.GetLast(ProfileMetric.Gpu_RcCascades),
            JfaMs = RcProfiler.GetLast(ProfileMetric.Gpu_JfaSdf),
            MergeMs = RcProfiler.GetLast(ProfileMetric.Gpu_GbufferMerge),
            BlockMs = RcProfiler.GetLast(ProfileMetric.Gpu_BlockLight),
            RelitMs = RcProfiler.GetLast(ProfileMetric.Gpu_RelightComposite),
            Rc0 = RcProfiler.GetRcLevelLast(0),
            Rc1 = RcProfiler.GetRcLevelLast(1),
            Rc2 = RcProfiler.GetRcLevelLast(2),
            Rc3 = RcProfiler.GetRcLevelLast(3),
            Rc4 = RcProfiler.GetRcLevelLast(4),
            Rc5 = RcProfiler.GetRcLevelLast(5),
            Rc6 = RcProfiler.GetRcLevelLast(6),
            Rc7 = rc7Plus,
            RcTop = (sbyte)Math.Clamp(rcTop, -1, 7),
        };

        _ring[_head] = s;
        _head = (_head + 1) % Capacity;
        if (_count < Capacity) _count++;
    }

    /// <summary>Reset the interval baseline when the game was paused or reloading, so the first
    /// sample after a stall does not report the stall as a frame time.</summary>
    internal static void BreakContinuity() => _lastStamp = 0L;

    /// <summary>Clear the diagnostic ring buffer (paired with RcProfiler.ResetStats for clean A/B captures).</summary>
    internal static void Reset()
    {
        _head = 0;
        _count = 0;
        _lastStamp = 0L;
    }

    internal readonly struct DiagSummary
    {
        public readonly int Frames;
        public readonly int Intervals;
        public readonly float AvgFps, Low10Fps, Low1Fps, Low01Fps;
        public readonly float StutterPct, Over16Pct, Over33Pct;
        public readonly float FtP50, FtP90, FtP99, FtMax, FtMean;
        public readonly float DrawMean, DrawP99;
        public readonly float RtMean, RtP99, RtMax;
        public readonly float GpuMean, GpuP99;
        public readonly float RcMean, RcP99;
        public readonly string FilePath;

        public DiagSummary(
            int frames, int intervals,
            float avgFps, float low10Fps, float low1Fps, float low01Fps,
            float stutterPct, float over16Pct, float over33Pct,
            float ftP50, float ftP90, float ftP99, float ftMax, float ftMean,
            float drawMean, float drawP99,
            float rtMean, float rtP99, float rtMax,
            float gpuMean, float gpuP99,
            float rcMean, float rcP99,
            string filePath)
        {
            Frames = frames; Intervals = intervals;
            AvgFps = avgFps; Low10Fps = low10Fps; Low1Fps = low1Fps; Low01Fps = low01Fps;
            StutterPct = stutterPct; Over16Pct = over16Pct; Over33Pct = over33Pct;
            FtP50 = ftP50; FtP90 = ftP90; FtP99 = ftP99; FtMax = ftMax; FtMean = ftMean;
            DrawMean = drawMean; DrawP99 = drawP99;
            RtMean = rtMean; RtP99 = rtP99; RtMax = rtMax;
            GpuMean = gpuMean; GpuP99 = gpuP99;
            RcMean = rcMean; RcP99 = rcP99;
            FilePath = filePath;
        }
    }

    /// <summary>
    /// Write the ring + a summary + the live configuration to
    /// <paramref name="dir"/>/diag_&lt;timestamp&gt;.txt. Returns the path, or null.
    /// Formatting is the only place this class allocates.
    /// </summary>
    internal static string Export(string dir, string header = null)
        => Export(dir, header, out _, "diag");

    internal static string Export(string dir, string header, out DiagSummary summary, string filePrefix = "diag")
    {
        summary = default;
        try
        {
            if (string.IsNullOrEmpty(dir)) return null;
            Directory.CreateDirectory(dir);
            string safePrefix = string.IsNullOrWhiteSpace(filePrefix) ? "diag" : filePrefix;
            string path = Path.Combine(dir, $"{safePrefix}_{DateTime.Now:yyyyMMdd_HHmmss}.txt");

            int n = _count;
            var idx = new int[n];
            int start = (_head - n + Capacity) % Capacity;
            for (int i = 0; i < n; i++) idx[i] = (start + i) % Capacity;

            // Summary over valid frame intervals (exclude continuity breaks where FrameMs == 0).
            var intervalList = new List<float>(n);
            for (int i = 0; i < n; i++)
            {
                float dt = _ring[idx[i]].FrameMs;
                if (dt > 0.05f) intervalList.Add(dt);
            }
            var intervals = intervalList.ToArray();
            Array.Sort(intervals);

            var updArr = Field(n, idx, static f => f.UpdateMs);
            var drawArr = Field(n, idx, static f => f.DrawMs);
            var rtArr = Field(n, idx, static f => f.RtFrameMs);
            var gpuArr = Field(n, idx, static f => f.GpuFrameMs);
            var rcArr = Field(n, idx, static f => f.RcMs);
            var jfaArr = Field(n, idx, static f => f.JfaMs);

            int ni = intervals.Length;
            float ftMean = ni > 0 ? Mean(intervals) : 0f;
            float avgFps = ftMean > 0.01f ? 1000f / ftMean : 0f;
            float low10 = ni > 0 ? RcProfiler.TailLowFpsSorted(intervals, ni, 0.10f) : 0f;
            float low1 = ni > 0 ? RcProfiler.TailLowFpsSorted(intervals, ni, 0.01f) : 0f;
            float low01 = ni > 0 ? RcProfiler.TailLowFpsSorted(intervals, ni, 0.001f) : 0f;
            float ftP50 = ni > 0 ? RcProfiler.PercentileSorted(intervals, ni, 0.50f) : 0f;
            float ftP90 = ni > 0 ? RcProfiler.PercentileSorted(intervals, ni, 0.90f) : 0f;
            float ftP99 = ni > 0 ? RcProfiler.PercentileSorted(intervals, ni, 0.99f) : 0f;
            float ftMax = ni > 0 ? intervals[ni - 1] : 0f;
            float stutterThresh = MathF.Max(ftP50 * 2f, ftP50 + 8f);
            int stutters = 0, over16 = 0, over33 = 0;
            for (int i = 0; i < ni; i++)
            {
                float v = intervals[i];
                if (v > stutterThresh) stutters++;
                if (v > 16.67f) over16++;
                if (v > 33.33f) over33++;
            }
            float stutPct = ni > 0 ? 100f * stutters / ni : 0f;
            float o16Pct = ni > 0 ? 100f * over16 / ni : 0f;
            float o33Pct = ni > 0 ? 100f * over33 / ni : 0f;

            summary = new DiagSummary(
                frames: n, intervals: ni,
                avgFps: avgFps, low10Fps: low10, low1Fps: low1, low01Fps: low01,
                stutterPct: stutPct, over16Pct: o16Pct, over33Pct: o33Pct,
                ftP50: ftP50, ftP90: ftP90, ftP99: ftP99, ftMax: ftMax, ftMean: ftMean,
                drawMean: n > 0 ? Mean(drawArr) : 0f,
                drawP99: n > 0 ? RcProfiler.PercentileSorted(drawArr, n, 0.99f) : 0f,
                rtMean: n > 0 ? Mean(rtArr) : 0f,
                rtP99: n > 0 ? RcProfiler.PercentileSorted(rtArr, n, 0.99f) : 0f,
                rtMax: n > 0 ? rtArr[n - 1] : 0f,
                gpuMean: n > 0 ? Mean(gpuArr) : 0f,
                gpuP99: n > 0 ? RcProfiler.PercentileSorted(gpuArr, n, 0.99f) : 0f,
                rcMean: n > 0 ? Mean(rcArr) : 0f,
                rcP99: n > 0 ? RcProfiler.PercentileSorted(rcArr, n, 0.99f) : 0f,
                filePath: path);

            int maxRcTop = -1;
            for (int i = 0; i < n; i++)
            {
                int top = _ring[idx[i]].RcTop;
                if (top > maxRcTop) maxRcTop = top;
            }
            maxRcTop = Math.Min(maxRcTop, 7);

            var sb = new StringBuilder(32 * 1024);
            sb.AppendLine("RadianceCascadesTML diagnostics");
            sb.AppendLine($"exported   {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"frames     {n} of {Capacity} slots ({intervals.Length} continuous intervals)");
            if (header != null) sb.AppendLine(header);
            sb.AppendLine();
            sb.AppendLine("[summary]");
            sb.AppendLine($" fps               : " + FpsStat(intervals));
            sb.AppendLine($" frame interval ms : " + Stat(intervals, includeP999: true));
            sb.AppendLine($" cpu update ms     : " + Stat(updArr));
            sb.AppendLine($" cpu draw ms       : " + Stat(drawArr));
            sb.AppendLine($" rt block ms       : " + Stat(rtArr));
            sb.AppendLine($" gpu gi block ms   : " + Stat(gpuArr));
            sb.AppendLine($" gpu rc ms         : " + Stat(rcArr));
            sb.AppendLine($" gpu jfa+sdf ms    : " + Stat(jfaArr));
            for (int c = 0; c <= maxRcTop; c++)
            {
                int lvl = c;
                sb.AppendLine($" gpu rc c{lvl} ms      : " + Stat(Field(n, idx, f => GetRcLevel(in f, lvl))));
            }
            sb.AppendLine();
            sb.AppendLine("[last " + n + " frames]  (ms)");
            sb.Append("  t_s      dt   fps   upd  draw  rtBlk  rtVan  rtCap   rtUp  gpuGi     rc   jfa  merge   blk  relit");
            for (int c = 0; c <= maxRcTop; c++)
                sb.Append(string.Format(CultureInfo.InvariantCulture, " {0,5}", $"rc{c}"));
            sb.AppendLine();
            long t0Stamp = n > 0 ? _ring[idx[0]].Stamp : 0L;
            double invFreq = 1.0 / Stopwatch.Frequency;
            for (int i = 0; i < n; i++)
            {
                var f = _ring[idx[i]];
                double tSec = (f.Stamp - t0Stamp) * invFreq;
                sb.Append(string.Format(CultureInfo.InvariantCulture,
                    " {0,6:F3} {1,6:F2} {2,5:F1} {3,5:F2} {4,5:F2} {5,6:F2} {6,6:F2} {7,6:F2} {8,6:F2} {9,6:F2} {10,6:F2} {11,5:F2} {12,6:F2} {13,5:F2} {14,6:F2}",
                    tSec, f.FrameMs, f.Fps, f.UpdateMs, f.DrawMs, f.RtFrameMs, f.RtVanillaMs, f.RtCaptureMs, f.RtUploadMs,
                    f.GpuFrameMs, f.RcMs, f.JfaMs, f.MergeMs, f.BlockMs, f.RelitMs));
                for (int c = 0; c <= maxRcTop; c++)
                    sb.Append(string.Format(CultureInfo.InvariantCulture, " {0,5:F2}", GetRcLevel(in f, c)));
                sb.AppendLine();
            }

            File.WriteAllText(path, sb.ToString());
            return path;
        }
        catch (Exception e)
        {
            ModLoggerSafe("[rc] diag export failed: " + e.Message);
            return null;
        }
    }

    private static float[] Field(int n, int[] idx, Func<FrameSample, float> get)
    {
        var a = new float[n];
        for (int i = 0; i < n; i++) a[i] = get(_ring[idx[i]]);
        Array.Sort(a);
        return a;
    }

    private static string FpsStat(float[] sortedMs)
    {
        int n = sortedMs.Length;
        if (n == 0) return "(no samples)";
        float meanMs = Mean(sortedMs);
        float avgFps = meanMs > 0.01f ? 1000f / meanMs : 0f;
        float low10 = RcProfiler.TailLowFpsSorted(sortedMs, n, 0.10f);
        float low1 = RcProfiler.TailLowFpsSorted(sortedMs, n, 0.01f);
        float low01 = RcProfiler.TailLowFpsSorted(sortedMs, n, 0.001f);
        float p50 = RcProfiler.PercentileSorted(sortedMs, n, 0.50f);
        float stutterThresh = MathF.Max(p50 * 2f, p50 + 8f);
        int stutters = 0, over16 = 0, over33 = 0;
        for (int i = 0; i < n; i++)
        {
            float v = sortedMs[i];
            if (v > stutterThresh) stutters++;
            if (v > 16.67f) over16++;
            if (v > 33.33f) over33++;
        }
        return string.Format(CultureInfo.InvariantCulture,
            "avg={0:F1}  10%low={1:F1}  1%low={2:F1}  0.1%low={3:F1}  (stut={4:F1}%  >16.7ms={5:F1}%  >33.3ms={6:F1}%)",
            avgFps, low10, low1, low01, 100f * stutters / n, 100f * over16 / n, 100f * over33 / n);
    }

    private static string Stat(float[] sorted, bool includeP999 = false)
    {
        int n = sorted.Length;
        if (n == 0) return "(no samples)";
        float p50 = RcProfiler.PercentileSorted(sorted, n, 0.50f);
        float p90 = RcProfiler.PercentileSorted(sorted, n, 0.90f);
        float p95 = RcProfiler.PercentileSorted(sorted, n, 0.95f);
        float p99 = RcProfiler.PercentileSorted(sorted, n, 0.99f);
        float max = sorted[n - 1];
        float mean = Mean(sorted);
        if (includeP999)
        {
            float p999 = RcProfiler.PercentileSorted(sorted, n, 0.999f);
            return string.Format(CultureInfo.InvariantCulture,
                "p50={0:F2}  p90={1:F2}  p95={2:F2}  p99={3:F2}  p99.9={4:F2}  max={5:F2}  mean={6:F2}",
                p50, p90, p95, p99, p999, max, mean);
        }
        return string.Format(CultureInfo.InvariantCulture,
            "p50={0:F2}  p90={1:F2}  p95={2:F2}  p99={3:F2}  max={4:F2}  mean={5:F2}",
            p50, p90, p95, p99, max, mean);
    }

    private static float Mean(float[] sorted)
    {
        double sum = 0;
        for (int i = 0; i < sorted.Length; i++) sum += sorted[i];
        return (float)(sum / Math.Max(1, sorted.Length));
    }

    /// <summary>Live configuration + the dump-directory contract, so a report is self-describing.</summary>
    internal static string Header()
    {
        var main = Main.instance;
        var sb = new StringBuilder(512);
        sb.Append($"screen     {Main.screenWidth}x{Main.screenHeight}  zoom={(Main.GameViewMatrix?.Zoom.X ?? 0f):F3}");
        sb.Append($"  offScreenRange={Main.offScreenRange}");
        sb.AppendLine();
        sb.Append($"rt         {main?.tileTarget?.Width ?? -1}x{main?.tileTarget?.Height ?? -1} (tileTarget)");
        sb.AppendLine();
        string cfg = LightingSystem.Instance?.DiagConfigSummary();
        if (!string.IsNullOrEmpty(cfg))
        {
            sb.Append("rc_cfg     ").AppendLine(cfg);
        }
        return sb.ToString();
    }

    private static void ModLoggerSafe(string s)
    {
        try { ModContent.GetInstance<LightingSystem>()?.Mod?.Logger?.Warn(s); } catch { }
    }

    // ---- chat notices -----------------------------------------------------------
    // A dump is invisible in play: the only evidence it happened is a line in client.log,
    // which the player has to go and find. So every dump/export also says so in chat.
    //
    // Queued rather than written immediately because half of these fire from inside
    // Main.DoDraw (AutoDumpTick / FrameSequenceTick) and Main.NewText touches the chat
    // monitor, which the draw phase is reading. The queue is drained from ProcessTriggers -
    // the update phase - so the line lands one frame later, which nobody can perceive.
    //
    // One struct per notice, no formatting here: the caller formats, once per dump.
    private static readonly Queue<(string Text, byte R, byte G, byte B)> _notices = new();

    /// <summary>Colour of a notice that says work was done (dump written, export landed).</summary>
    internal static readonly Color NoticeInfoColor = new(120, 200, 255);
    /// <summary>Colour of a notice that says work failed. Never used for anything that also
    /// logs an error: the log is the diagnosis, this is the "look at the log" nudge.</summary>
    internal static readonly Color NoticeWarnColor = new(255, 150, 90);

    internal static void Notify(string text, Color color)
    {
        if (string.IsNullOrEmpty(text)) return;
        // A dump that throws every frame must not fill the chat: drop the oldest instead.
        if (_notices.Count >= 8) _notices.Dequeue();
        _notices.Enqueue((text, color.R, color.G, color.B));
    }

    internal static void NotifyInfo(string text) => Notify(text, NoticeInfoColor);
    internal static void NotifyWarn(string text) => Notify(text, NoticeWarnColor);

    /// <summary>Drop anything still queued. Called on world unload so a notice raised just
    /// before leaving is not shown minutes later in the next world, where it would look
    /// like that world's dump.</summary>
    internal static void ClearNotices() => _notices.Clear();

    /// <summary>Push queued notices into the chat. Called once per frame from the update phase.</summary>
    internal static void FlushNotices()
    {
        while (_notices.Count > 0)
        {
            var n = _notices.Dequeue();
            try { Main.NewText(n.Text, n.R, n.G, n.B); }
            catch (Exception e) { ModLoggerSafe("[rc] chat notice failed: " + e.Message); }
        }
    }

    /// <summary>Path relative to the save folder. An absolute path is ~60 characters before it
    /// reaches the part that matters, and the chat window has no horizontal scroll.</summary>
    internal static string ShortPath(string full)
    {
        try
        {
            string root = Main.SavePath;
            if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(full)) return full;
            return Path.GetRelativePath(root, full);
        }
        catch { return full; }
    }
}
