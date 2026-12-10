using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using RadianceCascadesTML.Gpu;
using Terraria;

namespace RadianceCascadesTML.Sky;

/// <summary>
/// The 11 channels that describe one day of sky/atmosphere, plus the serialisation
/// contract shared by the default preset and the in-game editor.
///
/// Every channel is a periodic 24 h spline, so a preset is a small, human-editable JSON
/// document (files live under ModConfigs/RadianceCascadesTML_SkyPresets).
/// </summary>
public sealed class SkyAtmospherePreset
{
    public string PresetName = "Terraria Physical Golden Hour";

    // --- colour tracks (linear RGB, HDR allowed) ---
    public PeriodicColorSplineTrack SunIrradianceColor = new("Sun Irradiance", 4f);
    public PeriodicColorSplineTrack SkyZenithColor = new("Sky Zenith", 1.6f);
    public PeriodicColorSplineTrack SkyHorizonColor = new("Sky Horizon", 1.6f);
    public PeriodicColorSplineTrack AmbientFloorColor = new("Ambient Floor", 1.6f);

    // --- scalar tracks ---
    public PeriodicSplineTrack SunIntensity;
    public PeriodicSplineTrack RayleighDensity;
    public PeriodicSplineTrack AerosolDensity;
    public PeriodicSplineTrack AerosolAnisotropy;
    public PeriodicSplineTrack SunDiskSize;
    public PeriodicSplineTrack SunCoronaIntensity;
    public PeriodicSplineTrack VanillaBlendWeight;

    public SkyAtmospherePreset()
    {
        SunIntensity = new PeriodicSplineTrack("Sun Intensity", 0f, 3f);
        RayleighDensity = new PeriodicSplineTrack("Rayleigh Density", 0.05f, 3f);
        AerosolDensity = new PeriodicSplineTrack("Aerosol Density (Mie)", 0f, 3f);
        AerosolAnisotropy = new PeriodicSplineTrack("Mie Anisotropy (g)", 0f, 0.95f);
        SunDiskSize = new PeriodicSplineTrack("Sun Disk Size", 0.2f, 3f);
        SunCoronaIntensity = new PeriodicSplineTrack("Sun Corona Intensity", 0f, 3f);
        VanillaBlendWeight = new PeriodicSplineTrack("Vanilla Blend Weight", 0f, 1f);

        ScalarTracks = new[]
        {
            SunIntensity, RayleighDensity, AerosolDensity, AerosolAnisotropy,
            SunDiskSize, SunCoronaIntensity, VanillaBlendWeight,
        };
        ColorTracks = new[]
        {
            SunIrradianceColor, SkyZenithColor, SkyHorizonColor, AmbientFloorColor,
        };
    }

    public PeriodicSplineTrack[] ScalarTracks { get; }
    public PeriodicColorSplineTrack[] ColorTracks { get; }

    public void RecalculateAll()
    {
        foreach (var c in ColorTracks) c.SortAndRecalculateTangents();
        foreach (var s in ScalarTracks) s.SortAndRecalculateTangents();
    }

    // ------------------------------------------------------------------ default

    /// <summary>
    /// Default "physically plausible Terraria" day: silver-blue moonlight, a narrow
    /// orange dawn window, a bright slightly-cyan noon and a red dusk peak. Values are
    /// deliberately tame at the zenith so the vanilla sky texture still reads as sky.
    /// Times use the vanilla convention (4.5 h sunrise .. 19.5 h sunset).
    /// </summary>
    public static SkyAtmospherePreset CreateDefaultPreset()
    {
        var p = new SkyAtmospherePreset { PresetName = "Terraria Physical Golden Hour" };

        // 1. direct sun/moon irradiance colour (HDR)
        p.SunIrradianceColor.AddColorStop(0.0f, 0.20f, 0.26f, 0.44f);  // midnight moonlight
        p.SunIrradianceColor.AddColorStop(4.0f, 0.36f, 0.14f, 0.46f);  // pre-dawn glow
        p.SunIrradianceColor.AddColorStop(5.0f, 1.22f, 0.30f, 0.01f);  // sunrise
        p.SunIrradianceColor.AddColorStop(6.2f, 1.20f, 0.54f, 0.04f);  // golden morning
        p.SunIrradianceColor.AddColorStop(7.3f, 1.10f, 0.72f, 0.22f);  // morning warmth
        p.SunIrradianceColor.AddColorStop(9.0f, 1.00f, 0.94f, 0.86f);
        p.SunIrradianceColor.AddColorStop(12.0f, 1.00f, 0.97f, 0.91f); // high noon
        p.SunIrradianceColor.AddColorStop(15.0f, 1.00f, 0.93f, 0.83f); // crisp afternoon plateau
        p.SunIrradianceColor.AddColorStop(16.4f, 1.12f, 0.68f, 0.16f); // golden hour onset
        p.SunIrradianceColor.AddColorStop(17.5f, 1.22f, 0.50f, 0.03f); // golden hour
        p.SunIrradianceColor.AddColorStop(18.6f, 1.26f, 0.25f, 0.01f); // sunset
        p.SunIrradianceColor.AddColorStop(19.6f, 0.74f, 0.10f, 0.38f); // afterglow
        p.SunIrradianceColor.AddColorStop(21.0f, 0.22f, 0.26f, 0.46f); // night

        // 2. zenith / Raleigh
        p.SkyZenithColor.AddColorStop(0.0f, 0.014f, 0.022f, 0.060f);
        p.SkyZenithColor.AddColorStop(3.5f, 0.020f, 0.028f, 0.075f);
        p.SkyZenithColor.AddColorStop(4.6f, 0.07f, 0.05f, 0.28f);
        p.SkyZenithColor.AddColorStop(5.6f, 0.14f, 0.20f, 0.44f);
        p.SkyZenithColor.AddColorStop(7.4f, 0.20f, 0.36f, 0.68f);
        p.SkyZenithColor.AddColorStop(8.5f, 0.22f, 0.42f, 0.78f);
        p.SkyZenithColor.AddColorStop(12.0f, 0.26f, 0.56f, 0.96f);
        p.SkyZenithColor.AddColorStop(15.2f, 0.24f, 0.46f, 0.84f);
        p.SkyZenithColor.AddColorStop(16.6f, 0.20f, 0.32f, 0.62f);
        p.SkyZenithColor.AddColorStop(17.6f, 0.18f, 0.22f, 0.48f);
        p.SkyZenithColor.AddColorStop(18.6f, 0.14f, 0.10f, 0.36f);
        p.SkyZenithColor.AddColorStop(19.6f, 0.06f, 0.03f, 0.20f);
        p.SkyZenithColor.AddColorStop(21.5f, 0.014f, 0.022f, 0.060f);

        // 3. horizon (the Mie/aerosol-dominant low sky)
        p.SkyHorizonColor.AddColorStop(0.0f, 0.035f, 0.050f, 0.105f);
        p.SkyHorizonColor.AddColorStop(4.2f, 0.26f, 0.08f, 0.30f);
        p.SkyHorizonColor.AddColorStop(5.2f, 1.18f, 0.34f, 0.02f);
        p.SkyHorizonColor.AddColorStop(6.4f, 1.12f, 0.54f, 0.07f);
        p.SkyHorizonColor.AddColorStop(7.5f, 0.92f, 0.72f, 0.36f);
        p.SkyHorizonColor.AddColorStop(9.0f, 0.66f, 0.82f, 0.96f);
        p.SkyHorizonColor.AddColorStop(12.0f, 0.70f, 0.86f, 1.00f);
        p.SkyHorizonColor.AddColorStop(15.0f, 0.72f, 0.80f, 0.88f);
        p.SkyHorizonColor.AddColorStop(16.5f, 1.06f, 0.58f, 0.12f);
        p.SkyHorizonColor.AddColorStop(17.6f, 1.18f, 0.46f, 0.04f);
        p.SkyHorizonColor.AddColorStop(18.6f, 1.22f, 0.25f, 0.01f);
        p.SkyHorizonColor.AddColorStop(19.6f, 0.70f, 0.11f, 0.34f);
        p.SkyHorizonColor.AddColorStop(21.0f, 0.045f, 0.058f, 0.115f);

        // 4. ambient (diffuse hemisphere floor, feeds both the dome and the GI)
        p.AmbientFloorColor.AddColorStop(0.0f, 0.015f, 0.020f, 0.042f);
        p.AmbientFloorColor.AddColorStop(4.5f, 0.08f, 0.03f, 0.10f);
        p.AmbientFloorColor.AddColorStop(6.0f, 0.30f, 0.13f, 0.03f);
        p.AmbientFloorColor.AddColorStop(7.5f, 0.30f, 0.25f, 0.18f);
        p.AmbientFloorColor.AddColorStop(8.5f, 0.30f, 0.34f, 0.42f);
        p.AmbientFloorColor.AddColorStop(12.0f, 0.38f, 0.44f, 0.52f);
        p.AmbientFloorColor.AddColorStop(15.2f, 0.36f, 0.39f, 0.43f);
        p.AmbientFloorColor.AddColorStop(16.6f, 0.40f, 0.23f, 0.07f);
        p.AmbientFloorColor.AddColorStop(17.6f, 0.38f, 0.17f, 0.03f);
        p.AmbientFloorColor.AddColorStop(18.6f, 0.36f, 0.10f, 0.02f);
        p.AmbientFloorColor.AddColorStop(19.8f, 0.06f, 0.03f, 0.11f);
        p.AmbientFloorColor.AddColorStop(21.5f, 0.015f, 0.020f, 0.042f);

        // 5. scalars
        p.SunIntensity.Keys.AddRange(new[]
        {
            new SplineKey(0.0f, 0.07f), new SplineKey(4.0f, 0.09f), new SplineKey(4.7f, 0.46f),
            new SplineKey(6.0f, 1.10f), new SplineKey(8.5f, 1.95f), new SplineKey(12.0f, 2.50f),
            new SplineKey(15.0f, 1.95f), new SplineKey(17.0f, 1.18f),
            new SplineKey(18.8f, 0.45f), new SplineKey(19.6f, 0.14f), new SplineKey(21.0f, 0.08f),
        });

        p.RayleighDensity.Keys.AddRange(new[]
        {
            new SplineKey(0.0f, 0.60f), new SplineKey(4.5f, 0.90f), new SplineKey(5.5f, 1.35f),
            new SplineKey(12.0f, 1.00f), new SplineKey(18.8f, 1.45f),
        });

        p.AerosolDensity.Keys.AddRange(new[]
        {
            new SplineKey(0.0f, 0.18f), new SplineKey(4.8f, 0.40f), new SplineKey(5.6f, 0.68f),
            new SplineKey(12.0f, 0.24f), new SplineKey(18.8f, 0.62f), new SplineKey(20.5f, 0.25f),
        });

        p.AerosolAnisotropy.Keys.AddRange(new[]
        {
            new SplineKey(0.0f, 0.78f), new SplineKey(5.5f, 0.70f),
            new SplineKey(12.0f, 0.80f), new SplineKey(18.8f, 0.70f),
        });

        // NOTE: SunDiskSize is currently INERT. Taking over the sun disc would mean skipping
        // On_Main.DrawSunAndMoon (vanilla hardcodes the disc's red channel to 255, so sunColor
        // cannot hide it), which also drops the moon, the moon phases and the main-menu sun
        // drag. Kept as a channel so preset JSON stays compatible if that is ever revisited.
        p.SunDiskSize.Keys.AddRange(new[]
        {
            new SplineKey(0.0f, 1.00f), new SplineKey(5.0f, 1.24f),
            new SplineKey(12.0f, 0.96f), new SplineKey(19.0f, 1.26f),
        });

        p.SunCoronaIntensity.Keys.AddRange(new[]
        {
            new SplineKey(0.0f, 1.45f), new SplineKey(5.5f, 1.35f),
            new SplineKey(12.0f, 1.00f), new SplineKey(18.8f, 1.40f),
        });

        // 0 = fully physical, 1 = fully vanilla. 0.35 keeps a little of vanilla's own
        // hue while letting the spline own the day.
        p.VanillaBlendWeight.Keys.AddRange(new[]
        {
            new SplineKey(0.0f, 0.35f), new SplineKey(12.0f, 0.35f),
        });

        p.RecalculateAll();
        return p;
    }

    // -------------------------------------------------------------- self test

    /// <summary>
    /// Phase-1 acceptance check, run once at load: scan the whole 24 h cycle at 0.05 h,
    /// assert finite, non-negative, in-range values, C0 continuity across the midnight
    /// seam, and that the monotone mode really does not overshoot a step.
    /// </summary>
    public static string SelfTest(SkyAtmospherePreset p)
    {
        var sb = new StringBuilder();
        int bad = 0;
        float worstSeam = 0f;

        foreach (var t in p.ScalarTracks)
        {
            float lo = float.MaxValue, hi = float.MinValue;
            for (float h = 0f; h < 24f; h += 0.05f)
            {
                float v = t.Evaluate(h);
                if (!float.IsFinite(v) || v < t.MinLimit - 1e-4f || v > t.MaxLimit + 1e-4f) { bad++; break; }
                lo = Math.Min(lo, v); hi = Math.Max(hi, v);
            }
            float seam = Math.Abs(t.Evaluate(23.999f) - t.Evaluate(0.001f));
            worstSeam = Math.Max(worstSeam, seam);
            if (seam > 1e-2f) { bad++; sb.Append($" [seam:{t.Name}={seam:F4}]"); }
            sb.Append($"{t.Name}({t.Count}k {lo:F2}..{hi:F2}) ");
        }

        foreach (var c in p.ColorTracks)
        {
            for (float h = 0f; h < 24f; h += 0.05f)
            {
                c.Evaluate(h, out float r, out float g, out float b);
                if (!float.IsFinite(r) || !float.IsFinite(g) || !float.IsFinite(b) ||
                    r < -1e-4f || g < -1e-4f || b < -1e-4f ||
                    r > c.R.MaxLimit + 1e-3f || g > c.G.MaxLimit + 1e-3f || b > c.B.MaxLimit + 1e-3f)
                {
                    bad++; sb.Append($" [bad:{c.Name}@{h:F2}]");
                    break;
                }
            }
            float seam = Math.Abs(c.R.Evaluate(23.999f) - c.R.Evaluate(0.001f));
            worstSeam = Math.Max(worstSeam, seam);
        }

        // overshoot probe: a 0 -> 1 step must never leave [0,1] with AutoMonotone
        var probe = new PeriodicSplineTrack("probe", 0f, 1f,
            new SplineKey(6f, 0f), new SplineKey(7f, 1f), new SplineKey(18f, 1f), new SplineKey(19f, 0f));
        float probeLo = 1f, probeHi = 0f;
        for (float h = 0f; h < 24f; h += 0.01f)
        {
            float v = probe.Evaluate(h);
            probeLo = Math.Min(probeLo, v); probeHi = Math.Max(probeHi, v);
        }
        if (probeLo < -1e-3f || probeHi > 1f + 1e-3f) bad++;
        sb.Append($"stepProbe[{probeLo:F3}..{probeHi:F3}]");

        return $"sky self-test: {(bad == 0 ? "PASS" : "FAIL(" + bad + ")")} seam<={worstSeam:E1} | " + sb;
    }
}

// --------------------------------------------------------------------- persistence

/// <summary>Flat float[] per track so the JSON stays stable across code changes:
/// scalar key = (time, value, inTan, outTan, mode), colour stop = (time, r, g, b, mode).</summary>
public sealed class SkyPresetDto
{
    public int V { get; set; } = 1;
    public string Name { get; set; } = "";
    public Dictionary<string, float[]> Scalars { get; set; } = new();
    public Dictionary<string, float[]> Colors { get; set; } = new();
}

public static class SkyPresetIO
{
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

    public static string Dir
    {
        get
        {
            string root = string.IsNullOrEmpty(Main.SavePath)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "My Games", "Terraria", "tModLoader")
                : Main.SavePath;
            return Path.Combine(root, "ModConfigs", "RadianceCascadesTML_SkyPresets");
        }
    }

    public static string UserPath => Path.Combine(Dir, "sky_user.json");

    public static string SafeName(string name)
    {
        var sb = new StringBuilder();
        foreach (char ch in name ?? "")
            sb.Append(char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' ? ch : '_');
        string s = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(s) ? "preset" : s;
    }

    public static string PathFor(string presetName) => Path.Combine(Dir, SafeName(presetName) + ".json");

    public static SkyPresetDto ToDto(SkyAtmospherePreset p)
    {
        var dto = new SkyPresetDto { V = 2, Name = p.PresetName };
        foreach (var t in p.ScalarTracks)
        {
            var a = new float[t.Keys.Count * 5];
            for (int i = 0; i < t.Keys.Count; i++)
            {
                var k = t.Keys[i];
                int o = i * 5;
                a[o] = k.Time; a[o + 1] = k.Value; a[o + 2] = k.InTangent;
                a[o + 3] = k.OutTangent; a[o + 4] = (float)k.Mode;
            }
            dto.Scalars[t.Name] = a;
        }
        foreach (var t in p.ColorTracks)
        {
            // The three channels are edited independently and may have different lengths. Size
            // the record by the longest one and clamp each channel to its own last key, otherwise
            // a longer G/B track would be silently truncated on save.
            int n = Math.Max(t.R.Count, Math.Max(t.G.Count, t.B.Count));
            var a = new float[n * 13];
            for (int i = 0; i < n; i++)
            {
                int o = i * 13;
                var kr = t.R.Count > 0 ? t.R.Keys[Math.Min(i, t.R.Count - 1)] : default;
                var kg = t.G.Count > 0 ? t.G.Keys[Math.Min(i, t.G.Count - 1)] : default;
                var kb = t.B.Count > 0 ? t.B.Keys[Math.Min(i, t.B.Count - 1)] : default;
                a[o] = kr.Time;
                a[o + 1] = kr.Value;
                a[o + 2] = kg.Value;
                a[o + 3] = kb.Value;
                a[o + 4] = (float)kr.Mode;
                a[o + 5] = kr.InTangent;
                a[o + 6] = kr.OutTangent;
                a[o + 7] = kg.InTangent;
                a[o + 8] = kg.OutTangent;
                a[o + 9] = kb.InTangent;
                a[o + 10] = kb.OutTangent;
                a[o + 11] = (float)kg.Mode;
                a[o + 12] = (float)kb.Mode;
            }
            dto.Colors[t.Name] = a;
        }
        return dto;
    }

    public static void FromDto(SkyAtmospherePreset p, SkyPresetDto dto)
    {
        if (dto == null) return;
        if (!string.IsNullOrEmpty(dto.Name)) p.PresetName = dto.Name;

        if (dto.Scalars != null)
        {
            foreach (var t in p.ScalarTracks)
            {
                if (!dto.Scalars.TryGetValue(t.Name, out float[] a) || a == null || a.Length < 10) continue;
                t.Clear();
                for (int i = 0; i + 4 < a.Length; i += 5)
                {
                    var k = new SplineKey(a[i], a[i + 1], (TangentMode)Math.Clamp((int)a[i + 4], 0, 5),
                        a[i + 2], a[i + 3]);
                    t.Keys.Add(k);
                }
            }
        }

        if (dto.Colors != null)
        {
            foreach (var t in p.ColorTracks)
            {
                if (!dto.Colors.TryGetValue(t.Name, out float[] a) || a == null) continue;
                if (dto.V >= 2 && a.Length >= 13 && a.Length % 13 == 0)
                {
                    t.Clear();
                    for (int i = 0; i + 12 < a.Length; i += 13)
                    {
                        float time = a[i];
                        var modeR = (TangentMode)Math.Clamp((int)a[i + 4], 0, 5);
                        var modeG = (TangentMode)Math.Clamp((int)a[i + 11], 0, 5);
                        var modeB = (TangentMode)Math.Clamp((int)a[i + 12], 0, 5);
                        t.R.Keys.Add(new SplineKey(time, Math.Clamp(a[i + 1], 0f, t.R.MaxLimit), modeR, a[i + 5], a[i + 6]));
                        t.G.Keys.Add(new SplineKey(time, Math.Clamp(a[i + 2], 0f, t.G.MaxLimit), modeG, a[i + 7], a[i + 8]));
                        t.B.Keys.Add(new SplineKey(time, Math.Clamp(a[i + 3], 0f, t.B.MaxLimit), modeB, a[i + 9], a[i + 10]));
                    }
                }
                else if (a.Length >= 10)
                {
                    t.Clear();
                    for (int i = 0; i + 4 < a.Length; i += 5)
                        t.AddColorStop(a[i], a[i + 1], a[i + 2], a[i + 3],
                            (TangentMode)Math.Clamp((int)a[i + 4], 0, 5));
                }
            }
        }

        p.RecalculateAll();
    }

    public static bool Save(SkyAtmospherePreset p, string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            AtomicFile.Write(path, JsonSerializer.Serialize(ToDto(p), Opts));
            return true;
        }
        catch (Exception e)
        {
            Log.Warn("sky preset save failed: " + e.Message);
            return false;
        }
    }

    internal enum LoadResult { Ok, Missing, Corrupt }

    public static bool Load(SkyAtmospherePreset p, string path)
        => LoadWithStatus(p, path, out _) == LoadResult.Ok;

    internal static LoadResult LoadWithStatus(SkyAtmospherePreset p, string path, out bool quarantined)
    {
        quarantined = false;
        try
        {
            if (!File.Exists(path)) return LoadResult.Missing;
            var dto = JsonSerializer.Deserialize<SkyPresetDto>(File.ReadAllText(path), Opts);
            if (dto == null)
            {
                string moved = AtomicFile.Quarantine(path);
                quarantined = moved != null;
                Log.Warn(moved != null
                    ? $"sky preset '{Path.GetFileName(path)}' decoded to null; moved to {Path.GetFileName(moved)}"
                    : $"sky preset '{Path.GetFileName(path)}' decoded to null; could not quarantine");
                return LoadResult.Corrupt;
            }
            FromDto(p, dto);
            return LoadResult.Ok;
        }
        catch (Exception e)
        {
            // Distinguish "missing" from "corrupt": the caller treats Missing as "use the
            // built-in default", whereas Corrupt must quarantine the user's file first.
            string moved = AtomicFile.Quarantine(path);
            quarantined = moved != null;
            Log.Warn(moved != null
                ? $"sky preset '{Path.GetFileName(path)}' is corrupt; moved to {Path.GetFileName(moved)} ({e.Message})"
                : $"sky preset '{Path.GetFileName(path)}' load failed ({e.Message}); could not quarantine");
            return LoadResult.Corrupt;
        }
    }
}
