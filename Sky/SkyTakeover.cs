using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using RadianceCascadesTML.Gpu;
using Terraria;
using Terraria.GameContent;
using Terraria.ModLoader;

namespace RadianceCascadesTML.Sky;

/// <summary>User-facing knobs for the sky takeover, persisted next to the presets.</summary>
public static class SkySettings
{
    public static bool Enabled = true;       // master switch for the whole system
    public static bool WriteBack = true;     // write ColorOfTheSkies + sun/moon sprite tints
    public static bool DomeEnabled = true;   // draw the analytic dome
    public static float DomeStrength = 0.96f;
    public static bool CloudReshadeEnabled = true; // directional Reshade for vanilla Main.cloud
    public static float CloudReshadeStrength = 1.0f;
    public static float SkyAuthority = 0.52f; // how much of vanilla's painted sky the dome replaces
    public static float AureoleGain = 0.35f;
    public static float TintStrength = 0.60f;
    public static float RadianceScale = 1.40f;
    public static float AmbientScale = 0.30f;
    public static float AmbientGamma = 0.75f;
    public static float DomeResScale = 0.5f; // dome pixels per screen pixel
    public static bool FogEnabled = true;    // section 9 participating media + Tyndall pass
    public static bool FogAuto = true;       // automatic humidity/aerosol/biome dynamic fog takeover
    public static float FogStrength = 0.55f;
    public static float FogDensityScale = 1f; // multiplier over the evaluated beta_M fog density
    public static float FogKnee = 0.20f;      // Mie soft-knee luminance
    public static float FogDepthScale = 1f;   // multiplier over the per-layer virtual Z thickness
    public static float FogTyndallScale = 1.00f; // directional God Rays + GI volumetric cone multiplier
    /// <summary>Sky time override for the editor (0..24 h). Negative = follow the game clock.
    /// Only the sky evaluation is affected: Main.time and the world simulation are untouched.</summary>
    public static float PreviewHours = -1f;
    /// <summary>Write the dome texture to a PNG a few times after start (visual regression).</summary>
    public static bool DebugDumpDome = false;

    public sealed class Dto
    {
        public int V { get; set; } = 2;
        public bool? Enabled { get; set; }
        public bool? WriteBack { get; set; }
        public bool? DomeEnabled { get; set; }
        public float? DomeStrength { get; set; }
        public bool? CloudReshadeEnabled { get; set; }
        public float? CloudReshadeStrength { get; set; }
        public float? SkyAuthority { get; set; }
        public float? AureoleGain { get; set; }
        public float? TintStrength { get; set; }
        public float? RadianceScale { get; set; }
        public float? AmbientScale { get; set; }
        public float? AmbientGamma { get; set; }
        public float? DomeResScale { get; set; }
        public bool? FogEnabled { get; set; }
        public bool? FogAuto { get; set; }
        public float? FogStrength { get; set; }
        public float? FogDensityScale { get; set; }
        public float? FogKnee { get; set; }
        public float? FogDepthScale { get; set; }
        public float? FogTyndallScale { get; set; }
        public bool? DebugDumpDome { get; set; }
    }

        // TypeInfoResolver must be an EXPLICITLY constructed instance: STJ's process-global
    // TrackedCachingContexts table matches options instances by VALUE, and the lazily
    // assigned default resolver is a shared singleton - so every session's identical
    // options adopt the SAME JsonSerializerOptions.CachingContext, whose Type-keyed
    // dictionary then pins every previous session's DTO types (RuntimeType ->
    // LoaderAllocator), keeping each reloaded mod ALC alive forever. A fresh resolver per
    // session makes the equality check fail, giving each ALC a context that dies with it.
private static readonly JsonSerializerOptions Opts = new()
    {
        WriteIndented = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    public static string Path => System.IO.Path.Combine(SkyPresetIO.Dir, "sky_settings.json");

    // If a corrupt settings file could not be moved aside, refuse to overwrite it on Save()
    // so Unload() cannot destroy the user's only copy.
    private static bool _suppressSave;

    public static void Load()
    {
        _suppressSave = false;
        try
        {
            if (!File.Exists(Path)) return;
            var d = JsonSerializer.Deserialize<Dto>(File.ReadAllText(Path), Opts);
            if (d == null)
            {
                string moved = AtomicFile.Quarantine(Path);
                if (moved == null) _suppressSave = true;
                Log.Warn(moved != null
                    ? $"sky settings decoded to null; moved to {System.IO.Path.GetFileName(moved)}"
                    : "sky settings decoded to null; could not quarantine - autosave suppressed for this session");
                return;
            }
            Enabled = d.Enabled ?? Enabled;
            WriteBack = d.WriteBack ?? WriteBack;
            DomeEnabled = d.DomeEnabled ?? DomeEnabled;
            DomeStrength = d.DomeStrength ?? DomeStrength;
            CloudReshadeEnabled = d.CloudReshadeEnabled ?? CloudReshadeEnabled;
            CloudReshadeStrength = d.CloudReshadeStrength ?? CloudReshadeStrength;
            SkyAuthority = d.SkyAuthority ?? SkyAuthority;
            AureoleGain = d.AureoleGain ?? AureoleGain;
            TintStrength = d.TintStrength ?? TintStrength;
            RadianceScale = d.RadianceScale ?? RadianceScale;
            AmbientScale = d.AmbientScale ?? AmbientScale;
            AmbientGamma = d.AmbientGamma ?? AmbientGamma;
            DomeResScale = d.DomeResScale ?? DomeResScale;
            if (d.V >= 2)
            {
                FogEnabled = d.FogEnabled ?? FogEnabled;
                FogAuto = d.FogAuto ?? FogAuto;
                FogStrength = d.FogStrength ?? FogStrength;
                FogTyndallScale = d.FogTyndallScale ?? FogTyndallScale;
            }
            FogDensityScale = d.FogDensityScale ?? FogDensityScale;
            FogKnee = d.FogKnee ?? FogKnee;
            FogDepthScale = d.FogDepthScale ?? FogDepthScale;
            DebugDumpDome = d.DebugDumpDome ?? DebugDumpDome;
        }
        catch (Exception e)
        {
            // A parse failure used to be indistinguishable from "file absent": the default
            // settings were then written over the only copy on the next Save(). Preserve the
            // unreadable file instead, so the user can recover it by hand.
            string moved = AtomicFile.Quarantine(Path);
            if (moved == null) _suppressSave = true;
            Log.Warn(moved != null
                ? $"sky settings corrupt; moved to {System.IO.Path.GetFileName(moved)} ({e.Message})"
                : $"sky settings load failed ({e.Message}); could not quarantine {Path} - autosave suppressed for this session");
        }
    }

    public static void Save()
    {
        if (_suppressSave || GpuAutoConfig.IsPersistenceDisabled) return;
        try
        {
            Directory.CreateDirectory(SkyPresetIO.Dir);
            var d = new Dto
            {
                V = 2,
                Enabled = Enabled, WriteBack = WriteBack, DomeEnabled = DomeEnabled,
                DomeStrength = DomeStrength,
                CloudReshadeEnabled = CloudReshadeEnabled, CloudReshadeStrength = CloudReshadeStrength, AureoleGain = AureoleGain, TintStrength = TintStrength,
                SkyAuthority = SkyAuthority,
                RadianceScale = RadianceScale, AmbientScale = AmbientScale,
                AmbientGamma = AmbientGamma, DomeResScale = DomeResScale,
                FogEnabled = FogEnabled, FogAuto = FogAuto, FogStrength = FogStrength,
                FogDensityScale = FogDensityScale, FogKnee = FogKnee,
                FogDepthScale = FogDepthScale, FogTyndallScale = FogTyndallScale,
                DebugDumpDome = DebugDumpDome,
            };
            AtomicFile.Write(Path, JsonSerializer.Serialize(d, Opts));
        }
        catch (Exception e) { Log.Warn("sky settings save failed: " + e.Message); }
    }
}

/// <summary>
/// Sky & sun takeover.
///
/// Two hooks, nothing else:
///   * <c>On_Main.SetBackColor</c> evaluates the spline preset + environment stack and (if
///     write-back is on) retints vanilla's sky/sun/moon colours. Everything vanilla draws
///     with ColorOfTheSkies - clouds, parallax mountains, water - follows automatically.
///   * <c>On_Main.DrawStarsInBackground</c> draws the analytic Rayleigh/Mie dome right
///     after vanilla's sky image and right before the stars, so the dome sits behind the
///     parallax layers and cannot ever cover the stars or the sun sprite.
///
/// The GI chain is fed through <see cref="SampleSolar"/>, which returns the same
/// exposure-calibrated sun/ambient values that drive the dome, so RC and the sky agree.
/// </summary>
public sealed class SkyTakeover : ModSystem
{
    public static SkyTakeover Instance { get; private set; }
    public static SkyAtmospherePreset Preset { get; private set; }

    /// <summary>File the current preset was loaded from / will autosave to.</summary>
    public static string PresetPath { get; private set; } = "";

    /// <summary>The state evaluated for the current frame (valid after the first
    /// SetBackColor of the frame).</summary>
    public static ResolvedSkyState Resolved { get; private set; }
    public static RuntimeEnvironmentContext Env { get; private set; }
    /// <summary>Untinted vanilla sky color captured right after orig(SetBackColor) and before
    /// SkyTakeover overwrites Main.ColorOfTheSkies.</summary>
    public static Color RawVanillaSkyColor { get; private set; } = Color.White;
    public static Color RawVanillaTileColor { get; private set; } = Color.White;
    public static Color RawVanillaSunColor { get; private set; } = Color.White;
    public static Color RawVanillaMoonColor { get; private set; } = Color.White;
    public static Main.InfoToSetBackColor RawVanillaInfo { get; private set; }
    public static bool HasVanillaLighting { get; private set; }
    public static bool HasState { get; private set; }
    public static bool Ready => Preset != null;
    public static bool Active => Preset != null && SkySettings.Enabled;

    private RuntimeEnvironmentContext _smoothEnv;
    private bool _envSeeded;
    private long _envLastTicks;
    private long _lastBackColorTicks;
    private double _lastHours;
    public static string LastError = "";

    private void ResetWorldEnvironment()
    {
        _smoothEnv = default;
        _envSeeded = false;
        _envLastTicks = 0;
        _lastBackColorTicks = 0;
        Env = default;
        HasState = false;
        HasVanillaLighting = false;
        RawVanillaSkyColor = default;
        RawVanillaTileColor = default;
        RawVanillaSunColor = default;
        RawVanillaMoonColor = default;
        RawVanillaInfo = default;
        FogDynamics.Reset();
    }

    public override void OnWorldLoad() => ResetWorldEnvironment();
    public override void OnWorldUnload() => ResetWorldEnvironment();

    private void StepSmoothEnv(in RuntimeEnvironmentContext env)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (!_envSeeded)
        {
            _smoothEnv = env;
            _envSeeded = true;
            _envLastTicks = now;
        }
        else
        {
            float dt = (float)Math.Clamp((now - _envLastTicks) / (double)System.Diagnostics.Stopwatch.Frequency, 0.0, 0.1);
            if (dt >= 0.001f)
            {
                _smoothEnv = _smoothEnv.SmoothTowards(env, dt, 0.60f);
                _envLastTicks = now;
            }
        }
        Env = _smoothEnv;
    }

    // ---- dome texture handoff (FNA3D sys texture over our own D3D11 texture) ----
    private static Texture2D _domeTex;
    private static IntPtr _sysTex, _sysRes;
    private static BlendState _premulBlend;
    private static IntPtr _fna3dDevice;
    private static int _domeW, _domeH;
    private static readonly float[] _domeF = new float[32];
    private static bool _drawErrorLogged;
    private static int _domePace, _domeDumps;

    public override void Load()
    {
        RadianceCascadesTML.EnsureWindows();
        if (Main.dedServ)
            return;

        Instance = this;
        try
        {
            SkySettings.Load();

            Preset = SkyAtmospherePreset.CreateDefaultPreset();
            PresetPath = SkyPresetIO.UserPath;
            string userPath = SkyPresetIO.UserPath;
            var loadStatus = SkyPresetIO.LoadWithStatus(Preset, userPath, out bool quarantined);
            if (loadStatus == SkyPresetIO.LoadResult.Ok)
                Mod.Logger.Info($"[sky] user preset loaded from {userPath}");
            else if (loadStatus == SkyPresetIO.LoadResult.Missing)
                Mod.Logger.Info("[sky] no user preset, using the built-in default");
            else
                Mod.Logger.Warn(quarantined
                    ? "[sky] user preset was corrupt and quarantined; using the built-in default"
                    : "[sky] user preset was corrupt (could not quarantine); using the built-in default");

            string test = SkyAtmospherePreset.SelfTest(Preset);
            Mod.Logger.Info("[sky] " + test);

            On_Main.SetBackColor += Hook_SetBackColor;
            On_Main.DrawStarsInBackground += Hook_DrawStarsInBackground;
            CloudReshader.Install(Mod.Logger);

            Mod.Logger.Info($"[sky] takeover loaded (enabled={SkySettings.Enabled} writeBack={SkySettings.WriteBack} " +
                $"dome={SkySettings.DomeEnabled} strength={SkySettings.DomeStrength:F2}) " +
                $"settings={SkySettings.Path} editor=control panel -> 'Sky'");
        }
        catch (Exception e)
        {
            var msg = $"[sky] load failed: {e}";
            LastError = msg;
            Mod.Logger.Error(msg);
            Preset = null;
        }
    }

    /// <summary>Drop cached FNA/D3D11 dome texture wrappers on graphics device reset so a
    /// recreated resource that happens to reuse the same native address is never aliased.</summary>
    public static void OnDeviceReset()
    {
        try { _domeTex?.Dispose(); } catch { }
        _domeTex = null;
        _sysTex = IntPtr.Zero;
        _sysRes = IntPtr.Zero;
        _fna3dDevice = IntPtr.Zero;
        _domeW = 0;
        _domeH = 0;
    }

    public override void Unload()
    {
        if (Instance == null)
            return;
        SkySplineWindow.Visible = false;
        On_Main.SetBackColor -= Hook_SetBackColor;
        On_Main.DrawStarsInBackground -= Hook_DrawStarsInBackground;
        CloudReshader.Uninstall();
        if (_saveDueTick != 0)
        {
            _saveDueTick = 0;
            SaveUserPreset();
        }
        SkySettings.Save();
        // FNA ThreadCheck: BlendState/Texture2D Dispose throw ThreadStateException on any
        // non-main thread, and Unload runs on tML's loading thread - queue the disposal.
        var premul = _premulBlend;
        var dome = _domeTex;
        _premulBlend = null;
        _domeTex = null;
        if (premul != null || dome != null)
            Main.QueueMainThreadAction(() =>
            {
                try { premul?.Dispose(); } catch { }
                try { dome?.Dispose(); } catch { }
            });
        _sysTex = IntPtr.Zero;
        _sysRes = IntPtr.Zero;
        Instance = null;
        Preset = null;
        HasState = false;
    }

    // ------------------------------------------------------------------ update
    public override void PostUpdateEverything()
    {
        TickAutosave();

        // Only fall back to SampleStandalone when Hook_SetBackColor hasn't supplied
        // authoritative InfoToSetBackColor recently (menu/minimized/first tick), so
        // standalone raw tile counts do not drown out vanilla's smoothed biome weights.
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        double sinceBackColor = _lastBackColorTicks == 0
            ? 1e9
            : (now - _lastBackColorTicks) / (double)System.Diagnostics.Stopwatch.Frequency;
        if (!_envSeeded || sinceBackColor > 0.25)
        {
            var sampled = SkyEnvironment.SampleStandalone();
            StepSmoothEnv(sampled);
        }
        FogDynamics.StepWeatherLag(_smoothEnv);
    }

    private static readonly SolarState _cachedActiveSolar = new()
    {
        SunColor = new float[3],
        SkyZenith = new float[3],
        SkyHorizon = new float[3],
        CloudTint = new float[3],
        AmbientFloor = new float[3],
        MoonPhaseAngle = 0.82f,
        SkyTakeoverActive = true,
    };

    private static readonly SolarState _cachedVanillaSolar = new()
    {
        SunColor = new float[3],
        SkyZenith = new float[3],
        SkyHorizon = new float[3],
        CloudTint = new float[3],
        AmbientFloor = new float[3],
        MoonPhaseAngle = 0.82f,
        RayleighDensity = 1.0f,
        AerosolAnisotropy = 0.72f,
        SkyTakeoverActive = false,
    };

    // -------------------------------------------------------------- solar feed
    /// <summary>Solar state for the GI chain: the spline result when the takeover is
    /// active, otherwise derived dynamically from vanilla's live SetBackColor hook.</summary>
    public static SolarState SampleSolar(float hours)
    {
        if (!Active)
            return HasVanillaLighting ? SampleVanillaSolar(hours) : Weather.ComputeSolarState(hours);
        try
        {
            ResolvedSkyState s = HasState ? Resolved : EvaluateNow();
            float h = Instance != null && Instance._envSeeded ? Env.TimeHours24 : hours;
            var st = _cachedActiveSolar;
            st.TimeHours = h % 24f;
            st.SunDirection = s.SunDirection;
            st.SunOrbitAngle = SkyTime.OrbitAngle(SkyTime.SunProgress(h));
            st.SunVisibility = s.SunVisibility;
            st.MoonOrbitAngle = SkyTime.OrbitAngle(SkyTime.MoonProgress(h));
            st.MoonVisibility = s.MoonVisibility;
            st.SunColor[0] = s.SunColor.X; st.SunColor[1] = s.SunColor.Y; st.SunColor[2] = s.SunColor.Z;
            st.SkyZenith[0] = s.Zenith.X; st.SkyZenith[1] = s.Zenith.Y; st.SkyZenith[2] = s.Zenith.Z;
            st.SkyHorizon[0] = s.Horizon.X; st.SkyHorizon[1] = s.Horizon.Y; st.SkyHorizon[2] = s.Horizon.Z;
            st.CloudTint[0] = s.Horizon.X; st.CloudTint[1] = s.Horizon.Y; st.CloudTint[2] = s.Horizon.Z;
            st.StarIntensity = s.StarVis;
            st.AmbientFloor[0] = s.Ambient.X; st.AmbientFloor[1] = s.Ambient.Y; st.AmbientFloor[2] = s.Ambient.Z;
            st.IsDaytime = s.IsDaytime;
            st.RayleighDensity = s.Rayleigh;
            st.AerosolDensity = s.Aerosol;
            st.AerosolAnisotropy = s.Anisotropy;
            string phase = PhaseName(h);
            st.PhaseLabel = phase;
            st.PhaseNameEn = phase;
            return st;
        }
        catch (Exception e)
        {
            if (LastError != e.Message)
            {
                LastError = e.Message;
                Log.Warn("[sky] solar evaluation failed, falling back: " + e.Message);
            }
            return HasVanillaLighting ? SampleVanillaSolar(hours) : Weather.ComputeSolarState(hours);
        }
    }

    /// <summary>
    /// When Sky Takeover is inactive, dynamically derives the GI cascade SolarState directly
    /// from vanilla's live SetBackColor output (sunColor, moonColor, ColorOfTheSkies, and biome influences)
    /// instead of a static dead table. This ensures biomes like Corruption, Crimson, Jungle, Blood Moon,
    /// and Eclipse faithfully illuminate the world through RC GI even with Sky Takeover disabled.
    /// </summary>
    public static SolarState SampleVanillaSolar(float hours)
    {
        // Derive everything from the requested clock position: callers pass a preview or a
        // back-dated hour, and reading SkyTime.Hours24()/Main.dayTime here made the result
        // independent of the argument (preview lighting followed the live clock instead).
        float h = SplineKey.Wrap(hours);
        bool isDay = SkyTime.IsDayTime(h);
        float sunVis = SkyTime.SunVisibility(h);
        float moonVis = SkyTime.MoonVisibility(h);
        float sunAng = Math.Clamp(SkyTime.OrbitAngle(SkyTime.SunProgress(h)), 0.24f, MathF.PI - 0.24f);
        float moonAng = Math.Clamp(SkyTime.OrbitAngle(SkyTime.MoonProgress(h)), 0.28f, MathF.PI - 0.28f);
        float twilight = 0.28f + 0.72f * (1f - sunVis - moonVis);
        float dirX = MathF.Cos(sunAng) * sunVis + MathF.Cos(moonAng) * moonVis;
        float dirY = MathF.Sin(sunAng) * sunVis + MathF.Sin(moonAng) * moonVis + twilight;
        float sunDir = MathF.Atan2(dirY, dirX);

        var st = _cachedVanillaSolar;
        float sunScale = 2.04f / 255f;
        Color skyCol = RawVanillaSkyColor;
        Color tileCol = RawVanillaTileColor;
        // If a CustomSky (MoonLordSky, Celestial Pillars, modded boss sky) overrode tileColor via
        // SkyManager.ProcessTileColor, honor that arena lighting even when SkyTakeover is disabled.
        int skyMax = Math.Max(skyCol.R, Math.Max(skyCol.G, skyCol.B));
        int tileMax = Math.Max(tileCol.R, Math.Max(tileCol.G, tileCol.B));
        int customDelta = Math.Abs(tileCol.R - skyCol.R) + Math.Abs(tileCol.G - skyCol.G) + Math.Abs(tileCol.B - skyCol.B);
        bool hasCustomSkyOverride = customDelta > 28 && (tileMax > skyMax + 20 || !isDay);
        if (hasCustomSkyOverride)
        {
            float cr = MathF.Pow(tileCol.R / 255f, 2.2f);
            float cg = MathF.Pow(tileCol.G / 255f, 2.2f);
            float cb = MathF.Pow(tileCol.B / 255f, 2.2f);
            st.SunColor[0] = cr * 2.15f;
            st.SunColor[1] = cg * 2.15f;
            st.SunColor[2] = cb * 2.15f;
            skyCol = tileCol;
            if (!isDay)
                sunDir = MathF.Atan2(0.98f, 0.16f);
        }
        else if (isDay)
        {
            float eff = Math.Max(0.04f, sunVis);
            // Vanilla applies surface Mushroom darkening outside RawVanillaSunColor; replicate it
            // here so GI daytime direct sunlight dims cleanly when SkyTakeover is disabled.
            float mushKeep = 1f - 0.94f * Math.Clamp(RawVanillaInfo.MushroomBiomeInfluence, 0f, 1f);
            float scale = sunScale * eff * mushKeep;
            st.SunColor[0] = RawVanillaSunColor.R * scale;
            st.SunColor[1] = RawVanillaSunColor.G * scale;
            st.SunColor[2] = RawVanillaSunColor.B * scale;
        }
        else
        {
            // Vanilla resets moonColor to Color.White on every non-Blood-Moon night, so derive
            // nighttime GI radiance from RawVanillaSkyColor (which carries vanilla's exact dusk/dawn
            // fade, 8-phase minimalLight 11..19, Blood Moon 75/25/25, overcast, Graveyard, and Don't Starve).
            // Power 1.85 * 2.2 maps vanilla's 11..19/255 midnight range to ~20..32/255 sRGB (Option B:
            // dark and atmospheric while preserving readable moonlight shadows).
            float mr = MathF.Pow(skyCol.R / 255f, 1.85f) * 2.2f;
            float mg = MathF.Pow(skyCol.G / 255f, 1.85f) * 2.2f;
            float mb = MathF.Pow(skyCol.B / 255f, 1.85f) * 2.2f;
            float tintR = 0.5f + 0.5f * (RawVanillaMoonColor.R / 255f);
            float tintG = 0.5f + 0.5f * (RawVanillaMoonColor.G / 255f);
            float tintB = 0.5f + 0.5f * (RawVanillaMoonColor.B / 255f);
            st.SunColor[0] = mr * tintR;
            st.SunColor[1] = mg * tintG;
            st.SunColor[2] = mb * tintB;
        }

        float skyScale = 1.0f / 255f;
        float hr = skyCol.R * skyScale, hg = skyCol.G * skyScale, hb = skyCol.B * skyScale;
        st.SkyHorizon[0] = hr; st.SkyHorizon[1] = hg; st.SkyHorizon[2] = hb;
        st.CloudTint[0] = hr; st.CloudTint[1] = hg; st.CloudTint[2] = hb;
        st.SkyZenith[0] = hr * 0.72f; st.SkyZenith[1] = hg * 0.76f; st.SkyZenith[2] = hb * 0.88f;

        float ambScale = (isDay || hasCustomSkyOverride) ? (0.22f / 255f) : (0.06f / 255f);
        float ugFade = Instance != null && Instance._envSeeded ? Math.Clamp(Env.UndergroundFade, 0f, 1f) : 0f;
        float ugT = Math.Clamp((ugFade - 0.05f) / 0.80f, 0f, 1f);
        float surfCoupling = 1f - ugT * ugT * (3f - 2f * ugT);
        st.AmbientFloor[0] = MathHelper.Lerp(0.0020f, skyCol.R * ambScale, surfCoupling);
        st.AmbientFloor[1] = MathHelper.Lerp(0.0025f, skyCol.G * ambScale, surfCoupling);
        st.AmbientFloor[2] = MathHelper.Lerp(0.0040f, skyCol.B * ambScale, surfCoupling);

        float evil = Math.Max(RawVanillaInfo.CorruptionBiomeInfluence, RawVanillaInfo.CrimsonBiomeInfluence);
        st.AerosolDensity = 0.20f + 0.45f * evil;
        st.TimeHours = h % 24f;
        st.SunDirection = sunDir;
        st.SunOrbitAngle = sunAng;
        st.SunVisibility = sunVis;
        st.MoonOrbitAngle = moonAng;
        st.MoonVisibility = moonVis;
        st.StarIntensity = isDay ? 0f : (1f - moonVis * 0.6f);
        st.IsDaytime = isDay;
        string phase = PhaseName(h);
        st.PhaseLabel = phase;
        st.PhaseNameEn = phase;
        return st;
    }

    private static string PhaseName(float h) =>
        h < 5f ? "Starlit Night" :
        h < 8f ? "Golden Dawn" :
        h < 11f ? "Morning Light" :
        h < 15.5f ? "High Noon" :
        h < 18.5f ? "Crimson Dusk" : "Starlit Night";

    private static ResolvedSkyState EvaluateNow()
    {
        var env = Instance != null && Instance._envSeeded ? Env : SkyEnvironment.SampleStandalone();
        Color vanillaSky = RawVanillaSkyColor.A > 0
            ? RawVanillaSkyColor
            : Main.ColorOfTheSkies;
        Color sunCol = HasVanillaLighting ? RawVanillaSunColor : Color.White;
        Color moonCol = HasVanillaLighting ? RawVanillaMoonColor : Color.White;
        return SkyEvaluator.Evaluate(Preset,
            env,
            vanillaSky,
            sunCol,
            moonCol);
    }

    // ------------------------------------------------------------- hook: sky colour
    private void Hook_SetBackColor(On_Main.orig_SetBackColor orig,
        Main.InfoToSetBackColor info, out Color sunColor, out Color moonColor)
    {
        orig(info, out sunColor, out moonColor);
        // Capture the fresh untinted vanilla sky colour and sun/moon colors immediately after orig(SetBackColor)
        // computed them from scratch and before we overwrite Main.ColorOfTheSkies.
        RawVanillaSkyColor = Main.ColorOfTheSkies;
        SkyEnvironment.SampleCustomSkyTileColor(RawVanillaSkyColor, out _, out Color processedTile);
        RawVanillaTileColor = processedTile;
        RawVanillaSunColor = sunColor;
        RawVanillaMoonColor = moonColor;
        RawVanillaInfo = info;
        HasVanillaLighting = true;
        _lastBackColorTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        // Keep _smoothEnv synced with vanilla's SetBackColor biome weights even when takeover is off.
        StepSmoothEnv(SkyEnvironment.Sample(info, RawVanillaSkyColor));
        if (!Active) return;

        try
        {
            ResolvedSkyState s = SkyEvaluator.Evaluate(Preset, _smoothEnv, RawVanillaSkyColor,
                sunColor, moonColor);
            Resolved = s;
            HasState = true;
            _lastHours = Main.time;

            if (!SkySettings.WriteBack) return;

            Main.ColorOfTheSkies = s.SkyColor;
            sunColor = s.SunTint;
            moonColor = s.MoonTint;
        }
        catch (Exception e)
        {
            HasState = false;
            if (LastError != e.Message)
            {
                LastError = e.Message;
                Log.Warn("[sky] SetBackColor evaluation failed: " + e.Message);
            }
        }
    }

    /// <summary>Called from LightingSystem.ModifySunLightColor: retint ColorOfTheSkies.</summary>
    public static Color OverrideBackground(Color vanilla)
    {
        if (!Active || !SkySettings.WriteBack || !HasState) return vanilla;
        return Resolved.SkyColor;
    }

    public static bool ArmsWritesBackground => Active && SkySettings.WriteBack;

    // ------------------------------------------------------------ hook: dome draw
    private void Hook_DrawStarsInBackground(On_Main.orig_DrawStarsInBackground orig,
        Main self, Main.SceneArea sceneArea, bool artificial)
    {
        if (!artificial)
            TryDrawDome(sceneArea);
        orig(self, sceneArea, artificial);
    }

    private bool TryDrawDome(Main.SceneArea sceneArea)
    {
        if (!Active || !HasState || !SkySettings.DomeEnabled || SkySettings.DomeStrength <= 0.001f) return false;
        if (Main.gameMenu && !Main.dayTime) return false;
        if (Main.drawingPlayerChat || Main.mapFullscreen) return false;

        var gpu = LightingSystem.Instance?.Gpu;
        if (gpu == null) return false;

        try
        {
            // Distance below the surface: the deeper we are, the less of the sky is real.
            float below = 0f;
            if (!Main.gameMenu && Main.LocalPlayer != null)
            {
                float playerTileY = Main.LocalPlayer.Center.Y / 16f;
                below = playerTileY - (float)Main.worldSurface;
            }
            float depthFade = MathHelper.Clamp(1f - below / 8f, 0f, 1f);
            float strength = SkySettings.DomeStrength * depthFade;
            if (strength <= 0.002f) return false;

            int sw = Main.screenWidth, sh = Main.screenHeight;
            float resScale = MathHelper.Clamp(SkySettings.DomeResScale, 0.2f, 1f);
            int dw = Math.Max(64, (int)(sw * resScale));
            int dh = Math.Max(64, (int)(sh * resScale));

            SunBody(sceneArea, out Vector2 bodyPos, out float diskPx);
            var screen = new Vector2(sw, sh);
            Vector2 uv = bodyPos / screen;
            if (float.IsNaN(uv.X) || float.IsNaN(uv.Y)) uv = new Vector2(0.5f, 0.35f);

            float surfaceScreenY = Main.gameMenu
                ? sh * 0.92f
                : (float)(Main.worldSurface * 16.0 - Main.screenPosition.Y);
            float horizonY = MathHelper.Clamp(surfaceScreenY / sh, 0.12f, 1.15f);

            BuildDomeParams(uv, sw, sh, dw, dh, diskPx, horizonY, strength);

            if (!gpu.RenderSkyDome(_domeF, dw, dh)) return false;

            _fna3dDevice = _fna3dDevice != IntPtr.Zero
                ? _fna3dDevice
                : Fna3dInterop.GetFna3dDevice(Main.graphics.GraphicsDevice);
            if (_fna3dDevice == IntPtr.Zero) return false;

            IntPtr res = gpu.SkyDomeRes, srv = gpu.SkyDomeSrv;
            if (res == IntPtr.Zero || srv == IntPtr.Zero) return false;
            if (_sysTex == IntPtr.Zero || _sysRes != res || _domeTex == null || _domeW != dw || _domeH != dh)
            {
                IntPtr nextSys = Fna3dInterop.CreateSysTexture(_fna3dDevice, res, srv);
                if (nextSys == IntPtr.Zero) return false;
                try { _domeTex?.Dispose(); } catch { }
                _sysTex = nextSys;
                _sysRes = res;
                _domeTex = new Texture2D(Main.graphics.GraphicsDevice, 1, 1);
                Fna3dInterop.RedirectTexture(_domeTex, _sysTex);
            }
            _domeW = dw; _domeH = dh;

            // Visual regression: a handful of dome dumps with the clock in the file name.
            if (SkySettings.DebugDumpDome && _domeDumps < 6 && ++_domePace >= 60)
            {
                _domePace = 0;
                _domeDumps++;
                string path = System.IO.Path.Combine(SkyPresetIO.Dir,
                    $"skydome_{SkyTime.Hours24():F2}h.png");
                if (gpu.DumpSkyDome(path))
                    Log.Info($"[sky] dome dump -> {path} ({dw}x{dh} hour={SkyTime.Hours24():F2} " +
                        $"zenith={Resolved.Zenith.X:F2},{Resolved.Zenith.Y:F2},{Resolved.Zenith.Z:F2} " +
                        $"horizon={Resolved.Horizon.X:F2},{Resolved.Horizon.Y:F2},{Resolved.Horizon.Z:F2} " +
                        $"aerosol={Resolved.Aerosol:F2} atmo={Resolved.SpaceAtmo:F2})");
            }

            _premulBlend ??= new BlendState
            {
                ColorSourceBlend = Blend.One,
                ColorDestinationBlend = Blend.InverseSourceAlpha,
                AlphaSourceBlend = Blend.One,
                AlphaDestinationBlend = Blend.InverseSourceAlpha,
                ColorBlendFunction = BlendFunction.Add,
                AlphaBlendFunction = BlendFunction.Add,
            };

            var sb = Main.spriteBatch;
            bool vanillaEnded = false;
            bool domeBegun = false;
            try
            {
                sb.End();
                vanillaEnded = true;
                sb.Begin(SpriteSortMode.Deferred, _premulBlend, SamplerState.LinearClamp,
                    DepthStencilState.None, RasterizerState.CullNone, null, Matrix.Identity);
                domeBegun = true;
                sb.Draw(_domeTex, new Rectangle(0, 0, sw, sh), Color.White);
                sb.End();
                domeBegun = false;
            }
            finally
            {
                // If Draw threw, close our dome batch before reopening vanilla's batch, or
                // Begin throws "Begin cannot be called again" and breaks every later draw.
                if (domeBegun)
                {
                    try { sb.End(); } catch { }
                }
                if (vanillaEnded)
                {
                    try
                    {
                        sb.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, Main.DefaultSamplerState,
                            DepthStencilState.None, Main.Rasterizer, null, Main.BackgroundViewMatrix.EffectMatrix);
                    }
                    catch { }
                }
            }
            return true;
        }
        catch (Exception e)
        {
            if (!_drawErrorLogged)
            {
                _drawErrorLogged = true;
                Log.Warn("[sky] dome draw failed: " + e.Message);
            }
            return false;
        }
    }

    /// <summary>Vanilla's own sun/moon screen position (same maths as DrawSunAndMoon), so the
    /// aureole tracks the real sprite - including the main-menu sun dragging easter egg and
    /// editor PreviewHours scrubbing.</summary>
    private static void SunBody(Main.SceneArea sceneArea, out Vector2 screenPos, out float diskPx)
    {
        Texture2D sun = TextureAssets.Sun.Value;
        Texture2D moon = TextureAssets.Moon[Math.Clamp(Main.moonType, 0, 8)].Value;
        int sw = Main.screenWidth;
        double topY = sceneArea.bgTopY + sceneArea.SceneLocalScreenPositionOffset.Y;
        float offsetX = sceneArea.SceneLocalScreenPositionOffset.X;

        bool preview = SkySettings.PreviewHours >= 0f;
        bool isDay = preview ? SkyTime.IsDayTime(Env.TimeHours24) : Main.dayTime;
        double norm = preview
            ? (isDay ? SkyTime.SunProgress(Env.TimeHours24) : SkyTime.MoonProgress(Env.TimeHours24))
            : (isDay ? Main.time / 54000.0 : Main.time / 32400.0);

        if (isDay)
        {
            int x = (int)(norm * (sw + sun.Width * 2)) - sun.Width;
            double k = norm < 0.5
                ? Math.Pow(1.0 - norm * 2.0, 2.0)
                : Math.Pow((norm - 0.5) * 2.0, 2.0);
            int y = (int)(topY + k * 250.0 + 180.0);
            // Match Main.DrawSunAndMoon's daytime * 1.1f sprite scale and Sun3's 64x64
            // eclipse sprite (whose black moon disc edge sits at ~0.29 * Sun3.Width vs Sun.Width=114).
            float scale = (float)(1.2 - k * 0.4) * Main.ForcedMinimumZoom * 1.1f;
            if (Main.eclipse && TextureAssets.Sun3 is { IsLoaded: true } sun3)
                diskPx = sun3.Value.Width * 0.29f * scale;
            else
                diskPx = sun.Width * 0.5f * scale;
            screenPos = new Vector2(x + offsetX, y + Main.sunModY);
        }
        else
        {
            int x = (int)(norm * (sw + moon.Width * 2)) - moon.Width;
            double k = norm < 0.5
                ? Math.Pow(1.0 - norm * 2.0, 2.0)
                : Math.Pow((norm - 0.5) * 2.0, 2.0);
            int y = (int)(topY + k * 250.0 + 180.0);
            float scale = (float)(1.2 - k * 0.4) * Main.ForcedMinimumZoom;
            diskPx = moon.Width * 0.5f * scale;
            screenPos = new Vector2(x + offsetX, y + Main.moonModY);
        }

        screenPos = Vector2.Transform(screenPos, Main.BackgroundViewMatrix.EffectMatrix);
    }

    /// <summary>
    /// Un-transformed screen positions of Sun & Moon (matching Main.DrawSurfaceBG cloud coordinates)
    /// plus normalized horizon Y, used by CloudReshader.
    /// </summary>
    internal static void GetCloudLightState(out Vector2 sunScreen, out Vector2 moonScreen, out float horizonY)
    {
        int sw = Main.screenWidth;
        int sh = Main.screenHeight;
        float offsetX = sw < 800 ? -(800 - sw) * 0.5f : 0f;
        double topY = sh < 600 ? -(600 - sh) * 0.5 : 0.0;

        bool preview = SkySettings.PreviewHours >= 0f;
        float h = Env.TimeHours24;
        double sunNorm = preview ? SkyTime.SunProgress(h) : (Main.dayTime ? Main.time / 54000.0 : 0.0);
        double moonNorm = preview ? SkyTime.MoonProgress(h) : (!Main.dayTime ? Main.time / 32400.0 : 0.0);

        Texture2D sun = TextureAssets.Sun.Value;
        double kSun = sunNorm < 0.5 ? Math.Pow(1.0 - sunNorm * 2.0, 2.0) : Math.Pow((sunNorm - 0.5) * 2.0, 2.0);
        sunScreen = new Vector2((int)(sunNorm * (sw + sun.Width * 2)) - sun.Width + offsetX,
            (int)(topY + kSun * 250.0 + 180.0) + Main.sunModY);

        Texture2D moon = TextureAssets.Moon[Math.Clamp(Main.moonType, 0, 8)].Value;
        double kMoon = moonNorm < 0.5 ? Math.Pow(1.0 - moonNorm * 2.0, 2.0) : Math.Pow((moonNorm - 0.5) * 2.0, 2.0);
        moonScreen = new Vector2((int)(moonNorm * (sw + moon.Width * 2)) - moon.Width + offsetX,
            (int)(topY + kMoon * 250.0 + 180.0) + Main.moonModY);

        float surfaceScreenY = Main.gameMenu
            ? sh * 0.92f
            : (float)(Main.worldSurface * 16.0 - Main.screenPosition.Y);
        horizonY = MathHelper.Clamp(surfaceScreenY / Math.Max(1, sh), 0.12f, 1.15f);
    }

    private static void BuildDomeParams(Vector2 sunUv, int sw, int sh, int dw, int dh,
        float diskPx, float horizonY, float strength)
    {
        ResolvedSkyState s = Resolved;
        float[] f = _domeF;

        // 0: zenith rgb + beta_R
        f[0] = s.Zenith.X; f[1] = s.Zenith.Y; f[2] = s.Zenith.Z; f[3] = s.Rayleigh;
        // 1: horizon rgb + beta_M
        f[4] = s.Horizon.X; f[5] = s.Horizon.Y; f[6] = s.Horizon.Z; f[7] = s.Aerosol;
        // 2: sun irradiance rgb + mie anisotropy
        f[8] = s.SunColor.X; f[9] = s.SunColor.Y; f[10] = s.SunColor.Z; f[11] = s.Anisotropy;
        // 3: sun uv + disk radius (uv, scaled by SunDiskSize track outside eclipses) + corona
        f[12] = sunUv.X; f[13] = sunUv.Y;
        float diskScale = MathHelper.Lerp(Math.Clamp(s.SunDiskSize, 0.2f, 3.0f), 1.0f, s.Eclipse);
        f[14] = Math.Max(0.004f, diskPx * diskScale / Math.Max(1, sh));
        f[15] = s.Corona;
        // 4: atmo + aspect + eclipse + strength
        f[16] = s.SpaceAtmo; f[17] = sw / (float)Math.Max(1, sh);
        f[18] = s.Eclipse; f[19] = strength;
        // 5: ambient rgb + physical disk strength (0 = vanilla sprite only)
        f[20] = s.Ambient.X; f[21] = s.Ambient.Y; f[22] = s.Ambient.Z; f[23] = 0f;
        // 6: dome resolution, horizon Y (z/w reserved)
        f[24] = dw; f[25] = dh; f[26] = 0f; f[27] = horizonY;
        // 7: aureole gain, sky authority (y/w reserved)
        f[28] = SkySettings.AureoleGain; f[29] = 0f;
        f[30] = MathHelper.Clamp(SkySettings.SkyAuthority, 0f, 1f); f[31] = 0f;
    }

    /// <summary>Editing helpers used by the editor window.</summary>
    public static void SaveUserPreset()
    {
        if (Preset == null || GpuAutoConfig.IsPersistenceDisabled) return;
        string path = string.IsNullOrEmpty(PresetPath) ? SkyPresetIO.UserPath : PresetPath;
        if (SkyPresetIO.Save(Preset, path))
            Log.Info("[sky] preset saved to " + path);
    }

    /// <summary>Swap in another preset (editor preset cycler) and remember where it came from
    /// so autosave writes back to the same file.</summary>
    public static void ReplacePreset(SkyAtmospherePreset p, string path)
    {
        if (p == null) return;
        Preset = p;
        PresetPath = string.IsNullOrEmpty(path) ? SkyPresetIO.UserPath : path;
        HasState = false;
        Revision++;
        Log.Info($"[sky] preset '{p.PresetName}' loaded from {PresetPath}");
    }

    public static void ResetToDefault()
    {
        Preset = SkyAtmospherePreset.CreateDefaultPreset();
        PresetPath = SkyPresetIO.UserPath;
        HasState = false;
        Revision++;
        Log.Info("[sky] preset reset to built-in default");
    }

    /// <summary>
    /// The one master switch, shared by the control panel row (Debug tab: "Sky takeover") and
    /// the editor's own "Takeover" toggle.
    ///
    /// Off is a complete, immediate fallback to vanilla: <see cref="Active"/> is false, so
    /// SetBackColor stops retinting (and stops writing sunColor/moonColor), the dome is not
    /// drawn, and <see cref="SampleSolar"/> hands the GI chain the pre-takeover calibrated
    /// table again. Nothing is discarded - the preset, the curves and every sky setting stay
    /// exactly as they are, so flipping it back on is instant and lossless.
    /// </summary>
    public static void SetMasterEnabled(bool on)
    {
        if (SkySettings.Enabled == on) return;
        SkySettings.Enabled = on;
        if (on)
        {
            // Re-evaluate next frame against the live environment instead of replaying the
            // state that was captured before the switch went off.
            HasState = false;
            if (Instance != null) Instance._envSeeded = false;
        }
        // A master switch is worth an immediate write: the debounced autosave only fires for
        // curve edits, and losing this to a crash would look like the switch never worked.
        SkySettings.Save();
        Log.Info($"[sky] master {(on ? "ENABLED" : "DISABLED")} - " +
                 (on ? "spline sky driving colours again" : "fallback: vanilla sky, sun and light colours"));
    }

    /// <summary>Toggle cloud Reshade on/off, mirrored between the F6 panel and the sky editor.</summary>
    public static void SetCloudReshadeEnabled(bool on)
    {
        if (SkySettings.CloudReshadeEnabled == on) return;
        SkySettings.CloudReshadeEnabled = on;
        SkySettings.Save();
        Log.Info($"[clouds] reshade {(on ? "ENABLED" : "DISABLED")}");
    }

    /// <summary>Force the next frame to re-evaluate (used when the editor changes curves).</summary>
    public static void Invalidate()
    {
        HasState = false;
        Revision++;
    }

    /// <summary>Bumped on every edit. The editor's preview strip uses it to know when its
    /// cached per-hour colours are stale.</summary>
    public static int Revision { get; private set; }

    private static long _saveDueTick;

    /// <summary>Debounced autosave: dragging a key writes to disk 1.5 s after the mouse is
    /// released instead of on every edit.</summary>
    public static void SaveAllSoon()
    {
        if (GpuAutoConfig.IsPersistenceDisabled) return;
        _saveDueTick = Environment.TickCount64 + 1500;
    }

    private static void TickAutosave()
    {
        if (_saveDueTick == 0) return;
        if (Environment.TickCount64 < _saveDueTick) return;
        _saveDueTick = 0;
        SaveUserPreset();
        SkySettings.Save();
    }
}
