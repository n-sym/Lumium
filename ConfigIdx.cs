namespace RadianceCascadesTML;

/// <summary>
/// The ONLY place in the mod where a configuration index is written as a number.
///
/// Every other file addresses the shared <c>QualityPanel.Values</c> array through one of these
/// names, so a row can be renamed, added or reordered without a silent off-by-one: before this file
/// existed the same indices were spelled out three times (QualityPanel's const block,
/// GpuAutoConfig's Row* block, and ~120 bare literals across LightingSystem / SpikeGpu / the panel),
/// which is how the tier presets drifted apart from the panel buttons.
///
/// LAYOUT RULES
///   * <see cref="Count"/> equals <c>QualityPanel.Rows.Length</c> and <c>QualityPanel.Values</c>
///     length; the panel asserts it at startup.
///   * Rows[i] is index i. Adding, removing or moving a row means moving the number here too.
///   * This order is the save order. quality.json is keyed by row LocKey, but the array itself is
///     positional.
///
/// The four retired slots that used to sit at 15 / 20 / 26 / 47 (Specular, BgDeTint, AdditiveLight,
/// AutoPrecision) were removed once it was established that no released build writes quality.json.
/// Everything above them shifted down by 1, 2, 3 and 4 respectively; the historical positions are
/// noted next to the constants that moved most, so a stack trace from an older log can be read.
/// </summary>
internal static class ConfigIdx
{
    // ---- cascade geometry ----
    public const int CascadeCountRow = 0;
    public const int CascadeIntervalRow = 1;
    public const int PrecisionRow = 2;

    // ---- visual (tab 0) ----
    public const int ExposureRow = 3;
    public const int ToneMappingRow = 4;
    public const int BloomRow = 5;
    public const int LightScaleRow = 6;
    public const int BlockAbsorptionRow = 7;
    public const int BlockExtinctionRow = 8;
    public const int ScatterSSSRow = 9;
    public const int BloomEnabledRow = 40;
    public const int RimLightRow = 41;
    public const int FilterBgLocalGiRow = 42;
    public const int WindowLightRow = 48;
    public const int FogRow = 43;
    public const int TyndallRow = 44;
    public const int AutoFogRow = 45;
    public const int FogFinalScaleRow = 46;

    // ---- GI features ----
    public const int TemporalResolveRow = 10;
    public const int BlockLightRow = 11;
    public const int SunSkyLightRow = 12;
    public const int DiffuseBounceRow = 13;
    public const int BilinearFixRow = 14;
    public const int DirtySkipJfaRow = 15;   // was 16
    public const int GiEnabledRow = 18;      // was 19
    public const int SourceSoftCompressRow = 19; // was 21
    public const int EmitterSelfSatRow = 20;     // was 22
    public const int MultiLightSoftCapRow = 21;  // was 23
    public const int ConservativeFusionRow = 22; // was 24
    public const int CoreSelfGlowLerpRow = 23;   // was 25
    public const int SourceScaleRow = 24;        // was 27
    public const int SourceKneeRow = 25;         // was 28
    public const int SourceShoulderRow = 26;     // was 29
    public const int SourceSaturationRow = 27;   // was 30
    public const int SubTileEmittersRow = 57;
    public const int ConeEmitRow = 58;
    public const int Classic4xRow = 59;
    public const int SubpixelEmitFilterRow = 60;
    public const int AdaptiveBilinear4xRow = 63;
    public const int AdaptiveConeStepRow = 64;
    public const int Barycentric3xRow = 65;
    public const int SdfTubeClearanceRow = 66;
    public const int RefRaymarchRow = 67;
    public const int CascadeAmortModeRow = 68;
    public const int CascadeAmortMarginRow = 69;
    public const int CascadeAmortPeriodRow = 72;
    public const int AmortAuxPassesRow = 73;
    public const int MultiLightKneeRow = 70;
    public const int MultiLightShoulderRow = 71;
    public const int SunEscapeDepthRow = 38;
    public const int SkyEscapeDepthRow = 37;
    public const int SkyWindowGainRow = 39;
    public const int SkyTapsRow = 35;
    public const int MarchCapScaleRow = 36;
    public const int SolidAnalyticRow = 34;
    public const int WaterCausticsRow = 62;

    // ---- performance / diagnostics (tab 3) ----
    public const int RelightViewRow = 16;    // was 17
    public const int DebugThumbnailRow = 17; // was 18
    public const int RtManagementRow = 28;   // was 31
    public const int AutoHierarchyRow = 29;  // was 32
    public const int LightMarginRow = 30;    // was 33
    public const int RtRefreshRow = 31;      // was 34
    public const int ScrollWorldRtsRow = 32; // was 34 (FreezeWorldRenders/StickyLayerRefresh retired)

    // ---- subsystem masters ----
    public const int SkyRow = 33;            // was 35 (SkyEnabled)
    public const int CloudRow = 47;

    // ---- block light (tab 2) ----
    public const int BlEmitScaleRow = 49;
    public const int BlMipMixRow = 50;
    public const int BlAirSpreadRow = 51;
    public const int BlPersistenceRow = 52;
    public const int BlGainRow = 53;
    public const int BlAirWallMaskRow = 54;
    public const int BlDecoEntMaskRow = 55;
    public const int BlSolidSurfMaskRow = 56;
    public const int BlSolidSpreadRow = 61;

    /// <summary>Length of <c>QualityPanel.Values</c> / <c>QualityPanel.Rows</c>.
    /// The panel asserts both against this at startup.</summary>
    public const int Count = 74;
}
