using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Vortice;
using Vortice.DXGI;

namespace RadianceCascadesTML.Gpu;

public enum GpuVendor { Unknown, Nvidia, Amd, Intel }
public enum GpuTier { Unsupported = 0, Minimum = 1, Low = 2, Medium = 3, High = 4, Ultra = 5 }

/// <summary>
/// Identification and relative-performance score for a DXGI adapter.
/// Score 1.00 = reference RTX 4060 (2560x1440, GI precision 4 -> 4 ms GPU, 8 ms budget).
/// </summary>
public sealed class GpuInfo
{
    public string Name = "unknown";
    public GpuVendor Vendor = GpuVendor.Unknown;
    public uint VendorId, DeviceId;
    public Luid AdapterLuid;
    public int VramMB;                 // Dedicated VRAM; iGPU is typically 0 or a few dozen MB
    public bool IsSoftware;            // WARP / Microsoft Basic Render Driver
    public bool IsIntegrated;
    public bool Laptop;
    public float Score;
    public GpuTier Tier;
    public bool IsPrimary;

    public string Fingerprint => $"{(int)Vendor}:{Name}@{VramMB}MB";

    public override string ToString() =>
        $"{Name} [{Vendor}{(IsIntegrated ? " iGPU" : "")}{(IsSoftware ? " software" : "")}, " +
        $"{VramMB} MB, score {Score:F2}, tier {Tier}]";
}

public static class GpuProbe
{
    /// <summary>
    /// Enumerates all DXGI adapters and scores them, selecting the primary adapter.
    /// Does not create a D3D device or touch FNA.
    /// </summary>
    public static GpuInfo Probe(out List<GpuInfo> all)
    {
        all = new List<GpuInfo>();
        GpuInfo primary = null;
        try
        {
            using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();

            for (uint i = 0; factory.EnumAdapters1(i, out IDXGIAdapter1 a).Success; i++)
            {
                using (a)
                {
                    AdapterDescription1 d = a.Description1;
                    ulong vramMb = (ulong)d.DedicatedVideoMemory / (1024UL * 1024UL);
                    var g = new GpuInfo
                    {
                        Name = d.Description ?? "unknown",
                        VendorId = d.VendorId,
                        DeviceId = d.DeviceId,
                        AdapterLuid = d.Luid,
                        VramMB = (int)Math.Min(int.MaxValue, vramMb),
                        IsSoftware = d.Flags.HasFlag(AdapterFlags.Software) ||
                                     (d.Description?.Contains("BASIC RENDER", StringComparison.OrdinalIgnoreCase) ?? false),
                    };
                    Classify(g);
                    all.Add(g);
                }
            }

            // Prefer Windows HighPerformance adapter on hybrid-GPU laptops; fall back to
            // largest dedicated VRAM among non-software adapters on older systems.
            try
            {
                using IDXGIFactory6 f6 = factory.QueryInterfaceOrNull<IDXGIFactory6>();
                if (f6 != null &&
                    f6.EnumAdapterByGpuPreference(0u, GpuPreference.HighPerformance, out IDXGIAdapter1 pref).Success &&
                    pref != null)
                {
                    using (pref)
                    {
                        Luid prefLuid = pref.Description1.Luid;
                        primary = all.Find(x => x.AdapterLuid.Equals(prefLuid));
                    }
                }
            }
            catch { /* no Factory6 or preference unavailable */ }

            primary ??= PickByVram(all);
        }
        catch (Exception e)
        {
            Log.Warn($"[gpu] DXGI enumeration failed ({e.Message}); assume weak GPU");
            primary = new GpuInfo { Name = "probe failed", Score = 0.3f, Tier = GpuTier.Low };
            all.Add(primary);
        }

        if (primary == null)
        {
            primary = new GpuInfo { Name = "no adapter", Score = 0.3f, Tier = GpuTier.Low };
            all.Add(primary);
        }

        primary.IsPrimary = true;
        return primary;
    }

    private static GpuInfo PickByVram(List<GpuInfo> all)
    {
        GpuInfo best = null;
        foreach (var g in all)
        {
            if (g.IsSoftware) continue;
            if (best == null || g.VramMB > best.VramMB) best = g;
        }
        return best ?? (all.Count > 0 ? all[0] : null);
    }

    internal static GpuInfo FindByName(List<GpuInfo> all, string adapterName)
    {
        if (all == null || string.IsNullOrEmpty(adapterName)) return null;
        string target = adapterName.ToUpperInvariant();
        foreach (var g in all)
        {
            string gn = g.Name.ToUpperInvariant();
            if (gn == target || gn.Contains(target) || target.Contains(gn))
                return g;
        }
        return null;
    }

    // ------------------------------------------------------------ classification & scoring

    internal static void Classify(GpuInfo g)
    {
        string n = g.Name.ToUpperInvariant();

        g.Vendor =
            n.Contains("NVIDIA") ? GpuVendor.Nvidia :
            n.Contains("RADEON") || n.Contains("AMD") ? GpuVendor.Amd :
            n.Contains("INTEL") ? GpuVendor.Intel : GpuVendor.Unknown;

        if (g.IsSoftware || n.Contains("BASIC RENDER") || n.Contains("WARP"))
        {
            g.IsSoftware = true;
            g.IsIntegrated = true;
            g.Score = 0.02f;
            g.Tier = GpuTier.Unsupported;
            return;
        }

        g.Laptop = n.Contains("LAPTOP") || n.Contains("MAX-Q") || n.Contains("MAX-P");

        bool amdIgpu = g.Vendor == GpuVendor.Amd && (
            Regex.IsMatch(n, @"\b[678]\d0M\b") ||
            (n.Contains("VEGA") && !n.Contains("VEGA 56") && !n.Contains("VEGA 64") && !n.Contains("VEGA FRONTIER")) ||
            (!Regex.IsMatch(n, @"(RX\s*\d|R[579]\s*\d|HD\s*\d|PRO\s+[WV]|VII|VEGA|FIREPRO)") && g.VramMB <= 2048));

        g.IsIntegrated =
            (g.Vendor == GpuVendor.Intel && !n.Contains("ARC")) ||
            amdIgpu ||
            g.VramMB < 512;

        float s = ScoreByName(n, g.Vendor);
        if (s < 0) s = ScoreByVram(g);
        if (g.Laptop && !g.IsIntegrated) s *= 0.8f;
        g.Score = MathF.Max(0.02f, s);
        g.Tier = ScoreToTier(g.Score);
    }

    public static GpuTier ScoreToTier(float s) =>
        s >= 1.6f ? GpuTier.Ultra :
        s >= 1.0f ? GpuTier.High :
        s >= 0.55f ? GpuTier.Medium :
        s >= 0.28f ? GpuTier.Low :
        s >= 0.05f ? GpuTier.Minimum : GpuTier.Unsupported;

    // Substring table ordered longest-first within a family (e.g. "TI SUPER" before "TI" before base).
    private static readonly (string Key, float Score)[] Nvidia =
    {
        ("RTX 5090", 3.4f), ("RTX 5080", 2.7f), ("RTX 5070 TI", 2.0f), ("RTX 5070", 1.7f),
        ("RTX 5060 TI", 1.2f), ("RTX 5060", 1.05f),
        ("RTX 4090", 2.6f), ("RTX 4080 SUPER", 2.3f), ("RTX 4080", 2.2f),
        ("RTX 4070 TI SUPER", 1.95f), ("RTX 4070 TI", 1.75f), ("RTX 4070 SUPER", 1.65f), ("RTX 4070", 1.45f),
        ("RTX 4060 TI", 1.15f), ("RTX 4060", 1.0f), ("RTX 4050", 0.7f),
        ("RTX 3090 TI", 2.25f), ("RTX 3090", 2.1f), ("RTX 3080 TI", 1.9f), ("RTX 3080", 1.85f),
        ("RTX 3070 TI", 1.4f), ("RTX 3070", 1.3f), ("RTX 3060 TI", 1.05f), ("RTX 3060", 0.85f), ("RTX 3050", 0.55f),
        ("RTX 2080 TI", 1.6f), ("RTX 2080 SUPER", 1.4f), ("RTX 2080", 1.3f),
        ("RTX 2070 SUPER", 1.2f), ("RTX 2070", 1.05f), ("RTX 2060 SUPER", 0.95f), ("RTX 2060", 0.8f),
        ("GTX 1660 TI", 0.68f), ("GTX 1660 SUPER", 0.66f), ("GTX 1660", 0.58f),
        ("GTX 1650 SUPER", 0.45f), ("GTX 1650", 0.35f),
        ("GTX 1080 TI", 1.05f), ("GTX 1080", 0.80f), ("GTX 1070 TI", 0.70f), ("GTX 1070", 0.62f),
        ("GTX 1060", 0.42f), ("GTX 1050 TI", 0.28f), ("GTX 1050", 0.22f),
    };

    private static readonly (string Key, float Score)[] Amd =
    {
        ("RX 9070 XT", 1.9f), ("RX 9070", 1.6f),
        ("RX 7900 XTX", 2.3f), ("RX 7900 XT", 2.0f), ("RX 7900 GRE", 1.55f),
        ("RX 7800 XT", 1.5f), ("RX 7700 XT", 1.3f), ("RX 7600 XT", 1.05f), ("RX 7600", 0.95f),
        ("RX 6950 XT", 1.7f), ("RX 6900 XT", 1.65f), ("RX 6800 XT", 1.5f), ("RX 6800", 1.3f),
        ("RX 6750 XT", 1.2f), ("RX 6700 XT", 1.15f), ("RX 6650 XT", 0.95f), ("RX 6600 XT", 0.9f), ("RX 6600", 0.75f),
        ("RX 6500 XT", 0.4f), ("RX 6400", 0.28f),
        ("RX 5700 XT", 0.8f), ("RX 5700", 0.72f), ("RX 5600 XT", 0.65f), ("RX 5500 XT", 0.42f),
        ("VEGA 64", 0.68f), ("VEGA 56", 0.58f),
        ("RX 590", 0.46f), ("RX 580", 0.40f), ("RX 570", 0.34f), ("RX 560", 0.18f),
        ("890M", 0.5f), ("780M", 0.4f), ("760M", 0.32f), ("680M", 0.3f),
        ("660M", 0.22f), ("740M", 0.18f),
    };

    private static readonly (string Key, float Score)[] Intel =
    {
        ("B580", 0.95f), ("B570", 0.7f),
        ("A770", 0.8f), ("A750", 0.7f), ("A580", 0.45f), ("A380", 0.2f),
        ("140V", 0.35f), ("130V", 0.30f),
        ("IRIS XE", 0.12f), ("UHD", 0.06f), ("HD GRAPHICS", 0.04f),
    };

    private static float ScoreByName(string n, GpuVendor v)
    {
        var table = v switch
        {
            GpuVendor.Nvidia => Nvidia,
            GpuVendor.Amd => Amd,
            GpuVendor.Intel => Intel,
            _ => null,
        };
        if (table != null)
            foreach (var (key, score) in table)
                if (n.Contains(key)) return score;
        return -1f;
    }

    private static float ScoreByVram(GpuInfo g) =>
        g.IsIntegrated ? 0.10f :
        g.VramMB >= 12288 ? 0.85f :
        g.VramMB >= 8192 ? 0.70f :
        g.VramMB >= 6144 ? 0.50f :
        g.VramMB >= 4096 ? 0.40f :
        g.VramMB >= 2048 ? 0.25f : 0.10f;
}
