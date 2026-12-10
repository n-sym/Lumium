using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using RadianceCascadesTML.Gpu;
using Terraria;

namespace RadianceCascadesTML;

/// <summary>
/// GPU auto-detection, first-run performance tier dispatch (Quality / Balanced / Speed),
/// and persistence of QualityPanel user settings to ModConfigs/RadianceCascadesTML/quality.json.
/// </summary>
public static class GpuAutoConfig
{
    public enum PerfTier { Quality = 0, Balanced = 1, Speed = 2, UltraSpeed = 3 }

    private const int AutosaveDebounceMs = 1000;

    // Aliases, not numbers: ConfigIdx is the single source (see ConfigIdx.cs). Keeping the old
    // Row* names as constants means the ~60 call sites in this file did not have to change, while
    // the values they resolve to can no longer drift from the panel's row table.
    internal const int RowCascadeInterval = ConfigIdx.CascadeIntervalRow;
    internal const int RowPrecision = ConfigIdx.PrecisionRow;
    internal const int RowBilinearFix = ConfigIdx.BilinearFixRow;
    internal const int RowGiEnabled = ConfigIdx.GiEnabledRow;
    internal const int RowLightMargin = ConfigIdx.LightMarginRow;
    internal const int RowSkyEnabled = ConfigIdx.SkyRow;
    internal const int RowSkyTaps = ConfigIdx.SkyTapsRow;
    internal const int RowMarchCap = ConfigIdx.MarchCapScaleRow;
    internal const int RowFogStrength = ConfigIdx.FogRow;
    internal const int RowFogTyndall = ConfigIdx.TyndallRow;
    internal const int RowFogAuto = ConfigIdx.AutoFogRow;
    internal const int RowCloudEnabled = ConfigIdx.CloudRow;
    internal const int RowConeEmit = ConfigIdx.ConeEmitRow;
    internal const int RowSubpixelEmitFilter = ConfigIdx.SubpixelEmitFilterRow;
        // TypeInfoResolver must be an EXPLICITLY constructed instance: STJ's process-global
    // TrackedCachingContexts table matches options instances by VALUE, and the lazily
    // assigned default resolver is a shared singleton - so every session's identical
    // options adopt the SAME JsonSerializerOptions.CachingContext, whose Type-keyed
    // dictionary then pins every previous session's DTO types (RuntimeType ->
    // LoaderAllocator), keeping each reloaded mod ALC alive forever. A fresh resolver per
    // session makes the equality check fail, giving each ALC a context that dies with it.
private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    private sealed class QualityConfigFile
    {
        public int V { get; set; } = 1;
        public string GpuFingerprint { get; set; }
        public Dictionary<string, float> Settings { get; set; }
        public Dictionary<string, float> CustomStyle { get; set; }
    }

    private static List<GpuInfo> _allGpus;
    private static GpuInfo _gpu;
    private static QualityConfigFile _loadedFile;
    private static bool _firstRunDone, _resDone, _reconciled, _hasEnvOverride, _persistenceDisabled;
    private static readonly bool _testEnvActive = HasAnyTestEnvVar();
    /// <summary>True when any test/benchmark/diagnostic override env var is active and user
    /// config files (quality.json, sky_settings.json, sky presets) must not be overwritten.</summary>
    internal static bool IsPersistenceDisabled => _persistenceDisabled || _testEnvActive;
    private static long _saveDueTick;
    // quality.json exists but is unreadable and could not be moved aside: refuse to write the
    // defaults over the user's only copy for the rest of the session.
    private static bool _saveSuppressed;
    private static float _baseGiEnabled = 1f;

    public static string ConfigPath
    {
        get
        {
            string root = string.IsNullOrEmpty(Main.SavePath)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "My Games", "Terraria", "tModLoader")
                : Main.SavePath;
            return Path.Combine(root, "ModConfigs", "RadianceCascadesTML", "quality.json");
        }
    }

    // ---------------- Step 1: GPU probe + load persisted user config ----------------
    public static void ApplyFirstRunDefaults()
    {
        if (_firstRunDone) return;
        _firstRunDone = true;

        var v = QualityPanel.Values;
        _baseGiEnabled = v[RowGiEnabled];

        _persistenceDisabled = HasAnyTestEnvVar();
        _gpu ??= GpuProbe.Probe(out _allGpus);

        if (float.TryParse(Environment.GetEnvironmentVariable("RC_GPU_SCORE"),
            NumberStyles.Float, CultureInfo.InvariantCulture, out float sc))
        {
            _hasEnvOverride = true;
            _gpu.Score = MathF.Max(0.02f, sc);
            _gpu.Tier = GpuProbe.ScoreToTier(_gpu.Score);
            Log.Info($"[gpu] RC_GPU_SCORE={sc} overrides probe -> score {_gpu.Score:F2}");
        }
        if (int.TryParse(Environment.GetEnvironmentVariable("RC_GPU_TIER"),
            NumberStyles.Integer, CultureInfo.InvariantCulture, out int tier) &&
            tier is >= 0 and <= 5)
        {
            bool hadScoreOverride = _hasEnvOverride;
            _hasEnvOverride = true;
            _gpu.Tier = (GpuTier)tier;
            if (!hadScoreOverride)
            {
                _gpu.Score = _gpu.Tier switch
                {
                    GpuTier.Ultra => 1.8f,
                    GpuTier.High => 1.0f,
                    GpuTier.Medium => 0.75f,
                    GpuTier.Low => 0.35f,
                    GpuTier.Minimum => 0.12f,
                    _ => 0.02f,
                };
            }
            Log.Info($"[gpu] RC_GPU_TIER={tier} overrides probe -> tier {_gpu.Tier}, score {_gpu.Score:F2}");
        }

        Log.Info($"[gpu] probe: {_gpu}");
        ApplyTierBaseKnobs();

        if (!_persistenceDisabled)
            LoadPersistedConfig();
    }

    // ---------------- Step 2: cascade hierarchy solve & first-run save ----------------
    public static void ApplyResolutionTier(int screenW, int screenH)
    {
        if (_resDone || screenW <= 0 || screenH <= 0) return;
        _resDone = true;

        _gpu ??= GpuProbe.Probe(out _allGpus);
        if (_gpu.Tier == GpuTier.Unsupported)
        {
            if (!_persistenceDisabled && _loadedFile == null)
                SaveNow();
            return;
        }

        QualityPanel.AutoSolveHierarchy();

        var v = QualityPanel.Values;
        int prec = (int)MathF.Round(v[RowPrecision]);
        float interval = v[RowCascadeInterval];
        int fix = (int)MathF.Round(v[RowBilinearFix]);
        int margin = (int)MathF.Round(v[RowLightMargin]);
        PerfTier dispatched = DispatchTierFor(_gpu.Tier);
        Log.Info($"[gpu] tier={_gpu.Tier} -> profile={dispatched} prec={prec * prec}px2 " +
                 $"interval={interval:F2} fix={fix} margin={margin} @ {screenW}x{screenH}");

        if (!_persistenceDisabled && _loadedFile == null)
            SaveNow();
    }

    /// <summary>
    /// Called on screen resolution changes. Re-solves cascade hierarchy when AutoHierarchy
    /// is active while preserving the user's Precision, CascadeInterval, and Fix choice.
    /// </summary>
    public static void OnResolutionChanged(int screenW, int screenH)
    {
        if (screenW <= 0 || screenH <= 0) return;
        _gpu ??= GpuProbe.Probe(out _allGpus);
        if (_gpu.Tier == GpuTier.Unsupported) return;

        QualityPanel.AutoSolveHierarchy();
    }

    // ---------------- Step 3: reconcile with actual FNA D3D11 device ----------------
    public static void ReconcileWith(string actualAdapterName)
    {
        if (_reconciled || _hasEnvOverride || string.IsNullOrEmpty(actualAdapterName) || _gpu == null) return;
        if (actualAdapterName.Equals("unknown", StringComparison.OrdinalIgnoreCase) ||
            actualAdapterName.StartsWith("query failed", StringComparison.OrdinalIgnoreCase))
            return;

        _reconciled = true;
        if (NamesMatch(actualAdapterName, _gpu.Name)) return;

        Log.Info($"[gpu] actual device \"{actualAdapterName}\" != probed \"{_gpu.Name}\", re-scoring");

        GpuInfo matched = GpuProbe.FindByName(_allGpus, actualAdapterName);
        if (matched != null)
        {
            _gpu = matched;
        }
        else
        {
            var real = new GpuInfo { Name = actualAdapterName, VramMB = 0 };
            GpuProbe.Classify(real);
            _gpu = real;
        }

        ApplyTierBaseKnobs();
        if (!_persistenceDisabled && _loadedFile != null &&
            string.Equals(_loadedFile.GpuFingerprint, _gpu.Fingerprint, StringComparison.Ordinal))
        {
            ApplySavedPerfRows(_loadedFile);
        }
        _resDone = false;
    }

    // ---------------- Persistence (quality.json) ----------------
    public static void MarkConfigDirty()
    {
        if (_persistenceDisabled) return;
        _saveDueTick = Environment.TickCount64 + AutosaveDebounceMs;
    }

    public static void TickAutosave()
    {
        if (_persistenceDisabled || _saveDueTick == 0) return;
        if (Environment.TickCount64 < _saveDueTick) return;
        _saveDueTick = 0;
        SaveNow();
    }

    public static void FlushSave()
    {
        if (_persistenceDisabled || _saveDueTick == 0) return;
        _saveDueTick = 0;
        SaveNow();
    }

    private static void LoadPersistedConfig()
    {
        try
        {
            string path = ConfigPath;
            if (!File.Exists(path)) return;

            var file = JsonSerializer.Deserialize<QualityConfigFile>(File.ReadAllText(path), JsonOpts);
            if (file?.Settings == null) return;
            _loadedFile = file;

            var rows = QualityPanel.Rows;
            var v = QualityPanel.Values;

            // Load visual & non-tier settings unconditionally; perf rows only if GPU matches
            // (so upgrading/changing GPUs re-tiers perf knobs without losing visual taste).
            bool sameGpu = string.Equals(file.GpuFingerprint, _gpu?.Fingerprint, StringComparison.Ordinal);

            for (int i = 0; i < rows.Length; i++)
            {
                if (IsTransientOrExternalRow(i)) continue;
                if (i == RowPrecision) continue; // handled below (ignore legacy -1 auto marker)
                if (IsPerfTierRow(i) && !sameGpu) continue;

                if (file.Settings.TryGetValue(rows[i].LocKey, out float saved))
                {
                    v[i] = Math.Clamp(saved, rows[i].Min, rows[i].Max);
                }
            }

            if (sameGpu && file.Settings.TryGetValue(rows[RowPrecision].LocKey, out float savedPrec) && savedPrec >= 1f)
            {
                v[RowPrecision] = QualityPanel.SnapPrecision((int)MathF.Round(savedPrec));
            }

            if (file.CustomStyle != null && file.CustomStyle.Count > 0)
            {
                QualityPanel.ImportCustomStyle(file.CustomStyle);
            }
            else if (QualityPanel.GetActiveBuiltinStylePreset() < 0)
            {
                // Preserve pre-existing user visual tweaks into the Custom slot on first load.
                QualityPanel.ForkCustomStyle();
            }

            int activeP = (int)MathF.Round(v[RowPrecision]);
            Log.Info($"[rc] quality config loaded from {path} (prec={activeP * activeP}px2, sameGpu={sameGpu})");
        }
        catch (Exception e)
        {
            // Falling back to the defaults used to be indistinguishable from "file absent":
            // the first-run save then wrote the defaults over the only copy. Move the
            // unreadable file aside instead, so the user can recover it by hand.
            _saveSuppressed = AtomicFile.QuarantineUnreadable(ConfigPath, "[rc] quality config", e, Log.Warn);
        }
    }

    private static void ApplySavedPerfRows(QualityConfigFile file)
    {
        if (file?.Settings == null) return;
        var rows = QualityPanel.Rows;
        var v = QualityPanel.Values;
        for (int i = 0; i < rows.Length; i++)
        {
            if (!IsPerfTierRow(i)) continue;
            if (!file.Settings.TryGetValue(rows[i].LocKey, out float saved)) continue;
            if (i == RowPrecision)
            {
                if (saved >= 1f) v[i] = QualityPanel.SnapPrecision((int)MathF.Round(saved));
            }
            else
            {
                v[i] = Math.Clamp(saved, rows[i].Min, rows[i].Max);
            }
        }
    }

    private static void SaveNow()
    {
        if (_saveSuppressed) return;
        try
        {
            string path = ConfigPath;
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var rows = QualityPanel.Rows;
            var v = QualityPanel.Values;
            var dict = new Dictionary<string, float>(rows.Length);

            for (int i = 0; i < rows.Length; i++)
            {
                if (IsTransientOrExternalRow(i)) continue;
                if (i == RowPrecision)
                    dict[rows[i].LocKey] = QualityPanel.SnapPrecision((int)MathF.Round(v[i]));
                else
                    dict[rows[i].LocKey] = MathF.Round(v[i], 4);
            }

            var file = new QualityConfigFile
            {
                V = 1,
                GpuFingerprint = _gpu?.Fingerprint,
                Settings = dict,
                CustomStyle = QualityPanel.ExportCustomStyle(),
            };
            AtomicFile.Write(path, JsonSerializer.Serialize(file, JsonOpts));
            _loadedFile = file;
        }
        catch (Exception e)
        {
            Log.Warn($"[rc] quality config save failed: {e.Message}");
        }
    }

    // Rows that must not be written to quality.json: the debug-view rows and the rows SkySettings
    // owns in sky_settings.json. Spelled with ConfigIdx names - the previous version mixed the bare
    // numbers 15/17/18/20/35/47 with named rows in one expression, which is exactly the mix that
    // drifts when a row is inserted. The four retired slots those numbers referred to are gone.
    private static bool IsTransientOrExternalRow(int idx) =>
        idx == ConfigIdx.RelightViewRow
        || idx == ConfigIdx.DebugThumbnailRow
        || idx == ConfigIdx.RefRaymarchRow
        || idx == RowSkyEnabled || idx == RowFogStrength || idx == RowFogTyndall
        || idx == RowFogAuto || idx == RowCloudEnabled;
    private static bool IsPerfTierRow(int idx) => idx is RowGiEnabled or RowCascadeInterval or RowPrecision
        or RowBilinearFix or RowLightMargin or RowSkyTaps or RowMarchCap
        or RowConeEmit or RowSubpixelEmitFilter
        or ConfigIdx.AdaptiveBilinear4xRow or ConfigIdx.AdaptiveConeStepRow
        or ConfigIdx.Barycentric3xRow or ConfigIdx.SdfTubeClearanceRow
        or ConfigIdx.CascadeAmortModeRow or ConfigIdx.CascadeAmortMarginRow
        or ConfigIdx.CascadeAmortPeriodRow or ConfigIdx.AmortAuxPassesRow;

    private static bool HasAnyTestEnvVar()
    {
        string[] vars =
        {
            "RC_AUTOTEST", "RC_AUTODUMP", "RC_STRESS_TEST", "RC_SINGLE_LIGHT_TEST",
            "RC_SHOWCASE_TOUR", "RC_SHOWCASE_SPOTS",
            "RC_BENCH_PATH", "RC_BENCH_AB", "RC_BENCH_OUT",
            "RC_ADAPTIVE_CONESTEP", "RC_ADAPTIVE_BILIN", "RC_CONE_EMIT", "RC_BARY3", "RC_SDF_TUBE",
            "RC_CASCADE_AMORT", "RC_AMORT_MARGIN", "RC_AMORT_PERIOD", "RC_AMORT_AUX",
            "RC_RT_MODE", "RC_RT_REFRESH", "RC_RT_FREEZE", "RC_RT_STICKY", "RC_RT_SCROLL",
            "RC_PERF_TIER", "RC_PRECISION", "RC_INTERVAL", "RC_SUBPIXEL", "RC_REF_RAYMARCH",
            "RC_GPU_SCORE", "RC_GPU_TIER",
            "RC_SOLID_ANALYTIC", "RC_SUBTILE_EMIT", "RC_SKYTAPS", "RC_MARCHCAP",
            "RC_BILINEAR", "RC_SKYDEPTH", "RC_SUNDEPTH", "RC_WATER_CAUSTICS",
            "RC_DIRECT_RTV", "RC_RELIGHT_DEBUG", "RC_LIGHT_SCALE"
        };
        foreach (string name in vars)
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)))
                return true;
        return false;
    }

    // ---------------- Tier dispatch helpers ----------------
    public static PerfTier DispatchTierFor(GpuTier gpuTier) => gpuTier switch
    {
        GpuTier.Ultra => PerfTier.Quality,
        GpuTier.High => PerfTier.Balanced,
        _ => PerfTier.Speed,
    };

    private static void ApplyTierBaseKnobs()
    {
        var v = QualityPanel.Values;

        v[RowGiEnabled] = _baseGiEnabled;

        PerfTier perf = DispatchTierFor(_gpu.Tier);

        // One table, shared with the panel's tier buttons (see ConfigPresets.cs). PerfTier's
        // numeric order is ConfigPresets' tier order, so this is a plain cast.
        ConfigPresets.Apply((int)perf, v);

        // All four tiers enable Bilinear Fix: Quality/Balanced run full non-adaptive reprojection,
        // while Speed/UltraSpeed enable Adaptive Bilinear 4x (see ConfigPresets.cs). The panel's
        // PerfPresetDefs (QualityPanel.cs) reads the same arrays, so the two paths cannot drift.

        switch (_gpu.Tier)
        {
            case GpuTier.Unsupported:
                v[RowGiEnabled] = 0f;
                Log.Warn("[gpu] software/unknown adapter -> GI disabled by auto-tier");
                break;
            case GpuTier.Minimum:
                v[RowMarchCap] = 0.60f;
                v[RowSkyTaps] = 1f;
                break;
            case GpuTier.Low:
                v[RowMarchCap] = 0.75f;
                break;
        }

        SyncDefaults(new[]
        {
            RowCascadeInterval, RowPrecision, RowBilinearFix,
            RowLightMargin, RowMarchCap, RowSkyTaps, RowGiEnabled, RowConeEmit, RowSubpixelEmitFilter,
            // The four adaptive toggles belong to the tier table (ConfigPresets.cs): ConfigPresets
            // writes them per tier, and UltraSpeed turns them off, so Defaults must record the
            // tier's value; otherwise a right-click reset on the Perf tab would re-enable what
            // UltraSpeed disabled.
            ConfigIdx.AdaptiveBilinear4xRow, ConfigIdx.AdaptiveConeStepRow,
            ConfigIdx.Barycentric3xRow, ConfigIdx.SdfTubeClearanceRow
        });
    }

    private static bool NamesMatch(string a, string b)
    {
        string na = a.ToUpperInvariant(), nb = b.ToUpperInvariant();
        return na.Contains(nb) || nb.Contains(na);
    }

    private static void SyncDefaults(int[] rows)
    {
        float[] d = QualityPanel.Defaults;
        var v = QualityPanel.Values;
        if (d == null || d.Length != v.Length) return;
        foreach (int i in rows)
            if (i < d.Length && i < v.Length) d[i] = v[i];
    }
}
