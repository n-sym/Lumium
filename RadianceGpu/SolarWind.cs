using System;

namespace RadianceCascadesTML.Gpu;

// ============================================================================
// Solar / lunar / sky state — 1:1 port of weather.ts computeSolarState
// ============================================================================
public sealed record SolarState
{
    public float TimeHours;
    public string PhaseLabel = "";
    public string PhaseNameEn = "";
    public float SunDirection;
    public float SunOrbitAngle;
    public float SunVisibility;
    public float MoonOrbitAngle;
    public float MoonVisibility;
    public float MoonPhaseAngle;
    public float[] SunColor = [0, 0, 0];
    public float[] SkyZenith = [0, 0, 0];
    public float[] SkyHorizon = [0, 0, 0];
    public float[] CloudTint = [0, 0, 0];
    public float StarIntensity;
    public float[] AmbientFloor = [0, 0, 0];
    public bool IsDaytime;
    public float RayleighDensity = 1.0f;
    public float AerosolDensity = 0.25f;
    public float AerosolAnisotropy = 0.75f;
    public bool SkyTakeoverActive;
}

public static class Weather
{
    private static float Lerp(float a, float b, float t) => a + (b - a) * Math.Clamp(t, 0f, 1f);

    private static float[] LerpVec3(float[] a, float[] b, float t)
    {
        float c = Math.Clamp(t, 0f, 1f);
        return [Lerp(a[0], b[0], c), Lerp(a[1], b[1], c), Lerp(a[2], b[2], c)];
    }

    private static float Smoothstep01(float t)
    {
        float c = Math.Clamp(t, 0f, 1f);
        return c * c * (3 - 2 * c);
    }

    public static string FormatTimeHours(float hours)
    {
        float wrapped = ((hours % 24) + 24) % 24;
        int h = (int)wrapped;
        int m = (int)((wrapped - h) * 60);
        return $"{h:D2}:{m:D2}";
    }

    private readonly record struct SolarKeyframe(
        float StartHour,
        float[] Sun,
        float[] Zenith,
        float[] Horizon,
        float[] Cloud,
        float[] Ambient,
        float Stars,
        bool SineHalfWave = false);

    private static readonly float[] MidnightSun = [0.018f, 0.024f, 0.042f];
    private static readonly float[] MidnightZenith = [0.014f, 0.022f, 0.060f];
    private static readonly float[] MidnightHorizon = [0.035f, 0.050f, 0.105f];
    private static readonly float[] MidnightCloud = [0.10f, 0.13f, 0.20f];
    private static readonly float[] MidnightAmbient = [0.012f, 0.016f, 0.032f];

    private static readonly float[] DawnSun = [1.74f, 0.62f, 0.12f];
    private static readonly float[] DawnZenith = [0.14f, 0.22f, 0.48f];
    private static readonly float[] DawnHorizon = [1.02f, 0.42f, 0.08f];
    private static readonly float[] DawnCloud = [0.96f, 0.64f, 0.48f];
    private static readonly float[] DawnAmbient = [0.09f, 0.07f, 0.10f];

    private static readonly float[] MorningSun = [2.10f, 1.98f, 1.78f];
    private static readonly float[] MorningZenith = [0.16f, 0.44f, 0.82f];
    private static readonly float[] MorningHorizon = [0.54f, 0.78f, 0.96f];
    private static readonly float[] MorningCloud = [0.98f, 0.97f, 0.95f];
    private static readonly float[] MorningAmbient = [0.12f, 0.14f, 0.18f];

    private static readonly float[] NoonSun = [2.95f, 2.88f, 2.75f];
    private static readonly float[] NoonZenith = [0.12f, 0.48f, 0.88f];
    private static readonly float[] NoonHorizon = [0.58f, 0.84f, 0.98f];
    private static readonly float[] NoonCloud = [1.0f, 1.0f, 1.0f];
    private static readonly float[] NoonAmbient = [0.15f, 0.17f, 0.22f];

    private static readonly float[] DuskSun = [1.92f, 0.48f, 0.08f];
    private static readonly float[] DuskZenith = [0.16f, 0.14f, 0.38f];
    private static readonly float[] DuskHorizon = [1.08f, 0.32f, 0.06f];
    private static readonly float[] DuskCloud = [0.95f, 0.48f, 0.35f];
    private static readonly float[] DuskAmbient = [0.10f, 0.06f, 0.09f];

    private static readonly SolarKeyframe[] Keyframes =
    [
        new(5.0f,  MidnightSun, MidnightZenith, MidnightHorizon, MidnightCloud, MidnightAmbient, 1.0f),
        new(7.0f,  DawnSun,     DawnZenith,     DawnHorizon,     DawnCloud,     DawnAmbient,     0.22f),
        new(9.5f,  MorningSun,  MorningZenith,  MorningHorizon,  MorningCloud,  MorningAmbient,  0.0f, SineHalfWave: true),
        new(15.0f, NoonSun,     NoonZenith,     NoonHorizon,     NoonCloud,     NoonAmbient,     0.0f),
        new(17.5f, DuskSun,     DuskZenith,     DuskHorizon,     DuskCloud,     DuskAmbient,     0.25f),
        new(19.5f, MidnightSun, MidnightZenith, MidnightHorizon, MidnightCloud, MidnightAmbient, 1.0f),
    ];

    private static readonly (float StartHour, float EndHour, string Label)[] PhaseTable =
    [
        (5.0f,  8.0f,  "Golden Dawn"),
        (8.0f,  11.0f, "Morning Light"),
        (11.0f, 15.5f, "High Noon"),
        (15.5f, 18.5f, "Crimson Dusk"),
    ];

    public static SolarState ComputeSolarState(float rawHours)
    {
        float timeHours = ((rawHours % 24) + 24) % 24;

        float[] sunColor = MidnightSun, skyZenith = MidnightZenith, skyHorizon = MidnightHorizon;
        float[] cloudTint = MidnightCloud, ambientFloor = MidnightAmbient;
        float starIntensity = 1.0f;

        for (int i = 0; i < Keyframes.Length - 1; i++)
        {
            ref readonly var a = ref Keyframes[i];
            ref readonly var b = ref Keyframes[i + 1];
            if (timeHours < a.StartHour || timeHours >= b.StartHour) continue;

            float t = (timeHours - a.StartHour) / (b.StartHour - a.StartHour);
            if (a.SineHalfWave)
            {
                float s = MathF.Sin(t * MathF.PI);
                sunColor = LerpVec3(a.Sun, b.Sun, s);
                skyZenith = LerpVec3(a.Zenith, b.Zenith, s);
                skyHorizon = LerpVec3(a.Horizon, b.Horizon, s);
                cloudTint = b.Cloud;
                ambientFloor = b.Ambient;
                starIntensity = 0.0f;
            }
            else
            {
                float s = Smoothstep01(t);
                sunColor = LerpVec3(a.Sun, b.Sun, s);
                skyZenith = LerpVec3(a.Zenith, b.Zenith, s);
                skyHorizon = LerpVec3(a.Horizon, b.Horizon, s);
                cloudTint = LerpVec3(a.Cloud, b.Cloud, s);
                ambientFloor = LerpVec3(a.Ambient, b.Ambient, s);
                starIntensity = Lerp(a.Stars, b.Stars, s);
            }
            break;
        }

        bool isDaytime = timeHours >= 6.0f && timeHours < 18.0f;
        float sunProgress = Math.Clamp((timeHours - 6.0f) / 12.0f, 0f, 1f);
        // Terraria's sun rises on the LEFT (PI) and sets on the RIGHT (0).
        float sunOrbitAngle = Lerp(MathF.PI + 0.04f, -0.04f, sunProgress);

        float sunVisibility = 0.0f;
        if (timeHours > 6.0f && timeHours < 18.0f) {
            float riseFade = Smoothstep01((timeHours - 6.0f) / 1.65f);
            float setFade = Smoothstep01((18.0f - timeHours) / 1.65f);
            sunVisibility = Math.Min(riseFade, setFade);
        }

        float rawNightHours = timeHours >= 18.0f ? timeHours - 18.0f : timeHours + 6.0f;
        float moonProgress = Math.Clamp(rawNightHours / 12.0f, 0f, 1f);
        float moonOrbitAngle = Lerp(MathF.PI + 0.04f, -0.04f, moonProgress);

        float moonVisibility = 0.0f;
        if (timeHours > 18.0f || timeHours < 6.0f) {
            float riseFade = Smoothstep01(rawNightHours / 1.65f);
            float setFade = Smoothstep01((12.0f - rawNightHours) / 1.65f);
            moonVisibility = Math.Min(riseFade, setFade);
        }
        const float moonPhaseAngle = 0.82f;

        float clampedSunAng = Math.Clamp(sunOrbitAngle, 0.24f, MathF.PI - 0.24f);
        float clampedMoonAng = Math.Clamp(moonOrbitAngle, 0.28f, MathF.PI - 0.28f);
        float twilightDomeWeight = 0.28f + 0.72f * (1.0f - sunVisibility - moonVisibility);
        float dirX = MathF.Cos(clampedSunAng) * sunVisibility + MathF.Cos(clampedMoonAng) * moonVisibility;
        float dirY = MathF.Sin(clampedSunAng) * sunVisibility +
                     MathF.Sin(clampedMoonAng) * moonVisibility + twilightDomeWeight;
        float sunDirection = MathF.Atan2(dirY, dirX);

        string phaseLabel = "Starlit Night";
        foreach (var (startH, endH, label) in PhaseTable)
        {
            if (timeHours >= startH && timeHours < endH)
            {
                phaseLabel = label;
                break;
            }
        }
        string phaseNameEn = phaseLabel;

        return new SolarState
        {
            TimeHours = timeHours,
            PhaseLabel = phaseLabel,
            PhaseNameEn = phaseNameEn,
            SunDirection = sunDirection,
            SunOrbitAngle = sunOrbitAngle,
            SunVisibility = sunVisibility,
            MoonOrbitAngle = moonOrbitAngle,
            MoonVisibility = moonVisibility,
            MoonPhaseAngle = moonPhaseAngle,
            SunColor = sunColor,
            SkyZenith = skyZenith,
            SkyHorizon = skyHorizon,
            CloudTint = cloudTint,
            StarIntensity = starIntensity,
            AmbientFloor = ambientFloor,
            IsDaytime = isDaytime,
        };
    }
}
