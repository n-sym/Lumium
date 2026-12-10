using System;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.GameContent.Events;
using Terraria.Graphics.Effects;
using Terraria.ID;

namespace RadianceCascadesTML.Sky;

/// <summary>
/// Everything the sky evaluator needs to know about the live world, captured once per
/// frame as a plain value type (no Terraria references leak into the maths).
///
/// The biome influences come straight out of vanilla's <c>InfoToSetBackColor</c>, which
/// already contains the smoothed SceneMetrics values that vanilla's own sky used, so the
/// takeover can never drift out of sync with the biome transition that vanilla is playing.
/// </summary>
public struct RuntimeEnvironmentContext
{
    public float TimeHours24;           // continuous 24 h clock (4.5 = sunrise)
    public bool IsDayTime;
    public int MoonType;
    public int MoonPhase;

    // --- altitude ---
    public float SpaceAtmo;             // Main.atmo: 1 = sea level air, 0 = space
    public float NormalizedAltitude;    // +1 at the top of the world, 0 at the surface, -1 at the rock layer
    public float UndergroundFade;       // 0 above ground, 1 well below the rock layer

    // --- weather ---
    public float CloudAlpha;
    public float RainIntensity;
    public float WindSpeed;
    public float SandstormSeverity;
    public float LightningFlash;

    // --- biomes (0..1) ---
    public float Corruption;
    public float Crimson;
    public float Hallow;
    public float Jungle;
    public float Mushroom;
    public float Snow;
    public float Desert;
    public float Beach;
    public float Graveyard;
    public float Underworld;

    // --- events ---
    public float BloodMoon;
    public float Eclipse;               // Main.eclipseLight while an eclipse is running
    public float Shimmer;
    public float LanternNight;
    public float MoonLord;              // MoonLordSky / MonolithMoonLord intensity (0..1)
    public float TowerSolar;            // Solar Pillar / Monolith (0..1)
    public float TowerVortex;           // Vortex Pillar / Monolith (0..1)
    public float TowerNebula;           // Nebula Pillar / Monolith (0..1)
    public float TowerStardust;         // Stardust Pillar / Monolith (0..1)
    public float CustomSkyBoost;        // Generic CustomSky.OnTileColor override weight (0..1)
    public Vector3 CustomSkyColor;      // Linear RGB target color from CustomSky.OnTileColor

    /// <summary>Exponential follow so a discrete flag (blood moon, eclipse, snow zone)
    /// fades in instead of popping. <paramref name="dt"/> is in seconds.</summary>
    public RuntimeEnvironmentContext SmoothTowards(in RuntimeEnvironmentContext target, float dt, float tau)
    {
        if (tau <= 0f || dt <= 0f) return target;
        float k = 1f - MathF.Exp(-dt / tau);
        RuntimeEnvironmentContext r = this;
        r.TimeHours24 = target.TimeHours24;      // never smooth the clock
        r.IsDayTime = target.IsDayTime;
        r.MoonType = target.MoonType;
        r.MoonPhase = target.MoonPhase;
        r.SpaceAtmo = Lerp(SpaceAtmo, target.SpaceAtmo, k);
        r.NormalizedAltitude = Lerp(NormalizedAltitude, target.NormalizedAltitude, k);
        r.UndergroundFade = Lerp(UndergroundFade, target.UndergroundFade, k);
        r.CloudAlpha = Lerp(CloudAlpha, target.CloudAlpha, k);
        r.RainIntensity = Lerp(RainIntensity, target.RainIntensity, k);
        r.WindSpeed = Lerp(WindSpeed, target.WindSpeed, k);
        r.SandstormSeverity = Lerp(SandstormSeverity, target.SandstormSeverity, k);
        r.LightningFlash = target.LightningFlash; // must be instant
        r.Corruption = Lerp(Corruption, target.Corruption, k);
        r.Crimson = Lerp(Crimson, target.Crimson, k);
        r.Hallow = Lerp(Hallow, target.Hallow, k);
        r.Jungle = Lerp(Jungle, target.Jungle, k);
        r.Mushroom = Lerp(Mushroom, target.Mushroom, k);
        r.Snow = Lerp(Snow, target.Snow, k);
        r.Desert = Lerp(Desert, target.Desert, k);
        r.Beach = Lerp(Beach, target.Beach, k);
        r.Graveyard = Lerp(Graveyard, target.Graveyard, k);
        r.Underworld = Lerp(Underworld, target.Underworld, k);
        r.BloodMoon = Lerp(BloodMoon, target.BloodMoon, k);
        r.Eclipse = Lerp(Eclipse, target.Eclipse, k);
        r.Shimmer = Lerp(Shimmer, target.Shimmer, k);
        r.LanternNight = Lerp(LanternNight, target.LanternNight, k);
        r.MoonLord = Lerp(MoonLord, target.MoonLord, k);
        r.TowerSolar = Lerp(TowerSolar, target.TowerSolar, k);
        r.TowerVortex = Lerp(TowerVortex, target.TowerVortex, k);
        r.TowerNebula = Lerp(TowerNebula, target.TowerNebula, k);
        r.TowerStardust = Lerp(TowerStardust, target.TowerStardust, k);
        r.CustomSkyBoost = Lerp(CustomSkyBoost, target.CustomSkyBoost, k);
        r.CustomSkyColor = Vector3.Lerp(CustomSkyColor, target.CustomSkyColor, k);
        return r;
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
}

public static class SkyTime
{
    /// <summary>Continuous 24 h clock. Main.time runs 0..54000 by day (4:30..19:30) and
    /// 0..32400 by night (19:30..4:30), 3600 ticks per in-game hour.</summary>
    public static float Hours24()
    {
        float h = Main.dayTime
            ? 4.5f + (float)(Main.time / 3600.0)
            : 19.5f + (float)(Main.time / 3600.0);
        float w = h % 24f;
        if (w < 0f) w += 24f;
        return w;
    }

    private static float Smooth01(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    public static bool IsDayTime(float hours24)
    {
        float h = SplineKey.Wrap(hours24);
        return h >= 4.5f && h < 19.5f;
    }

    /// <summary>0..1 fade of the sun at a 24 h clock position (day window 04:30..19:30, 15 h).</summary>
    public static float SunVisibility(float hours24)
    {
        float h = SplineKey.Wrap(hours24);
        if (h < 4.5f || h >= 19.5f) return 0f;
        float t = h - 4.5f;
        float rise = Smooth01(t / 1.65f);
        float set = Smooth01((15.0f - t) / 1.65f);
        return Math.Min(rise, set);
    }

    /// <summary>0..1 fade of the moon at a 24 h clock position (night window 19:30..04:30, 9 h).</summary>
    public static float MoonVisibility(float hours24)
    {
        float h = SplineKey.Wrap(hours24);
        if (h >= 4.5f && h < 19.5f) return 0f;
        float t = h >= 19.5f ? h - 19.5f : h + 4.5f;
        float rise = Smooth01(t / 1.65f);
        float set = Smooth01((9.0f - t) / 1.65f);
        return Math.Min(rise, set);
    }

    /// <summary>0..1 progress of the sun across the sky (0 = 04:30, 1 = 19:30).</summary>
    public static float SunProgress(float hours24)
        => Math.Clamp((SplineKey.Wrap(hours24) - 4.5f) / 15f, 0f, 1f);

    /// <summary>0..1 progress of the moon across the night (0 = 19:30, 1 = 04:30).</summary>
    public static float MoonProgress(float hours24)
    {
        float h = SplineKey.Wrap(hours24);
        float t = h >= 19.5f ? h - 19.5f : h + 4.5f;
        return Math.Clamp(t / 9f, 0f, 1f);
    }

    // Terraria's sun & moon rise on the LEFT (progress=0 -> angle ~ PI, cos < 0) and set on the RIGHT (progress=1 -> angle ~ 0, cos > 0).
    public static float OrbitAngle(float progress) => MathHelper.Lerp(MathF.PI + 0.04f, -0.04f, progress);
}

public static class SkyEnvironment
{
    private static uint _tileColorCacheTick = uint.MaxValue;
    private static Color _tileColorCacheIn, _tileColorCacheBase, _tileColorCacheProc;

    /// <summary>Evaluates vanilla's ApplyColorOfTheSkiesToTiles + SkyManager.ProcessTileColor
    /// purely against the untinted raw vanilla sky color (cached once per game tick + input color
    /// so modded CustomSky.OnTileColor hooks are not invoked 3x per frame).</summary>
    public static void SampleCustomSkyTileColor(Color rawVanillaSky, out Color baseTile, out Color processedTile)
    {
        uint tick = Main.GameUpdateCount;
        if (tick == _tileColorCacheTick && rawVanillaSky == _tileColorCacheIn)
        {
            baseTile = _tileColorCacheBase;
            processedTile = _tileColorCacheProc;
            return;
        }
        baseTile = new Color(
            (byte)((rawVanillaSky.R + rawVanillaSky.G + rawVanillaSky.B + rawVanillaSky.R * 7) / 10),
            (byte)((rawVanillaSky.R + rawVanillaSky.G + rawVanillaSky.B + rawVanillaSky.G * 7) / 10),
            (byte)((rawVanillaSky.R + rawVanillaSky.G + rawVanillaSky.B + rawVanillaSky.B * 7) / 10),
            (byte)255);
        try
        {
            processedTile = SkyManager.Instance != null
                ? SkyManager.Instance.ProcessTileColor(baseTile)
                : baseTile;
        }
        catch
        {
            processedTile = baseTile;
        }
        _tileColorCacheTick = tick;
        _tileColorCacheIn = rawVanillaSky;
        _tileColorCacheBase = baseTile;
        _tileColorCacheProc = processedTile;
    }

    /// <summary>Sample the world. Called from the SetBackColor hook, where vanilla has
    /// already computed the smoothed biome influences for this exact frame.</summary>
    public static RuntimeEnvironmentContext Sample(in Main.InfoToSetBackColor info,
        Color? rawVanillaSky = null)
    {
        var env = default(RuntimeEnvironmentContext);
        // Editor time scrubbing: override only the sky clock, never Main.time itself.
        if (SkySettings.PreviewHours >= 0f)
        {
            env.TimeHours24 = SplineKey.Wrap(SkySettings.PreviewHours);
            env.IsDayTime = SkyTime.IsDayTime(env.TimeHours24);
        }
        else
        {
            env.TimeHours24 = SkyTime.Hours24();
            env.IsDayTime = Main.dayTime;
        }
        env.MoonType = Main.moonType;
        env.MoonPhase = Main.moonPhase;

        Player p = Main.LocalPlayer;
        float playerTileY = p != null ? p.Center.Y / 16f : (float)Main.worldSurface;
        float surf = (float)Main.worldSurface;
        float rock = (float)Main.rockLayer;
        env.SpaceAtmo = Main.atmo;
        env.UndergroundFade = Math.Clamp((playerTileY - surf) / Math.Max(16f, rock - surf), 0f, 1f);
        // +1 at the top of the world, 0 at the surface, -1 at the rock layer
        env.NormalizedAltitude = playerTileY <= surf
            ? Math.Clamp(1f - playerTileY / Math.Max(1f, surf), -1f, 1f)
            : -Math.Clamp((playerTileY - surf) / Math.Max(16f, rock - surf), 0f, 1f);

        env.CloudAlpha = Math.Clamp(Main.cloudAlpha, 0f, 1f);
        env.RainIntensity = Math.Clamp(Main.maxRaining, 0f, 1f);
        env.WindSpeed = Main.windSpeedCurrent;
        try { env.SandstormSeverity = Math.Clamp(Sandstorm.Severity, 0f, 1f); } catch { env.SandstormSeverity = 0f; }
        env.LightningFlash = Math.Clamp(Main.lightning, 0f, 1f);

        env.Corruption = Math.Clamp(info.CorruptionBiomeInfluence, 0f, 1f);
        env.Crimson = Math.Clamp(info.CrimsonBiomeInfluence, 0f, 1f);
        env.Jungle = Math.Clamp(info.JungleBiomeInfluence, 0f, 1f);
        env.Mushroom = Math.Clamp(info.MushroomBiomeInfluence, 0f, 1f);
        env.Graveyard = Math.Clamp(info.GraveyardInfluence, 0f, 1f);

        // The zone booleans are the only cheap source for snow/desert/hallow; the caller
        // smooths them, so an instantaneous pop here is harmless.
        if (p != null)
        {
            env.Hallow = p.ZoneHallow ? 1f : 0f;
            env.Snow = p.ZoneSnow ? 1f : 0f;
            // Beaches are built of sand tiles so EnoughTilesForDesert also fires at the ocean;
            // match vanilla's Sandstorm/HeatDistortion exclusion so Beach isn't blended 50/50 with Desert.
            env.Desert = (p.ZoneDesert && !p.ZoneBeach) ? 1f : 0f;
            env.Beach = p.ZoneBeach ? 1f : 0f;
            env.Underworld = p.ZoneUnderworldHeight ? 1f : 0f;

            env.TowerSolar = (p.ZoneTowerSolar || p.solarMonolithShader) ? 1f : 0f;
            env.TowerVortex = (p.ZoneTowerVortex || p.vortexMonolithShader) ? 1f : 0f;
            env.TowerNebula = (p.ZoneTowerNebula || p.nebulaMonolithShader) ? 1f : 0f;
            env.TowerStardust = (p.ZoneTowerStardust || p.stardustMonolithShader) ? 1f : 0f;
        }

        // Moon Lord sky intensity: mirrors Terraria.GameContent.Skies.MoonLordSky.GetIntensity()
        float ml = 0f;
        if (!Main.gameMenu && p != null)
        {
            if (p.moonLordMonolithShader)
                ml = 1f;
            if (ml < 1f && Main.npc != null)
            {
                int nMax = Math.Min(Main.maxNPCs, Main.npc.Length);
                for (int i = 0; i < nMax; i++)
                {
                    NPC n = Main.npc[i];
                    if (n != null && n.active && n.type == NPCID.MoonLordCore)
                    {
                        float dist = Vector2.Distance(p.Center, n.Center);
                        float d = 1f - Utils.SmoothStep(3000f, 6000f, dist);
                        if (d > ml) ml = d;
                    }
                }
            }
            if (ml < 0.01f)
            {
                try
                {
                    var mlSky = SkyManager.Instance?["MoonLord"];
                    var mlMono = SkyManager.Instance?["MonolithMoonLord"];
                    if ((mlSky != null && mlSky.IsActive()) || (mlMono != null && mlMono.IsActive()))
                        ml = 1f;
                }
                catch { }
            }
        }
        env.MoonLord = ml;

        // Generic CustomSky.OnTileColor override (supports modded boss skies such as Calamity/Fargo/Thorium)
        if (!Main.gameMenu)
        {
            Color skyRef = rawVanillaSky ?? (SkyTakeover.HasVanillaLighting ? SkyTakeover.RawVanillaSkyColor : Main.ColorOfTheSkies);
            SampleCustomSkyTileColor(skyRef, out Color baseTile, out Color procTile);
            int deltaSum = Math.Abs(procTile.R - baseTile.R) + Math.Abs(procTile.G - baseTile.G) + Math.Abs(procTile.B - baseTile.B);
            if (deltaSum > 10)
            {
                env.CustomSkyBoost = Math.Clamp((deltaSum - 10f) / 140f, 0f, 1f);
                env.CustomSkyColor = new Vector3(
                    MathF.Pow(procTile.R / 255f, 2.2f),
                    MathF.Pow(procTile.G / 255f, 2.2f),
                    MathF.Pow(procTile.B / 255f, 2.2f));
            }
        }

        env.BloodMoon = info.BloodMoonActive ? 1f : 0f;
        env.Eclipse = Main.eclipse ? Math.Clamp(Main.eclipseLight, 0f, 1f) : 0f;
        env.Shimmer = Math.Clamp(Main.shimmerAlpha, 0f, 1f);
        env.LanternNight = info.LanternNightActive ? 1f : 0f;
        return env;
    }

    /// <summary>Fallback sampler for the paths that have no InfoToSetBackColor at hand
    /// (menu, first frame, GI running before the sky hook).</summary>
    public static RuntimeEnvironmentContext SampleStandalone()
    {
        var info = default(Main.InfoToSetBackColor);
        info.isInGameMenuOrIsServer = Main.gameMenu || Main.netMode == NetmodeID.Server;
        try
        {
            info.CorruptionBiomeInfluence = (float)Main.SceneMetrics.EvilTileCount / Terraria.SceneMetrics.CorruptionTileMax;
            info.CrimsonBiomeInfluence = (float)Main.SceneMetrics.BloodTileCount / Terraria.SceneMetrics.CrimsonTileMax;
            info.JungleBiomeInfluence = (float)Main.SceneMetrics.JungleTileCount / Terraria.SceneMetrics.JungleTileMax;
            info.MushroomBiomeInfluence = Main.SmoothedMushroomLightInfluence;
            info.GraveyardInfluence = Main.GraveyardVisualIntensity;
            info.BloodMoonActive = Main.bloodMoon || Main.SceneMetrics.BloodMoonMonolith;
            info.LanternNightActive = LanternNight.LanternsUp;
        }
        catch { }
        return Sample(info);
    }
}
