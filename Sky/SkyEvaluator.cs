using System;
using Microsoft.Xna.Framework;

namespace RadianceCascadesTML.Sky;

/// <summary>
/// The single evaluated sky state for one frame: physical parameters (which drive the sky
/// dome shader and the RC/Relight sun + ambient inputs) plus the colours that are written
/// back into vanilla so clouds, parallax layers and water stay in the same light.
/// </summary>
public struct ResolvedSkyState
{
    public float TimeHours;

    // --- physical (linear RGB) ---
    public Vector3 SunColor;      // irradiance colour * intensity, on the RC exposure scale
    public Vector3 SunSprite;     // 0..1 hue for the vanilla sun sprite
    public Vector3 MoonSprite;    // 0..1 hue for the moon sprite
    public Vector3 Zenith;
    public Vector3 Horizon;
    public Vector3 Ambient;

    public float Rayleigh, Aerosol, Anisotropy;
    public float SunDiskSize, Corona, VanillaBlend;
    public float SpaceAtmo, StarVis, Eclipse;
    public float SunDirection, SunVisibility, MoonVisibility;
    public bool IsDaytime;

    // --- write-back to vanilla ---
    public Color SkyColor;        // Main.ColorOfTheSkies
    public Color SunTint;         // SetBackColor out sunColor
    public Color MoonTint;        // SetBackColor out moonColor
}

/// <summary>
/// Spline preset + live environment -> <see cref="ResolvedSkyState"/>.
///
/// Four stages, in this order: altitude thinning, weather/overcast Mie broadening, biome
/// chromaticity, astronomical events. Each stage only ever *modulates* the preset, so the
/// 24 h curve an artist drew is still recognisable in the final image.
///
/// Calibration: the preset numbers are artistic/physical, while the RC pipeline's exposure
/// convention (noon sun ~2.0, noon ambient ~0.15-0.22) is much narrower. RadianceScale /
/// AmbientScale / AmbientGamma are the bridge; with their defaults the noon state lands on
/// the same values the old hardcoded table produced, so enabling the takeover changes the
/// *colour and the sky*, not the overall GI brightness.
/// </summary>
public static class SkyEvaluator
{
    private static Vector3 V3(float r, float g, float b) => new(r, g, b);

    private static float MaxComp(in Vector3 v) => Math.Max(v.X, Math.Max(v.Y, v.Z));

    private static float Luma(in Vector3 v) => 0.2126f * v.X + 0.7152f * v.Y + 0.0722f * v.Z;

    private static Vector3 Lerp(in Vector3 a, in Vector3 b, float t)
        => a + (b - a) * Math.Clamp(t, 0f, 1f);

    private static Vector3 Mul(in Vector3 a, in Vector3 b) => new(a.X * b.X, a.Y * b.Y, a.Z * b.Z);

    /// <summary>Chromaticity only: the colour divided by its largest channel.</summary>
    private static Vector3 Hue(in Vector3 v)
    {
        float m = MaxComp(v);
        if (m < 1e-5f) return Vector3.One;
        return new Vector3(v.X / m, v.Y / m, v.Z / m);
    }

    public static ResolvedSkyState Evaluate(SkyAtmospherePreset p, in RuntimeEnvironmentContext env,
        Color vanillaSky, Color vanillaSun, Color vanillaMoon)
    {
        float t = env.TimeHours24;
        var s = default(ResolvedSkyState);
        s.TimeHours = t;

        // ---------------------------------------------------------- 0. preset
        p.SunIrradianceColor.Evaluate(t, out float sr, out float sg, out float sb);
        p.SkyZenithColor.Evaluate(t, out float zr, out float zg, out float zb);
        p.SkyHorizonColor.Evaluate(t, out float hr, out float hg, out float hb);
        p.AmbientFloorColor.Evaluate(t, out float ar, out float ag, out float ab);

        Vector3 diurnalSunRgb = V3(sr, sg, sb);
        Vector3 sunRgb = diurnalSunRgb;
        Vector3 zenith = V3(zr, zg, zb);
        Vector3 horizon = V3(hr, hg, hb);
        Vector3 ambient = V3(ar, ag, ab);

        float sunI = p.SunIntensity.Evaluate(t);
        float betaR = p.RayleighDensity.Evaluate(t);
        float betaM = p.AerosolDensity.Evaluate(t);
        float g = p.AerosolAnisotropy.Evaluate(t);
        float disk = p.SunDiskSize.Evaluate(t);
        float corona = p.SunCoronaIntensity.Evaluate(t);
        float blend = p.VanillaBlendWeight.Evaluate(t);

        // ------------------------------------------------- 1. altitude / space
        float atmo = Math.Clamp(env.SpaceAtmo, 0f, 1f);
        betaR *= MathF.Pow(atmo, 1.2f);                    // molecules thin out slowly
        betaM *= MathF.Pow(atmo, 2.0f);                    // aerosols hug the ground
        zenith *= atmo;
        horizon *= LerpF(0.15f, 1f, atmo);             // limb keeps a blue arc
        sunI *= LerpF(1.25f, 1f, atmo);                // no atmosphere, no extinction
        float starVis = Math.Clamp(Math.Max(env.IsDayTime ? 0f : 1f, 1f - MathF.Pow(atmo, 0.7f)), 0f, 1f);

        // ------------------------------------------------------- 2. weather
        float overcast = Math.Clamp(env.CloudAlpha * 0.75f + env.RainIntensity * 0.55f
                                    + env.SandstormSeverity * 0.85f, 0f, 1f);
        betaM += 0.65f * overcast;
        g = LerpF(g, 0.25f, overcast);                 // multiple scattering -> isotropic
        float stormBlock = Math.Clamp(env.CloudAlpha * 0.86f + env.RainIntensity * 0.35f
                                      + env.SandstormSeverity * 0.45f, 0f, 0.92f);
        float transmit = 1f - stormBlock * atmo;
        sunI *= Math.Clamp(transmit, 0.08f, 1f);
        // Direct circumsolar aureole requires unscattered sunlight: extinguish forward glare under clouds
        corona *= Math.Clamp(1f - 0.80f * overcast, 0.1f, 1f);

        if (overcast > 0f)
        {
            // Desaturate and realistically dim stormy/overcast skies so the dome matches vanilla's
            // darkened rain/storm backdrop instead of painting a full-noon-bright grey veil.
            float stormDim = LerpF(1f, 0.58f,
                Math.Clamp(env.RainIntensity * 0.65f + env.CloudAlpha * 0.45f + env.SandstormSeverity * 0.35f, 0f, 1f));
            float zl = Luma(zenith) * stormDim;
            float hl = Luma(horizon) * LerpF(1f, stormDim, 0.85f);
            zenith = Lerp(zenith, new Vector3(zl, zl, zl * 1.04f), overcast * 0.75f);
            horizon = Lerp(horizon, new Vector3(hl, hl, hl * 1.06f), overcast * 0.60f);
            ambient *= LerpF(1f, 0.78f, overcast);
        }

        if (env.SandstormSeverity > 0f)
        {
            var dust = new Vector3(0.82f, 0.64f, 0.38f);
            horizon = Lerp(horizon, Mul(dust, new Vector3(Luma(horizon))), env.SandstormSeverity * 0.75f);
            ambient = Lerp(ambient, Mul(dust, new Vector3(Luma(ambient))), env.SandstormSeverity * 0.55f);
        }

        if (env.LightningFlash > 0f)
        {
            float f = Math.Clamp(env.LightningFlash, 0f, 1f);
            zenith += new Vector3(0.55f, 0.60f, 0.75f) * f;
            horizon += new Vector3(0.65f, 0.68f, 0.80f) * f;
            ambient += new Vector3(0.35f, 0.38f, 0.46f) * f;
        }

        // ---------------------------------------------------------- 3. biomes
        float ugFade = Math.Clamp(env.UndergroundFade, 0f, 1f);
        float surfCoupling = 1f - SmoothStep(0.05f, 0.85f, ugFade);

        BiomeStyleRegistry.EvaluateBlended(env, out var bStyle);
        if (bStyle.TintWeight > 0.001f)
        {
            horizon = Lerp(horizon, Mul(horizon, bStyle.HorizonTint), bStyle.TintWeight);
            zenith = Lerp(zenith, Mul(zenith, Lerp(Vector3.One, bStyle.HorizonTint, 0.85f)), bStyle.TintWeight);
            ambient = Lerp(ambient, Mul(ambient, bStyle.AmbientTint), bStyle.TintWeight * 0.72f * surfCoupling);
        }

        // Surface Glowing Mushroom: vanilla subtracts 250*influence from ColorOfTheSkies so the
        // sky becomes near-black indigo with stars at ALL times of day (not just at night).
        float mushW = Math.Clamp(bStyle.MushroomWeight, 0f, 1f);
        if (mushW > 0.001f)
        {
            float skyKeep = LerpF(1f, 0.035f, mushW);
            zenith *= skyKeep;
            horizon *= skyKeep;
            Vector3 mushSkyFloor = new(0.003f, 0.008f, 0.026f);
            zenith = Vector3.Max(zenith, mushSkyFloor * (mushW * atmo));
            horizon = Vector3.Max(horizon, mushSkyFloor * (1.30f * mushW * atmo));
            corona *= LerpF(1f, 0.05f, mushW);
            // Full-weight dark bioluminescent ambient on the surface only (no daytime bleed, no midnight lift)
            ambient = Lerp(ambient, new Vector3(0.008f, 0.016f, 0.045f), mushW * surfCoupling);
        }

        // Graveyard: vanilla strongly desaturates and darkens the sky/ambient regardless of time-of-day.
        float gravW = Math.Clamp(env.Graveyard, 0f, 1f);
        if (gravW > 0.001f)
        {
            float zl = Luma(zenith);
            float hl = Luma(horizon);
            float al = Luma(ambient);
            zenith = Lerp(zenith, new Vector3(zl * 0.62f, zl * 0.64f, zl * 0.68f), gravW * 0.80f);
            horizon = Lerp(horizon, new Vector3(hl * 0.64f, hl * 0.66f, hl * 0.70f), gravW * 0.80f);
            ambient = Lerp(ambient, new Vector3(al * 0.65f, al * 0.67f, al * 0.72f), gravW * 0.75f * surfCoupling);
        }

        // Corruption: vanilla subtractive darkening + cold violet cast (prevents cyan noon washout
        // and keeps dusk eerie dark purple instead of warm magenta).
        float corrW = Math.Clamp(env.Corruption, 0f, 1f);
        if (corrW > 0.001f)
        {
            float corrKeep = LerpF(1f, 0.68f, corrW);
            zenith = Mul(zenith, new Vector3(LerpF(1f, 0.78f, corrW), LerpF(1f, 0.62f, corrW), LerpF(1f, 0.96f, corrW))) * corrKeep;
            horizon = Mul(horizon, new Vector3(LerpF(1f, 0.76f, corrW), LerpF(1f, 0.62f, corrW), LerpF(1f, 0.98f, corrW))) * corrKeep;
            ambient = Mul(ambient, new Vector3(LerpF(1f, 0.80f, corrW), LerpF(1f, 0.68f, corrW), LerpF(1f, 0.95f, corrW))) * LerpF(1f, 0.78f, corrW * surfCoupling);
        }

        // Crimson: vanilla darkens into a deep iron-red sky rather than full-noon brightness.
        float crimW = Math.Clamp(env.Crimson, 0f, 1f);
        if (crimW > 0.001f)
        {
            float crimKeep = LerpF(1f, 0.74f, crimW);
            zenith *= crimKeep;
            horizon *= crimKeep;
            ambient *= LerpF(1f, 0.82f, crimW * surfCoupling);
        }

        if (bStyle.SnowWeight > 0f && env.IsDayTime)
            ambient = Lerp(ambient, ambient * 1.15f + new Vector3(0.01f, 0.012f, 0.015f), bStyle.SnowWeight * surfCoupling);

        sunI *= bStyle.SunMul;
        corona *= bStyle.CoronaMul;
        betaM += bStyle.AerosolBias * atmo;
        if (env.Corruption > 0f)
            sunRgb = Lerp(sunRgb, Mul(sunRgb, V3(0.62f, 0.52f, 1.05f)), env.Corruption * 0.85f);
        if (env.Crimson > 0f)
            sunRgb = Lerp(sunRgb, Mul(sunRgb, V3(1.0f, 0.55f, 0.45f)), env.Crimson * 0.7f);

        // ---------------------------------------------------------- 4. events
        if (!env.IsDayTime)
        {
            // moon phase: full 1.0, quarter 0.65, new 0.25
            float phase = Math.Abs(env.MoonPhase - 4) / 4f;         // 0 at new, 1 at full
            float phaseWeight = LerpF(0.25f, 1.0f, phase);
            float venus = Math.Clamp(SkyTime.MoonVisibility(t), 0f, 1f);
            sunI *= LerpF(1f, phaseWeight, venus);
            sunRgb = Lerp(sunRgb, Mul(sunRgb, MoonTypeTint(env.MoonType)), venus * 0.65f);
        }

        if (env.BloodMoon > 0f)
        {
            float b = Math.Clamp(env.BloodMoon, 0f, 1f);
            zenith = Lerp(zenith, new Vector3(0.18f, 0.02f, 0.04f), b * 0.85f);
            horizon = Lerp(horizon, new Vector3(0.75f, 0.08f, 0.10f), b * 0.85f);
            ambient = Lerp(ambient, new Vector3(0.10f, 0.02f, 0.03f), b * 0.6f);
            sunRgb = Lerp(sunRgb, new Vector3(1.0f, 0.18f, 0.15f), b * 0.9f);
        }

        if (env.Eclipse > 0f)
        {
            float e = Math.Clamp(env.Eclipse, 0f, 1f);
            zenith = Mul(zenith, new Vector3(1f - 0.925f * e, 1f - 0.96f * e, 1f - 1.0f * e));
            horizon = Mul(horizon, new Vector3(1f - 0.925f * e, 1f - 0.96f * e, 1f - 1.0f * e));
            ambient = Mul(ambient, new Vector3(1f - 0.90f * e, 1f - 0.93f * e, 1f - 0.97f * e));
            sunRgb = Lerp(sunRgb, new Vector3(1.0f, 0.50f, 0.26f), e * 0.85f);
        }

        if (env.LanternNight > 0f)
        {
            ambient += new Vector3(0.05f, 0.035f, 0.015f) * env.LanternNight;
            horizon = Lerp(horizon, Mul(horizon, V3(1.0f, 0.94f, 0.86f)), env.LanternNight * 0.5f);
        }

        // Celestial Pillars (Solar / Vortex / Nebula / Stardust): vanilla OnTileColor lifts night
        // brightness 50% toward white; mirror that arena visibility with each pillar's cosmic hue.
        float towerSum = env.TowerSolar + env.TowerVortex + env.TowerNebula + env.TowerStardust;
        float towerW = Math.Clamp(towerSum, 0f, 1f);
        if (towerW > 0.001f)
        {
            Vector3 towerTint = (
                new Vector3(1.16f, 0.58f, 0.22f) * env.TowerSolar +
                new Vector3(0.28f, 0.94f, 0.86f) * env.TowerVortex +
                new Vector3(1.04f, 0.34f, 0.96f) * env.TowerNebula +
                new Vector3(0.36f, 0.78f, 1.18f) * env.TowerStardust
            ) / Math.Max(0.001f, towerSum);
            sunRgb = Lerp(sunRgb, towerTint, towerW * 0.65f);
            sunI = LerpF(sunI, Math.Max(sunI, 1.10f), towerW);
            ambient = Lerp(ambient, Vector3.Max(ambient, towerTint * 0.22f), towerW * 0.85f);
            horizon = Lerp(horizon, towerTint * 0.42f, towerW * 0.75f);
            zenith = Lerp(zenith, towerTint * 0.14f, towerW * 0.75f);
        }

        // Moon Lord / Void Monolith: vanilla MoonLordSky.Draw blacks out the sky & sun, while
        // MoonLordSky.OnTileColor replaces tile illumination with eerie cyan-blue (0.5, 0.8, 1.0)
        // regardless of time of day, weather, or space altitude.
        float ml = Math.Clamp(env.MoonLord, 0f, 1f);
        if (ml > 0.001f)
        {
            Vector3 mlSunRgb = new(0.45f, 0.86f, 1.12f);
            Vector3 mlAmbient = new(0.14f, 0.32f, 0.46f);
            sunRgb = Lerp(sunRgb, mlSunRgb, ml);
            sunI = LerpF(sunI, 1.48f, ml);
            ambient = Lerp(ambient, mlAmbient, ml);
            horizon = Lerp(horizon, new Vector3(0.16f, 0.42f, 0.58f), ml);
            zenith = Lerp(zenith, new Vector3(0.04f, 0.12f, 0.22f), ml);
        }

        // Generic third-party CustomSky.OnTileColor fallback (e.g. Calamity / Fargo / Thorium boss skies)
        float specialHandled = Math.Clamp(ml + towerW, 0f, 1f);
        float customW = Math.Clamp(env.CustomSkyBoost, 0f, 1f) * (1f - specialHandled);
        if (customW > 0.01f)
        {
            Vector3 cLin = env.CustomSkyColor;
            float cPeak = MaxComp(cLin);
            if (cPeak > 0.02f)
            {
                Vector3 cHue = Hue(cLin);
                float cSunTarget = Math.Clamp(cPeak * 1.95f, 0.25f, 2.20f);
                sunRgb = Lerp(sunRgb, cHue, customW * 0.75f);
                sunI = LerpF(sunI, Math.Max(sunI, cSunTarget), customW);
                ambient = Lerp(ambient, Vector3.Max(ambient, cLin * 0.40f), customW * 0.85f);
                horizon = Lerp(horizon, cLin * 0.55f, customW * 0.60f);
            }
        }

        // ------------------------------------------------------- 5. pack out
        float sunEff = Math.Max(0f, sunI);
        Vector3 sunIrr = sunRgb * sunEff * SkySettings.RadianceScale;
        Vector3 ambOut = new(
            MathF.Pow(Math.Max(0f, ambient.X), SkySettings.AmbientGamma) * SkySettings.AmbientScale,
            MathF.Pow(Math.Max(0f, ambient.Y), SkySettings.AmbientGamma) * SkySettings.AmbientScale,
            MathF.Pow(Math.Max(0f, ambient.Z), SkySettings.AmbientGamma) * SkySettings.AmbientScale);
        // Deep underground caverns & Underworld must not inherit surface diurnal/biome ambient via blockAmbient.
        ambOut = Lerp(new Vector3(0.0020f, 0.0025f, 0.0040f), ambOut, surfCoupling);

        s.SunColor = sunIrr;
        s.Ambient = ambOut;
        s.Zenith = zenith;
        s.Horizon = horizon;
        s.Rayleigh = betaR;
        s.Aerosol = betaM;
        s.Anisotropy = Math.Clamp(g, 0f, 0.95f);
        s.SunDiskSize = disk;
        s.Corona = corona;
        s.VanillaBlend = blend;
        s.SpaceAtmo = atmo;
        s.StarVis = starVis;
        s.Eclipse = Math.Clamp(env.Eclipse, 0f, 1f);
        s.IsDaytime = env.IsDayTime;

        // Fog (participating media) is evaluated once per frame by the fog pass itself
        // (FogDynamics.LastState, consumed by the renderer and the biome editor). Computing it
        // here too produced a full duplicate evaluation whose result nothing ever read.

        // --- sprite hues ---
        // Use the pure diurnal chromaticity for the sun sprite rather than post-biome sunRgb:
        // vanillaSun already has vanilla's authored biome tint applied (e.g. Corruption 155,155,255).
        // Modulating with post-biome sunRgb would double-darken the color channels and cause the
        // opaque sun sprite to render darker than its own sky halo ("black sun").
        s.SunSprite = Hue(diurnalSunRgb);
        s.MoonSprite = Hue(Lerp(diurnalSunRgb, new Vector3(0.62f, 0.72f, 1.0f), 0.55f));

        // --- sun direction: identical blend to the old hardcoded table, so the GI sun
        //     ray direction does not jump when the takeover is switched on ---
        float sunVis = env.IsDayTime ? SkyTime.SunVisibility(t) : 0f;
        float moonVis = env.IsDayTime ? 0f : SkyTime.MoonVisibility(t);
        s.SunVisibility = sunVis;
        s.MoonVisibility = moonVis;
        float sunAng = Math.Clamp(SkyTime.OrbitAngle(SkyTime.SunProgress(t)), 0.24f, MathF.PI - 0.24f);
        float moonAng = Math.Clamp(SkyTime.OrbitAngle(SkyTime.MoonProgress(t)), 0.28f, MathF.PI - 0.28f);
        float twilight = 0.28f + 0.72f * (1f - sunVis - moonVis);
        float dirX = MathF.Cos(sunAng) * sunVis + MathF.Cos(moonAng) * moonVis;
        float dirY = MathF.Sin(sunAng) * sunVis + MathF.Sin(moonAng) * moonVis + twilight;
        // During Moon Lord / night-time celestial events, elevate overhead arena light so
        // platforms and boss arenas do not cast flat grazing horizon shadows at midnight.
        float celestialDir = Math.Clamp(Math.Max(ml, Math.Max(towerW, customW) * (env.IsDayTime ? 0f : 1f)), 0f, 1f);
        if (celestialDir > 0.001f)
        {
            dirX = LerpF(dirX, 0.16f, celestialDir * 0.80f);
            dirY = LerpF(dirY, 0.98f, celestialDir * 0.80f);
        }
        s.SunDirection = MathF.Atan2(dirY, dirX);

        // -------------------------------------- 6. vanilla write-back colours
        // Hue transfer, NOT an absolute colour: vanilla's ColorOfTheSkies also carries the
        // authored day/night + cloud + biome brightness that every background texture was
        // painted against. We keep that luminance exactly and only re-tint it, so nothing
        // in the vanilla art pipeline can end up double-darkened or blown out.
        Vector3 skyPhys = Lerp(zenith, horizon, 0.42f);
        // ColorOfTheSkies in Terraria tints the surface parallax trees and (when GI is off)
        // surface tiles, not just the sky texture. Blending in the solar irradiance keeps
        // daytime neutral-warm while preserving full twilight, night, and event colour casts.
        Vector3 envTintRef = Lerp(skyPhys, sunRgb, sunVis * 0.65f);
        Vector3 envHueLin = Hue(envTintRef);
        Vector3 envHue = new(
            MathF.Pow(Math.Clamp(envHueLin.X, 0f, 1f), 1f / 2.2f),
            MathF.Pow(Math.Clamp(envHueLin.Y, 0f, 1f), 1f / 2.2f),
            MathF.Pow(Math.Clamp(envHueLin.Z, 0f, 1f), 1f / 2.2f));
        float hueAuthority = Math.Clamp((1f - blend) * SkySettings.TintStrength, 0f, 1f);
        Vector3 factor = Lerp(Vector3.One, envHue, hueAuthority);

        Color baseSky = vanillaSky;
        if (SkySettings.PreviewHours >= 0f)
        {
            // When scrubbing PreviewHours, vanilla's ColorOfTheSkies is still evaluated at
            // the real Main.time, so synthesize the preview luminance from the spline sky.
            float pR = MathF.Pow(Math.Clamp(skyPhys.X, 0f, 1f), 1f / 2.2f);
            float pG = MathF.Pow(Math.Clamp(skyPhys.Y, 0f, 1f), 1f / 2.2f);
            float pB = MathF.Pow(Math.Clamp(skyPhys.Z, 0f, 1f), 1f / 2.2f);
            baseSky = new Color(
                (int)Math.Clamp(pR * 255f, 8f, 255f),
                (int)Math.Clamp(pG * 255f, 8f, 255f),
                (int)Math.Clamp(pB * 255f, 12f, 255f),
                vanillaSky.A);
        }

        s.SkyColor = new Color(
            (int)Math.Clamp(baseSky.R * factor.X, 0f, 255f),
            (int)Math.Clamp(baseSky.G * factor.Y, 0f, 255f),
            (int)Math.Clamp(baseSky.B * factor.Z, 0f, 255f),
            baseSky.A);

        Vector3 sunFactor = Lerp(Vector3.One, s.SunSprite, hueAuthority);
        s.SunTint = new Color(
            (int)Math.Clamp(vanillaSun.R * sunFactor.X, 0f, 255f),
            (int)Math.Clamp(vanillaSun.G * sunFactor.Y, 0f, 255f),
            (int)Math.Clamp(vanillaSun.B * sunFactor.Z, 0f, 255f),
            vanillaSun.A);

        Vector3 moonFactor = Lerp(Vector3.One, s.MoonSprite, hueAuthority);
        s.MoonTint = new Color(
            (int)Math.Clamp(vanillaMoon.R * moonFactor.X, 0f, 255f),
            (int)Math.Clamp(vanillaMoon.G * moonFactor.Y, 0f, 255f),
            (int)Math.Clamp(vanillaMoon.B * moonFactor.Z, 0f, 255f),
            vanillaMoon.A);

        return s;
    }

    private static readonly Vector3[] MoonTypeTints =
    [
        Vector3.One,
        new Vector3(1.08f, 0.96f, 0.82f), // 1: yellow/orange moon
        new Vector3(0.88f, 1.06f, 0.92f), // 2: green ringed moon
        new Vector3(0.84f, 0.94f, 1.12f), // 3: blue mythril moon
        new Vector3(0.94f, 1.00f, 1.08f), // 4: ice white moon
        new Vector3(0.86f, 1.06f, 0.88f), // 5: green moon
        new Vector3(1.08f, 0.88f, 1.04f), // 6: pink candy moon
        new Vector3(1.10f, 0.92f, 0.78f), // 7: orange triple moon
        new Vector3(0.98f, 0.86f, 1.10f), // 8: purple triple moon
    ];

    private static Vector3 MoonTypeTint(int moonType)
        => (uint)moonType < (uint)MoonTypeTints.Length ? MoonTypeTints[moonType] : Vector3.One;

    private static float LerpF(float a, float b, float t) => a + (b - a) * Math.Clamp(t, 0f, 1f);

    private static float SmoothStep(float e0, float e1, float x)
    {
        float t = Math.Clamp((x - e0) / Math.Max(1e-5f, e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
