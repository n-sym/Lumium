using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace RadianceCascadesTML;

/// <summary>
/// Deterministic Underworld dynamic-light GPU stress test (activated by RC_STRESS_TEST=1).
///
/// Pins the player in an open Underworld cavern pocket (maximum GI/lava/fog pressure), then sweeps
/// N = 2^4 .. 2^10 (16 .. 1024) deterministic dynamic lights injected via Lighting.AddLight:
///   - Warmup: 90 frames in Underworld + 20-frame baseline (N = 0)
///   - Per stage:
///       * Spawn N lights for 30 frames (fixed-seed nested prefix across the viewport)
///       * Sample at frame +10 (and collect steady-state frames +10..+29)
///       * Rest 50 frames with 0 synthetic lights
///   - Writes a formatted Markdown/ASCII table to <SavePath>/radiance_rts/stress_table.txt
///     (plus a timestamped archive copy) and logs it to client.log.
/// </summary>
internal static class LightStressTest
{
    public const int FixedSeed = 20261130;
    private const int MinPow = 4;   // 2^4 = 16
    private const int MaxPow = 10;  // 2^10 = 1024
    private const int StageCount = MaxPow - MinPow + 1;
    private const int MaxLights = 1 << MaxPow;

    private const int WarmupFrames = 90;
    private const int BaselineFrames = 20;
    private const int ActiveFrames = 30;
    private const int DumpOffsetFrame = 10;
    private const int RestFrames = 50;

    private enum Phase : byte
    {
        Idle,
        Warmup,
        Baseline,
        Active,
        Rest,
        Done,
    }

    private struct SyntheticLight
    {
        public float NormX; // [-0.46, +0.46] of screen width
        public float NormY; // [-0.44, +0.44] of screen height
        public float R, G, B;
    }

    private struct Sample
    {
        public float Dt, Fps, Draw, GpuGi, Rc, Merge, Blk, Relit;
        public float Rc0, Rc1, Rc2, Rc3, Rc4, Rc5, Rc6;
        public int DynLights;
        public bool GpuValid;   // false => GPU timestamp queries were off/not ready; print N/A
    }

    private struct StageReport
    {
        public int LightCount;
        public Sample AtFrame10;
        public Sample Median;
        public Sample PeakRc;
        public int SampleCount;
    }

    private static readonly bool _envEnabled = Environment.GetEnvironmentVariable("RC_STRESS_TEST") == "1";
    private static readonly bool _singleLightEnv = Environment.GetEnvironmentVariable("RC_SINGLE_LIGHT_TEST") == "1";
    private static readonly string _pngDir = Environment.GetEnvironmentVariable("RC_STRESS_PNG_DIR");
    private static readonly SyntheticLight[] _lights = BuildDeterministicLights();
    private static readonly List<Sample> _stageSamples = new(ActiveFrames);
    private static readonly List<StageReport> _reports = new(StageCount + 1);

    private static Phase _phase = Phase.Idle;
    private static int _stageIdx; // 0 .. StageCount - 1
    private static int _phaseFrame;
    private static bool _hellPlaced;
    private static bool _singleEnvPrepared;
    private static Vector2 _hellPos;
    private static int _hellTileX, _hellTileY;
    private static long _lastFrameTs;

    // Values the single-light run overrides, restored on completion or Reset so a test
    // cannot leave sun/sky light disabled and volumetric fog turned off in memory.
    private static bool _savedSingleEnv;
    private static float _savedSunSky;
    private static bool _savedFogAuto;
    private static float _savedFogStrength;

    internal static bool Enabled => _envEnabled || _singleLightEnv;
    internal static bool SingleLightMode => _singleLightEnv;
    internal static volatile bool SuppressOtherLights;
    internal static volatile bool InRefDumpWindow;
    internal static bool Active => Enabled && _phase != Phase.Idle && _phase != Phase.Done;
    internal static bool Completed => _phase == Phase.Done;

    private static SyntheticLight[] BuildDeterministicLights()
    {
        var rng = new Random(FixedSeed);
        var arr = new SyntheticLight[MaxLights];
        for (int i = 0; i < MaxLights; i++)
        {
            // Spread across the visible screen in vivid rainbow/prism hues
            float nx = (float)(rng.NextDouble() * 0.92 - 0.46);
            float ny = (float)(rng.NextDouble() * 0.88 - 0.44);
            float hue = (float)rng.NextDouble();
            HsvToRgb(hue, 0.88f, 1.15f, out float r, out float g, out float b);
            arr[i] = new SyntheticLight { NormX = nx, NormY = ny, R = r, G = g, B = b };
        }
        return arr;
    }

    private static void HsvToRgb(float h, float s, float v, out float r, out float g, out float b)
    {
        float h6 = (h - MathF.Floor(h)) * 6f;
        int sector = (int)h6;
        float f = h6 - sector;
        float p = v * (1f - s);
        float q = v * (1f - s * f);
        float t = v * (1f - s * (1f - f));
        (r, g, b) = sector switch
        {
            0 => (v, t, p),
            1 => (q, v, p),
            2 => (p, v, t),
            3 => (p, q, v),
            4 => (t, p, v),
            _ => (v, p, q),
        };
    }

    private static void RestoreSingleLightEnv()
    {
        if (!_savedSingleEnv) return;
        _savedSingleEnv = false;
        QualityPanel.Values[ConfigIdx.SunSkyLightRow] = _savedSunSky;
        QualityPanel.SetFogAuto(_savedFogAuto);
        QualityPanel.SetFogStrength(_savedFogStrength);
        QualityPanel.OnChanged?.Invoke(QualityPanel.Values);
        DynamicLightCapture.MarkStaticDirty();
    }

    internal static void Reset()
    {
        RestoreSingleLightEnv();
        _phase = Phase.Idle;
        _stageIdx = 0;
        _phaseFrame = 0;
        _hellPlaced = false;
        _singleEnvPrepared = false;
        _lastFrameTs = 0;
        _stageSamples.Clear();
        _reports.Clear();
        // A single-light run sets this true to mute every real dynamic light. If it was
        // interrupted before its own cleanup, leaving it set would silently black out the
        // entire game's dynamic lighting for the rest of the session.
        SuppressOtherLights = false;
        InRefDumpWindow = false;
    }

    /// <summary>
    /// Called during Update (PostUpdateEverything, right before DynamicLightCapture.EndUpdate)
    /// so injected lights flow through the exact Lighting.AddLight capture path.
    /// </summary>
    internal static void OnUpdateInjectLights()
    {
        if (!Enabled || Main.gameMenu || Main.netMode != NetmodeID.SinglePlayer || _phase == Phase.Done) return;

        if (_singleLightEnv)
        {
            if (_phase == Phase.Idle)
            {
                _phase = Phase.Warmup;
                _phaseFrame = 0;
                _stageSamples.Clear();
                _reports.Clear();
            }
            if (!_singleEnvPrepared)
            {
                _singleEnvPrepared = true;
                _savedSunSky = QualityPanel.Values[ConfigIdx.SunSkyLightRow];
                _savedFogAuto = Sky.SkySettings.FogAuto;
                _savedFogStrength = Sky.SkySettings.FogEnabled ? Sky.SkySettings.FogStrength : 0f;
                _savedSingleEnv = true;
                QualityPanel.Values[ConfigIdx.SunSkyLightRow] = 0f;
                QualityPanel.SetFogAuto(false);
                QualityPanel.SetFogStrength(0f);
                QualityPanel.OnChanged?.Invoke(QualityPanel.Values);
                DynamicLightCapture.MarkStaticDirty();
            }
            Main.dayTime = false;
            Main.time = 16200.0; // midnight
            Main.cloudAlpha = 0f;
            Main.numClouds = 0;
            PinPlayerInEmptySky();
            SuppressOtherLights = false;
            Lighting.AddLight(_hellPos, 1.8f, 1.8f, 1.8f);
            SuppressOtherLights = true;
            return;
        }

        if (_phase == Phase.Idle)
        {
            _phase = Phase.Warmup;
            _phaseFrame = 0;
            _stageIdx = 0;
            _stageSamples.Clear();
            _reports.Clear();
        }

        PinPlayerInUnderworld();

        if (_phase == Phase.Active)
        {
            int n = 1 << (MinPow + _stageIdx);
            float cx = Main.screenPosition.X + Main.screenWidth * 0.5f;
            float cy = Main.screenPosition.Y + Main.screenHeight * 0.5f;
            float w = Math.Max(320f, Main.screenWidth);
            float h = Math.Max(240f, Main.screenHeight);
            for (int i = 0; i < n; i++)
            {
                ref readonly var l = ref _lights[i];
                Lighting.AddLight(new Vector2(cx + l.NormX * w, cy + l.NormY * h), l.R, l.G, l.B);
            }
        }
    }

    /// <summary>
    /// Called once per rendered frame right after RcDiag.Record() so GPU timestamps are fresh.
    /// </summary>
    internal static void OnAfterDrawFrame()
    {
        if (!Enabled || Main.gameMenu || _phase == Phase.Idle || _phase == Phase.Done) return;

        long now = Stopwatch.GetTimestamp();
        // Environment.TickCount64 has ~15.6 ms granularity, so every "dt" it produced was a
        // quantised multiple of a frame and the stress table could not resolve real pacing.
        float dt = _lastFrameTs == 0
            ? 0f
            : (float)((now - _lastFrameTs) * 1000.0 / Stopwatch.Frequency);
        _lastFrameTs = now;

        if (_singleLightEnv)
        {
            _phaseFrame++;
            InRefDumpWindow = (_phaseFrame >= 57 && _phaseFrame <= 66);
            if (_phaseFrame >= 40 && _phaseFrame < 60)
                _stageSamples.Add(CaptureSample(dt));

            if (_phaseFrame == 60)
            {
                _reports.Add(BuildStageReport(1, _stageSamples, 0));
                DumpNamedPngIfRequested("single_out.png");
                QualityPanel.Values[ConfigIdx.RelightViewRow] = 1f; // 1: GI Light Field
                QualityPanel.OnChanged?.Invoke(QualityPanel.Values);
            }
            else if (_phaseFrame == 66)
            {
                DumpNamedPngIfRequested("single_gi.png");
                QualityPanel.Values[ConfigIdx.RelightViewRow] = 0f;
                QualityPanel.OnChanged?.Invoke(QualityPanel.Values);
                RestoreSingleLightEnv();
                SuppressOtherLights = false;
                InRefDumpWindow = false;
                _phase = Phase.Done;
                ExportTable();
            }
            return;
        }

        switch (_phase)
        {
            case Phase.Warmup:
                if (++_phaseFrame >= WarmupFrames)
                {
                    _phase = Phase.Baseline;
                    _phaseFrame = 0;
                    _stageSamples.Clear();
                }
                break;

            case Phase.Baseline:
                _stageSamples.Add(CaptureSample(dt));
                InRefDumpWindow = (_phaseFrame >= BaselineFrames - 3);
                if (++_phaseFrame >= BaselineFrames)
                {
                    _reports.Add(BuildStageReport(0, _stageSamples, Math.Min(DumpOffsetFrame, _stageSamples.Count - 1)));
                    DumpStagePngIfRequested(0);
                    InRefDumpWindow = false;
                    _stageSamples.Clear();
                    _phase = Phase.Active;
                    _phaseFrame = 0;
                    _stageIdx = 0;
                }
                break;

            case Phase.Active:
                // Frame indices 0..29; collect steady-state samples starting at +10 after spawn
                if (_phaseFrame >= DumpOffsetFrame)
                    _stageSamples.Add(CaptureSample(dt));
                InRefDumpWindow = (_phaseFrame >= ActiveFrames - 3);

                if (++_phaseFrame >= ActiveFrames)
                {
                    int n = 1 << (MinPow + _stageIdx);
                    _reports.Add(BuildStageReport(n, _stageSamples, 0));
                    DumpStagePngIfRequested(n);
                    InRefDumpWindow = false;
                    _stageSamples.Clear();
                    _phase = Phase.Rest;
                    _phaseFrame = 0;
                }
                break;

            case Phase.Rest:
                if (++_phaseFrame >= RestFrames)
                {
                    _stageIdx++;
                    if (_stageIdx >= StageCount)
                    {
                        _phase = Phase.Done;
                        ExportTable();
                    }
                    else
                    {
                        _phase = Phase.Active;
                        _phaseFrame = 0;
                    }
                }
                break;
        }
    }

    private static void DumpStagePngIfRequested(int lightCount)
        => DumpNamedPngIfRequested($"stress_n{lightCount:D4}.png");

    private static void DumpNamedPngIfRequested(string fileName)
    {
        if (string.IsNullOrWhiteSpace(_pngDir)) return;
        try
        {
            Directory.CreateDirectory(_pngDir);
            string path = Path.Combine(_pngDir, fileName);
            Terraria.ModLoader.ModContent.GetInstance<LightingSystem>()?.DumpFinalPng(path);
        }
        catch { }
    }

    private static void PinPlayerInEmptySky()
    {
        var p = Main.player[Main.myPlayer];
        if (p == null) return;

        if (!_hellPlaced)
        {
            _hellPlaced = true;
            int cx = Main.maxTilesX / 2;
            int yMin = 70;
            int yMax = Math.Clamp((int)Main.worldSurface - 110, yMin + 10, Main.maxTilesY - 200);
            int bestX = cx, bestY = (yMin + yMax) / 2;
            int bestObstructions = int.MaxValue;

            // Search upper sky for a completely empty viewport (zero tiles, zero walls, zero liquids)
            for (int dx = 0; dx <= 600 && bestObstructions > 0; dx += 20)
            {
                for (int sign = -1; sign <= 1 && bestObstructions > 0; sign += 2)
                {
                    if (dx == 0 && sign == 1) continue;
                    int tx = Math.Clamp(cx + sign * dx, 120, Main.maxTilesX - 120);
                    for (int ty = yMin; ty <= yMax && bestObstructions > 0; ty += 12)
                    {
                        int obs = 0;
                        for (int oy = -45; oy <= 45; oy += 3)
                        {
                            for (int ox = -75; ox <= 75; ox += 3)
                            {
                                Tile t = Main.tile[tx + ox, ty + oy];
                                if (t.HasTile || t.WallType != WallID.None || t.LiquidAmount > 0)
                                    obs++;
                            }
                        }
                        if (obs < bestObstructions)
                        {
                            bestObstructions = obs;
                            bestX = tx;
                            bestY = ty;
                        }
                    }
                }
            }
            _hellTileX = bestX;
            _hellTileY = bestY;
            _hellPos = new Vector2(bestX * 16f, bestY * 16f);
            p.Teleport(_hellPos, 1);
            Terraria.ModLoader.ModContent.GetInstance<RadianceCascadesTML>()?.Logger.Info(
                $"[stress] EmptySky single-light spot: tile=({bestX},{bestY}) obs={bestObstructions}");
        }

        // Move player 1200 px off-screen below viewport + invisible so zero player silhouette/occlusion
        // contaminates the pure 1-light empty-sky GI integral while keeping screenPosition pinned on _hellPos.
        p.position = new Vector2(_hellPos.X, Math.Min(_hellPos.Y + 1200f, (Main.maxTilesY - 90) * 16f));
        p.invis = true;
        p.velocity = Vector2.Zero;
        p.fallStart = _hellTileY;
        p.immune = true;
        p.immuneTime = 60;
        p.statLife = p.statLifeMax2;
        Main.screenPosition = new Vector2(
            Math.Clamp(_hellPos.X - Main.screenWidth * 0.5f, 0f, (Main.maxTilesX - 100) * 16f),
            Math.Clamp(_hellPos.Y - Main.screenHeight * 0.5f, 0f, (Main.maxTilesY - 80) * 16f));
    }

    internal static void LockEmptySkyCamera()
    {
        if (!_singleLightEnv || !_hellPlaced) return;
        Main.screenPosition = new Vector2(
            Math.Clamp(_hellPos.X - Main.screenWidth * 0.5f, 0f, (Main.maxTilesX - 100) * 16f),
            Math.Clamp(_hellPos.Y - Main.screenHeight * 0.5f, 0f, (Main.maxTilesY - 80) * 16f));
    }

    private static Sample CaptureSample(float dt)
    {
        float gpuGi = RcProfiler.GetLast(ProfileMetric.Gpu_TotalFrame);
        return new Sample
        {
            Dt = dt,
            Fps = Main.frameRate,
            Draw = RcProfiler.GetLast(ProfileMetric.Cpu_TotalFrame),
            GpuGi = gpuGi,
            Rc = RcProfiler.GetLast(ProfileMetric.Gpu_RcCascades),
            Merge = RcProfiler.GetLast(ProfileMetric.Gpu_GbufferMerge),
            Blk = RcProfiler.GetLast(ProfileMetric.Gpu_BlockLight),
            Relit = RcProfiler.GetLast(ProfileMetric.Gpu_RelightComposite),
            Rc0 = RcProfiler.GetRcLevelLast(0),
            Rc1 = RcProfiler.GetRcLevelLast(1),
            Rc2 = RcProfiler.GetRcLevelLast(2),
            Rc3 = RcProfiler.GetRcLevelLast(3),
            Rc4 = RcProfiler.GetRcLevelLast(4),
            Rc5 = RcProfiler.GetRcLevelLast(5),
            Rc6 = RcProfiler.GetRcLevelLast(6),
            DynLights = DynamicLightCapture.Count,
            // A missing/disabled timestamp query leaves the metric at exactly 0. Do not let
            // that read as a measured 0.00 ms pass in the exported table.
            GpuValid = RcProfiler.GpuReady && gpuGi > 0.0001f,
        };
    }

    private static StageReport BuildStageReport(int lightCount, List<Sample> samples, int snapIdx)
    {
        if (samples.Count == 0)
            return new StageReport { LightCount = lightCount };

        Sample snap = samples[Math.Clamp(snapIdx, 0, samples.Count - 1)];
        Sample peak = samples[0];
        for (int i = 1; i < samples.Count; i++)
            if (samples[i].Rc > peak.Rc) peak = samples[i];

        Sample med = new()
        {
            Dt = MedianOf(samples, s => s.Dt),
            Fps = MedianOf(samples, s => s.Fps),
            Draw = MedianOf(samples, s => s.Draw),
            GpuGi = MedianOf(samples, s => s.GpuGi),
            Rc = MedianOf(samples, s => s.Rc),
            Merge = MedianOf(samples, s => s.Merge),
            Blk = MedianOf(samples, s => s.Blk),
            Relit = MedianOf(samples, s => s.Relit),
            Rc0 = MedianOf(samples, s => s.Rc0),
            Rc1 = MedianOf(samples, s => s.Rc1),
            Rc2 = MedianOf(samples, s => s.Rc2),
            Rc3 = MedianOf(samples, s => s.Rc3),
            Rc4 = MedianOf(samples, s => s.Rc4),
            Rc5 = MedianOf(samples, s => s.Rc5),
            Rc6 = MedianOf(samples, s => s.Rc6),
            DynLights = (int)MathF.Round(MedianOf(samples, s => s.DynLights)),
            GpuValid = samples.Exists(s => s.GpuValid),
        };
        // A median of exactly zero is not a measurement even if one sample had a query.
        med.GpuValid = med.GpuValid && med.GpuGi > 0.0001f;

        return new StageReport
        {
            LightCount = lightCount,
            AtFrame10 = snap,
            Median = med,
            PeakRc = peak,
            SampleCount = samples.Count,
        };
    }

    private static float MedianOf(List<Sample> list, Func<Sample, float> sel)
    {
        float[] tmp = new float[list.Count];
        for (int i = 0; i < list.Count; i++) tmp[i] = sel(list[i]);
        Array.Sort(tmp);
        return tmp[tmp.Length / 2];
    }

    private static void PinPlayerInUnderworld()
    {
        var p = Main.player[Main.myPlayer];
        if (p == null) return;

        if (!_hellPlaced)
        {
            _hellPlaced = true;
            int cx = Main.maxTilesX / 2;
            int yMin = Math.Clamp(Main.UnderworldLayer + 35, 100, Main.maxTilesY - 90);
            int yMax = Math.Clamp(Main.UnderworldLayer + 120, yMin + 10, Main.maxTilesY - 60);
            int bestX = cx, bestY = yMin + 20;
            int bestScore = int.MinValue;
            for (int dx = -180; dx <= 180; dx += 6)
            {
                int tx = Math.Clamp(cx + dx, 80, Main.maxTilesX - 80);
                for (int ty = yMin; ty <= yMax; ty += 4)
                {
                    bool clear = true;
                    for (int oy = -4; oy <= 4 && clear; oy++)
                    {
                        for (int ox = -4; ox <= 4; ox++)
                        {
                            Tile t = Main.tile[tx + ox, ty + oy];
                            if ((t.HasTile && Main.tileSolid[t.TileType]) || t.LiquidAmount > 32)
                            {
                                clear = false;
                                break;
                            }
                        }
                    }
                    if (!clear) continue;
                    int openBg = 0, solids = 0, walls = 0;
                    for (int oy = -18; oy <= 18; oy += 3)
                    {
                        for (int ox = -24; ox <= 24; ox += 3)
                        {
                            Tile t = Main.tile[tx + ox, ty + oy];
                            if (t.HasTile && Main.tileSolid[t.TileType]) solids++;
                            else if (t.WallType == WallID.None) openBg++;
                            else walls++;
                        }
                    }
                    int score = openBg * 3 + Math.Min(solids, 45) * 4 + Math.Min(walls, 25) * 5 - Math.Abs(dx) / 6;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestX = tx;
                        bestY = ty;
                    }
                }
            }
            _hellTileX = bestX;
            _hellTileY = bestY;
            _hellPos = new Vector2(bestX * 16f, bestY * 16f);
            p.Teleport(_hellPos, 1);
        }

        p.position = _hellPos;
        p.velocity = Vector2.Zero;
        p.fallStart = _hellTileY;
        p.immune = true;
        p.immuneTime = 60;
        p.lavaImmune = true;
        p.fireWalk = true;
        p.gills = true;
        p.breath = p.breathMax;
        p.statLife = p.statLifeMax2;
        Main.screenPosition = new Vector2(
            Math.Clamp(_hellPos.X - Main.screenWidth * 0.5f, 0f, (Main.maxTilesX - 100) * 16f),
            Math.Clamp(_hellPos.Y - Main.screenHeight * 0.5f, 0f, (Main.maxTilesY - 80) * 16f));
    }

    private static void ExportTable()
    {
        try
        {
            string dir = Path.Combine(Main.SavePath, "radiance_rts");
            Directory.CreateDirectory(dir);
            string latestPath = Path.Combine(dir, "stress_table.txt");
            string archivePath = Path.Combine(dir, $"stress_{DateTime.Now:yyyyMMdd_HHmmss}.txt");

            var ic = CultureInfo.InvariantCulture;
            var sb = new StringBuilder(4096);
            sb.AppendLine("RadianceCascadesTML Underworld Dynamic-Light Stress Test");
            sb.AppendLine($"exported   {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"seed       {FixedSeed}  location=Underworld({_hellTileX},{_hellTileY})  schedule=30f live / +10f dump / 50f rest");
            sb.AppendLine("N/A in GPU columns = timestamp queries unavailable/not ready (not a measured 0.00 ms).");
            sb.Append(RcDiag.Header());
            sb.AppendLine();

            sb.AppendLine("[+10f snapshot after spawn] (ms)");
            AppendTableHeader(sb);
            foreach (var r in _reports)
                AppendRow(sb, r.LightCount, r.AtFrame10, ic);

            sb.AppendLine();
            sb.AppendLine("[steady-state median: frames +10..+29] (ms)");
            AppendTableHeader(sb);
            foreach (var r in _reports)
                AppendRow(sb, r.LightCount, r.Median, ic);

            sb.AppendLine();
            sb.AppendLine("[peak RC frame in +10..+29] (ms)");
            AppendTableHeader(sb);
            foreach (var r in _reports)
                AppendRow(sb, r.LightCount, r.PeakRc, ic);

            string text = sb.ToString();
            File.WriteAllText(archivePath, text, Encoding.UTF8);
            File.WriteAllText(latestPath, text, Encoding.UTF8);

            Terraria.ModLoader.ModContent.GetInstance<LightingSystem>()?.Mod?.Logger?.Info("\n" + text);
            RcDiag.NotifyInfo($"Stress test complete -> {RcDiag.ShortPath(archivePath)}");
        }
        catch (Exception e)
        {
            Terraria.ModLoader.ModContent.GetInstance<LightingSystem>()?.Mod?.Logger?.Error("[rc] stress test export failed: " + e);
        }
    }

    private static void AppendTableHeader(StringBuilder sb)
    {
        sb.AppendLine("|   N | dynCnt |    dt | fps |  draw | gpuGi |    rc |   rc0 |   rc1 |   rc2 |   rc3 |   rc4 |   rc5 |   rc6 | merge |   blk | relit | other |");
        sb.AppendLine("|----:|-------:|------:|----:|------:|------:|------:|------:|------:|------:|------:|------:|------:|------:|------:|------:|------:|------:|");
    }

    private static void AppendRow(StringBuilder sb, int n, in Sample s, CultureInfo ic)
    {
        // Copy out of the `in` parameter before the local function: C# forbids capturing a
        // ref/out/in parameter in a local function or lambda.
        bool gpuValid = s.GpuValid;
        float gpuGi = s.GpuGi, rc = s.Rc, merge = s.Merge, blk = s.Blk, relit = s.Relit;
        string G(float v) => gpuValid ? v.ToString("F2", ic) : "N/A";
        string other = gpuValid
            ? MathF.Max(0f, gpuGi - (rc + merge + blk + relit)).ToString("F2", ic)
            : "N/A";
        sb.AppendFormat(ic,
            "| {0,3} | {1,6} | {2,5:F1} | {3,3:F0} | {4,5:F2} | {5,5} | {6,5} | {7,5} | {8,5} | {9,5} | {10,5} | {11,5} | {12,5} | {13,5} | {14,5} | {15,5} | {16,5} | {17,5} |",
            n, s.DynLights, s.Dt, s.Fps, s.Draw, G(gpuGi), G(rc),
            G(s.Rc0), G(s.Rc1), G(s.Rc2), G(s.Rc3), G(s.Rc4), G(s.Rc5), G(s.Rc6),
            G(merge), G(blk), G(relit), other);
        sb.AppendLine();
    }
}
