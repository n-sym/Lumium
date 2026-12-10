using System;
using Microsoft.Xna.Framework;

namespace RadianceCascadesTML.Sky;

public struct FogDynamicState
{
    public float Humidity;         // 0..1 relative air moisture
    public float Aerosol;          // Mie particulate concentration (beta_M)
    public float PostRainMoisture; // 0..1 lingering post-rain humidity
    public float FogSigma;         // base optical extinction (before manual FogDensityScale)
    public float FogStrength;      // 0..1 effective composite blend strength
    public float FogTyndall;       // 0..2 effective God Ray / cone intensity
    public float FogKnee;          // 0.05..0.25 Mie soft-knee luminance
    public float FogDepth;         // 0.35..2.2 effective 2.5D depth thickness
    public Vector3 FogAlbedo;      // linear scattering albedo tint
}

/// <summary>
/// Dynamic atmospheric fog &amp; Tyndall shaft solver coupling diurnal moisture, weather
/// (rain, post-rain evaporation lag, overcast, wind dispersion, sandstorms), aerosol load,
/// altitude, and per-biome style profiles into coherent physical parameters.
/// </summary>
public static class FogDynamics
{
    private static float _postRainMoisture;
    private static long _lastTicks;

    public static FogDynamicState LastState { get; private set; }

    /// <summary>Clear lingering post-rain humidity &amp; timing state on world load/unload.</summary>
    public static void Reset()
    {
        _postRainMoisture = 0f;
        _lastTicks = 0;
        LastState = default;
    }

    public static float DiurnalAerosolBaseline(float hours24)
    {
        float h = SplineKey.Wrap(hours24);
        // Dawn peak around 5.6h (~0.36), crisp noon (~0.12), dusk peak around 18.8h (~0.32), night (~0.12)
        float dawn = MathF.Exp(-MathF.Pow((h - 5.6f) / 1.4f, 2f)) * 0.24f;
        float dusk = MathF.Exp(-MathF.Pow((h - 18.8f) / 1.5f, 2f)) * 0.20f;
        return 0.12f + dawn + dusk;
    }

    public static float DiurnalHumidityBaseline(float hours24)
    {
        float h = SplineKey.Wrap(hours24);
        // Morning dew condensation (04:30..08:00), dry crisp midday (~0.16), gentle evening cooling
        float morningDew = MathF.Exp(-MathF.Pow((h - 6.0f) / 2.2f, 2f)) * 0.24f;
        float eveningCool = MathF.Exp(-MathF.Pow((h - 19.5f) / 2.5f, 2f)) * 0.12f;
        float noonDry = MathF.Exp(-MathF.Pow((h - 13.5f) / 2.6f, 2f)) * 0.08f;
        return Math.Clamp(0.24f + morningDew + eveningCool - noonDry, 0.10f, 0.62f);
    }

    public static void StepWeatherLag(in RuntimeEnvironmentContext env)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        float dt = _lastTicks == 0
            ? 1f / 60f
            : (float)Math.Clamp((now - _lastTicks) / (double)System.Diagnostics.Stopwatch.Frequency, 0.0, 0.25);
        _lastTicks = now;

        float rain = Math.Clamp(env.RainIntensity, 0f, 1f);
        if (rain > _postRainMoisture)
        {
            float kRise = 1f - MathF.Exp(-dt / 1.5f);
            _postRainMoisture = _postRainMoisture + (rain - _postRainMoisture) * kRise;
        }
        else
        {
            // Lingers for ~20s after rain stops so clearing sunlight illuminates humid mist (strong God Rays)
            float kDecay = 1f - MathF.Exp(-dt / 20f);
            _postRainMoisture = _postRainMoisture + (rain - _postRainMoisture) * kDecay;
        }
    }

    public static FogDynamicState Evaluate(in RuntimeEnvironmentContext env, in BlendedBiomeStyle biome,
        float baseDiurnalAerosol, in Vector3 horizonLin)
    {
        float atmo = Math.Clamp(env.SpaceAtmo, 0f, 1f);
        float posAlt = Math.Clamp(env.NormalizedAltitude, 0f, 1f);
        float ugFade = Math.Clamp(env.UndergroundFade, 0f, 1f);
        // Surface weather & diurnal sky cycles fade out between worldSurface and rockLayer so
        // underground caves keep a stable subterranean atmosphere regardless of surface rain/storms.
        float surfCoupling = 1f - SmoothStep(0.05f, 0.85f, ugFade);

        // Boundary-layer scale height: humidity & heavy ground aerosols thin smoothly as you
        // climb toward floating islands (long before Main.atmo drops at the edge of space).
        float humAltScale = MathF.Exp(-posAlt * 1.35f) * MathHelper.Lerp(0.15f, 1f, atmo);
        float aeroAltScale = MathF.Exp(-posAlt * 1.75f) * atmo;
        float rain = Math.Clamp(env.RainIntensity, 0f, 1f) * surfCoupling;
        float cloud = Math.Clamp(env.CloudAlpha, 0f, 1f) * surfCoupling;
        float sand = Math.Clamp(env.SandstormSeverity, 0f, 1f) * surfCoupling;
        float windNorm = Math.Clamp(MathF.Abs(env.WindSpeed) / 0.8f, 0f, 1f) * surfCoupling;

        float postRainEff = _postRainMoisture * surfCoupling;
        float postRain = Math.Max(0f, postRainEff - rain * 0.55f);

        // 1. Relative Humidity (0..1)
        float baseDew = MathHelper.Lerp(0.26f, DiurnalHumidityBaseline(env.TimeHours24), surfCoupling);
        float windDisperse = 0.10f * windNorm * (1f - rain) * (1f - cloud * 0.5f);
        float rawHum = baseDew + 0.48f * rain + 0.32f * postRain + 0.14f * cloud - windDisperse + biome.HumidityBias;
        float humidity = Math.Clamp(rawHum * humAltScale, 0f, 1f);

        // 2. Aerosol concentration (Mie particulate load, scaled cleanly for ground mist)
        float overcast = Math.Clamp(cloud * 0.72f + rain * 0.50f + sand * 0.85f, 0f, 1f);
        float effDiurnalAerosol = MathHelper.Lerp(0.14f, baseDiurnalAerosol, surfCoupling);
        float groundAero = effDiurnalAerosol * 0.55f;
        float aerosol = Math.Clamp(
            groundAero * MathF.Pow(atmo, 2.0f) * MathF.Exp(-posAlt * 1.40f)
            + (0.26f * cloud + 0.26f * rain + 1.35f * sand + biome.AerosolBias) * aeroAltScale,
            0.02f, 3.0f);

        // Heavy weather (rain, blizzards, sandstorms) lifts low-fog biomes so storms still feel misty
        float effSigmaMul = MathHelper.Lerp(biome.FogSigmaMul, Math.Max(biome.FogSigmaMul, 0.85f), overcast);

        // 3. Extinction Sigma
        float fogSigma = Math.Clamp(
            (0.04f + 0.34f * aerosol + 0.28f * humidity + 0.52f * overcast * MathHelper.Lerp(0.45f, 1f, aeroAltScale)) * effSigmaMul,
            0f, 4.5f);

        // 4. Composite Strength (subtle on clear Forest & nearly absent in clear Snow; surges in mist/weather, fades at altitude/space)
        float spaceGate = SmoothStep(0.06f, 0.45f, atmo);
        float altStrFade = MathHelper.Lerp(1f, 0.45f, SmoothStep(0.15f, 0.85f, posAlt));
        float rawStr = 0.08f + 0.42f * humidity + 0.22f * Math.Min(aerosol, 1.5f) + 0.26f * overcast;
        float strBiomeScale = MathHelper.Lerp(0.05f, 1.12f, Math.Clamp(effSigmaMul / 1.10f, 0f, 1.25f));
        float fogStrength = Math.Clamp(rawStr * strBiomeScale * spaceGate * altStrFade, 0f, 0.92f);

        // 5. Tyndall Shaft Intensity: subtle on dry clear days, peaks in humid dawn, Jungle & post-rain sunbreaks
        float scatterDrive = Math.Clamp(0.45f * aerosol + 0.55f * humidity + 0.42f * postRainEff * humAltScale, 0f, 1.4f);
        float cloudAtten = MathHelper.Lerp(1f, 0.52f, Math.Clamp((cloud - 0.45f) / 0.55f, 0f, 1f) * Math.Clamp(rain * 0.7f + 0.3f, 0f, 1f));
        float weatherTynFloor = Math.Clamp(postRain + sand * 0.5f, 0f, 1f);
        float effTynMul = MathHelper.Lerp(biome.TyndallMul, Math.Max(biome.TyndallMul, 0.72f), weatherTynFloor);
        float fogTyndall = Math.Clamp(
            (0.26f + 0.74f * scatterDrive) * cloudAtten * effTynMul * spaceGate * altStrFade,
            0.04f, 2.0f);

        // 6. Mie Soft Knee: lower in humid mist for creamy glows, higher in dry/arid air for crisp contrast
        float fogKnee = Math.Clamp(
            MathHelper.Lerp(0.16f, 0.085f, humidity) + 0.025f * sand,
            0.05f, 0.24f);

        // 7. 2.5D Depth Thickness
        float fogDepth = Math.Clamp(
            (0.92f + 0.24f * humidity - 0.26f * sand - 0.16f * ugFade) * biome.DepthMul,
            0.35f, 2.2f);

        // 8. Scattering Albedo (sky horizon + cold mist blended with biome FogTint + sandstorm dust)
        Vector3 neutralMist = new(0.78f, 0.86f, 1.00f);
        Vector3 horHue = NormalizeMax(horizonLin);
        Vector3 baseAlb = Vector3.Lerp(neutralMist, horHue, 0.45f * surfCoupling);
        Vector3 albedo = Vector3.Lerp(baseAlb, biome.FogTint, biome.FogTintWeight);
        if (sand > 0.001f)
            albedo = Vector3.Lerp(albedo, new Vector3(0.96f, 0.78f, 0.50f), sand * 0.65f);
        albedo = new Vector3(Math.Clamp(albedo.X, 0.05f, 1f), Math.Clamp(albedo.Y, 0.05f, 1f), Math.Clamp(albedo.Z, 0.05f, 1f));

        var st = new FogDynamicState
        {
            Humidity = humidity,
            Aerosol = aerosol,
            PostRainMoisture = _postRainMoisture,
            FogSigma = fogSigma,
            FogStrength = fogStrength,
            FogTyndall = fogTyndall,
            FogKnee = fogKnee,
            FogDepth = fogDepth,
            FogAlbedo = albedo,
        };
        LastState = st;
        return st;
    }

    private static float SmoothStep(float e0, float e1, float x)
    {
        float t = Math.Clamp((x - e0) / Math.Max(1e-5f, e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static Vector3 NormalizeMax(in Vector3 v)
    {
        float m = Math.Max(v.X, Math.Max(v.Y, v.Z));
        if (m < 1e-4f) return Vector3.One;
        return new Vector3(v.X / m, v.Y / m, v.Z / m);
    }
}
