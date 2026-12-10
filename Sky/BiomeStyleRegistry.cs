using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Xna.Framework;
using RadianceCascadesTML.Gpu;

namespace RadianceCascadesTML.Sky;

public enum BiomeStyleId
{
    Forest = 0,
    Jungle = 1,
    Corruption = 2,
    Crimson = 3,
    Hallow = 4,
    Mushroom = 5,
    Snow = 6,
    Desert = 7,
    Beach = 8,
    Graveyard = 9,
    Shimmer = 10,
    Underworld = 11,
    BloodMoon = 12,
    Eclipse = 13,
}

public struct BiomeStyleProfile
{
    // --- sky & GI tone ---
    public Vector3 HorizonTint;
    public Vector3 AmbientTint;
    public float TintWeight;
    public float SunMul;
    public float CoronaMul;

    // --- climate & volumetric fog ---
    public float HumidityBias;
    public float AerosolBias;
    public Vector3 FogTint;
    public float FogTintWeight;
    public float FogSigmaMul;
    public float TyndallMul;
    public float DepthMul;
}

public struct BlendedBiomeStyle
{
    public Vector3 HorizonTint;
    public Vector3 AmbientTint;
    public float TintWeight;
    public float SunMul;
    public float CoronaMul;

    public float HumidityBias;
    public float AerosolBias;
    public Vector3 FogTint;
    public float FogTintWeight;
    public float FogSigmaMul;
    public float TyndallMul;
    public float DepthMul;

    // Preserve extra environment signals that keep exact vanilla/physical parity
    public float SnowWeight;
    public float MushroomWeight;
    public float BloodMoonWeight;
    public float EclipseWeight;
}

/// <summary>
/// Data-driven registry of per-biome atmospheric tints and dynamic fog parameters
/// (persisted to <c>biome_styles.json</c> next to sky presets and edited in the Sky module's
/// Biome Styles panel).
/// </summary>
public static class BiomeStyleRegistry
{
    public const int BiomeCount = 14;

    private readonly record struct BiomeMeta(
        string Key,
        string EnglishName,
        string Badge,
        bool IsEvent,
        Func<RuntimeEnvironmentContext, float> WeightOf);

    private static readonly BiomeMeta[] Meta =
    [
        new("Forest",     "Forest (Base)", "BASE",   false, null),
        new("Jungle",     "Jungle",        "HUMID",  false, e => e.Jungle),
        new("Corruption", "Corruption",    "EVIL",   false, e => e.Corruption),
        new("Crimson",    "Crimson",       "EVIL",   false, e => e.Crimson),
        new("Hallow",     "Hallow",        "MAGIC",  false, e => e.Hallow),
        new("Mushroom",   "Mushroom",      "CAVE",   false, e => e.Mushroom),
        new("Snow",       "Snow",          "COLD",   false, e => e.Snow),
        new("Desert",     "Desert",        "ARID",   false, e => e.Desert),
        new("Beach",      "Beach / Ocean", "COAST",  false, e => e.Beach),
        new("Graveyard",  "Graveyard",     "MIST",   false, e => e.Graveyard),
        new("Shimmer",    "Shimmer",       "AETHER", false, e => e.Shimmer),
        new("Underworld", "Underworld",    "HEAT",   false, e => e.Underworld),
        new("BloodMoon",  "Blood Moon",    "EVENT",  true,  e => e.BloodMoon),
        new("Eclipse",    "Solar Eclipse", "EVENT",  true,  e => e.Eclipse),
    ];

    private static readonly BiomeStyleProfile[] Defaults = new BiomeStyleProfile[BiomeCount];
    private static readonly BiomeStyleProfile[] Profiles = new BiomeStyleProfile[BiomeCount];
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

    public static string ConfigPath => Path.Combine(SkyPresetIO.Dir, "biome_styles.json");

    // biome_styles.json exists but is unreadable and could not be moved aside: refuse to write
    // the defaults over the user's only copy for the rest of the session.
    private static bool _saveSuppressed;

    static BiomeStyleRegistry()
    {
        InitDefaults();
        ResetAll();
        LoadConfig();
    }

    public static string GetName(int id)
    {
        int idx = Math.Clamp(id, 0, BiomeCount - 1);
        ref readonly var m = ref Meta[idx];
        return Loc.Tr($"UI.Biomes.Names.{m.Key}", m.EnglishName);
    }

    public static string GetKey(int id) => Meta[Math.Clamp(id, 0, BiomeCount - 1)].Key;

    public static string GetBadge(int id) => Meta[Math.Clamp(id, 0, BiomeCount - 1)].Badge;

    public static BiomeStyleProfile GetProfile(int id) => Profiles[Math.Clamp(id, 0, BiomeCount - 1)];

    public static BiomeStyleProfile GetDefaultProfile(int id) => Defaults[Math.Clamp(id, 0, BiomeCount - 1)];

    public static void SetProfile(int id, in BiomeStyleProfile p)
    {
        int idx = Math.Clamp(id, 0, BiomeCount - 1);
        Profiles[idx] = Sanitize(p);
        SkyTakeover.Invalidate();
    }

    public static void ResetProfile(int id)
    {
        int idx = Math.Clamp(id, 0, BiomeCount - 1);
        Profiles[idx] = Defaults[idx];
        SkyTakeover.Invalidate();
    }

    public static void ResetAll()
    {
        for (int i = 0; i < BiomeCount; i++) Profiles[i] = Defaults[i];
        SkyTakeover.Invalidate();
    }

    /// <summary>Apply one of the built-in atmosphere style presets across all biomes:
    /// 0 = Natural+, 1 = Cinematic Mist, 2 = Crisp Clear.</summary>
    public static void ApplyAtmospherePreset(int preset)
    {
        ResetAll();
        if (preset == 1) // Cinematic Mist
        {
            for (int i = 0; i < BiomeCount; i++)
            {
                var p = Profiles[i];
                p.HumidityBias = Math.Clamp(p.HumidityBias + 0.14f, -0.5f, 0.65f);
                p.AerosolBias = Math.Clamp(p.AerosolBias + 0.22f, 0f, 1.5f);
                p.FogSigmaMul = Math.Clamp(p.FogSigmaMul * 1.28f, 0f, 2.5f);
                p.TyndallMul = Math.Clamp(p.TyndallMul * 1.32f, 0f, 2.5f);
                p.DepthMul = Math.Clamp(p.DepthMul * 1.15f, 0.2f, 2.5f);
                Profiles[i] = Sanitize(p);
            }
        }
        else if (preset == 2) // Crisp Clear
        {
            for (int i = 0; i < BiomeCount; i++)
            {
                var p = Profiles[i];
                p.HumidityBias = Math.Clamp(p.HumidityBias - 0.12f, -0.5f, 0.65f);
                p.AerosolBias = Math.Clamp(p.AerosolBias * 0.60f, 0f, 1.5f);
                p.FogSigmaMul = Math.Clamp(p.FogSigmaMul * 0.65f, 0f, 2.5f);
                p.TyndallMul = Math.Clamp(p.TyndallMul * 0.80f, 0f, 2.5f);
                p.DepthMul = Math.Clamp(p.DepthMul * 0.90f, 0.2f, 2.5f);
                Profiles[i] = Sanitize(p);
            }
        }
        SkyTakeover.Invalidate();
    }

    private static BiomeStyleProfile Make(
        float hr, float hg, float hb,
        float ar, float ag, float ab,
        float tintW, float sunMul, float coronaMul,
        float humBias, float aeroBias,
        float fr, float fg, float fb, float fogTintW,
        float sigmaMul, float tyndallMul, float depthMul) => new()
    {
        HorizonTint = new Vector3(hr, hg, hb),
        AmbientTint = new Vector3(ar, ag, ab),
        TintWeight = tintW,
        SunMul = sunMul,
        CoronaMul = coronaMul,
        HumidityBias = humBias,
        AerosolBias = aeroBias,
        FogTint = new Vector3(fr, fg, fb),
        FogTintWeight = fogTintW,
        FogSigmaMul = sigmaMul,
        TyndallMul = tyndallMul,
        DepthMul = depthMul,
    };

    private static void InitDefaults()
    {
        // Baseline Forest / Clear Air: clean and restrained by default; dawn/rain/humid biomes bloom naturally
        Defaults[(int)BiomeStyleId.Forest] = Make(
            1.00f, 1.00f, 1.00f, 1.00f, 1.00f, 1.00f, 0.00f, 1.00f, 1.00f,
            0.00f, 0.00f, 0.78f, 0.88f, 1.00f, 0.10f, 0.72f, 0.76f, 0.95f);

        // Jungle: lush warm green canopy humidity + crepuscular shafts (restrained blue mist)
        Defaults[(int)BiomeStyleId.Jungle] = Make(
            0.88f, 1.02f, 0.78f, 0.88f, 1.02f, 0.78f, 0.85f, 0.92f, 1.05f,
            0.22f, 0.18f, 0.58f, 0.86f, 0.50f, 0.78f, 0.78f, 1.15f, 1.00f);

        // Corruption: violet twilight miasma, heavier particulates, dimmed sun
        Defaults[(int)BiomeStyleId.Corruption] = Make(
            0.62f, 0.45f, 0.72f, 0.65f, 0.48f, 0.85f, 0.90f, 0.72f, 0.75f,
            0.08f, 0.26f, 0.52f, 0.38f, 0.78f, 0.70f, 0.88f, 0.85f, 0.90f);

        // Crimson: dark iron-red mist and blood-tinged horizon
        Defaults[(int)BiomeStyleId.Crimson] = Make(
            0.85f, 0.50f, 0.42f, 0.86f, 0.54f, 0.48f, 0.88f, 0.84f, 0.92f,
            0.12f, 0.35f, 0.92f, 0.44f, 0.40f, 0.58f, 1.18f, 0.92f, 0.94f);

        // Hallow: pastel magenta-gold shimmer with luminous god rays
        Defaults[(int)BiomeStyleId.Hallow] = Make(
            1.10f, 0.90f, 1.14f, 1.06f, 0.94f, 1.12f, 0.85f, 1.05f, 1.25f,
            0.06f, 0.16f, 0.94f, 0.84f, 1.06f, 0.42f, 0.88f, 1.22f, 1.08f);

        // Mushroom: near-black indigo sky + subtle bioluminescent mist, minimal solar penetration
        Defaults[(int)BiomeStyleId.Mushroom] = Make(
            0.65f, 0.78f, 1.15f, 0.42f, 0.62f, 1.25f, 0.80f, 0.02f, 0.10f,
            0.14f, 0.14f, 0.14f, 0.26f, 0.55f, 0.78f, 0.55f, 0.70f, 0.90f);

        // Snow: sub-zero air holds very little vapor -> nearly fog-free when clear (blizzards still raise snow haze)
        Defaults[(int)BiomeStyleId.Snow] = Make(
            0.94f, 1.00f, 1.08f, 1.08f, 1.12f, 1.18f, 0.65f, 1.00f, 1.05f,
            -0.26f, 0.00f, 0.84f, 0.94f, 1.06f, 0.45f, 0.18f, 0.26f, 1.08f);

        // Desert: arid air (low mist until sandstorm hits), warm ochre horizon
        Defaults[(int)BiomeStyleId.Desert] = Make(
            1.08f, 0.97f, 0.82f, 1.06f, 0.98f, 0.90f, 0.65f, 1.06f, 1.08f,
            -0.28f, 0.12f, 1.02f, 0.86f, 0.62f, 0.42f, 0.72f, 0.75f, 1.05f);

        // Beach / Ocean: marine humidity + expansive horizon depth
        Defaults[(int)BiomeStyleId.Beach] = Make(
            0.92f, 1.02f, 1.12f, 0.94f, 1.00f, 1.08f, 0.45f, 1.02f, 1.10f,
            0.26f, 0.12f, 0.74f, 0.92f, 1.08f, 0.45f, 0.95f, 1.08f, 1.18f);

        // Graveyard: cold desaturated fog + moody particulates (restrained so night stays dark)
        Defaults[(int)BiomeStyleId.Graveyard] = Make(
            0.62f, 0.64f, 0.68f, 0.66f, 0.68f, 0.74f, 0.85f, 0.58f, 0.50f,
            0.16f, 0.28f, 0.58f, 0.62f, 0.68f, 0.74f, 0.95f, 0.72f, 0.85f);

        // Shimmer / Aether: ethereal cyan-lavender volumetric glow
        Defaults[(int)BiomeStyleId.Shimmer] = Make(
            0.68f, 0.84f, 1.16f, 0.58f, 0.74f, 1.12f, 0.65f, 0.90f, 1.15f,
            0.18f, 0.28f, 0.54f, 0.86f, 1.06f, 0.72f, 1.10f, 1.28f, 1.05f);

        // Underworld: subtle volcanic ash glow without washing out cavern silhouettes
        Defaults[(int)BiomeStyleId.Underworld] = Make(
            1.15f, 0.62f, 0.34f, 1.10f, 0.58f, 0.36f, 0.75f, 0.85f, 0.80f,
            -0.22f, 0.20f, 0.92f, 0.44f, 0.22f, 0.78f, 0.45f, 0.70f, 0.80f);

        // Blood Moon event
        Defaults[(int)BiomeStyleId.BloodMoon] = Make(
            1.15f, 0.24f, 0.26f, 1.08f, 0.28f, 0.32f, 0.85f, 1.00f, 1.30f,
            0.16f, 0.30f, 1.00f, 0.26f, 0.26f, 0.72f, 1.22f, 1.15f, 0.94f);

        // Solar Eclipse event
        Defaults[(int)BiomeStyleId.Eclipse] = Make(
            1.02f, 0.66f, 0.42f, 0.92f, 0.68f, 0.52f, 0.90f, 0.08f, 2.50f,
            0.08f, 0.24f, 0.86f, 0.56f, 0.36f, 0.65f, 1.12f, 1.35f, 1.05f);
    }

    private static BiomeStyleProfile Sanitize(BiomeStyleProfile p)
    {
        p.HorizonTint = ClampV3(p.HorizonTint, 0.10f, 1.50f);
        p.AmbientTint = ClampV3(p.AmbientTint, 0.10f, 1.50f);
        p.TintWeight = Math.Clamp(p.TintWeight, 0f, 1f);
        p.SunMul = Math.Clamp(p.SunMul, 0.02f, 2.0f);
        p.CoronaMul = Math.Clamp(p.CoronaMul, 0f, 3.0f);
        p.HumidityBias = Math.Clamp(p.HumidityBias, -0.6f, 0.7f);
        p.AerosolBias = Math.Clamp(p.AerosolBias, 0f, 2.0f);
        p.FogTint = ClampV3(p.FogTint, 0.05f, 1.30f);
        p.FogTintWeight = Math.Clamp(p.FogTintWeight, 0f, 1f);
        p.FogSigmaMul = Math.Clamp(p.FogSigmaMul, 0f, 2.5f);
        p.TyndallMul = Math.Clamp(p.TyndallMul, 0f, 2.5f);
        p.DepthMul = Math.Clamp(p.DepthMul, 0.2f, 2.5f);
        return p;
    }

    private static Vector3 ClampV3(in Vector3 v, float lo, float hi)
        => new(Math.Clamp(v.X, lo, hi), Math.Clamp(v.Y, lo, hi), Math.Clamp(v.Z, lo, hi));

    /// <summary>Compute normalized live influence weights across biomes + events, and return the
    /// smoothly blended <see cref="BlendedBiomeStyle"/> for this frame.</summary>
    public static void EvaluateBlended(in RuntimeEnvironmentContext env, out BlendedBiomeStyle outStyle,
        float[] liveWeightsOut = null)
    {
        // Spatial biomes compete and normalize against Forest base; astronomical events layer on top.
        Span<float> weights = stackalloc float[BiomeCount];
        float biomeSum = 0f;
        for (int i = 1; i < BiomeCount; i++)
        {
            float w = Math.Clamp(Meta[i].WeightOf(env), 0f, 1f);
            weights[i] = w;
            if (!Meta[i].IsEvent)
                biomeSum += w;
        }

        weights[(int)BiomeStyleId.Forest] = Math.Max(0f, 1f - biomeSum);
        float normScale = biomeSum > 1f ? 1f / biomeSum : 1f;
        for (int i = 1; i < BiomeCount; i++)
            if (!Meta[i].IsEvent)
                weights[i] *= normScale;

        if (liveWeightsOut != null && liveWeightsOut.Length >= BiomeCount)
        {
            for (int i = 0; i < BiomeCount; i++)
                liveWeightsOut[i] = weights[i];
        }

        // Accumulate normalized spatial biomes, then modulate astronomical events on top
        Vector3 horTint = Vector3.Zero, ambTint = Vector3.Zero, fogTint = Vector3.Zero;
        float tintW = 0f, sunMul = 0f, coronaMul = 0f;
        float humBias = 0f, aeroBias = 0f, fogTintW = 0f, sigmaMul = 0f, tyndallMul = 0f, depthMul = 0f;

        for (int i = 0; i < BiomeCount; i++)
        {
            if (!Meta[i].IsEvent)
                Accum((BiomeStyleId)i, weights[i]);
        }
        for (int i = 0; i < BiomeCount; i++)
        {
            if (Meta[i].IsEvent)
                ApplyEventOverlay((BiomeStyleId)i, weights[i]);
        }

        outStyle = new BlendedBiomeStyle
        {
            HorizonTint = horTint,
            AmbientTint = ambTint,
            TintWeight = Math.Clamp(tintW, 0f, 1f),
            SunMul = Math.Clamp(sunMul, 0.02f, 2.0f),
            CoronaMul = Math.Clamp(coronaMul, 0f, 3.0f),
            HumidityBias = Math.Clamp(humBias, -0.6f, 0.7f),
            AerosolBias = Math.Clamp(aeroBias, 0f, 2.2f),
            FogTint = fogTint,
            FogTintWeight = Math.Clamp(fogTintW, 0f, 1f),
            FogSigmaMul = Math.Clamp(sigmaMul, 0f, 2.5f),
            TyndallMul = Math.Clamp(tyndallMul, 0f, 2.5f),
            DepthMul = Math.Clamp(depthMul, 0.2f, 2.5f),
            SnowWeight = weights[(int)BiomeStyleId.Snow],
            MushroomWeight = weights[(int)BiomeStyleId.Mushroom],
            BloodMoonWeight = weights[(int)BiomeStyleId.BloodMoon],
            EclipseWeight = weights[(int)BiomeStyleId.Eclipse],
        };

        void Accum(BiomeStyleId id, float w)
        {
            if (w <= 1e-5f) return;
            var p = Profiles[(int)id];
            horTint += p.HorizonTint * w;
            ambTint += p.AmbientTint * w;
            tintW += p.TintWeight * w;
            sunMul += p.SunMul * w;
            coronaMul += p.CoronaMul * w;
            humBias += p.HumidityBias * w;
            aeroBias += p.AerosolBias * w;
            fogTint += p.FogTint * w;
            fogTintW += p.FogTintWeight * w;
            sigmaMul += p.FogSigmaMul * w;
            tyndallMul += p.TyndallMul * w;
            depthMul += p.DepthMul * w;
        }

        void ApplyEventOverlay(BiomeStyleId id, float w)
        {
            if (w <= 1e-5f) return;
            var p = Profiles[(int)id];
            horTint = Vector3.Lerp(horTint, p.HorizonTint, w * 0.75f);
            ambTint = Vector3.Lerp(ambTint, p.AmbientTint, w * 0.75f);
            tintW = MathHelper.Lerp(tintW, Math.Max(tintW, p.TintWeight), w);
            sunMul *= MathHelper.Lerp(1f, p.SunMul, w);
            coronaMul *= MathHelper.Lerp(1f, p.CoronaMul, w);
            humBias += p.HumidityBias * w;
            aeroBias += p.AerosolBias * w;
            fogTint = Vector3.Lerp(fogTint, p.FogTint, w * 0.80f);
            fogTintW = MathHelper.Lerp(fogTintW, Math.Max(fogTintW, p.FogTintWeight), w);
            sigmaMul *= MathHelper.Lerp(1f, p.FogSigmaMul, w);
            tyndallMul *= MathHelper.Lerp(1f, p.TyndallMul, w);
            depthMul *= MathHelper.Lerp(1f, p.DepthMul, w);
        }
    }

    public static int GetDominantBiomeId(in RuntimeEnvironmentContext env)
    {
        float[] weights = new float[BiomeCount];
        EvaluateBlended(env, out _, weights);
        int best = 0;
        float bestW = weights[0];
        for (int i = 1; i < BiomeCount; i++)
        {
            if (weights[i] > bestW) { bestW = weights[i]; best = i; }
        }
        return best;
    }

    // ---- JSON persistence ----
    private sealed class BiomeFileDto
    {
        public int V { get; set; } = 1;
        public Dictionary<string, float[]> Biomes { get; set; } = new();
    }

    public static bool SaveConfig()
    {
        if (_saveSuppressed)
        {
            Log.Warn("biome styles not saved: " + ConfigPath + " is unreadable and could not be moved aside");
            return false;
        }
        try
        {
            Directory.CreateDirectory(SkyPresetIO.Dir);
            var dto = new BiomeFileDto { V = 1 };
            for (int i = 0; i < BiomeCount; i++)
            {
                var p = Profiles[i];
                dto.Biomes[Meta[i].Key] = new[]
                {
                    p.HorizonTint.X, p.HorizonTint.Y, p.HorizonTint.Z,
                    p.AmbientTint.X, p.AmbientTint.Y, p.AmbientTint.Z,
                    p.TintWeight, p.SunMul, p.CoronaMul,
                    p.HumidityBias, p.AerosolBias,
                    p.FogTint.X, p.FogTint.Y, p.FogTint.Z, p.FogTintWeight,
                    p.FogSigmaMul, p.TyndallMul, p.DepthMul,
                };
            }
            AtomicFile.Write(ConfigPath, JsonSerializer.Serialize(dto, JsonOpts));
            return true;
        }
        catch (Exception e)
        {
            Log.Warn("biome styles save failed: " + e.Message);
            return false;
        }
    }

    public static bool LoadConfig()
    {
        _saveSuppressed = false;
        try
        {
            if (!File.Exists(ConfigPath)) return false;
            var dto = JsonSerializer.Deserialize<BiomeFileDto>(File.ReadAllText(ConfigPath), JsonOpts);
            if (dto?.Biomes == null) return false;
            for (int i = 0; i < BiomeCount; i++)
            {
                if (!dto.Biomes.TryGetValue(Meta[i].Key, out var a) || a == null || a.Length < 18) continue;
                var p = new BiomeStyleProfile
                {
                    HorizonTint = new Vector3(a[0], a[1], a[2]),
                    AmbientTint = new Vector3(a[3], a[4], a[5]),
                    TintWeight = a[6],
                    SunMul = a[7],
                    CoronaMul = a[8],
                    HumidityBias = a[9],
                    AerosolBias = a[10],
                    FogTint = new Vector3(a[11], a[12], a[13]),
                    FogTintWeight = a[14],
                    FogSigmaMul = a[15],
                    TyndallMul = a[16],
                    DepthMul = a[17],
                };
                Profiles[i] = Sanitize(p);
            }
            SkyTakeover.Invalidate();
            return true;
        }
        catch (Exception e)
        {
            // Returning false leaves the built-in profiles active, and the next SaveConfig()
            // used to write them over the only copy. Move the unreadable file aside instead.
            _saveSuppressed = AtomicFile.QuarantineUnreadable(ConfigPath, "biome styles config", e, Log.Warn);
            return false;
        }
    }
}
