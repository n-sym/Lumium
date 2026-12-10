using System;

namespace RadianceCascadesTML;

/// <summary>
/// The single definition of the four performance tiers.
///
/// Two independent paths apply a tier and they used to carry their own copy of these numbers:
/// <c>GpuAutoConfig.ApplyTierBaseKnobs</c> (runs once at startup from the detected GPU tier) and
/// <c>QualityPanel.PerfPresetDefs</c> (run whenever the user clicks a tier button). They had
/// already drifted - the panel still said "16 px²/block" for Quality after the startup table moved
/// to 25, and the panel's Speed kept "merge fix off" after the startup table turned it on - so a
/// user got a different picture depending on which table ran last.
///
/// The tier order here is the panel's button order and also <c>GpuAutoConfig.PerfTier</c>'s
/// numeric order, which is why <see cref="Apply"/> can be called with a plain cast.
/// </summary>
internal static class ConfigPresets
{
    public const int Quality = 0;
    public const int Balanced = 1;
    public const int Speed = 2;
    public const int UltraSpeed = 3;
    public const int TierCount = 4;

    /// <summary>
    /// Per-tier row values forming a clean geometric GPU cost ladder across Underworld N=0..1024:
    ///   Quality (25 px²/block) -> Balanced (16 px²/block) -> Speed (9 px²/block) -> UltraSpeed (4 px²/block).
    ///
    /// All four tiers run Cone-Matched RC + Bilinear Fix (Barycentric 3-Ray):
    ///   Quality / Balanced: Full non-adaptive Barycentric 3-Ray Bilinear Fix (AdaptiveBilinear4x OFF for full geometric fidelity).
    ///   Speed / UltraSpeed: Adaptive Bilinear 4x + Barycentric 3-Ray + SDF Ray-Tube Clearance (better than disabling Bilinear Fix).
    /// </summary>
    private static readonly (int Row, float Val)[][] _tiers =
    {
        // Quality: 25 px²/block, full Cone-Matched RC + full Barycentric 3-Ray Bilinear Fix (Adaptive OFF)
        new[]
        {
            (ConfigIdx.PrecisionRow, 5f),
            (ConfigIdx.CascadeIntervalRow, 1.0f),
            (ConfigIdx.BilinearFixRow, 1f),
            (ConfigIdx.LightMarginRow, 24f),
            (ConfigIdx.SkyTapsRow, 3f),
            (ConfigIdx.MarchCapScaleRow, 1.0f),
            (ConfigIdx.ConeEmitRow, 1f),
            (ConfigIdx.SubpixelEmitFilterRow, 1f),
            (ConfigIdx.AdaptiveBilinear4xRow, 0f),
            (ConfigIdx.AdaptiveConeStepRow, 1f),
            (ConfigIdx.Barycentric3xRow, 1f),
            (ConfigIdx.SdfTubeClearanceRow, 1f),
        },
        // Balanced: 16 px²/block, full Cone-Matched RC + full Barycentric 3-Ray Bilinear Fix (Adaptive OFF)
        new[]
        {
            (ConfigIdx.PrecisionRow, 4f),
            (ConfigIdx.CascadeIntervalRow, 1.0f),
            (ConfigIdx.BilinearFixRow, 1f),
            (ConfigIdx.LightMarginRow, 20f),
            (ConfigIdx.SkyTapsRow, 3f),
            (ConfigIdx.MarchCapScaleRow, 1.0f),
            (ConfigIdx.ConeEmitRow, 1f),
            (ConfigIdx.SubpixelEmitFilterRow, 1f),
            (ConfigIdx.AdaptiveBilinear4xRow, 0f),
            (ConfigIdx.AdaptiveConeStepRow, 1f),
            (ConfigIdx.Barycentric3xRow, 1f),
            (ConfigIdx.SdfTubeClearanceRow, 1f),
        },
        // Speed: 9 px²/block, Cone-Matched RC + Adaptive Bilinear 4x + Barycentric 3-Ray + SDF Ray-Tube
        new[]
        {
            (ConfigIdx.PrecisionRow, 3f),
            (ConfigIdx.CascadeIntervalRow, 1.0f),
            (ConfigIdx.BilinearFixRow, 1f),
            (ConfigIdx.LightMarginRow, 16f),
            (ConfigIdx.SkyTapsRow, 2f),
            (ConfigIdx.MarchCapScaleRow, 0.90f),
            (ConfigIdx.ConeEmitRow, 1f),
            (ConfigIdx.SubpixelEmitFilterRow, 1f),
            (ConfigIdx.AdaptiveBilinear4xRow, 1f),
            (ConfigIdx.AdaptiveConeStepRow, 1f),
            (ConfigIdx.Barycentric3xRow, 1f),
            (ConfigIdx.SdfTubeClearanceRow, 1f),
        },
        // UltraSpeed: 4 px²/block, Cone-Matched RC + Adaptive Bilinear 4x + Barycentric 3-Ray + SDF Ray-Tube
        new[]
        {
            (ConfigIdx.PrecisionRow, 2f),
            (ConfigIdx.CascadeIntervalRow, 2.0f),
            (ConfigIdx.BilinearFixRow, 1f),
            (ConfigIdx.LightMarginRow, 12f),
            (ConfigIdx.SkyTapsRow, 1f),
            (ConfigIdx.MarchCapScaleRow, 0.75f),
            (ConfigIdx.ConeEmitRow, 1f),
            (ConfigIdx.SubpixelEmitFilterRow, 0f),
            (ConfigIdx.AdaptiveBilinear4xRow, 1f),
            (ConfigIdx.AdaptiveConeStepRow, 1f),
            (ConfigIdx.Barycentric3xRow, 1f),
            (ConfigIdx.SdfTubeClearanceRow, 1f),
        },
    };

    /// <summary>Rows a tier sets. Returned by span so the panel can copy it without allocating a
    /// second table; the underlying arrays are static and never mutated.</summary>
    public static ReadOnlySpan<(int Row, float Val)> Rows(int tier)
        => _tiers[tier < 0 ? 0 : (tier >= TierCount ? TierCount - 1 : tier)];

    /// <summary>The tier's row array itself, for callers that must store it (the panel's preset
    /// table holds an array reference). Do NOT mutate what comes back.</summary>
    public static (int Row, float Val)[] RowsArray(int tier)
        => _tiers[tier < 0 ? 0 : (tier >= TierCount ? TierCount - 1 : tier)];

    /// <summary>Write the tier into the shared settings array. Rows beyond the array are skipped,
    /// so a truncated Values[] (an older build) degrades instead of throwing.</summary>
    public static void Apply(int tier, float[] v)
    {
        if (v == null) return;
        foreach (var (row, val) in Rows(tier))
        {
            if ((uint)row < (uint)v.Length) v[row] = val;
        }
    }

    // ---- Visual style presets (orthogonal to performance tiers) ----
    public const int StyleNatural = 0;
    public const int StyleVibrant = 1;
    public const int StylePlain = 2;
    public const int StyleCount = 3;

    private static readonly (int Row, float Val)[][] _styles =
    {
        // Natural (current default): 1:1 Terraria colors, balanced GI & dynamic weather fog
        new[]
        {
            (ConfigIdx.ExposureRow, 1.00f),
            (ConfigIdx.ToneMappingRow, 0f),
            (ConfigIdx.BloomEnabledRow, 1f),
            (ConfigIdx.BloomRow, 0.15f),
            (ConfigIdx.LightScaleRow, 1.00f),
            (ConfigIdx.DiffuseBounceRow, 0.12f),
            (ConfigIdx.ScatterSSSRow, 0.65f),
            (ConfigIdx.RimLightRow, 0.65f),
            (ConfigIdx.WindowLightRow, 1.00f),
            (ConfigIdx.SourceScaleRow, 1.00f),
            (ConfigIdx.SourceSaturationRow, 1.00f),
            (ConfigIdx.BlockAbsorptionRow, 1.00f),
            (ConfigIdx.AutoFogRow, 1f),
            (ConfigIdx.FogFinalScaleRow, 1.00f),
        },
        // Vibrant (光污染): strong HDR bloom, vivid colored GI bounce, rim light & dynamic weather fog
        new[]
        {
            (ConfigIdx.ExposureRow, 1.05f),
            (ConfigIdx.ToneMappingRow, 0f),
            (ConfigIdx.BloomEnabledRow, 1f),
            (ConfigIdx.BloomRow, 0.55f),
            (ConfigIdx.LightScaleRow, 1.00f),
            (ConfigIdx.DiffuseBounceRow, 0.14f),
            (ConfigIdx.ScatterSSSRow, 1.20f),
            (ConfigIdx.RimLightRow, 1.25f),
            (ConfigIdx.WindowLightRow, 1.00f),
            (ConfigIdx.SourceScaleRow, 1.25f),
            (ConfigIdx.SourceSaturationRow, 1.45f),
            (ConfigIdx.BlockAbsorptionRow, 0.85f),
            (ConfigIdx.AutoFogRow, 1f),
            (ConfigIdx.FogFinalScaleRow, 1.00f),
        },
        // Plain (朴素): crisp vanilla-faithful readability, no bloom/rim, subtle 0.1x dynamic fog/Tyndall
        new[]
        {
            (ConfigIdx.ExposureRow, 1.00f),
            (ConfigIdx.ToneMappingRow, 0f),
            (ConfigIdx.BloomEnabledRow, 0f),
            (ConfigIdx.BloomRow, 0.00f),
            (ConfigIdx.LightScaleRow, 1.00f),
            (ConfigIdx.DiffuseBounceRow, 0.04f),
            (ConfigIdx.ScatterSSSRow, 0.25f),
            (ConfigIdx.RimLightRow, 0.00f),
            (ConfigIdx.WindowLightRow, 0.50f),
            (ConfigIdx.SourceScaleRow, 1.00f),
            (ConfigIdx.SourceSaturationRow, 0.90f),
            (ConfigIdx.BlockAbsorptionRow, 1.05f),
            (ConfigIdx.AutoFogRow, 1f),
            (ConfigIdx.FogFinalScaleRow, 0.10f),
        },
    };

    /// <summary>The style preset's row array itself. Do NOT mutate what comes back.</summary>
    public static (int Row, float Val)[] StyleRowsArray(int style)
        => _styles[style < 0 ? 0 : (style >= StyleCount ? StyleCount - 1 : style)];
}
