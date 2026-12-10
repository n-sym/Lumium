using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace RadianceCascadesTML;

/// <summary>
/// Deterministic fixed-path recorder &amp; automated replay benchmark.
///
/// Records player + camera trajectory at 60 Hz logic ticks (with world/time/weather/zoom metadata)
/// into <c>&lt;SavePath&gt;/radiance_rts/paths/&lt;slot&gt;.csv</c>, and replays it deterministically:
/// teleport to start -&gt; 60-tick warmup -&gt; reset profiler &amp; diagnostic ring -&gt; tick-stepped replay
/// with smooth sub-tick camera interpolation -&gt; export <c>diag_*.txt</c> + in-UI A/B summary.
///
/// Driven either from the in-game UI (<see cref="Ui.PathBenchWindow"/>) or headlessly via
/// <c>RC_AUTOTEST=1</c> + <c>RC_BENCH_PATH=&lt;name&gt;</c> (plus optional <c>RC_BENCH_AB=1</c> / <c>RC_BENCH_OUT=&lt;dir&gt;</c>).
/// </summary>
internal static class PathBench
{
    internal enum BenchState
    {
        Idle,
        Recording,
        Warmup,
        Playing,
    }

    internal readonly struct Sample
    {
        public readonly float PlayerX, PlayerY;
        public readonly float CamX, CamY;

        public Sample(float px, float py, float cx, float cy)
        {
            PlayerX = px;
            PlayerY = py;
            CamX = cx;
            CamY = cy;
        }
    }

    internal sealed class PathMeta
    {
        public string Name = "slot1";
        public string FilePath = "";
        public bool Exists;
        public string WorldName = "";
        public int TickCount;
        public bool DayTime = true;
        public double Time = 27000.0;
        public bool Raining;
        public float MaxRaining;
        public float Zoom = 1f;

        public float DurationSec => TickCount / 60f;
    }

    internal readonly struct RunResult
    {
        public readonly string PathName;
        public readonly string ModeLabel;
        public readonly RtManagementMode RtMode;
        public readonly RcDiag.DiagSummary Stats;
        public readonly DateTime StartTime;
        public readonly DateTime EndTime;

        public RunResult(string pathName, string modeLabel, RtManagementMode rtMode, RcDiag.DiagSummary stats,
            DateTime startTime, DateTime endTime)
        {
            PathName = pathName;
            ModeLabel = modeLabel;
            RtMode = rtMode;
            Stats = stats;
            StartTime = startTime;
            EndTime = endTime;
        }
    }

    private const int WarmupTotalTicks = 60;          // 1.0 s settle at start before sampling
    private const int MaxRecordTicks = 60 * 120;      // 2 minutes safety cap
    private const float TeleportJumpPx = 192f;        // don't sub-tick lerp across teleports

    private static readonly string[] DefaultSlots = { "slot1", "slot2", "slot3", "slot4", "slot5" };

    // Environment-driven headless benchmark mode (paired with RC_AUTOTEST=1)
    private static readonly bool _envAutotest = Environment.GetEnvironmentVariable("RC_AUTOTEST") == "1";
    private static readonly string _envBenchPath = Environment.GetEnvironmentVariable("RC_BENCH_PATH")?.Trim();
    private static readonly bool _envBenchAb = Environment.GetEnvironmentVariable("RC_BENCH_AB") == "1";
    private static readonly string _envBenchOut = Environment.GetEnvironmentVariable("RC_BENCH_OUT")?.Trim();

    internal static bool HeadlessEnabled => _envAutotest && !string.IsNullOrWhiteSpace(_envBenchPath);
    internal static bool HeadlessDone { get; private set; }
    private static bool _headlessStarted;
    private static int _headlessWorldTicks;
    private static string _headlessFailReason;

    // User-toggleable options (persisted in-session)
    internal static bool LockEnvironment { get; set; } = true;
    internal static bool HideUiDuringPlay { get; set; } = true;

    // Live state
    internal static BenchState State { get; private set; } = BenchState.Idle;
    internal static bool IsRecording => State == BenchState.Recording;
    internal static bool IsPlaying => State == BenchState.Warmup || State == BenchState.Playing;
    internal static bool IsActive => State != BenchState.Idle;
    internal static bool IsAbRun => _abRun;

    // Slot catalog
    private static readonly List<PathMeta> _slots = new();
    private static int _selectedSlotIdx;
    private static bool _slotsLoaded;

    internal static IReadOnlyList<PathMeta> Slots
    {
        get
        {
            if (!_slotsLoaded) RefreshSlots();
            return _slots;
        }
    }

    internal static int SelectedSlotIndex
    {
        get
        {
            if (!_slotsLoaded) RefreshSlots();
            return Math.Clamp(_selectedSlotIdx, 0, Math.Max(0, _slots.Count - 1));
        }
    }

    internal static PathMeta CurrentSlot
    {
        get
        {
            if (!_slotsLoaded) RefreshSlots();
            if (_slots.Count == 0) return new PathMeta { Name = "slot1" };
            return _slots[Math.Clamp(_selectedSlotIdx, 0, _slots.Count - 1)];
        }
    }

    // Active recording / playback data
    private static readonly List<Sample> _samples = new(1024);
    private static PathMeta _activeMeta;
    private static int _warmupTick;
    private static int _playTick;
    private static long _playTickStamp;
    private static DateTime _passPlayStartTime;
    private static Vector2 _prevCamSample;
    private static Vector2 _curCamSample;
    private static Vector2 _prevPlayerSample;

    // A/B pass queue & saved state to restore after run
    private static readonly Queue<RtManagementMode> _passQueue = new();
    private static bool _abRun;
    private static int _passIndex;
    private static int _passTotal;
    private static RtManagementMode _currentPassMode;
    private static RtManagementMode _savedRtMode;
    private static bool _hasSavedRtMode;
    private static double _savedDayRate;
    private static float _savedZoom;
    private static bool _hasSavedEnv;
    private static bool _savedPanelVisible;
    private static bool _savedMiniHud;
    private static bool _hasSavedUi;

    // Results shown in UI
    internal static RunResult? LastSingleResult { get; private set; }
    internal static RunResult? LastAbVanilla { get; private set; }
    internal static RunResult? LastAbIncremental { get; private set; }
    internal static string LastStatusMessage { get; private set; } = "";
    internal static bool LastStatusIsWarn { get; private set; }

    // Progress readouts for UI / floating pill
    internal static int RecordedTicks => _samples.Count;
    internal static int PlayTick => _playTick;
    internal static int TotalPlayTicks => _samples.Count;
    internal static int WarmupTick => _warmupTick;
    internal static int WarmupTotal => WarmupTotalTicks;
    internal static int PassIndex => _passIndex;
    internal static int PassTotal => _passTotal;
    internal static RtManagementMode CurrentPassMode => _currentPassMode;

    internal static string PathsDir => Path.Combine(Main.SavePath, "radiance_rts", "paths");
    internal static string BenchExportDir =>
        !string.IsNullOrWhiteSpace(_envBenchOut)
            ? _envBenchOut
            : Path.Combine(Main.SavePath, "radiance_rts", "bench");

    internal static string GetPreferredWorldName()
    {
        if (!HeadlessEnabled) return null;
        try
        {
            string file = ResolvePathFile(_envBenchPath);
            if (!File.Exists(file)) return null;
            var meta = ReadMeta(file, Path.GetFileNameWithoutExtension(file));
            return string.IsNullOrWhiteSpace(meta.WorldName) ? null : meta.WorldName;
        }
        catch { return null; }
    }

    internal static void RefreshSlots()
    {
        string prevName = (_slotsLoaded && _slots.Count > 0 && _selectedSlotIdx < _slots.Count)
            ? _slots[_selectedSlotIdx].Name
            : "slot1";

        _slots.Clear();
        _slotsLoaded = true;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string dir = PathsDir;

        foreach (string slot in DefaultSlots)
        {
            seen.Add(slot);
            string f = Path.Combine(dir, slot + ".csv");
            _slots.Add(ReadMeta(f, slot));
        }

        try
        {
            if (Directory.Exists(dir))
            {
                var files = Directory.GetFiles(dir, "*.csv");
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                foreach (string f in files)
                {
                    string name = Path.GetFileNameWithoutExtension(f);
                    if (string.IsNullOrWhiteSpace(name) || !seen.Add(name)) continue;
                    _slots.Add(ReadMeta(f, name));
                }
            }
        }
        catch { }

        _selectedSlotIdx = 0;
        for (int i = 0; i < _slots.Count; i++)
        {
            if (string.Equals(_slots[i].Name, prevName, StringComparison.OrdinalIgnoreCase))
            {
                _selectedSlotIdx = i;
                break;
            }
        }
    }

    internal static void SelectSlotDelta(int delta)
    {
        if (!_slotsLoaded) RefreshSlots();
        if (_slots.Count == 0 || IsActive) return;
        _selectedSlotIdx = (_selectedSlotIdx + delta % _slots.Count + _slots.Count) % _slots.Count;
    }

    internal static bool DeleteSelectedSlot()
    {
        if (IsActive) return false;
        var slot = CurrentSlot;
        if (!slot.Exists || string.IsNullOrEmpty(slot.FilePath)) return false;
        try
        {
            if (File.Exists(slot.FilePath))
                File.Delete(slot.FilePath);
            RefreshSlots();
            SetStatus($"Deleted path '{slot.Name}'", warn: false);
            return true;
        }
        catch (Exception e)
        {
            SetStatus($"Delete failed: {e.Message}", warn: true);
            return false;
        }
    }

    // ---- Recording ----

    internal static bool StartRecording(string slotName = null)
    {
        if (Main.gameMenu || Main.LocalPlayer == null || !Main.LocalPlayer.active)
        {
            SetStatus("Enter a world before recording a path.", warn: true);
            return false;
        }
        if (IsActive) Stop(cancelled: true);

        string name = SanitizeName(string.IsNullOrWhiteSpace(slotName) ? CurrentSlot.Name : slotName);
        _samples.Clear();
        _activeMeta = new PathMeta
        {
            Name = name,
            FilePath = Path.Combine(PathsDir, name + ".csv"),
            WorldName = Main.worldName ?? "",
            DayTime = Main.dayTime,
            Time = Main.time,
            Raining = Main.raining,
            MaxRaining = Main.maxRaining,
            Zoom = Math.Clamp(Main.GameZoomTarget, 0.5f, 4f),
        };

        SaveUiVisibility(hidePanel: true, hideMiniHud: false);
        State = BenchState.Recording;
        SetStatus($"Recording '{name}'... fly/move freely, click Stop when done.", warn: false);
        return true;
    }

    internal static bool StopRecordingAndSave()
    {
        if (State != BenchState.Recording) return false;
        State = BenchState.Idle;
        RestoreUiVisibility(openBenchWindow: true);

        if (_samples.Count < 15)
        {
            SetStatus("Recording too short (< 0.25s), discarded.", warn: true);
            _samples.Clear();
            return false;
        }

        try
        {
            Directory.CreateDirectory(PathsDir);
            string path = _activeMeta.FilePath;
            var sb = new StringBuilder(_samples.Count * 40 + 256);
            sb.AppendLine("# rc_path v1");
            sb.AppendLine("# world=" + (_activeMeta.WorldName ?? "").Replace('\n', ' ').Replace('\r', ' '));
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "# dayTime={0}", _activeMeta.DayTime ? 1 : 0));
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "# time={0:F2}", _activeMeta.Time));
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "# raining={0}", _activeMeta.Raining ? 1 : 0));
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "# maxRaining={0:F4}", _activeMeta.MaxRaining));
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "# zoom={0:F4}", _activeMeta.Zoom));
            sb.AppendLine("playerX,playerY,camX,camY");
            for (int i = 0; i < _samples.Count; i++)
            {
                var s = _samples[i];
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "{0:F2},{1:F2},{2:F2},{3:F2}", s.PlayerX, s.PlayerY, s.CamX, s.CamY));
            }
            File.WriteAllText(path, sb.ToString());

            int savedTicks = _samples.Count;
            RefreshSlots();
            SelectSlotByName(_activeMeta.Name);
            string msg = $"Saved '{_activeMeta.Name}' ({savedTicks / 60f:F1}s, {savedTicks} ticks)";
            SetStatus(msg, warn: false);
            RcDiag.NotifyInfo("[RC PathBench] " + msg);
            ModLoggerSafe("[rc-bench] " + msg + " -> " + path);
            return true;
        }
        catch (Exception e)
        {
            SetStatus("Save failed: " + e.Message, warn: true);
            ModLoggerSafe("[rc-bench] save failed: " + e);
            return false;
        }
    }

    // ---- Replay & A/B ----

    internal static bool StartReplay(bool abCompare, string pathSpec = null)
    {
        if (Main.gameMenu || Main.LocalPlayer == null || !Main.LocalPlayer.active)
        {
            SetStatus("Enter a world before running a path benchmark.", warn: true);
            return false;
        }
        // A replay teleports the player and freezes the clock and the weather every tick. In
        // multiplayer the server owns all three, so a client would only fight it.
        if (Main.netMode != NetmodeID.SinglePlayer)
        {
            SetStatus("Path replay needs a single-player world.", warn: true);
            return false;
        }
        if (IsActive) Stop(cancelled: true);

        string file = string.IsNullOrWhiteSpace(pathSpec)
            ? CurrentSlot.FilePath
            : ResolvePathFile(pathSpec);
        string displayName = string.IsNullOrWhiteSpace(pathSpec)
            ? CurrentSlot.Name
            : Path.GetFileNameWithoutExtension(file);

        if (!LoadSamples(file, displayName, out var meta, out string err))
        {
            SetStatus(err, warn: true);
            return false;
        }

        _activeMeta = meta;
        _abRun = abCompare;
        _passQueue.Clear();

        _savedRtMode = ManagedRtDispatcher.Mode;
        _hasSavedRtMode = true;

        if (abCompare)
        {
            _passQueue.Enqueue(RtManagementMode.Vanilla);
            _passQueue.Enqueue(RtManagementMode.Adaptive);
            _passTotal = 2;
            LastAbVanilla = null;
            LastAbIncremental = null;
        }
        else
        {
            _passQueue.Enqueue(ManagedRtDispatcher.Mode);
            _passTotal = 1;
        }

        _passIndex = 0;

        if (!_hasSavedEnv)
        {
            _savedDayRate = Main.dayRate;
            _savedZoom = Main.GameZoomTarget;
            _hasSavedEnv = true;
        }

        if (HideUiDuringPlay || HeadlessEnabled)
            SaveUiVisibility(hidePanel: true, hideMiniHud: true);

        BeginNextPass();
        return true;
    }

    internal static void Stop(bool cancelled = true)
    {
        if (State == BenchState.Recording && !cancelled)
        {
            StopRecordingAndSave();
            return;
        }

        bool wasActive = IsActive;
        State = BenchState.Idle;
        _passQueue.Clear();
        _abRun = false;
        _passIndex = 0;
        _passTotal = 0;

        RestoreRtMode();
        RestoreEnvironment();
        RestoreUiVisibility(openBenchWindow: wasActive && !HeadlessEnabled);

        if (wasActive && cancelled)
            SetStatus("Benchmark stopped.", warn: false);
    }

    private static void BeginNextPass()
    {
        if (_passQueue.Count == 0)
        {
            FinishAllPasses();
            return;
        }

        _passIndex++;
        _currentPassMode = _passQueue.Dequeue();
        ApplyRtMode(_currentPassMode);

        _warmupTick = 0;
        _playTick = 0;
        _playTickStamp = Stopwatch.GetTimestamp();

        var first = _samples[0];
        _prevCamSample = new Vector2(first.CamX, first.CamY);
        _curCamSample = _prevCamSample;
        _prevPlayerSample = new Vector2(first.PlayerX, first.PlayerY);

        var p = Main.LocalPlayer;
        if (p != null)
        {
            p.position = _prevPlayerSample;
            p.velocity = Vector2.Zero;
            p.fallStart = (int)(first.PlayerY / 16f);
        }
        Main.screenPosition = ClampCam(_curCamSample);
        Main.renderNow = true;
        Lighting.Clear();

        State = BenchState.Warmup;
        SetStatus($"Pass {_passIndex}/{_passTotal} [{ShortModeName(_currentPassMode)}] warming up...", warn: false);
    }

    private static void FinishCurrentPass()
    {
        string modeTag = _currentPassMode.ToString().ToLowerInvariant();
        string safePath = SanitizeName(_activeMeta?.Name ?? "path");
        string prefix = $"diag_path_{safePath}_{modeTag}";
        string extraHeader =
            $"bench_path {safePath} ({_samples.Count} ticks / {_samples.Count / 60f:F1}s, world={_activeMeta?.WorldName})\n" +
            $"bench_pass {_passIndex}/{_passTotal} rtMode={_currentPassMode} lockEnv={LockEnvironment}\n" +
            RcDiag.Header();

        string dir = BenchExportDir;
        string exported = RcDiag.Export(dir, extraHeader, out var summary, prefix);
        if (string.IsNullOrWhiteSpace(exported) && _headlessFailReason == null)
        {
            _headlessFailReason =
                $"RcDiag.Export failed for pass {_passIndex}/{_passTotal} ({_currentPassMode}) -> {dir}";
        }
        DateTime endTime = DateTime.Now;
        var result = new RunResult(safePath, ShortModeName(_currentPassMode), _currentPassMode, summary, _passPlayStartTime, endTime);

        if (_abRun)
        {
            if (_currentPassMode == RtManagementMode.Vanilla) LastAbVanilla = result;
            else LastAbIncremental = result;
        }
        else
        {
            LastSingleResult = result;
        }

        string line = string.Format(CultureInfo.InvariantCulture,
            "[rc-bench] pass {0}/{1} path={2} mode={3} frames={4} avg={5:F1}fps 10%L={6:F1} 1%L={7:F1} 0.1%L={8:F1} ftP50={9:F2} ftP99={10:F2} rtP99={11:F2} rtMax={12:F2} gpuP99={13:F2} stut={14:F1}% file={15}",
            _passIndex, _passTotal, safePath, _currentPassMode, summary.Frames,
            summary.AvgFps, summary.Low10Fps, summary.Low1Fps, summary.Low01Fps,
            summary.FtP50, summary.FtP99, summary.RtP99, summary.RtMax, summary.GpuP99, summary.StutterPct,
            exported ?? "(failed)");
        ModLoggerSafe(line);

        if (_passQueue.Count > 0)
        {
            BeginNextPass();
        }
        else
        {
            FinishAllPasses();
        }
    }

    private static void FinishAllPasses()
    {
        bool wasAb = _abRun;
        State = BenchState.Idle;
        _abRun = false;

        RestoreRtMode();
        RestoreEnvironment();
        RestoreUiVisibility(openBenchWindow: !HeadlessEnabled);

        if (wasAb && LastAbVanilla.HasValue && LastAbIncremental.HasValue)
        {
            var va = LastAbVanilla.Value.Stats;
            var inc = LastAbIncremental.Value.Stats;
            float avgDeltaPct = va.AvgFps > 0.1f ? (inc.AvgFps - va.AvgFps) / va.AvgFps * 100f : 0f;
            float low1DeltaPct = va.Low1Fps > 0.1f ? (inc.Low1Fps - va.Low1Fps) / va.Low1Fps * 100f : 0f;
            string msg = string.Format(CultureInfo.InvariantCulture,
                "A/B done: Van {0:F1}/{1:F1}fps vs Inc {2:F1}/{3:F1}fps (avg {4:+0.0;-0.0}%, 1%L {5:+0.0;-0.0}%)",
                va.AvgFps, va.Low1Fps, inc.AvgFps, inc.Low1Fps, avgDeltaPct, low1DeltaPct);
            SetStatus(msg, warn: false);
            RcDiag.NotifyInfo("[RC PathBench] " + msg);
            ModLoggerSafe("[rc-bench] " + msg);
        }
        else if (LastSingleResult.HasValue)
        {
            var s = LastSingleResult.Value.Stats;
            string msg = string.Format(CultureInfo.InvariantCulture,
                "Done [{0}]: {1:F1} fps (10%L {2:F1} | 1%L {3:F1}), rtP99 {4:F2}ms -> {5}",
                LastSingleResult.Value.ModeLabel, s.AvgFps, s.Low10Fps, s.Low1Fps, s.RtP99,
                RcDiag.ShortPath(s.FilePath));
            SetStatus(msg, warn: false);
            RcDiag.NotifyInfo("[RC PathBench] " + msg);
        }

        if (HeadlessEnabled)
        {
            WriteHeadlessMarker();
            HeadlessDone = true;
        }
    }

    private static void WriteHeadlessMarker()
    {
        try
        {
            Directory.CreateDirectory(BenchExportDir);
            string marker = Path.Combine(BenchExportDir, "bench_done.txt");
            var sb = new StringBuilder(1024);

            // The marker is the only thing the offline runner sees: a start/export failure
            // must be explicit there, not an ordinary-looking file with no result lines.
            bool failed = _headlessFailReason != null;
            if (!failed)
            {
                bool haveResults = _envBenchAb
                    ? LastAbVanilla.HasValue && LastAbIncremental.HasValue
                    : LastSingleResult.HasValue;
                if (!haveResults)
                {
                    failed = true;
                    _headlessFailReason = "benchmark finished without producing a result";
                }
            }
            sb.AppendLine(failed ? "STATUS=FAIL" : "STATUS=OK");
            if (failed && !string.IsNullOrWhiteSpace(_headlessFailReason))
                sb.AppendLine("reason=" + _headlessFailReason.Replace('\r', ' ').Replace('\n', ' '));
            sb.AppendLine($"done={DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"path={_activeMeta?.Name}");
            sb.AppendLine($"ticks={_samples.Count}");
            sb.AppendLine($"screen={Main.screenWidth}x{Main.screenHeight}");
            sb.AppendLine($"rc_cfg={LightingSystem.Instance?.DiagConfigSummary()}");
            AppendResultLines(sb, "single", LastSingleResult);
            AppendResultLines(sb, "vanilla", LastAbVanilla);
            AppendResultLines(sb, "incremental", LastAbIncremental);
            File.WriteAllText(marker, sb.ToString());
            ModLoggerSafe("[rc-bench] headless marker written -> " + marker);
        }
        catch (Exception e)
        {
            ModLoggerSafe("[rc-bench] failed writing marker: " + e);
        }
    }

    private static void AppendResultLines(StringBuilder sb, string tag, RunResult? res)
    {
        if (!res.HasValue) return;
        var s = res.Value.Stats;
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
            "result.{0}=mode:{1}|frames:{2}|avgFps:{3:F2}|low10Fps:{4:F2}|low1Fps:{5:F2}|low01Fps:{6:F2}|ftP50:{7:F2}|ftP90:{8:F2}|ftP99:{9:F2}|ftMax:{10:F2}|stutPct:{11:F2}|drawMean:{12:F2}|drawP99:{13:F2}|rtMean:{14:F2}|rtP99:{15:F2}|rtMax:{16:F2}|gpuMean:{17:F2}|gpuP99:{18:F2}|rcMean:{19:F2}|rcP99:{20:F2}|start:{21}|end:{22}|file:{23}",
            tag, res.Value.RtMode, s.Frames,
            s.AvgFps, s.Low10Fps, s.Low1Fps, s.Low01Fps,
            s.FtP50, s.FtP90, s.FtP99, s.FtMax, s.StutterPct,
            s.DrawMean, s.DrawP99, s.RtMean, s.RtP99, s.RtMax,
            s.GpuMean, s.GpuP99, s.RcMean, s.RcP99,
            res.Value.StartTime.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture),
            res.Value.EndTime.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture),
            s.FilePath ?? ""));
    }

    // ---- Hooks called from LightingSystem ----

    internal static void OnPreUpdateEntities()
    {
        if (Main.gameMenu) return;

        // Headless auto-trigger once in world and settled
        if (HeadlessEnabled && !_headlessStarted && !HeadlessDone && Main.LocalPlayer != null && Main.LocalPlayer.active)
        {
            _headlessWorldTicks++;
            if (_headlessWorldTicks >= 120)
            {
                _headlessStarted = true;
                if (!StartReplay(_envBenchAb, _envBenchPath))
                {
                    _headlessFailReason = "StartReplay failed: " +
                        (string.IsNullOrWhiteSpace(LastStatusMessage) ? "unknown error" : LastStatusMessage);
                    ModLoggerSafe("[rc-bench] headless start failed: " + _headlessFailReason);
                    WriteHeadlessMarker();
                    HeadlessDone = true;
                }
            }
        }

        if (IsPlaying)
        {
            PinPlayerAndEnvironment();
        }
    }

    internal static void OnPostUpdateEverything()
    {
        if (Main.gameMenu) return;
        var p = Main.LocalPlayer;
        if (p == null || !p.active) return;

        if (State == BenchState.Recording)
        {
            _samples.Add(new Sample(p.position.X, p.position.Y, Main.screenPosition.X, Main.screenPosition.Y));
            if (_samples.Count >= MaxRecordTicks)
                StopRecordingAndSave();
            return;
        }

        if (State == BenchState.Warmup)
        {
            PinPlayerAndEnvironment();
            _warmupTick++;
            if (_warmupTick >= WarmupTotalTicks)
            {
                RcProfiler.ResetStats();
                RcDiag.Reset();
                _playTick = 0;
                _playTickStamp = Stopwatch.GetTimestamp();
                _passPlayStartTime = DateTime.Now;
                var s0 = _samples[0];
                _prevCamSample = new Vector2(s0.CamX, s0.CamY);
                _curCamSample = _prevCamSample;
                _prevPlayerSample = new Vector2(s0.PlayerX, s0.PlayerY);
                State = BenchState.Playing;
                SetStatus($"Pass {_passIndex}/{_passTotal} [{ShortModeName(_currentPassMode)}] running...", warn: false);
            }
            return;
        }

        if (State == BenchState.Playing)
        {
            if (_playTick >= _samples.Count)
            {
                FinishCurrentPass();
                return;
            }

            var s = _samples[_playTick];
            _prevCamSample = _curCamSample;
            _curCamSample = new Vector2(s.CamX, s.CamY);
            _playTickStamp = Stopwatch.GetTimestamp();

            Vector2 nextPlayer = new Vector2(s.PlayerX, s.PlayerY);
            Vector2 deltaP = nextPlayer - _prevPlayerSample;
            p.position = nextPlayer;
            p.velocity = (deltaP.LengthSquared() < TeleportJumpPx * TeleportJumpPx) ? deltaP : Vector2.Zero;
            p.fallStart = (int)(nextPlayer.Y / 16f);
            _prevPlayerSample = nextPlayer;

            ApplyInvulnerability(p);
            ApplyEnvironmentLock();

            _playTick++;
            if (_playTick >= _samples.Count)
                FinishCurrentPass();
        }
    }

    /// <summary>Called inside ModSystem.ModifyScreenPosition on every rendered frame.</summary>
    internal static void ApplyCamera()
    {
        if (!IsPlaying || Main.gameMenu || _samples.Count == 0) return;

        if (State == BenchState.Warmup)
        {
            Main.screenPosition = ClampCam(_curCamSample);
            return;
        }

        // Smooth sub-tick interpolation on 120/144+ Hz displays so camera glides across
        // render frames instead of stair-stepping every 2nd frame, while snapping across teleports.
        Vector2 delta = _curCamSample - _prevCamSample;
        if (delta.LengthSquared() > TeleportJumpPx * TeleportJumpPx)
        {
            Main.screenPosition = ClampCam(_curCamSample);
            return;
        }

        double elapsedMs = (Stopwatch.GetTimestamp() - _playTickStamp) * 1000.0 / Stopwatch.Frequency;
        float alpha = Math.Clamp((float)(elapsedMs / (1000.0 / 60.0)), 0f, 1f);
        Main.screenPosition = ClampCam(Vector2.Lerp(_prevCamSample, _curCamSample, alpha));
    }

    internal static void OnWorldUnload()
    {
        if (IsActive)
            Stop(cancelled: true);
        _headlessWorldTicks = 0;
    }

    internal static void Unload()
    {
        if (IsActive)
            Stop(cancelled: true);
        _samples.Clear();
        _slots.Clear();
        _slotsLoaded = false;
        _headlessStarted = false;
        HeadlessDone = false;
        _headlessWorldTicks = 0;
        _headlessFailReason = null;
        Ui.PathBenchWindow.Unload();
    }

    // ---- Helpers ----

    private static void PinPlayerAndEnvironment()
    {
        Main.gamePaused = false;
        var p = Main.LocalPlayer;
        if (p == null) return;

        int idx = State == BenchState.Warmup ? 0 : Math.Clamp(_playTick, 0, Math.Max(0, _samples.Count - 1));
        if (_samples.Count > 0)
        {
            var s = _samples[idx];
            p.position = new Vector2(s.PlayerX, s.PlayerY);
            p.fallStart = (int)(s.PlayerY / 16f);
            if (State == BenchState.Warmup)
                p.velocity = Vector2.Zero;
        }
        ApplyInvulnerability(p);
        ApplyEnvironmentLock();
    }

    private static void ApplyInvulnerability(Player p)
    {
        p.immune = true;
        p.immuneTime = 60;
        p.lavaImmune = true;
        p.fireWalk = true;
        p.gills = true;
        p.breath = p.breathMax;
        p.statLife = p.statLifeMax2;
        p.noFallDmg = true;
    }

    private static void ApplyEnvironmentLock()
    {
        if (!LockEnvironment || _activeMeta == null) return;
        Main.dayTime = _activeMeta.DayTime;
        Main.time = _activeMeta.Time;
        Main.dayRate = 0;
        Main.raining = _activeMeta.Raining;
        Main.rainTime = _activeMeta.Raining ? 36000 : 0;
        Main.maxRaining = _activeMeta.Raining ? _activeMeta.MaxRaining : 0f;
        if (_activeMeta.Zoom >= 0.5f && _activeMeta.Zoom <= 4f)
            Main.GameZoomTarget = _activeMeta.Zoom;
    }

    private static Vector2 ClampCam(Vector2 cam)
    {
        float maxX = Math.Max(16f * 45f, (Main.maxTilesX - 45) * 16f - Main.screenWidth);
        float maxY = Math.Max(16f * 45f, (Main.maxTilesY - 45) * 16f - Main.screenHeight);
        return new Vector2(
            Math.Clamp(cam.X, 16f * 45f, maxX),
            Math.Clamp(cam.Y, 16f * 45f, maxY));
    }

    private static void ApplyRtMode(RtManagementMode mode)
    {
        int modeVal = Math.Clamp((int)mode, 0, 2);
        QualityPanel.Values[ConfigIdx.RtManagementRow] = modeVal;
        ManagedRtDispatcher.Mode = mode;
        QualityPanel.OnChanged?.Invoke(QualityPanel.Values);
        Main.renderNow = true;
    }

    private static void RestoreRtMode()
    {
        if (!_hasSavedRtMode) return;
        _hasSavedRtMode = false;
        ApplyRtMode(_savedRtMode);
    }

    private static void RestoreEnvironment()
    {
        if (!_hasSavedEnv) return;
        _hasSavedEnv = false;
        Main.dayRate = _savedDayRate;
        if (_savedZoom >= 0.5f && _savedZoom <= 4f)
            Main.GameZoomTarget = _savedZoom;
    }

    private static void SaveUiVisibility(bool hidePanel, bool hideMiniHud)
    {
        if (!_hasSavedUi)
        {
            _savedPanelVisible = QualityPanel.Visible;
            _savedMiniHud = RcProfiler.ShowMiniHud;
            _hasSavedUi = true;
        }
        if (hidePanel) QualityPanel.Visible = false;
        if (hideMiniHud) RcProfiler.ShowMiniHud = false;
    }

    private static void RestoreUiVisibility(bool openBenchWindow)
    {
        if (_hasSavedUi)
        {
            _hasSavedUi = false;
            QualityPanel.Visible = _savedPanelVisible;
            RcProfiler.ShowMiniHud = _savedMiniHud;
        }
        if (openBenchWindow)
            Ui.PathBenchWindow.Visible = true;
    }

    private static string ResolvePathFile(string pathSpec)
    {
        if (string.IsNullOrWhiteSpace(pathSpec))
            return Path.Combine(PathsDir, "slot1.csv");
        if (Path.IsPathRooted(pathSpec) && File.Exists(pathSpec))
            return pathSpec;
        string name = pathSpec.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)
            ? pathSpec
            : pathSpec + ".csv";
        return Path.Combine(PathsDir, name);
    }

    private static PathMeta ReadMeta(string filePath, string name)
    {
        var meta = new PathMeta { Name = name, FilePath = filePath, Exists = false };
        if (!File.Exists(filePath)) return meta;

        try
        {
            meta.Exists = true;
            int ticks = 0;
            foreach (string raw in File.ReadLines(filePath))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                if (line[0] == '#')
                {
                    ParseHeaderLine(line, meta);
                    continue;
                }
                if (line.StartsWith("playerX", StringComparison.OrdinalIgnoreCase)) continue;
                ticks++;
            }
            meta.TickCount = ticks;
        }
        catch { }
        return meta;
    }

    private static bool LoadSamples(string filePath, string name, out PathMeta meta, out string error)
    {
        meta = new PathMeta { Name = name, FilePath = filePath };
        error = null;
        _samples.Clear();

        if (!File.Exists(filePath))
        {
            error = $"Path '{name}' is empty — record a path first.";
            return false;
        }

        try
        {
            meta.Exists = true;
            foreach (string raw in File.ReadLines(filePath))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                if (line[0] == '#')
                {
                    ParseHeaderLine(line, meta);
                    continue;
                }
                if (line.StartsWith("playerX", StringComparison.OrdinalIgnoreCase)) continue;
                string[] parts = line.Split(',');
                if (parts.Length < 4) continue;
                if (float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float px) &&
                    float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float py) &&
                    float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float cx) &&
                    float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float cy))
                {
                    _samples.Add(new Sample(px, py, cx, cy));
                }
            }
            meta.TickCount = _samples.Count;
            if (_samples.Count < 15)
            {
                error = $"Path '{name}' has too few ticks ({_samples.Count}).";
                _samples.Clear();
                return false;
            }
            return true;
        }
        catch (Exception e)
        {
            error = $"Failed to load '{name}': {e.Message}";
            _samples.Clear();
            return false;
        }
    }

    private static void ParseHeaderLine(string line, PathMeta meta)
    {
        string body = line.Substring(1).Trim();
        int eq = body.IndexOf('=');
        if (eq <= 0) return;
        string key = body.Substring(0, eq).Trim();
        string val = body.Substring(eq + 1).Trim();
        switch (key)
        {
            case "world": meta.WorldName = val; break;
            case "dayTime": meta.DayTime = val == "1" || val.Equals("true", StringComparison.OrdinalIgnoreCase); break;
            case "time":
                if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double t))
                    meta.Time = t;
                break;
            case "raining": meta.Raining = val == "1" || val.Equals("true", StringComparison.OrdinalIgnoreCase); break;
            case "maxRaining":
                if (float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out float mr))
                    meta.MaxRaining = mr;
                break;
            case "zoom":
                if (float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out float z))
                    meta.Zoom = z;
                break;
        }
    }

    private static void SelectSlotByName(string name)
    {
        for (int i = 0; i < _slots.Count; i++)
        {
            if (string.Equals(_slots[i].Name, name, StringComparison.OrdinalIgnoreCase))
            {
                _selectedSlotIdx = i;
                return;
            }
        }
    }

    private static string SanitizeName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "slot1";
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw.Trim())
        {
            if (char.IsLetterOrDigit(c) || c == '_' || c == '-')
                sb.Append(c);
        }
        return sb.Length > 0 ? sb.ToString() : "slot1";
    }

    internal static string ShortModeName(RtManagementMode mode) => mode switch
    {
        RtManagementMode.Vanilla => "Vanilla",
        RtManagementMode.FullSync => "FullSync",
        _ => "Incremental",
    };

    private static void SetStatus(string msg, bool warn)
    {
        LastStatusMessage = msg;
        LastStatusIsWarn = warn;
    }

    private static void ModLoggerSafe(string s)
    {
        try { ModContent.GetInstance<LightingSystem>()?.Mod?.Logger?.Info(s); } catch { }
    }
}
