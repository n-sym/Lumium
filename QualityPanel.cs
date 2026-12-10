using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using ReLogic.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.UI;
using RadianceCascadesTML.Gpu;
using RadianceCascadesTML.Ui;
using static RadianceCascadesTML.ConfigIdx;

namespace RadianceCascadesTML;

/// <summary>
/// Interactive mouse + keyboard UI Control Panel (F6) for RadianceCascadesTML.
/// Preserves the exact 19-float Values[] contract with SpikeGpu.ApplySettings and LightingSystem,
/// while upgrading the UX with draggable window, 4 presets, 4 category tabs, mouse sliders,
/// human-readable enum selectors, right-click reset, and Main.LocalPlayer.mouseInterface protection.
/// </summary>
internal static class QualityPanel
{
    private static string Tr(string key, string fallback) => Loc.Tr(key, fallback);

    private static string Tr(string key, string fallback, params object[] args) => Loc.Tr(key, fallback, args);

    /// <summary>The subsystem outside the 74-float Values[] contract that a row writes to.</summary>
    internal enum RowMirror
    {
        None = 0,
        /// <summary>SkyTakeover.SetMasterEnabled (`ConfigIdx.SkyRow`).</summary>
        Sky,
        /// <summary>SkyTakeover.SetCloudReshadeEnabled (`ConfigIdx.CloudRow`).</summary>
        Cloud,
        /// <summary>SetFogStrength, which writes both fog documents (`ConfigIdx.FogRow`).</summary>
        FogStrength,
        /// <summary>SetFogTyndall, which writes both fog documents (`ConfigIdx.TyndallRow`).</summary>
        FogTyndall,
        /// <summary>SetFogAuto (`ConfigIdx.AutoFogRow`).</summary>
        AutoFog,
        /// <summary>Turning it on re-solves the cascade grid (`ConfigIdx.AutoHierarchyRow`).</summary>
        Hierarchy,
    }

    internal struct Row
    {
        public string LocKey;
        public string FallbackLabel;
        public float Min, Max, Step;
        public bool IsBool;
        public int Tab;
        public string FallbackTooltip;
        public string[] EnumLabels;
        public bool IsAdvanced;

        // ---- cross-row relations, filled in by WireRowRelations() ----
        /// <summary>Row whose switch locks this one. Touching this row forces that one to
        /// manual, and its state is also what makes this row render as "(Auto)". Same
        /// relation in both directions, which is why it is one field and not two lists.</summary>
        public int AutoOwner;
        /// <summary>Row whose auto solver has to re-run after this value changes.</summary>
        public int ResolveOwner;
        /// <summary>Where the value has to be mirrored.</summary>
        public RowMirror Mirror;

        public string Label => Tr("UI.Rows." + LocKey + ".Label", FallbackLabel);
        public string Tooltip => Tr("UI.Rows." + LocKey + ".Tooltip", FallbackTooltip);

        public Row(string locKey, string label, float min, float max, float step, bool isBool = false,
            int tab = 0, string tooltip = "", string[] enumLabels = null, bool isAdvanced = false)
        {
            LocKey = locKey; FallbackLabel = label; Min = min; Max = max; Step = step; IsBool = isBool;
            Tab = tab; FallbackTooltip = tooltip; EnumLabels = enumLabels; IsAdvanced = isAdvanced;
            AutoOwner = -1; ResolveOwner = -1; Mirror = RowMirror.None;
        }
    }

    private static readonly string[] ToneMapNames =
    {
        "0: Terraria Natural",
        "1: Reinhard Soft",
        "2: ACES Filmic",
        "3: Punchy Filmic",
    };

    private static readonly string[] RelightDbgNames =
    {
        "0: Final Composite",
        "1: GI Light Field",
        "2: Unlit Albedo",
        "3: BlockLight",
        "4: Scattered GI",
        "5: G-Buffer Coverage",
        "6: G-Buffer Material ID",
        "7: G-Buffer Layer Tag",
        "8: Material Absorption",
        "9: Surface Normal",
        "10: (Reserved)",
        "11: Alignment Probe",
        "12: Emissive Strength",
        "13: Corner LUT Parity",
        "14: Block Rim Light",
        "15: SSS Layer",
        "16: GI vs BlockLight",
    };

    private static readonly string[] OnOffNames = { "0: Off", "1: On" };
    private static readonly string[] RtModeNames = { "Vanilla", "Force Redraw", "Incremental Draw" };
    private static readonly string[] FilterBgNames = { "Off", "Above Horizon", "All" };
    private static readonly string[] MergeFixNames = { "0: Off", "1: Bilinear 4x", "2: Interlaced 1x", "3: Nearest 1x", "4: TileClamp 1x" };
    private static readonly string[] RefRaymarchNames = { "0: Off (RC)", "1: 64 spp", "2: 256 spp", "3: 512 spp", "4: 1024 spp" };
    private static readonly string[] CascadeAmortModeNames = { "0: Off", "1: Near Full-Rate", "2: Adaptive Full" };
    private static readonly string[] CascadeAmortPeriodNames = { "0: Auto (30Hz)", "1: 2 Frames", "2: 3 Frames", "3: 4 Frames" };
    private static readonly string[] AmortAuxPassesNames = { "0: Off", "1: Balanced", "2: Max (120fps)" };

    private static readonly string[] DebugViewNames =
    {
        "0: Off",
        "1: Cascade0 (Direct)",
        "2: ScatterMip 1",
        "3: ScatterMip 2",
        "4: ScatterMip 3",
        "5: SDF + Emissive",
        "6: BlockLight",
        "7: WorldData",
        "8: Material Albedo",
        "9: Emitters",
    };

    private static string GetEnumLabel(int rowIdx, int val)
    {
        return rowIdx switch
        {
            ToneMappingRow => Math.Clamp(val, 0, 3) switch
            {
                0 => Tr("UI.Enums.ToneMap.0", ToneMapNames[0]),
                1 => Tr("UI.Enums.ToneMap.1", ToneMapNames[1]),
                2 => Tr("UI.Enums.ToneMap.2", ToneMapNames[2]),
                _ => Tr("UI.Enums.ToneMap.3", ToneMapNames[3]),
            },
            BilinearFixRow => Math.Clamp(val, 0, 4) switch
            {
                0 => Tr("UI.Enums.MergeFix.0", MergeFixNames[0]),
                1 => Tr("UI.Enums.MergeFix.1", MergeFixNames[1]),
                2 => Tr("UI.Enums.MergeFix.2", MergeFixNames[2]),
                3 => Tr("UI.Enums.MergeFix.3", MergeFixNames[3]),
                _ => Tr("UI.Enums.MergeFix.4", MergeFixNames[4]),
            },
            RelightViewRow => (val >= 0 && val < RelightDbgNames.Length) ? Tr($"UI.Enums.RelightDbg.{val}", RelightDbgNames[val]) : val.ToString(),
            DebugThumbnailRow => (val >= 0 && val < DebugViewNames.Length) ? Tr($"UI.Enums.DebugView.{val}", DebugViewNames[val]) : val.ToString(),
            RtManagementRow => Math.Clamp(val, 0, 2) switch
            {
                0 => Tr("UI.Enums.RtMode.0", RtModeNames[0]),
                1 => Tr("UI.Enums.RtMode.1", RtModeNames[1]),
                _ => Tr("UI.Enums.RtMode.2", RtModeNames[2]),
            },
            FilterBgLocalGiRow => Math.Clamp(val, 0, 2) switch
            {
                0 => Tr("UI.Enums.FilterBgLocalGi.0", FilterBgNames[0]),
                1 => Tr("UI.Enums.FilterBgLocalGi.1", FilterBgNames[1]),
                _ => Tr("UI.Enums.FilterBgLocalGi.2", FilterBgNames[2]),
            },
            RefRaymarchRow => Math.Clamp(val, 0, 4) switch
            {
                0 => Tr("UI.Enums.RefRaymarch.0", RefRaymarchNames[0]),
                1 => Tr("UI.Enums.RefRaymarch.1", RefRaymarchNames[1]),
                2 => Tr("UI.Enums.RefRaymarch.2", RefRaymarchNames[2]),
                3 => Tr("UI.Enums.RefRaymarch.3", RefRaymarchNames[3]),
                _ => Tr("UI.Enums.RefRaymarch.4", RefRaymarchNames[4]),
            },
            CascadeAmortModeRow => Math.Clamp(val, 0, 2) switch
            {
                0 => Tr("UI.Enums.CascadeAmort.0", CascadeAmortModeNames[0]),
                1 => Tr("UI.Enums.CascadeAmort.1", CascadeAmortModeNames[1]),
                _ => Tr("UI.Enums.CascadeAmort.2", CascadeAmortModeNames[2]),
            },
            CascadeAmortPeriodRow => Math.Clamp(val, 0, 3) switch
            {
                0 => Tr("UI.Enums.CascadeAmortPeriod.0", CascadeAmortPeriodNames[0]),
                1 => Tr("UI.Enums.CascadeAmortPeriod.1", CascadeAmortPeriodNames[1]),
                2 => Tr("UI.Enums.CascadeAmortPeriod.2", CascadeAmortPeriodNames[2]),
                _ => Tr("UI.Enums.CascadeAmortPeriod.3", CascadeAmortPeriodNames[3]),
            },
            AmortAuxPassesRow => Math.Clamp(val, 0, 2) switch
            {
                0 => Tr("UI.Enums.AmortAuxPasses.0", AmortAuxPassesNames[0]),
                1 => Tr("UI.Enums.AmortAuxPasses.1", AmortAuxPassesNames[1]),
                _ => Tr("UI.Enums.AmortAuxPasses.2", AmortAuxPassesNames[2]),
            },
            _ => (Rows[rowIdx].EnumLabels != null && val >= 0 && val < Rows[rowIdx].EnumLabels.Length)
                ? (val == 0 ? Tr("UI.Common.Off", Rows[rowIdx].EnumLabels[0]) : Tr("UI.Common.On", Rows[rowIdx].EnumLabels[1]))
                : val.ToString()
        };
    }

    // Order MUST strictly match SpikeGpu.ApplySettings (indices 0..18).
    internal static readonly Row[] Rows =
    {
        // [0..2] Performance & Hierarchy (Tab 3)
        new("CascadeCount",          "Cascade count",          4f,   10f,  1f,    false, 3, "Number of radiance cascade levels (locked when Auto Hierarchy is active)", isAdvanced: true),
        new("CascadeInterval",       "Cascade interval",       0.5f, 4f,   0.25f, false, 3, "Base ray step distance for cascade 0 (locked when Auto Hierarchy is active)", isAdvanced: true),
        new("Precision",             "Precision (px^2/block)", 1f,   8f,   1f,    false, 3, "GI resolution in px^2 per block (1/4/9/16/25/49/64)"),

        // [3..6] Visual & Tone (Tab 0)
        new("Exposure",               "Exposure",               0.3f, 2.5f, 0.05f, false, 0, "Overall scene exposure multiplier (1.00 = canonical reference)"),
        new("ToneMapping",            "Tone mapping",           0f,   3f,   1f,    false, 0, "Highlight rolloff and tone curve ('Terraria Natural' preserves 1:1 sprite colors)", ToneMapNames),
        new("Bloom",                  "Bloom",                  0f,   1.5f, 0.05f, false, 0, "Glow halo intensity around bright emitters (lava, torches, light swords)"),
        new("LightScale",             "Light scale",            0.2f, 3.0f, 0.05f, false, 0, "Master light intensity multiplier for all emitters (1.00 = default)"),

        // [7..9] Global Scattering & Occlusion (Tab 1)
        new("BlockAbsorption",        "Block absorption",       0f,   2.0f, 0.05f, false, 1, "Light absorption strength of solid tiles (1.00 = default)"),
        new("BlockExtinction",        "Block extinction",       0f,   1.0f, 0.02f, false, 1, "Deep-underground light cutoff threshold to eliminate subterranean light leaks", isAdvanced: true),
        new("ScatterSSS",             "Scatter (SSS)",          0f,   2.0f, 0.05f, false, 1, "Subsurface scattering radius through thin and translucent materials"),

        // [10..16] Features & Bounce (split across Tabs 0, 1, 3)
        new("TemporalResolve",        "Temporal Denoising (TAA)",0f,  1f,   1f,    true,  3, "Smooths lighting using history frames to eliminate noise and flickering (recommended)"),
        new("BlockLight",             "Block light",            0f,   1f,   1f,    true,  2, "Smooth diffusion of vanilla block light across corners and tiles"),
        new("SunSkyLight",            "Sun / sky light",        0f,   1f,   1f,    true,  1, "Injects directional sunlight and sky dome light into the world"),
        new("DiffuseBounce",          "Diffuse bounce",         0f,   0.30f,0.01f, false, 0, "Secondary bounce color bleeding strength (0 = off, 0.12 = recommended)"),
        new("BilinearFix",            "Cascade merge fix",      0f,   4f,   1f,    false, 3, "Cascade merge reprojection: Off (fastest), Bilinear 4x (eliminates corner leaks & ringing), Interlaced 1x, Nearest 1x, or TileClamp 1x", MergeFixNames, isAdvanced: true),
        // [15] Reserved ABI slot (removed SurfaceSpecular; tab = -1 keeps indices 16..54 intact)
        new("DirtySkipJFA",           "Dirty-skip JFA",         0f,   1f,   1f,    true,  3, "Reuses distance data when tiles and player are static to reduce GPU load", isAdvanced: true),

        // [17..18] Diagnostics (Tab 3: Perf & Debug)
        new("RelightView",            "Relight view",           0f,   16f,  1f,    false, 3, "Full-screen diagnostic view for G-Buffer and intermediate lighting passes", RelightDbgNames),
        new("DebugThumbnail",         "Corner PiP monitor",     0f,   9f,   1f,    false, 3, "Corner picture-in-picture preview for intermediate buffer passes", DebugViewNames),

        // [19+] appended after original contract
        new("GiEnabled",              "GI enabled",             0f,   1f,   1f,    true,  3, "Master GI switch. Turning off falls back to unmodded vanilla lighting", OnOffNames),
        // [20] Reserved ABI slot (removed BgDeTint; tab = -1 keeps indices 21..54 intact)

        // [21..26] Photometric Bridge Switches
        new("SourceSoftCompress",     "Source soft-compress",   0f,   1f,   1f,    true,  1, "Compresses extremely bright lights to prevent blown-out white areas", isAdvanced: true),
        new("EmitterSelfSat",         "Emitter self-sat",       0f,   1f,   1f,    true,  1, "Limits multi-tile large light emitters from over-brightening themselves", isAdvanced: true),
        new("MultiLightSoftCap",      "Multi-light soft cap",   0f,   1f,   1f,    true,  1, "Soft maximum brightness ceiling for rooms crowded with multiple torches", isAdvanced: true),
        new("ConservativeFusion",     "Conservative fusion",    0f,   1f,   1f,    true,  0, "Merges direct, block, and scattered light conservatively to prevent over-exposure", isAdvanced: true),
        new("CoreSelfGlowLerp",       "Core self-glow lerp",    0f,   1f,   1f,    true,  0, "Prevents light emitters from washing out their own sprite texture details", isAdvanced: true),
        // [26] Reserved ABI slot (removed AdditiveLight; tab = -1 keeps indices 27..68 intact)

        // [27..30] Photometric Coefficients
        new("SourceScale",            "Source scale",           0.2f, 3.0f, 0.05f, false, 1, "Global multiplier on raw vanilla light emitter brightness (1.00 = default)"),
        new("SourceKnee",             "Source knee",            0.10f,1.50f,0.05f, false, 1, "Threshold below which dim light sources and glows are kept uncompressed", isAdvanced: true),
        new("SourceShoulder",         "Source shoulder",        0.20f,2.00f,0.05f, false, 1, "Transition range for smoothing bright lights into the compression zone", isAdvanced: true),
        new("SourceSaturation",       "Source saturation",      0.20f,2.00f,0.05f, false, 1, "Color saturation multiplier for colored light emitters"),

        // [31] Managed RT Dispatcher
        new("RtManagement",           "Composite mode",         0f,   2f,   1f,    false, 3, "World layer composition strategy: Vanilla (staggered 15Hz) / Force Redraw (sync) / Incremental (on-demand + strip scroll, fastest)", RtModeNames),

        // [32] Auto Hierarchy Solver
        new("AutoHierarchy",          "Auto hierarchy",         0f,   1f,   1f,    true,  3, "Automatically solves optimal cascade count and ray step for your resolution and zoom", OnOffNames),

        // [33] Off-Screen Light Margin
        new("LightMargin",            "Light margin (tiles)",   12f,  48f,  2f,    false, 3, "Off-screen lighting simulation border (12 = fastest, 20 = recommended, 28 = wide)"),

        // [34] World-RT pass cadence
        new("RtRefresh",              "RT refresh (frames)",    1f,   8f,   1f,    false, 3, "Minimum frame gap between non-static world redraws in Force Redraw or Incremental Draw (default 4; frame-based, so a higher frame rate refreshes sooner)", isAdvanced: true),

        // [32] Native D3D11 strip scrolling (graduated from [Exp]; FreezeWorldRenders & StickyLayerRefresh retired)
        new("ScrollWorldRts",         "Tile strip scroll",      0f,   1f,   1f,    true,  3, "Active in Incremental / Force Redraw: shifts existing world pixels and repaints only newly exposed strips (on by default; disable if a modded tile glitches)", OnOffNames, isAdvanced: true),

        // [38] Sky & sun takeover master switch. Deliberately next to the GI master switch in
        // the same tab: the two are the only rows here that decide whether a whole subsystem
        // exists this frame, rather than tuning a pass. Mirrors SkySettings.Enabled (see
        // SyncSkyRow/ApplySkyRow) because the sky window owns the same switch.
        new("SkyEnabled",             "Sky takeover",           0f,   1f,   1f,    true,  3, "Master sky switch. Off = vanilla sky, sun and light tints", OnOffNames),

        // [39] Solid block light blocking mode (keeps internal LocKey "SolidAnalytic" for quality.json compatibility):
        // On  = opaque solid blocks (effAbs >= 0.60: dirt/stone/wood/brick/ore) immediately cut off light with zero tunneling.
        // Off = legacy stepwise Beer-Lambert penetration through solid blocks.
        // Semi-transparent media (rain/water/leaves/platforms) always march stepwise safely in both modes.
        new("SolidAnalytic",          "Opaque solid cutoff",    0f,   1f,   1f,    true,  3, "Solid block light blocking: On = opaque blocks (wood/stone/dirt/brick) cut off light immediately with zero wall tunneling. Off = legacy stepwise Beer-Lambert penetration through solid blocks. Semi-transparent media (rain/water/leaves) always march stepwise safely", OnOffNames),

        // [40..41] The other two halves of the RC march budget. Both are pure cost/quality
        // trades on texture reads, and both are only safe together with Solid analytic.
        new("SkyTaps",                "Sky window taps",        1f,   3f,   1f,    false, 3, "Sky-visibility taps per unoccluded ray segment. 3 = smooth courtyards and wall holes, 1 = fastest (one scattered full-res G-buffer read instead of three)", isAdvanced: true),
        new("MarchCapScale",          "March steps scale",      0.1f, 1f,   0.05f, false, 3, "Multiplier on the per-cascade ray step cap. 1.00 = shipped. Lower = faster, far cascades are already truncated at 1.00", isAdvanced: true),

        // [43..45] 2.5D Z-slab sky window (Telescoping Z-Slab Sky Escape). These only
        // redistribute sky light between cascade intervals - the telescope still sums to 1.0
        // for an unobstructed ray - so they tune depth and penumbra, never exposure.
        new("SkyEscapeDepth",         "Sky escape depth",       0.5f, 24f,  0.1f,  false, 1, "Escape depth D of the diffuse sky dome, in tiles: the sky share of a probe is 1-exp(-distance/D). Smaller = sky light penetrates narrow courtyards further (tighter, brighter corner AO). Larger = only wide openings light up", isAdvanced: true),
        new("SunEscapeDepth",         "Sun escape depth",       2f,   48f,  0.5f,  false, 1, "How far the directional sun beam reaches, in tiles. Higher = longer crisp beam shadows under overhangs and cliffs", isAdvanced: true),
        new("SkyWindowGain",          "Skylight transmission",  0f,   1f,   0.05f, false, 1, "Transmission of the open-sky window sample. 1.00 = shipped. Lower = openings read as tinted glass or grating", isAdvanced: true),

        // [46] Global post-processing bloom master switch (Tab 0)
        new("BloomEnabled",           "Global bloom",           0f,   1f,   1f,    true,  0, "Global post-processing HDR bloom (on by default; turn off if another post-processing mod provides bloom)", OnOffNames),

        // [47] Reserved ABI slot (removed AutoPrecision; replaced by Quality/Balanced/Speed tiers)

        // [48] GI-driven block & canopy rim light (Tab 0, Basic)
        new("RimLight",               "Block rim light",        0f,   2.0f, 0.05f, false, 0, "GI-driven edge rim lighting on exposed solid blocks and tree canopies (0 = off)"),

        // [49] Isolate distant sky/parallax backgrounds from foreground light and block AO (Tab 0, Basic)
        new("FilterBgLocalGi",        "Isolate distant BG",     0f,   2f,   1f,    false, 0, "Stops foreground lights and near-block AO from projecting onto distant backgrounds (gbLayer 0): Above Horizon keeps underground cavern BG GI, All isolates everywhere, Off disables", FilterBgNames),

        // [43..46] Separate Volumetric Fog & Tyndall Shafts Pass (Tab 0, Basic)
        new("FogStrength",            "Volumetric fog",         0f,   1f,   0.05f, false, 0, "Separate participating-media fog pass strength (0 = off; dragging switches Auto fog to Manual)"),
        new("FogTyndall",             "Tyndall shafts",         0f,   2f,   0.05f, false, 0, "Intensity of directional sun/moon God Rays and GI volumetric light cones (dragging switches Auto fog to Manual)"),
        new("AutoFog",                "Auto fog (Dynamic)",     0f,   1f,   1f,    true,  0, "Automatically couples fog strength, density, depth, and Tyndall shafts to weather humidity, aerosol load, and biomes", OnOffNames),
        new("FogFinalScale",          "Fog & Tyndall scale",    0f,   2.0f, 0.05f, false, 0, "Final intensity multiplier for volumetric fog and Tyndall shafts (works with Auto fog; 0 = off, 1.00 = default)"),

        // [53] Cloud directional Reshade toggle (Tab 3, Basic; mirrors SkySettings.CloudReshadeEnabled)
        new("CloudTakeover",          "Cloud takeover",         0f,   1f,   1f,    true,  3, "Directional pixel-art Reshade for vanilla clouds and overcast cloud banks. Off = vanilla clouds", OnOffNames),

        // [49] CPU-detected indoor glass & stained-glass window ambient light (Tab 0, Basic; 0 = off)
        new("WindowLightGain",        "Window ambient light",   0f,   2.0f, 0.05f, false, 0, "CPU-detected sky light radiating indoors through glass and stained-glass windows (0 = off)"),

        // [49..56] BlockLight vs GI live calibration sliders (Tab 2: Tile Light)
        new("BlockLightEmitScale",    "Emitter inject",         0f,   1.5f, 0.05f, false, 2, "How much direct self-emission (torches, AddLight, lantern) seeds into BlockLight. 0.00 = diffuse Cascade 0 only"),
        new("BlockLightMipMix",       "Scatter mix",            0f,   1.0f, 0.05f, false, 2, "Fraction of ScatterMip1 blended into BlockLight's GI seed (0.00 = pure Cascade 0, 0.30 = default)"),
        new("BlockLightAirSpread",    "Air diffusion",          0f,   1.5f, 0.05f, false, 2, "How freely BlockLight diffuses through open air tiles. 0.00 = zero sideways air spread into shadows (solid intake only)"),
        new("BlockLightPersistence",  "Temporal hold",          0f,   1.0f, 0.05f, false, 2, "Cross-frame persistence of BlockLight (0.00 = 1-frame 4-hop relaxation only, 1.00 = default multi-frame flood)"),
        new("BlockLightGain",         "Intensity",              0f,   1.5f, 0.05f, false, 2, "Master multiplier on CornerLight during Relight and FogVolume composition (0.00 = pure GI)"),
        new("BlockLightAirWallMask",  "Air & Walls",            0f,   1.0f, 0.05f, false, 2, "CornerLight weight on open air, parallax backgrounds, background walls, and fog (0.00 = pure RC GI)"),
        new("BlockLightDecoEntMask",  "Deco & Entities",        0f,   1.0f, 0.05f, false, 2, "CornerLight weight on non-solid tiles (trees, furniture, platforms), liquids, and entities (0.00 = pure RC GI)"),
        new("BlockLightSolidSurfMask","Solid surface",          0f,   1.0f, 0.05f, false, 2, "CornerLight weight on exterior solid block faces near air; deep cores always keep full BlockLight (0.00 = GI surfaces + BL interiors)"),

        // [64] Sub-tile static emitter extraction (Tab 1, Basic; default ON)
        new("SubTileEmitters",        "Sub-tile emitters",      0f,   1f,   1f,    true,  1, "Extracts pixel-exact glowing regions from partially lit tiles (mushroom grass, glowing moss, hellstone veins, torches) instead of whole-tile light blobs", OnOffNames),

        // [65] Cone-matched RC air-emitter sampling + pure-occluder JFA (Tab 3, Advanced; default ON)
        new("ConeEmit",               "Cone-matched RC",        0f,   1f,   1f,    true,  3, "Decouples air emitters from occluder JFA and integrates them via tangential Mip-0 cone filtering and linear cross-fade, reducing starburst spokes and cascade ringing", OnOffNames, isAdvanced: true),

        // [66] Full-diagonal RC reach (removes 112-tile cap, up to ~4x growth; enables near-wall smooth SDF under ConeEmit) (Tab 3, Advanced; default OFF)
        new("Classic4xCascades",      "Full-diagonal RC reach", 0f,   1f,   1f,    true,  3, "Removes the 112-tile reach cap and uses a compact base interval with steeper growth (up to ~4x) to cover the full GI diagonal (also enables near-wall bilinear SDF when Cone-matched RC is on)", OnOffNames, isAdvanced: true),

        // [67] Flux-conserving visibility-masked sub-pixel emission prefilter + Catmull-Rom Cascade0 readout (Tab 3, Advanced; default ON)
        new("SubpixelEmitFilter",     "Sub-pixel RC filter",    0f,   1f,   1f,    true,  3, "Eliminates sub-texel brightness pulsing and stair-stepping on small moving/swaying emitters via LDS area-integrated visibility-renormalized Gaussian prefiltering + 5-tap Catmull-Rom Cascade 0 readout", OnOffNames, isAdvanced: true),

        // [61] BlockLight solid block diffusion (Tab 2: Tile Light)
        new("BlockLightSolidSpread",  "Solid diffusion",        0f,   1.5f, 0.05f, false, 2, "How freely BlockLight diffuses through solid tiles. 0.00 = zero inward penetration past surface (surface intake only)"),

        // [69] Water scattering & refracted caustics (Tab 0, Basic; default ON)
        new("WaterCaustics",          "Water scattering",       0f,   1f,   1f,    true,  0, "Enables world-locked refracted caustic ripples, underwater volumetric scattering, and seabed projection on water and shimmer", OnOffNames),

        // [70] Option A2: 2-pass stream-compacted Adaptive Bilinear 4x (Tab 3, Advanced; default ON)
        new("AdaptiveBilinear4x",     "Adaptive Bilinear 4x",   0f,   1f,   1f,    true,  3, "In Bilinear 4x mode (c1+), Pass 1 resolves uniform parent probes in 1 exact ray and stream-compacts disagreeing edge pixels into a 100%-occupied indirect 4-ray Pass 2 (zero warp lockstep)", OnOffNames, isAdvanced: true),

        // [67] Adaptive cone-width air-emitter integration step (Tab 3, Advanced; default ON)
        new("AdaptiveConeStep",       "Adaptive cone step",     0f,   1f,   1f,    true,  3, "Scales Cone-matched RC air-emitter march step with cascade level & cone width (clamped to occluder SDF) to cut oversampling on long beams like Last Prism", OnOffNames, isAdvanced: true),

        // [68] Nearest-3 exact barycentric reprojection (Tab 3, Advanced; default ON)
        new("Barycentric3x",          "Barycentric 3-ray",      0f,   1f,   1f,    true,  3, "Replaces 4-corner bilinear reprojection with exact nearest-3 linear barycentric interpolation (drops the 1/16 farthest diagonal probe; cuts 25% of reprojection rays with ~54 dB fidelity and zero heuristics)", OnOffNames, isAdvanced: true),

        // [69] Geometric SDF ray-tube clearance in Adaptive Pass 1 (Tab 3, Advanced; default ON)
        new("SdfTubeClearance",       "SDF ray-tube clearance", 0f,   1f,   1f,    true,  3, "In Adaptive Pass 1, accepts 1-ray merge whenever the full 3/4-ray reprojection pyramid stays clear of solid walls in the SDF (zero heuristic thresholds, eliminates Last Prism open-air Pass-2 spikes without wall leaking)", OnOffNames, isAdvanced: true),

        // [70] Non-RC brute-force stratified ray-march reference (Tab 3, Advanced; transient, never saved to quality.json)
        new("RefRaymarch",            "[Test] Non-RC Ref",      0f,   4f,   1f,    false, 3, "Diagnostic ground-truth mode: replaces Radiance Cascades with a brute-force stratified ray-marching integrator (0=Off/RC, 64..1024 spp; very heavy, transient and never saved)", RefRaymarchNames, isAdvanced: true),

        // [69..70] Adaptive Cascade Multi-Frame Amortization (Tab 3, Advanced)
        new("CascadeAmortMode",       "Multi-frame cascades",   0f,   2f,   1f,    false, 3, "Splits far cascades into K contiguous buckets refreshed round-robin while K-frame refresh travel stays inside remaining off-screen margin: Off / Near Full-Rate (keeps c0 every frame) / Adaptive Full (also amortizes c0 and temporal resolve when strictly stationary)", CascadeAmortModeNames, isAdvanced: true),
        new("CascadeAmortMargin",     "Amort margin budget",    0.10f,1.00f,0.05f, false, 3, "Max fraction of usable leading-edge GI margin (LightMargin - drift - guard) allowed per K-frame refresh cycle; exceeding it falls back to full cascades", isAdvanced: true),

        // [71..72] Multi-light soft cap (Stage 3b) curve tuning (Tab 1, Advanced)
        new("MultiLightKnee",         "Multi-light knee",       0.10f,2.50f,0.05f, false, 1, "Irradiance threshold (Td) where Multi-light soft cap starts compressing Cascade 0. Lower = activates on dimmer rooms too (1.15 = default)", isAdvanced: true),
        new("MultiLightShoulder",     "Multi-light shoulder",   0.10f,3.00f,0.05f, false, 1, "Excess headroom above the knee before soft saturation; asymptotic ceiling is Knee + Shoulder (1.05 = default -> 2.20 Td ceiling)", isAdvanced: true),

        // [73..74] Multi-frame cascade amortization clock and auxiliary-pass amortization (Tab 3, Advanced)
        new("CascadeAmortPeriod",     "Amort refresh period",   0f,   3f,   1f,    false, 3, "Far-cascade refresh period: 0 = Auto (~30 Hz far refresh: 2 frames at 60fps, 3 at 90fps, 4 at 120+fps), 1 = 2 frames, 2 = 3 frames, 3 = 4 frames", CascadeAmortPeriodNames, isAdvanced: true),
        new("AmortAuxPasses",         "Amortize aux passes",    0f,   2f,   1f,    false, 3, "Reuses JFA/SDF, scatter mips + bloom, BlockLight and fog volume on the K-frame phase clock once their inputs are unchanged: 0 = Off, 1 = Balanced, 2 = Max (120fps)", AmortAuxPassesNames, isAdvanced: true),
    };

    // Normalized defaults:
    // ToneMap = 0 (Terraria Natural), Exposure = 1.0, LightScale = 1.0 (1 Td reference illuminance),
    // Absorption = 1.00 (canonical per-tile optical depth sigma_t), BlockExtinction = 0.25,
    // DiffuseBounce = 0.12 (safe natural GI), PbrSpecular = 0 (off by default to keep pixel art crisp).
    internal static readonly float[] Values =
    {
        7f, // [0]  Cascade count
        1.0f, // [1]  Cascade interval
        4f, // [2]  Precision (4 = 16 px^2/block, Balanced default)
        1.00f, // [3]  Exposure (1.00 = canonical 1 Td reference)
        0f, // [4]  Tone map (0 = Terraria Natural)
        0.15f, // [5]  Bloom
        1.00f, // [6]  Light scale (1.00 = canonical 1 Td reference)
        1.00f, // [7]  Block absorption (1.00 = canonical sigma_t in 1/tile)
        0.25f, // [8]  Block extinction (0.25 = natural deep-core cutoff)
        0.65f, // [9]  Scatter (SSS)
        1f, // [10] Temporal resolve
        1f, // [11] Block light
        1f, // [12] Sun / sky light
        0.12f, // [13] Diffuse bounce scale (0.00 .. 0.30)
        0f, // [14] Cascade merge fix (0 = Off, 1 = Bilinear 4x, 2 = Interlaced 1x, 3 = Nearest 1x, 4 = TileClamp 1x)
        1f, // [15] Dirty-skip JFA
        0f, // [16] Relight debug
        0f, // [17] Corner PiP debug view
        1f, // [18] GI enabled (0 = vanilla fallback, see LightingSystem.OnChanged)
        1f, // [19] Source soft-compress (Stage 1)
        1f, // [20] Emitter self-sat (Stage 3a, tile emitters only)
        1f, // [21] Multi-light soft cap (Stage 3b)
        1f, // [22] Conservative fusion (Stage 4)
        1f, // [23] Core self-glow lerp (Stage 5)
        1.00f, // [24] Source scale (1.00 = vanilla 1:1 input)
        0.50f, // [25] Source knee (0.50 = linear toe threshold)
        0.85f, // [26] Source shoulder (0.85 = sub-linear shoulder span)
        1.00f, // [27] Source saturation (1.00 = standard authentic saturation)
        2f, // [28] RT management (2 = Incremental on-demand + strip scroll)
        1f, // [29] Auto hierarchy (1 = ON, foolproof auto-tuning)
        20f, // [30] Light margin (tiles) (20 = default; 12 = vanilla, 28 = high preset)
        4f, // [31] RT refresh (frames between non-static world passes; 4 = vanilla cadence)
        1f, // [32] Tile strip scroll (native D3D11 dirty-strip repair; ON by default)
        1f, // [33] Sky takeover master switch (mirror of SkySettings.Enabled)
        1f, // [34] Solid analytic (1 = B/analytic, 0 = A/stepwise; see RcCascade.hlsl)
        3f, // [35] Sky window taps per ray segment (3 = smooth, 1 = fastest)
        1f, // [36] March step-cap scale (1.00 = shipped curve)
        2.8f, // [37] Sky escape depth (tiles) - diffuse sky dome
        12f, // [38] Sun escape depth (tiles) - directional beam
        1f, // [39] Skylight window transmission (1.00 = shipped)
        1f, // [40] Global post-processing bloom master switch (1 = ON by default)
        0.65f, // [41] Block rim light strength (0 = off, 0.65 = natural GI rim)
        1f, // [42] Isolate distant BG from foreground local light (1 = ON by default)
        0.55f, // [43] Volumetric fog pass strength
        1.00f, // [44] Tyndall shafts intensity
        1f, // [45] Auto fog (Dynamic humidity/aerosol/biome coupling)
        1.00f, // [46] Fog / Tyndall final intensity multiplier
        1f, // [47] Cloud takeover (mirror of SkySettings.CloudReshadeEnabled)
        1.00f, // [48] CPU glass window ambient light (0 = off, 1.00 = natural indoor window glow)
        0.00f, // [49] BL emitter inject (0.00 = default diffuse Cascade 0 only)
        0.30f, // [50] BL scatter mix (0.30 = default; 0 = pure Cascade 0 seed)
        0.85f, // [51] BL air diffusion (0.85 = default; 0 = no sideways air bleed)
        1.00f, // [52] BL temporal hold (1.00 = default 0.86/0.90 persistence)
        1.00f, // [53] BL intensity (1.00 = default; 0 = pure GI)
        1.00f, // [54] BL mask: Air & Walls (1.00 = default; 0 = pure GI)
        1.00f, // [55] BL mask: Deco & Entities (1.00 = default; 0 = pure GI)
        1.00f, // [56] BL mask: Solid surface (1.00 = default; 0 = GI surfaces + BL deep cores)
        1f, // [57] Sub-tile static emitter extraction (1 = ON, 0 = legacy whole-tile blobs)
        1f, // [58] Cone-matched RC air-emitter sampling + pure-occluder JFA (1 = ON, 0 = legacy)
        0f, // [59] Classic ~4x cascade growth (full GI diagonal reach) + smooth bilinear SDF (0 = OFF by default)
        1f, // [60] Sub-pixel bandlimited flux-conserving emit prefilter + Catmull-Rom Cascade0 readout (1 = ON, 0 = legacy)
        0.80f, // [61] BL solid diffusion (0.80 = default; 0 = zero inward solid penetration)
        1f, // [62] Water scattering & caustics (1 = ON by default, 0 = off)
        0f, // [63] Adaptive Bilinear 4x (Option A2: 2-pass indirect compacted 1x/4x Bilinear Fix; OFF for Quality/Balanced, ON for Speed/UltraSpeed)
        1f, // [64] Adaptive cone-width air-emitter march step (1 = ON by default, 0 = fixed nearFloor)
        1f, // [65] Nearest-3 exact barycentric reprojection (1 = ON by default, 0 = classic 4-ray bilinear)
        1f, // [66] Geometric SDF ray-tube clearance in Pass 1 (1 = ON by default, 0 = brightness-diff only)
        0f, // [67] Transient non-RC brute-force raymarch reference (0=Off, 1=64, 2=256, 3=512, 4=1024 spp)
        0f, // [68] Adaptive cascade multi-frame amortization mode (0=Off, 1=Near Full-Rate, 2=Adaptive Full)
        0.50f, // [69] Adaptive cascade multi-frame amortization margin budget (fraction of remaining off-screen margin)
        1.15f, // [70] Multi-light soft cap knee threshold (Td)
        1.05f, // [71] Multi-light soft cap shoulder span (Td; asymptote = knee + shoulder)
        0f, // [72] Far-cascade refresh period (0 = Auto ~30Hz)
        0f, // [73] Auxiliary-pass amortization (0 = Off)
    };

    static QualityPanel()
    {
        GpuAutoConfig.ApplyFirstRunDefaults();
        // The Sky / cloud / fog / Tyndall / auto-fog rows are external mirrors owned by SkySettings
        // (sky_settings.json); ConfigIdx names them, the numbers are not repeated here.
        SyncSkyRow();
        SyncCloudRow();
        SyncFogRows();
        // A/B harness: RC_SOLID_ANALYTIC=0 starts the session on the stepwise (A) path, so the
        // two versions can be measured from one build without editing this table. The other
        // rows take their aggressive value the same way (RC_SKYTAPS / RC_AIRSTEP / RC_MARCHCAP).
        // A/B harness: RC_PERF_TIER applies a performance preset first, then individual env vars override it.
        if (int.TryParse(Environment.GetEnvironmentVariable("RC_PERF_TIER"), out int perfTierEnv))
            ConfigPresets.Apply(Math.Clamp(perfTierEnv, 0, ConfigPresets.TierCount - 1), Values);
        if (int.TryParse(Environment.GetEnvironmentVariable("RC_PRECISION"), out int precEnv))
            Values[PrecisionRow] = SnapPrecision(precEnv);
        if (float.TryParse(Environment.GetEnvironmentVariable("RC_INTERVAL"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float intEnv))
            Values[CascadeIntervalRow] = Math.Clamp(intEnv, 0.5f, 4.0f);
        if (Environment.GetEnvironmentVariable("RC_SUBPIXEL") is string subpixEnv)
            Values[SubpixelEmitFilterRow] = subpixEnv == "0" ? 0f : 1f;
        if (Environment.GetEnvironmentVariable("RC_SOLID_ANALYTIC") == "0") Values[SolidAnalyticRow] = 0f;
        if (Environment.GetEnvironmentVariable("RC_SUBTILE_EMIT") == "0") Values[SubTileEmittersRow] = 0f;
        if (int.TryParse(Environment.GetEnvironmentVariable("RC_SKYTAPS"), out int skyTaps))
            Values[SkyTapsRow] = Math.Clamp(skyTaps, 1, 3);
        if (float.TryParse(Environment.GetEnvironmentVariable("RC_MARCHCAP"), out float cap))
            Values[MarchCapScaleRow] = Math.Clamp(cap, 0.1f, 1f);
        if (Environment.GetEnvironmentVariable("RC_BILINEAR") is string bilinEnv)
            Values[BilinearFixRow] = bilinEnv == "0" ? 0f : 1f;
        if (float.TryParse(Environment.GetEnvironmentVariable("RC_SKYDEPTH"), out float skyD))
            Values[SkyEscapeDepthRow] = Math.Clamp(skyD, 0.5f, 24f);
        if (float.TryParse(Environment.GetEnvironmentVariable("RC_SUNDEPTH"), out float sunD))
            Values[SunEscapeDepthRow] = Math.Clamp(sunD, 2f, 48f);
        if (Environment.GetEnvironmentVariable("RC_WATER_CAUSTICS") == "0") Values[WaterCausticsRow] = 0f;
        if (Environment.GetEnvironmentVariable("RC_ADAPTIVE_BILIN") is string adaptBilinEnv)
            Values[AdaptiveBilinear4xRow] = adaptBilinEnv == "0" ? 0f : 1f;
        if (Environment.GetEnvironmentVariable("RC_ADAPTIVE_CONESTEP") is string adaptConeEnv)
            Values[AdaptiveConeStepRow] = adaptConeEnv == "0" ? 0f : 1f;
        if (Environment.GetEnvironmentVariable("RC_CONE_EMIT") is string coneEmitEnv)
            Values[ConeEmitRow] = coneEmitEnv == "0" ? 0f : 1f;
        if (Environment.GetEnvironmentVariable("RC_BARY3") is string bary3Env)
            Values[Barycentric3xRow] = bary3Env == "0" ? 0f : 1f;
        if (Environment.GetEnvironmentVariable("RC_SDF_TUBE") is string sdfTubeEnv)
            Values[SdfTubeClearanceRow] = sdfTubeEnv == "0" ? 0f : 1f;
        if (int.TryParse(Environment.GetEnvironmentVariable("RC_REF_RAYMARCH"), out int refSppEnv) && refSppEnv > 0)
        {
            Values[RefRaymarchRow] = refSppEnv <= 96 ? 1f : refSppEnv <= 320 ? 2f : refSppEnv <= 768 ? 3f : 4f;
        }
        if (int.TryParse(Environment.GetEnvironmentVariable("RC_CASCADE_AMORT"), out int amortEnv))
        {
            Values[CascadeAmortModeRow] = Math.Clamp(amortEnv, 0, 2);
        }
        if (float.TryParse(Environment.GetEnvironmentVariable("RC_AMORT_MARGIN"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float amortMarginEnv))
        {
            Values[CascadeAmortMarginRow] = Math.Clamp(amortMarginEnv, 0.10f, 1.00f);
        }
        if (int.TryParse(Environment.GetEnvironmentVariable("RC_AMORT_PERIOD"), out int amortPeriodEnv))
        {
            // Raw frames -> enum index: 0 Auto, 2 -> 2 Frames, 3 -> 3 Frames, 4 -> 4 Frames.
            Values[CascadeAmortPeriodRow] = amortPeriodEnv switch
            {
                2 => 1f,
                3 => 2f,
                4 => 3f,
                1 => 1f,
                _ => 0f,
            };
        }
        if (int.TryParse(Environment.GetEnvironmentVariable("RC_AMORT_AUX"), out int amortAuxEnv))
        {
            Values[AmortAuxPassesRow] = Math.Clamp(amortAuxEnv, 0, 2);
        }
        // A/B harness for the RT-management ladder. These used to be reachable only through the
        // panel or quality.json, which makes an automated benchmark run impossible to script:
        // every pass/freeze/sticky combination needs a rebuild or a manual click. Values are
        // clamped to the exact ranges ApplySettings uses so an out-of-range env var cannot put
        // the array into a state the UI cannot represent.
        if (int.TryParse(Environment.GetEnvironmentVariable("RC_RT_MODE"), out int rtModeEnv))
            Values[RtManagementRow] = Math.Clamp(rtModeEnv, 0, 2);
        if (int.TryParse(Environment.GetEnvironmentVariable("RC_RT_REFRESH"), out int rtRefreshEnv))
            Values[RtRefreshRow] = Math.Clamp(rtRefreshEnv, 1, 8);
        if (int.TryParse(Environment.GetEnvironmentVariable("RC_RT_SCROLL"), out int rtScrollEnv))
            Values[ScrollWorldRtsRow] = rtScrollEnv != 0 ? 1f : 0f;

        WireRowRelations();
        ValidateRows();
    }

    /// <summary>
    /// Keeps the row table and the index constants in ConfigIdx.cs in lockstep. Runs once, from the
    /// static constructor, before anything reads <c>Values[]</c>.
    ///
    /// The row-to-index mapping is positional (Rows[i] is settings index i), so the only way it can
    /// break is an edit that adds, removes or moves a row without moving the matching constant in
    /// ConfigIdx.cs. Every row must also carry a LocKey now that the retired slots are gone: an
    /// empty one means the row is invisible to quality.json and to the localization checker.
    /// A duplicate LocKey is rejected too - quality.json would write one row twice and silently drop
    /// the other. Debug builds throw; release builds log, because a mistake in this table must not
    /// make the mod unloadable for a player.
    /// </summary>
    private static void ValidateRows()
    {
        if (Rows.Length != ConfigIdx.Count || Values.Length != ConfigIdx.Count)
        {
            RowTableBroken($"[rc] Rows={Rows.Length} Values={Values.Length} but ConfigIdx.Count is " +
                $"{ConfigIdx.Count}; ConfigIdx.cs, Rows[] and the Values initializer must be updated together");
            return;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < Rows.Length; i++)
        {
            if (string.IsNullOrEmpty(Rows[i].LocKey))
            {
                RowTableBroken($"[rc] row {i} has no LocKey; a row was inserted or removed without " +
                    "moving its index - quality.json and the tier presets would address the wrong row");
                return;
            }
            if (!seen.Add(Rows[i].LocKey))
            {
                RowTableBroken($"[rc] duplicate row LocKey '{Rows[i].LocKey}' - quality.json would " +
                    "save it twice and one of the two rows would never persist");
                return;
            }
        }
        // Verify every ConfigIdx row appears exactly once in TabSpecs so layout and ABI stay in lockstep.
        var covered = new bool[ConfigIdx.Count];
        for (int t = 0; t < TabSpecs.Length; t++)
        {
            void CheckSections(LayoutSection[] sections)
            {
                foreach (var sec in sections)
                {
                    foreach (var entry in sec.Entries)
                    {
                        if ((uint)entry.RowIdx >= (uint)ConfigIdx.Count)
                        {
                            RowTableBroken($"[rc] TabSpecs[{t}] references out-of-range row {entry.RowIdx}");
                            return;
                        }
                        if (covered[entry.RowIdx])
                        {
                            RowTableBroken($"[rc] TabSpecs duplicates row {entry.RowIdx} ({Rows[entry.RowIdx].LocKey})");
                            return;
                        }
                        covered[entry.RowIdx] = true;
                    }
                }
            }
            CheckSections(TabSpecs[t].BasicSections);
            CheckSections(TabSpecs[t].AdvancedSections);
        }
        for (int i = 0; i < covered.Length; i++)
        {
            if (!covered[i])
            {
                RowTableBroken($"[rc] row {i} ({Rows[i].LocKey}) is missing from TabSpecs");
                return;
            }
        }
    }

    private static void RowTableBroken(string message)
    {
#if DEBUG
        throw new InvalidOperationException(message);
#else
        // ValidateRows() runs from the static constructor, before the mod instance exists:
        // Gpu.Log still reaches the console there, Mod.Logger does not.
        Log.Warn(message);
#endif
    }

    // Cloned before static QualityPanel() runs LoadPersistedConfig() so Defaults holds factory + GPU-tier defaults.
    internal static readonly float[] Defaults = (float[])Values.Clone();

    private const int TabVisual = 0;
    private const int TabGlobal = 1;
    private const int TabTileLight = 2;
    private const int TabPerf = 3;
    private const int TabDiag = 4;
    private const int TabCount = 5;

    private readonly record struct LayoutEntry(int RowIdx, byte Indent = 0, Func<bool> ActiveWhen = null);
    private readonly record struct LayoutSection(string TitleKey, string TitleFallback, LayoutEntry[] Entries);
    private readonly record struct TabSpec(
        string NameKey, string NameFallback,
        LayoutSection[] BasicSections,
        LayoutSection[] AdvancedSections);

    private static bool RowOn(int idx) => Values[idx] > 0.5f;
    private static int RowInt(int idx) => (int)MathF.Round(Values[idx]);

    // Explicit UI presentation layout decoupled from ConfigIdx ABI indices:
    // Controls tab placement, section headings, parent-before-child ordering, indents, and live dimming.
    private static readonly TabSpec[] TabSpecs =
    [
        // Tab 0: Visual & Atmosphere
        new("UI.Tabs.Visual", "Visual",
            [
                new("UI.Sections.ColorExposure", "Color & Exposure", [
                    new(ExposureRow),
                    new(ToneMappingRow),
                    new(LightScaleRow),
                ]),
                new("UI.Sections.BloomDetail", "Bloom & Detail", [
                    new(BloomEnabledRow),
                    new(BloomRow, 1, () => RowOn(BloomEnabledRow)),
                    new(RimLightRow),
                    new(WaterCausticsRow),
                ]),
                new("UI.Sections.SkyFog", "Sky, Fog & Tyndall", [
                    new(SkyRow),
                    new(CloudRow),
                    new(AutoFogRow),
                    new(FogFinalScaleRow),
                    new(FogRow, 1),
                    new(TyndallRow, 1),
                ]),
            ],
            [
                new("UI.Sections.CompositeGuard", "Composite Protection", [
                    new(ConservativeFusionRow),
                    new(CoreSelfGlowLerpRow),
                ]),
            ]),

        // Tab 1: Global Illumination
        new("UI.Tabs.Global", "Global",
            [
                new("UI.Sections.GiPropagation", "Propagation & Material", [
                    new(DiffuseBounceRow),
                    new(ScatterSSSRow),
                    new(BlockAbsorptionRow),
                    new(SolidAnalyticRow),
                    new(FilterBgLocalGiRow),
                ]),
                new("UI.Sections.SunSky", "Sun & Sky", [
                    new(SunSkyLightRow),
                    new(WindowLightRow, 1, () => RowOn(SunSkyLightRow)),
                ]),
                new("UI.Sections.Emitters", "Emitters & Color", [
                    new(SubTileEmittersRow),
                    new(SourceScaleRow),
                    new(SourceSaturationRow),
                ]),
            ],
            [
                new("UI.Sections.SkyGeometry", "Sky Penetration Geometry", [
                    new(SkyEscapeDepthRow, 1, () => RowOn(SunSkyLightRow)),
                    new(SunEscapeDepthRow, 1, () => RowOn(SunSkyLightRow)),
                    new(SkyWindowGainRow, 1, () => RowOn(SunSkyLightRow)),
                ]),
                new("UI.Sections.SourceCompression", "Single-Source Dynamic Range", [
                    new(SourceSoftCompressRow),
                    new(SourceKneeRow, 1, () => RowOn(SourceSoftCompressRow)),
                    new(SourceShoulderRow, 1, () => RowOn(SourceSoftCompressRow)),
                    new(EmitterSelfSatRow),
                ]),
                new("UI.Sections.MultiLightExtinction", "Multi-Light Cap & Extinction", [
                    new(MultiLightSoftCapRow),
                    new(MultiLightKneeRow, 1, () => RowOn(MultiLightSoftCapRow)),
                    new(MultiLightShoulderRow, 1, () => RowOn(MultiLightSoftCapRow)),
                    new(BlockExtinctionRow),
                ]),
            ]),

        // Tab 2: Tile Light
        new("UI.Tabs.DiffuseLight", "Tile Light",
            [
                new("UI.Sections.TileLightCore", "Core Controls", [
                    new(BlockLightRow),
                    new(BlGainRow, 1, () => RowOn(BlockLightRow)),
                ]),
            ],
            [
                new("UI.Sections.TileLightDiffusion", "Seed & Diffusion", [
                    new(BlEmitScaleRow, 1, () => RowOn(BlockLightRow)),
                    new(BlMipMixRow, 1, () => RowOn(BlockLightRow)),
                    new(BlAirSpreadRow, 1, () => RowOn(BlockLightRow)),
                    new(BlSolidSpreadRow, 1, () => RowOn(BlockLightRow)),
                    new(BlPersistenceRow, 1, () => RowOn(BlockLightRow)),
                ]),
                new("UI.Sections.TileLightMasks", "Layer Blend Masks", [
                    new(BlAirWallMaskRow, 1, () => RowOn(BlockLightRow)),
                    new(BlDecoEntMaskRow, 1, () => RowOn(BlockLightRow)),
                    new(BlSolidSurfMaskRow, 1, () => RowOn(BlockLightRow)),
                ]),
            ]),

        // Tab 3: Performance & Pipeline
        new("UI.Tabs.Perf", "Perf",
            [
                new("UI.Sections.PerfCore", "Core Performance", [
                    new(GiEnabledRow),
                    new(PrecisionRow, 1, () => RowOn(GiEnabledRow)),
                    new(TemporalResolveRow, 1, () => RowOn(GiEnabledRow)),
                    new(LightMarginRow, 1, () => RowOn(GiEnabledRow)),
                    new(RtManagementRow),
                ]),
            ],
            [
                new("UI.Sections.CascadeHierarchy", "Cascade Hierarchy", [
                    new(AutoHierarchyRow, 0, () => RowOn(GiEnabledRow)),
                    new(CascadeCountRow, 1, () => RowOn(GiEnabledRow)),
                    new(CascadeIntervalRow, 1, () => RowOn(GiEnabledRow)),
                    new(Classic4xRow, 0, () => RowOn(GiEnabledRow)),
                ]),
                new("UI.Sections.MergeReproj", "Merge Fix & Reprojection", [
                    new(BilinearFixRow, 0, () => RowOn(GiEnabledRow)),
                    new(Barycentric3xRow, 1, () => RowOn(GiEnabledRow) && RowInt(BilinearFixRow) == 1),
                    new(AdaptiveBilinear4xRow, 1, () => RowOn(GiEnabledRow) && RowInt(BilinearFixRow) == 1),
                    new(SdfTubeClearanceRow, 2, () => RowOn(GiEnabledRow) && RowInt(BilinearFixRow) == 1 && RowOn(AdaptiveBilinear4xRow)),
                ]),
                new("UI.Sections.ConeMarch", "Cone-Matched RC & Marching", [
                    new(ConeEmitRow, 0, () => RowOn(GiEnabledRow)),
                    new(AdaptiveConeStepRow, 1, () => RowOn(GiEnabledRow) && RowOn(ConeEmitRow)),
                    new(SubpixelEmitFilterRow, 1, () => RowOn(GiEnabledRow) && RowOn(ConeEmitRow)),
                    new(SkyTapsRow, 0, () => RowOn(GiEnabledRow)),
                    new(MarchCapScaleRow, 0, () => RowOn(GiEnabledRow)),
                ]),
                new("UI.Sections.AmortCache", "Multi-Frame Amortization & Cache", [
                    new(CascadeAmortModeRow, 0, () => RowOn(GiEnabledRow)),
                    new(CascadeAmortMarginRow, 1, () => RowOn(GiEnabledRow) && RowInt(CascadeAmortModeRow) > 0),
                    new(CascadeAmortPeriodRow, 1, () => RowOn(GiEnabledRow) && RowInt(CascadeAmortModeRow) > 0),
                    new(AmortAuxPassesRow, 1, () => RowOn(GiEnabledRow) && RowInt(CascadeAmortModeRow) > 0),
                    new(DirtySkipJfaRow, 0, () => RowOn(GiEnabledRow)),
                ]),
                new("UI.Sections.WorldRt", "World Layer RT Scheduling", [
                    new(RtRefreshRow, 0, () => RowInt(RtManagementRow) > 0),
                    new(ScrollWorldRtsRow, 0, () => RowInt(RtManagementRow) > 0),
                ]),
            ]),

        // Tab 4: Diagnostics & Telemetry
        new("UI.Tabs.Diag", "Diagnostics",
            [
                new("UI.Sections.DiagViews", "Visual Diagnostics", [
                    new(RelightViewRow),
                    new(DebugThumbnailRow),
                ]),
                new("UI.Sections.DiagTest", "Ground-Truth Testing", [
                    new(RefRaymarchRow),
                ]),
            ],
            []),
    ];

    private static readonly string[] PresetNames = { "Natural", "Vibrant", "Plain" };
    private static readonly string[] PerfPresetNames = { "Quality", "Balanced", "Speed", "Ultra" };

    private static string GetTabName(int t)
    {
        var spec = TabSpecs[Math.Clamp(t, 0, TabSpecs.Length - 1)];
        return Tr(spec.NameKey, spec.NameFallback);
    }

    private readonly record struct PresetDef(
        string NameKey, string NameFallback,
        string TipKey, string TipFallback,
        (int Row, float Val)[] Overrides);

    private static readonly PresetDef[] PresetDefs =
    [
        new("UI.Presets.Natural", PresetNames[0],
            "UI.Presets.NaturalTip", "Style [Natural]: 1:1 Terraria colors, balanced GI & dynamic weather fog",
            ConfigPresets.StyleRowsArray(ConfigPresets.StyleNatural)),
        new("UI.Presets.Vibrant", PresetNames[1],
            "UI.Presets.VibrantTip", "Style [Vibrant]: Heavy HDR bloom, vivid colored GI bounce, strong rim light & SSS",
            ConfigPresets.StyleRowsArray(ConfigPresets.StyleVibrant)),
        new("UI.Presets.Plain", PresetNames[2],
            "UI.Presets.PlainTip", "Style [Plain]: Crisp vanilla-faithful lighting with bloom & rim light off and subtle 0.1x dynamic fog/Tyndall",
            ConfigPresets.StyleRowsArray(ConfigPresets.StylePlain)),
    ];

    private static readonly PresetDef[] PerfPresetDefs =
    [
        new("UI.PerfPresets.Quality", PerfPresetNames[0],
            "UI.PerfPresets.QualityTip", "Perf [Quality]: 25 px²/block | Full Barycentric 3-Ray Bilinear Fix | Cone-Matched RC",
            ConfigPresets.RowsArray(ConfigPresets.Quality)),
        new("UI.PerfPresets.Balanced", PerfPresetNames[1],
            "UI.PerfPresets.BalancedTip", "Perf [Balanced]: 16 px²/block | Full Barycentric 3-Ray Bilinear Fix | Cone-Matched RC",
            ConfigPresets.RowsArray(ConfigPresets.Balanced)),
        new("UI.PerfPresets.Speed", PerfPresetNames[2],
            "UI.PerfPresets.SpeedTip", "Perf [Speed]: 9 px²/block | Adaptive Bilinear 4x + Barycentric 3-Ray + SDF Tube | Cone-Matched RC",
            ConfigPresets.RowsArray(ConfigPresets.Speed)),
        new("UI.PerfPresets.UltraSpeed", PerfPresetNames[3],
            "UI.PerfPresets.UltraSpeedTip", "Perf [Ultra Speed]: 4 px²/block | Adaptive Bilinear 4x + Barycentric 3-Ray + SDF Tube | Cone-Matched RC",
            ConfigPresets.RowsArray(ConfigPresets.UltraSpeed)),
    ];

    private static string GetPerfPresetName(int p)
    {
        var def = PerfPresetDefs[Math.Clamp(p, 0, PerfPresetDefs.Length - 1)];
        return Tr(def.NameKey, def.NameFallback);
    }

    private static string GetPerfPresetTip(int p)
    {
        var def = PerfPresetDefs[Math.Clamp(p, 0, PerfPresetDefs.Length - 1)];
        return Tr(def.TipKey, def.TipFallback);
    }

    /// <summary>
    /// Which tier button to highlight. The four values that *identify* a preset (precision,
    /// interval, merge fix, cone emit) are read back out of <see cref="PerfPresetDefs"/> instead of
    /// being re-spelled: the hardcoded list this replaced was a third copy of the same numbers, so
    /// retuning a preset there silently stopped its button from ever lighting up. Rows the presets
    /// do not agree on (margin, sky taps, march cap) are still ignored, so dragging one of those
    /// does not clear the highlight.
    /// </summary>
    private static int GetActivePerfPreset()
    {
        int prec = (int)MathF.Round(Values[PrecisionRow]);
        float interval = Values[CascadeIntervalRow];
        int fix = (int)MathF.Round(Values[BilinearFixRow]);
        bool cone = Values[ConeEmitRow] > 0.5f;
        bool adapt = Values[AdaptiveBilinear4xRow] > 0.5f;
        bool coneStep = Values[AdaptiveConeStepRow] > 0.5f;
        bool bary3 = Values[Barycentric3xRow] > 0.5f;
        bool sdfTube = Values[SdfTubeClearanceRow] > 0.5f;

        for (int p = 0; p < PerfPresetDefs.Length; p++)
        {
            if (!TryPresetVal(p, PrecisionRow, out float pPrec) ||
                !TryPresetVal(p, CascadeIntervalRow, out float pInterval) ||
                !TryPresetVal(p, BilinearFixRow, out float pFix) ||
                !TryPresetVal(p, ConeEmitRow, out float pCone))
            {
                continue;   // preset does not define the identifying rows: cannot match it
            }
            if (MathF.Abs(prec - pPrec) >= 0.01f ||
                MathF.Abs(interval - pInterval) >= 0.05f ||
                MathF.Abs(fix - pFix) >= 0.01f ||
                cone != (pCone > 0.5f))
            {
                continue;
            }
            if (TryPresetVal(p, AdaptiveBilinear4xRow, out float pAdapt) && adapt != (pAdapt > 0.5f)) continue;
            if (TryPresetVal(p, AdaptiveConeStepRow, out float pCs) && coneStep != (pCs > 0.5f)) continue;
            if (TryPresetVal(p, Barycentric3xRow, out float pB3) && bary3 != (pB3 > 0.5f)) continue;
            if (TryPresetVal(p, SdfTubeClearanceRow, out float pTube) && sdfTube != (pTube > 0.5f)) continue;
            return p;
        }
        return -1;
    }

    private static bool TryPresetVal(int preset, int row, out float val)
    {
        foreach (var (r, v) in PerfPresetDefs[preset].Overrides)
        {
            if (r == row)
            {
                val = v;
                return true;
            }
        }
        val = 0f;
        return false;
    }

    private const int CustomStyleIndex = ConfigPresets.StyleCount;
    private static float[] _customStyle;
    internal static bool HasCustomStyle => _customStyle != null;

    /// <summary>Snapshot all current visual/style rows (including fog controls) into the Custom style slot.</summary>
    internal static void ForkCustomStyle()
    {
        _customStyle ??= new float[Values.Length];
        for (int i = 0; i < Values.Length; i++)
        {
            if (!IsPerfSettingRow(i))
                _customStyle[i] = Values[i];
        }
    }

    internal static Dictionary<string, float> ExportCustomStyle()
    {
        if (_customStyle == null) return null;
        var dict = new Dictionary<string, float>(Values.Length);
        for (int i = 0; i < Rows.Length; i++)
        {
            if (IsPerfSettingRow(i)) continue;
            dict[Rows[i].LocKey] = MathF.Round(_customStyle[i], 4);
        }
        return dict;
    }

    internal static void ImportCustomStyle(Dictionary<string, float> saved)
    {
        if (saved == null || saved.Count == 0) return;
        _customStyle = (float[])Defaults.Clone();
        for (int i = 0; i < Rows.Length; i++)
        {
            if (IsPerfSettingRow(i)) continue;
            if (saved.TryGetValue(Rows[i].LocKey, out float val))
                _customStyle[i] = Math.Clamp(val, Rows[i].Min, Rows[i].Max);
        }
    }

    private static bool TryStyleVal(int preset, int row, out float val)
    {
        foreach (var (r, v) in PresetDefs[preset].Overrides)
        {
            if (r == row)
            {
                val = v;
                return true;
            }
        }
        val = 0f;
        return false;
    }

    internal static int GetActiveBuiltinStylePreset()
    {
        for (int p = 0; p < PresetDefs.Length; p++)
        {
            bool presetAutoFog = TryStyleVal(p, AutoFogRow, out float pAf) ? pAf > 0.5f : Defaults[AutoFogRow] > 0.5f;
            bool match = true;
            for (int i = 0; i < Values.Length; i++)
            {
                if (IsPerfSettingRow(i)) continue;
                if (presetAutoFog && (i == FogRow || i == TyndallRow)) continue;
                float expected = TryStyleVal(p, i, out float ov) ? ov : Defaults[i];
                if (MathF.Abs(Values[i] - expected) > 0.015f)
                {
                    match = false;
                    break;
                }
            }
            if (match) return p;
        }
        return -1;
    }

    private static bool MatchesCustomStyle()
    {
        if (_customStyle == null) return false;
        bool customAutoFog = _customStyle[AutoFogRow] > 0.5f;
        for (int i = 0; i < Values.Length; i++)
        {
            if (IsPerfSettingRow(i)) continue;
            if (customAutoFog && (i == FogRow || i == TyndallRow)) continue;
            if (MathF.Abs(Values[i] - _customStyle[i]) > 0.015f)
                return false;
        }
        return true;
    }

    private static int GetActiveStylePreset()
    {
        int builtin = GetActiveBuiltinStylePreset();
        if (builtin >= 0) return builtin;
        if (MatchesCustomStyle()) return CustomStyleIndex;
        return -1;
    }

    private static string GetPresetName(int p)
    {
        if (p == CustomStyleIndex)
            return Tr("UI.Presets.Custom", "Custom");
        var def = PresetDefs[Math.Clamp(p, 0, PresetDefs.Length - 1)];
        return Tr(def.NameKey, def.NameFallback);
    }

    private static string GetPresetTip(int p)
    {
        if (p == CustomStyleIndex)
        {
            return HasCustomStyle
                ? Tr("UI.Presets.CustomTip", "Style [Custom]: Restore your saved custom visual settings")
                : Tr("UI.Presets.CustomEmptyTip", "Style [Custom]: Edit any visual setting to automatically save a custom style");
        }
        var def = PresetDefs[Math.Clamp(p, 0, PresetDefs.Length - 1)];
        return Tr(def.TipKey, def.TipFallback);
    }

    private static string DefaultHoverTip => Tr("UI.FooterDefault", "Left-Click / Drag sliders | Right-Click any row to reset");

    private static bool _visible;
    public static bool Visible
    {
        get => _visible;
        set
        {
            if (_visible == value) return;
            _visible = value;
            if (!_visible)
            {
                _matPickMode = false;
                CancelDrag();
            }
            else
            {
                SyncSkyRow();
                SyncCloudRow();
                SyncFogRows();
            }
        }
    }
    public static int Selected;
    public static Action<float[]> OnChanged;
    public static Action<int> OnMaterialChanged;
    public static Action OnMaterialMappingChanged;

    private enum DragKind : byte { None, RowSlider, Scrollbar, MatSlider }
    private static DragKind _dragKind;
    private static int _dragTarget = -1;
    private static UiWindowDrag _windowDrag;

    /// <summary>
    /// True while the panel owns the mouse: a row slider, a material-editor slider, the scrollbar
    /// thumb or the title bar is being dragged. Cleared by <see cref="CancelDrag"/> whenever the
    /// panel closes, so "dragging" cannot outlive it.
    ///
    /// <see cref="Sky.SkySplineWindow"/> reads this to yield the cursor to the panel; without it,
    /// dragging a panel slider whose cursor crosses the sky editor's rect hands the mouse to the
    /// sky window mid-drag.
    /// </summary>
    public static bool IsDragging => _windowDrag.Dragging || _dragKind != DragKind.None;

    private static void CancelDrag()
    {
        _windowDrag.Cancel();
        _dragKind = DragKind.None;
        _dragTarget = -1;
    }

    private static int _selectedMatId = (int)PbrMaterialRegistry.MatId.Tree;
    private static bool _matGridExpanded;
    private static float _matGridScrollY;
    private static bool _matPickMode;
    private static bool _inspectedValid;
    private static int _inspectedTx = -1, _inspectedTy = -1;
    private static bool _inspectedHasTile;
    private static int _inspectedTileType = -1;
    private static int _inspectedWallType;
    private static int _inspectedLiquidType = -1;
    private static string _matStatusMsg = "";
    private static int _matStatusTimer = 0;

    private const int RowHeight = 30;
    private const int SectionHeaderH = 20;
    private const int SectionGap = 4;
    private const int FoldHeaderHeight = 24;

    private static int _activeTab;
    private static bool _matEditorOpen;
    private static readonly bool[] _tabAdvancedOpen = new bool[TabCount];
    private static readonly float[] _tabScrollY = new float[TabCount];
    private static float _dragScrollStartY;
    private static float _dragScrollStartVal;
    private static string _hoverTip = DefaultHoverTip;
    private static RasterizerState _scissorRasterizer;

    private enum SlotKind : byte { Section, Row, Fold }
    private readonly record struct LayoutSlot(
        SlotKind Kind, int Y, int Height, int RowIdx, byte Indent, bool IsActive,
        string TitleKey, string TitleFallback, int AdvCount);
    private static readonly List<LayoutSlot> _slots = new(64);

    private static int CountAdvancedRows(int tab)
    {
        int n = 0;
        foreach (var sec in TabSpecs[tab].AdvancedSections) n += sec.Entries.Length;
        return n;
    }

    /// <summary>Single source of truth for vertical Y layout of the active tab's scrolling list.
    /// Both input hit-testing and drawing iterate the exact same slots so they can never drift.</summary>
    private static int BuildTabSlots(int tab)
    {
        _slots.Clear();
        if ((uint)tab >= (uint)TabSpecs.Length) return 0;
        var spec = TabSpecs[tab];
        int y = 0;

        void AppendSections(LayoutSection[] sections, bool isAdv)
        {
            for (int s = 0; s < sections.Length; s++)
            {
                var sec = sections[s];
                if (y > 0) y += SectionGap;
                _slots.Add(new LayoutSlot(SlotKind.Section, y, SectionHeaderH, -1, 0, true, sec.TitleKey, sec.TitleFallback, isAdv ? 1 : 0));
                y += SectionHeaderH;
                for (int e = 0; e < sec.Entries.Length; e++)
                {
                    var entry = sec.Entries[e];
                    bool active = entry.ActiveWhen == null || entry.ActiveWhen();
                    _slots.Add(new LayoutSlot(SlotKind.Row, y, RowHeight, entry.RowIdx, entry.Indent, active, null, null, 0));
                    y += RowHeight;
                }
            }
        }

        AppendSections(spec.BasicSections, false);

        int advCount = CountAdvancedRows(tab);
        if (advCount > 0)
        {
            if (y > 0) y += SectionGap;
            _slots.Add(new LayoutSlot(SlotKind.Fold, y, FoldHeaderHeight, -1, 0, true, null, null, advCount));
            y += FoldHeaderHeight + 4;
            if (_tabAdvancedOpen[tab])
                AppendSections(spec.AdvancedSections, true);
        }

        return y;
    }

    internal static void ResetMaterialInspector()
    {
        _matPickMode = false;
        _inspectedValid = false;
        _inspectedTx = -1;
        _inspectedTy = -1;
    }

    internal static void Unload()
    {
        Visible = false;
        // FNA ThreadCheck: RasterizerState.Dispose throws on any non-main thread, and Unload
        // runs on tML's loading thread - dispose on the main thread instead.
        var rasterizer = _scissorRasterizer;
        _scissorRasterizer = null;
        if (rasterizer != null)
            Main.QueueMainThreadAction(() => { try { rasterizer.Dispose(); } catch { } });
        OnChanged = null;
        OnMaterialChanged = null;
        OnMaterialMappingChanged = null;
        _matPickMode = false;
        _inspectedValid = false;
    }

    private const int PanelW = 472;
    private const int PanelH = 612;

    /// <summary>Header button that opens the sky/sun spline editor. The editor deliberately has
    /// NO keybind of its own: F8 and friends belong to tModLoader, and the panel already owns
    /// the "open my window" gesture (F6). Sits left of [X] in the header, where window-level
    /// actions belong - the footer bar is a tooltip surface and must not hold controls.</summary>
    private static Rectangle SkyButtonRect(int x, int y)
        => new(x + PanelW - 30 - 6 - 78, y + 4, 78, 22);

    private static Rectangle MaterialButtonRect(int x, int y)
        => new(x + PanelW - 30 - 6 - 78 - 4 - 72, y + 4, 72, 22);

    // ---------------------------------------------------------------------------------
    // Panel geometry.
    //
    // The input pass and the draw pass used to derive every rectangle independently, in
    // thirteen places. That is invisible as long as both copies agree, which is exactly the
    // kind of invariant that rots - the perf-tab HUD button had already drifted 2 px apart
    // between the two: the drawn one is at board.X + 12 + (PanelW - 24 - 4) - 76 and the
    // hit-test one was at panel.X + PanelW - 88, so its left 2 px did not respond and its
    // right 2 px responded off the visual. Both sides call these now, so a rect can only be
    // in one place.
    //
    // Everything is in UI units, exactly like the coordinates the hit tests compare against.
    // ---------------------------------------------------------------------------------
    private static Rectangle CloseButtonRect(int x, int y) => new(x + PanelW - 30, y + 5, 24, 24);

    private static Rectangle HeaderDragRect(int x, int y)
        => new(x, y, Math.Max(0, MaterialButtonRect(x, y).X - x), 32);

    // Dual pinned orthogonal preset dock: Row 1 = Visual Style, Row 2 = Performance Tier
    private const int PresetLabelW = 62;
    private const int PresetRowY = 38, PerfSwitchRowY = 66, PresetRowH = 24;
    private const int PresetCount = 4, PerfPresetCount = 4;
    private static Rectangle StyleLabelRect(int x, int y) => new(x + 12, y + PresetRowY, PresetLabelW, PresetRowH);
    private static Rectangle PerfLabelRect(int x, int y) => new(x + 12, y + PerfSwitchRowY, PresetLabelW, PresetRowH);
    private static Rectangle DockButtonRect(int x, int rowY, int p, int count)
    {
        int startX = x + 12 + PresetLabelW + 4;
        int totalW = (x + PanelW - 12) - startX;
        int gap = 4;
        int bw = (totalW - (count - 1) * gap) / count;
        int rx = startX + p * (bw + gap);
        int rw = (p == count - 1) ? (x + PanelW - 12 - rx) : bw;
        return new(rx, rowY, rw, PresetRowH);
    }
    private static Rectangle PresetRect(int x, int y, int p) => DockButtonRect(x, y + PresetRowY, p, PresetCount);
    private static Rectangle PerfSwitchSegRect(int x, int y, int p) => DockButtonRect(x, y + PerfSwitchRowY, p, PerfPresetCount);

    private const int TabRowY = 96, TabRowH = 26;
    private static Rectangle TabRect(int x, int y, int t, int count)
    {
        int gap = 4;
        int totalW = PanelW - 24;
        int tw = (totalW - (count - 1) * gap) / count;
        int rx = x + 12 + t * (tw + gap);
        int rw = (t == count - 1) ? (x + PanelW - 12 - rx) : tw;
        return new(rx, y + TabRowY, rw, TabRowH);
    }

    // Material editor mode banner (replaces preset dock + category tabs while Material Editor is open)
    private static Rectangle MatBannerRect(int x, int y) => new(x + 12, y + 38, PanelW - 24, 26);
    private static Rectangle MatBackButtonRect(int x, int y) => new(x + PanelW - 12 - 90, y + 40, 86, 22);

    private const int FooterH = 42, FooterGap = 54;
    private static Rectangle FooterRect(int x, int y)
        => new(x + 12, y + PanelH - FooterGap + 6, PanelW - 24, FooterH);

    /// <summary>The bottom board on the Diagnostics tab (telemetry / legend).</summary>
    private const int BoardH = 196, BoardReserved = 200;
    private static Rectangle BottomBoardRect(int x, int y)
        => new(x + 12, y + PanelH - FooterGap - BoardReserved, PanelW - 24, BoardH);

    /// <summary>HUD toggle inside the telemetry board's header band.</summary>
    private static Rectangle BoardHudButtonRect(Rectangle board)
    {
        var head = new Rectangle(board.X + 2, board.Y + 2, board.Width - 4, 20);
        return new Rectangle(head.Right - 76, head.Y + 1, 72, 18);
    }

    /// <summary>Stats reset button left of the HUD toggle in the telemetry board's header band.</summary>
    private static Rectangle BoardResetButtonRect(Rectangle board)
    {
        var hud = BoardHudButtonRect(board);
        return new Rectangle(hud.X - 54, hud.Y, 50, 18);
    }

    /// <summary>Path benchmark window toggle left of Reset in the telemetry board's header band.</summary>
    private static Rectangle BoardBenchButtonRect(Rectangle board)
    {
        var rst = BoardResetButtonRect(board);
        return new Rectangle(rst.X - 58, rst.Y, 54, 18);
    }

    // ---- the scrolling row list ------------------------------------------------------
    private static Rectangle ScrollTrackRect(Rectangle listVp)
        => new(listVp.Right - 6 - 2, listVp.Y + 2, 6, listVp.Height - 4);

    private static Rectangle ScrollThumbRect(Rectangle listVp, Rectangle track, int contentH, float scrollY, float maxScroll)
    {
        int thumbH = Math.Max(24, (int)(track.Height * (listVp.Height / (float)Math.Max(1, contentH))));
        int thumbY = track.Y + (maxScroll > 0f ? (int)((track.Height - thumbH) * (scrollY / maxScroll)) : 0);
        return new Rectangle(track.X, thumbY, track.Width, thumbH);
    }

    private static Rectangle RowRectAtY(Rectangle listVp, int rowW, int scrollY, int slotY, byte indent)
    {
        int shift = indent * 12;
        return new(listVp.X + shift, listVp.Y - scrollY + slotY, Math.Max(180, rowW - shift), RowHeight - 4);
    }

    /// <summary>The value control at the right edge of a row.</summary>
    private static Rectangle RowCtrlRect(Rectangle rowRect)
        => new(rowRect.Right - 176, rowRect.Y + 4, 168, rowRect.Height - 8);

    private static Rectangle FoldRowRectAtY(Rectangle listVp, int rowW, int scrollY, int slotY)
        => new(listVp.X, listVp.Y - scrollY + slotY + 1, rowW, FoldHeaderHeight);

    private static Rectangle SectionHeaderRectAtY(Rectangle listVp, int rowW, int scrollY, int slotY)
        => new(listVp.X, listVp.Y - scrollY + slotY, rowW, SectionHeaderH);

    // ---- materials tab ---------------------------------------------------------------
    private const int MatSelectorY = 72, MatSelectorH = 26, MatStepperW = 26, MatNewSlotW = 34, MatDelSlotW = 26;
    private static Rectangle MatPrevRect(int x, int y) => new(x + 12, y + MatSelectorY, MatStepperW, MatSelectorH);
    private static Rectangle MatNextRect(int x, int y)
        => new(x + PanelW - 12 - MatDelSlotW - 3 - MatNewSlotW - 3 - MatStepperW, y + MatSelectorY, MatStepperW, MatSelectorH);
    private static Rectangle MatNewRect(int x, int y)
        => new(x + PanelW - 12 - MatDelSlotW - 3 - MatNewSlotW, y + MatSelectorY, MatNewSlotW, MatSelectorH);
    private static Rectangle MatDelRect(int x, int y)
        => new(x + PanelW - 12 - MatDelSlotW, y + MatSelectorY, MatDelSlotW, MatSelectorH);
    private static Rectangle MatSelectorRect(int x, int y)
    {
        int left = x + 12 + MatStepperW + 3;
        int right = MatNextRect(x, y).X - 3;
        return new(left, y + MatSelectorY, right - left, MatSelectorH);
    }

    private static Rectangle MatPropRowRect(int x, int y, int p)
        => new(x + 12, y + MatPropStartY + p * MatPropStep, PanelW - 24, 25);

    private static Rectangle MatPropCtrlRect(Rectangle rowRect)
        => new(rowRect.Right - 170, rowRect.Y + 2, 160, rowRect.Height - 4);

    private static Rectangle MatWallRect(int x, int y, int propCount)
        => new(x + 12, y + MatFlagsY(propCount), PanelW - 24, 25);

    private static int MatActionWidth => (PanelW - 24 - 12) / 4;
    private static Rectangle MatActionRect(int x, int y, int propCount, int b)
        => new(x + 12 + b * (MatActionWidth + 4), y + MatBtnY(propCount), MatActionWidth, 26);

    internal static float TierIntervalFor(int precisionScale)
    {
        int p = Math.Clamp(precisionScale, 1, 8);
        return p <= 2 ? 2.0f : 1.0f;
    }

    private static int _lastSolveW, _lastSolveH;
    private static float _lastSolveZoom;
    // Re-entrancy guard: the OnChanged handler below calls AutoSolveHierarchy() itself (LightingSystem
    // re-solves before ApplySettings), and the solve now notifies the renderer. Without this the
    // notification path would solve -> notify -> solve -> notify inside a single interaction.
    private static bool _solvingHierarchy;
    // True while AutoSolveHierarchy's own OnChanged callback is running. The renderer handler
    // re-enters the solver; any value it moves is applied by that same handler, so another
    // notification from the nested solve would only duplicate the work (and could ping-pong if
    // an external input changed mid-apply).
    private static bool _notifyingHierarchy;
    // CommitValue / ApplyPerfPreset already notify exactly once after they mutate `Values`; a solve
    // they trigger must not fire an extra OnChanged with a half-applied row set.
    private static bool _deferHierarchyNotify;

    /// <summary>Re-solve cascade count and safe cascade interval from resolution/zoom/fix.
    /// No-op unless the `Auto hierarchy` row is on, so every caller can invoke it unconditionally.</summary>
    internal static void AutoSolveHierarchy()
    {
        if (_solvingHierarchy) return;
        if (Values[AutoHierarchyRow] < 0.5f) return;
        _lastSolveW = Main.screenWidth;
        _lastSolveH = Main.screenHeight;
        _lastSolveZoom = Main.GameViewMatrix?.Zoom.X ?? 1f;
        float prevCount = Values[CascadeCountRow];
        float prevInterval = Values[CascadeIntervalRow];
        _solvingHierarchy = true;
        try
        {
            float zoom = Main.GameViewMatrix?.Zoom.X ?? 1f;
            int prec = Math.Clamp((int)MathF.Round(Values[PrecisionRow]), 1, 8);
            int margin = Math.Clamp((int)MathF.Round(Values[LightMarginRow]), 12, 64);
            int mergeFix = Math.Clamp((int)MathF.Round(Values[BilinearFixRow]), 0, 4);

            // Spatial reprojection fixes (Bilinear 4x / Interlaced 1x / Nearest 1x) require
            // C0 baseInterval >= 2.0 GI px (C1 parent probe spacing) so reprojected rays stay forward.
            // This naturally yields 1.0 for p>=3 (Quality/Balanced) and 1.5 for p=2 (Speed).
            float tierInterval = TierIntervalFor(prec);

            // Same T/16 inflation ApplyGridAndTargets applies: the camera translation eats that
            // much of the margin on the left/top edge, so the solve has to hand it back on both.
            // Use physical backbuffer size so UI-draw UIScale mutation of Main.screenWidth never shrinks the grid.
            var (sw, sh) = LightingSystem.GetWorldScreenSize();
            float zc = Math.Clamp(zoom, 0.5f, 4f);
            int gx = (int)MathF.Ceiling(MathF.Max(0f, sw * 0.5f - sw * 0.5f / zc) / 16f);
            int gy = (int)MathF.Ceiling(MathF.Max(0f, sh * 0.5f - sh * 0.5f / zc) / 16f);
            bool classic4x = Values[Classic4xRow] > 0.5f;
            var sol = GiConfig.SolveOptimalRcGridAndCascades(
                sw, sh, zoom, prec, tierInterval, margin + gx,
                lightMarginTilesY: margin + gy, mergeFixMode: mergeFix, classic4x: classic4x);
            Values[CascadeCountRow] = sol.CascadeCount;
            Values[CascadeIntervalRow] = tierInterval;
        }
        // The previous values stay in place, but a solver that fails on every call must not
        // be invisible: the tier presets and the zoom / resolution hooks both land here.
        catch (Exception e) { Logx.WarnThrottled("auto-solve", $"[rc] cascade hierarchy auto-solve failed: {e.Message}"); }
        finally { _solvingHierarchy = false; }

        // The renderer owns the cascade grid: publishing a new CascadeCount/Interval here without
        // telling it would leave the GPU on the previous grid until some unrelated row happened to
        // fire OnChanged. Only fire when the solve actually moved a value, so the resolution/zoom
        // hook can keep calling this every frame without re-applying settings every frame.
        // OnChanged is null during the static constructor (LightingSystem binds it later).
        if ((Values[CascadeCountRow] != prevCount || Values[CascadeIntervalRow] != prevInterval)
            && !_deferHierarchyNotify && !_notifyingHierarchy)
        {
            _notifyingHierarchy = true;
            try { OnChanged?.Invoke(Values); }
            finally { _notifyingHierarchy = false; }
        }
    }

    private static Rectangle GetListViewport(int tab, int px, int py)
    {
        int startY = py + 128;
        int reservedBottom = (tab == TabDiag) ? BoardReserved : 0;
        int bottomY = py + PanelH - FooterGap - reservedBottom;
        int viewH = Math.Max(30, bottomY - startY);
        return new Rectangle(px + 12, startY, PanelW - 24, viewH);
    }

    private static int GetContentHeight(int tab) => BuildTabSlots(tab);

    private static float GetMaxScroll(int tab)
    {
        if (_matEditorOpen) return 0f;
        Rectangle vp = GetListViewport(tab, 0, 0);
        int contentH = GetContentHeight(tab);
        return Math.Max(0f, contentH - vp.Height);
    }

    private static Rectangle GetScreenScissor(SpriteBatch sb, Rectangle uiRect)
    {
        float s = UIScale;
        int sx = (int)MathF.Floor(uiRect.X * s);
        int sy = (int)MathF.Floor(uiRect.Y * s);
        int sw = (int)MathF.Ceiling(uiRect.Width * s);
        int sh = (int)MathF.Ceiling(uiRect.Height * s);

        var vp = sb.GraphicsDevice.Viewport;
        int clampedX = Math.Clamp(sx, 0, vp.Width);
        int clampedY = Math.Clamp(sy, 0, vp.Height);
        int clampedW = Math.Clamp(sw - (clampedX - sx), 0, vp.Width - clampedX);
        int clampedH = Math.Clamp(sh - (clampedY - sy), 0, vp.Height - clampedY);

        return new Rectangle(clampedX, clampedY, Math.Max(1, clampedW), Math.Max(1, clampedH));
    }

    /// <summary>
    /// Terraria's interface is drawn through Main.UIScaleMatrix, so all UI layout
    /// coordinates (and therefore every hit test) live in "UI units", not backbuffer
    /// pixels: a point at (x, y) is rasterised at (x*UIScale, y*UIScale).
    /// Main.MouseScreen is ALREADY in those units (that is why vanilla UI works at any
    /// UI scale) - dividing it by UIScale again made every click land off-target, and
    /// the error was zero only when the UI scale happened to be 1.
    /// </summary>
    private static float UIScale => UiViewport.Scale;
    private static Vector2 MouseUi => UiInput.Mouse;
    private static int ViewW => UiViewport.Width;
    private static int ViewH => UiViewport.Height;

    private static bool IsPerfSettingRow(int idx) => idx is
        CascadeCountRow or CascadeIntervalRow or PrecisionRow or TemporalResolveRow
        or BilinearFixRow or DirtySkipJfaRow or RelightViewRow or DebugThumbnailRow or GiEnabledRow
        or RtManagementRow or AutoHierarchyRow or LightMarginRow or RtRefreshRow
        or ScrollWorldRtsRow
        or SkyRow or CloudRow or SolidAnalyticRow or SkyTapsRow
        or MarchCapScaleRow or ConeEmitRow or Classic4xRow
        or SubpixelEmitFilterRow or AdaptiveBilinear4xRow or AdaptiveConeStepRow
        or Barycentric3xRow or SdfTubeClearanceRow or RefRaymarchRow
        or CascadeAmortModeRow or CascadeAmortMarginRow
        or CascadeAmortPeriodRow or AmortAuxPassesRow;

    private static void ApplyPreset(int preset)
    {
        if (preset == CustomStyleIndex)
        {
            if (_customStyle == null) return;
            for (int i = 0; i < Values.Length; i++)
            {
                if (!IsPerfSettingRow(i))
                    Values[i] = _customStyle[i];
            }
            bool autoFog = _customStyle[AutoFogRow] > 0.5f;
            SetFogAuto(autoFog);
            if (!autoFog)
            {
                SetFogStrength(_customStyle[FogRow]);
                SetFogTyndall(_customStyle[TyndallRow]);
            }
            SyncSkyRow();
            SyncCloudRow();
            SyncFogRows();
            OnChanged?.Invoke(Values);
            GpuAutoConfig.MarkConfigDirty();
            return;
        }

        // Visual style presets reset only visual/lighting parameters and preserve the active
        // performance tier, diagnostics, and Sky/Cloud master toggles.
        for (int i = 0; i < Values.Length; i++)
        {
            if (!IsPerfSettingRow(i))
                Values[i] = Defaults[i];
        }
        if ((uint)preset < (uint)PresetDefs.Length)
        {
            foreach (var (row, val) in PresetDefs[preset].Overrides)
            {
                Values[row] = val;
                if (row == AutoFogRow) SetFogAuto(val > 0.5f);
                else if (row == FogRow) SetFogStrength(val);
                else if (row == TyndallRow) SetFogTyndall(val);
            }
        }
        // Sky and Cloud masters belong to SkySettings and are never touched by a style preset.
        SyncSkyRow();
        SyncCloudRow();
        SyncFogRows();
        OnChanged?.Invoke(Values);
        GpuAutoConfig.MarkConfigDirty();
    }

    private static void ApplyPerfPreset(int perfTier)
    {
        if ((uint)perfTier >= (uint)PerfPresetDefs.Length) return;
        foreach (var (row, val) in PerfPresetDefs[perfTier].Overrides)
        {
            Values[row] = val;
        }
        bool prevDefer = _deferHierarchyNotify;
        _deferHierarchyNotify = true;
        try
        {
            Values[AutoHierarchyRow] = 1f;
            AutoSolveHierarchy();
        }
        finally { _deferHierarchyNotify = prevDefer; }
        OnChanged?.Invoke(Values);
        // Discrete preset click (not a slider drag): flush target resize on the very next
        // RunFrame (outside UI SpriteBatch and UIScale-mutated Main.screenWidth).
        LightingSystem.FlushPendingReinitNextFrame();
        GpuAutoConfig.MarkConfigDirty();
    }

    private static void AdjustRow(int idx, int dir)
    {
        ref Row r = ref Rows[idx];
        float v = Values[idx];
        if (r.IsBool)
        {
            v = v > 0.5f ? 0f : 1f;
        }
        else if (r.EnumLabels != null)
        {
            int next = (int)MathF.Round(v) + dir;
            int maxIdx = (int)MathF.Round(r.Max);
            if (next > maxIdx) next = (int)MathF.Round(r.Min);
            if (next < (int)MathF.Round(r.Min)) next = maxIdx;
            v = next;
        }
        else
        {
            v = MathF.Round((v + r.Step * dir) / r.Step) * r.Step;
            v = Math.Clamp(v, r.Min, r.Max);
            if (idx == PrecisionRow) v = SnapPrecision((int)MathF.Round(v));
        }
        Values[idx] = v;
        CommitValue(idx);
    }

    internal static float SnapPrecision(int v)
    {
        int[] allowed = { 1, 2, 3, 4, 5, 7, 8 };
        int best = allowed[0];
        int bestDist = int.MaxValue;
        foreach (int a in allowed)
        {
            int d = Math.Abs(a - v);
            if (d < bestDist) { bestDist = d; best = a; }
        }
        return best;
    }

    // ---------------------------------------------------------------------------------
    // Row index contract.
    //
    // The indices themselves live in ConfigIdx.cs and are imported into this file with
    // `using static`. That file is the only place in the mod where a configuration index is
    // written as a number: the same values used to be spelled out here, again in GpuAutoConfig's
    // Row* block, and a third time as ~45 bare literals in LightingSystem/SpikeGpu, which is how
    // the tier presets drifted away from the panel.
    //
    // Row semantics stay as data on Row (see below) precisely so this file can keep checking
    // itself: WireRowRelations asserts the LocKey at every index it wires, and ValidateRows()
    // asserts that the table still covers ConfigIdx.Count entries, so reordering or dropping a
    // row fails at startup instead of silently moving a switch onto the wrong slider.
    // ---------------------------------------------------------------------------------

    // ---------------------------------------------------------------------------------
    // Row semantics, declared once.
    //
    // Five input paths used to re-derive these relations by hand — keyboard adjust
    // (AdjustRow), right-click reset, left-click press, drag, and the draw pass — with the
    // same hard-coded index lists written out five times. Every list answered one of three
    // questions, so they are data on Row now:
    //
    //   AutoOwner     which row's switch locks this one. Touching a locked row forces that
    //                 switch to manual, and the switch is also what makes the row render as
    //                 "(Auto)": the relation is the same both ways round, which is why one
    //                 field replaced two separate index lists.
    //   ResolveOwner  which row's auto solver has to re-run after this value changes.
    //   Mirror        which subsystem outside Values[] has to be told.
    //
    // Keeping this as data is what makes it checkable: WireRowRelations asserts the LocKey
    // at every index it wires, so reordering the Rows table fails a debug build instead of
    // silently moving a switch onto the wrong slider.
    // ---------------------------------------------------------------------------------
    private static void WireRowRelations()
    {
        // Sync Row.Tab and Row.IsAdvanced from TabSpecs so any consumer reading them stays consistent.
        for (int t = 0; t < TabSpecs.Length; t++)
        {
            foreach (var sec in TabSpecs[t].BasicSections)
                foreach (var e in sec.Entries) { Rows[e.RowIdx].Tab = t; Rows[e.RowIdx].IsAdvanced = false; }
            foreach (var sec in TabSpecs[t].AdvancedSections)
                foreach (var e in sec.Entries) { Rows[e.RowIdx].Tab = t; Rows[e.RowIdx].IsAdvanced = true; }
        }

        foreach (int i in new[] { CascadeCountRow, CascadeIntervalRow })
        {
            Rows[i].AutoOwner = AutoHierarchyRow;
            Rows[i].ResolveOwner = AutoHierarchyRow;
        }
        Rows[PrecisionRow].ResolveOwner = AutoHierarchyRow;
        Rows[BilinearFixRow].ResolveOwner = AutoHierarchyRow;
        Rows[LightMarginRow].ResolveOwner = AutoHierarchyRow;
        Rows[Classic4xRow].ResolveOwner = AutoHierarchyRow;

        Rows[AutoHierarchyRow].Mirror = RowMirror.Hierarchy;

        Rows[SkyRow].Mirror = RowMirror.Sky;
        Rows[CloudRow].Mirror = RowMirror.Cloud;

        Rows[FogRow].AutoOwner = AutoFogRow;
        Rows[FogRow].Mirror = RowMirror.FogStrength;
        Rows[TyndallRow].AutoOwner = AutoFogRow;
        Rows[TyndallRow].Mirror = RowMirror.FogTyndall;
        Rows[AutoFogRow].Mirror = RowMirror.AutoFog;

        // The table order is the ApplySettings ABI; a reorder would rewire everything above.
        System.Diagnostics.Debug.Assert(Rows[CascadeCountRow].LocKey == "CascadeCount", "CascadeCountRow row 0 moved");
        System.Diagnostics.Debug.Assert(Rows[PrecisionRow].LocKey == "Precision", "PrecisionRow row 2 moved");
        System.Diagnostics.Debug.Assert(Rows[BilinearFixRow].LocKey == "BilinearFix", "BilinearFixRow row 14 moved");
        System.Diagnostics.Debug.Assert(Rows[AutoHierarchyRow].LocKey == "AutoHierarchy", "AutoHierarchyRow row 32 moved");
        System.Diagnostics.Debug.Assert(Rows[LightMarginRow].LocKey == "LightMargin", "LightMarginRow row 33 moved");
        System.Diagnostics.Debug.Assert(Rows[SkyRow].LocKey == "SkyEnabled", "SkyRow row 38 moved");
        System.Diagnostics.Debug.Assert(Rows[FogRow].LocKey == "FogStrength", "FogRow row 50 moved");
        System.Diagnostics.Debug.Assert(Rows[TyndallRow].LocKey == "FogTyndall", "TyndallRow row 51 moved");
        System.Diagnostics.Debug.Assert(Rows[AutoFogRow].LocKey == "AutoFog", "AutoFogRow row 45 moved");
        System.Diagnostics.Debug.Assert(Rows[FogFinalScaleRow].LocKey == "FogFinalScale", "FogFinalScaleRow row 46 moved");
        System.Diagnostics.Debug.Assert(Rows[CloudRow].LocKey == "CloudTakeover", "CloudRow row 53 moved");
        System.Diagnostics.Debug.Assert(Rows[WindowLightRow].LocKey == "WindowLightGain", "WindowLightRow moved");
        System.Diagnostics.Debug.Assert(Rows[BlEmitScaleRow].LocKey == "BlockLightEmitScale", "BlEmitScaleRow moved");
        System.Diagnostics.Debug.Assert(Rows[BlMipMixRow].LocKey == "BlockLightMipMix", "BlMipMixRow row 57 moved");
        System.Diagnostics.Debug.Assert(Rows[BlAirSpreadRow].LocKey == "BlockLightAirSpread", "BlAirSpreadRow row 58 moved");
        System.Diagnostics.Debug.Assert(Rows[BlPersistenceRow].LocKey == "BlockLightPersistence", "BlPersistenceRow row 59 moved");
        System.Diagnostics.Debug.Assert(Rows[BlGainRow].LocKey == "BlockLightGain", "BlGainRow row 60 moved");
        System.Diagnostics.Debug.Assert(Rows[BlAirWallMaskRow].LocKey == "BlockLightAirWallMask", "BlAirWallMaskRow row 61 moved");
        System.Diagnostics.Debug.Assert(Rows[BlDecoEntMaskRow].LocKey == "BlockLightDecoEntMask", "BlDecoEntMaskRow row 62 moved");
        System.Diagnostics.Debug.Assert(Rows[BlSolidSurfMaskRow].LocKey == "BlockLightSolidSurfMask", "BlSolidSurfMaskRow row 63 moved");
        System.Diagnostics.Debug.Assert(Rows[SubTileEmittersRow].LocKey == "SubTileEmitters", "SubTileEmittersRow row 64 moved");
        System.Diagnostics.Debug.Assert(Rows[ConeEmitRow].LocKey == "ConeEmit", "ConeEmitRow row 65 moved");
        System.Diagnostics.Debug.Assert(Rows[Classic4xRow].LocKey == "Classic4xCascades", "Classic4xRow row 66 moved");
        System.Diagnostics.Debug.Assert(Rows[SubpixelEmitFilterRow].LocKey == "SubpixelEmitFilter", "SubpixelEmitFilterRow row 67 moved");
        System.Diagnostics.Debug.Assert(Rows[BlSolidSpreadRow].LocKey == "BlockLightSolidSpread", "BlSolidSpreadRow row 68 moved");
        System.Diagnostics.Debug.Assert(Rows[WaterCausticsRow].LocKey == "WaterCaustics", "WaterCausticsRow row 69 moved");
        System.Diagnostics.Debug.Assert(Rows[AdaptiveBilinear4xRow].LocKey == "AdaptiveBilinear4x", "AdaptiveBilinear4xRow row 70 moved");
        System.Diagnostics.Debug.Assert(Rows[AdaptiveConeStepRow].LocKey == "AdaptiveConeStep", "AdaptiveConeStepRow row 67 moved");
        System.Diagnostics.Debug.Assert(Rows[Barycentric3xRow].LocKey == "Barycentric3x", "Barycentric3xRow row 68 moved");
        System.Diagnostics.Debug.Assert(Rows[SdfTubeClearanceRow].LocKey == "SdfTubeClearance", "SdfTubeClearanceRow row 69 moved");
        System.Diagnostics.Debug.Assert(Rows[RefRaymarchRow].LocKey == "RefRaymarch", "RefRaymarchRow row 70 moved");
        System.Diagnostics.Debug.Assert(Rows[CascadeAmortModeRow].LocKey == "CascadeAmortMode", "CascadeAmortModeRow moved");
        System.Diagnostics.Debug.Assert(Rows[CascadeAmortMarginRow].LocKey == "CascadeAmortMargin", "CascadeAmortMarginRow moved");
        System.Diagnostics.Debug.Assert(Rows[CascadeAmortPeriodRow].LocKey == "CascadeAmortPeriod", "CascadeAmortPeriodRow moved");
        System.Diagnostics.Debug.Assert(Rows[AmortAuxPassesRow].LocKey == "AmortAuxPasses", "AmortAuxPassesRow moved");
        System.Diagnostics.Debug.Assert(Rows[MultiLightKneeRow].LocKey == "MultiLightKnee", "MultiLightKneeRow moved");
        System.Diagnostics.Debug.Assert(Rows[MultiLightShoulderRow].LocKey == "MultiLightShoulder", "MultiLightShoulderRow moved");
    }

    /// <summary>Is this row currently overridden by its owner switch?</summary>
    private static bool IsAuto(int idx)
    {
        if ((uint)idx >= (uint)Rows.Length) return false;
        int owner = Rows[idx].AutoOwner;   // -1 = no owning switch
        return owner >= 0 && Values[owner] > 0.5f;
    }

    /// <summary>
    /// The user just touched a row that an auto switch owns: drop that switch to manual,
    /// which is what unlocks the row. Returns true when something was unlocked.
    /// </summary>
    private static bool ClearAuto(int idx)
    {
        if (!IsAuto(idx)) return false;
        int owner = Rows[idx].AutoOwner;
        Values[owner] = 0f;
        ApplyMirror(owner);
        _hoverTip = owner switch
        {
            AutoHierarchyRow => Tr("UI.ManualHierarchyTip", "Switched to Manual mode (Cascade parameters unlocked)"),
            AutoFogRow => Tr("UI.ManualFogTip", "Switched to Manual fog controls"),
            _ => _hoverTip,
        };
        GpuAutoConfig.MarkConfigDirty();
        return true;
    }

    /// <summary>Tell the subsystem outside Values[] about a row's new value.</summary>
    private static void ApplyMirror(int idx)
    {
        if ((uint)idx >= (uint)Rows.Length) return;
        float v = Values[idx];
        switch (Rows[idx].Mirror)
        {
            case RowMirror.Sky: ApplySkyRow(); break;
            case RowMirror.Cloud: ApplyCloudRow(); break;
            case RowMirror.FogStrength: SetFogAuto(false); SetFogStrength(v); break;
            case RowMirror.FogTyndall: SetFogAuto(false); SetFogTyndall(v); break;
            case RowMirror.AutoFog: SetFogAuto(v > 0.5f); break;
            case RowMirror.Hierarchy: if (v > 0.5f) AutoSolveHierarchy(); break;
        }
    }

    /// <summary>
    /// One place that knows what happens after <c>Values[idx]</c> changed, whatever changed
    /// it. Every input path ends here instead of repeating the index lists.
    /// </summary>
    private static void CommitValue(int idx)
    {
        // A solve started here must not notify on its own: this method notifies once, below,
        // after every mirrored / derived value is in its final state.
        bool prevDefer = _deferHierarchyNotify;
        _deferHierarchyNotify = true;
        try
        {
            ClearAuto(idx);
            ApplyMirror(idx);

            if (!IsPerfSettingRow(idx))
                ForkCustomStyle();

            int resolver = Rows[idx].ResolveOwner;   // -1 = nothing to re-solve
            if (resolver >= 0 && resolver != idx && Values[resolver] > 0.5f)
                AutoSolveHierarchy();
        }
        finally { _deferHierarchyNotify = prevDefer; }

        OnChanged?.Invoke(Values);
        GpuAutoConfig.MarkConfigDirty();
    }

    /// <summary>Pull the sky system's own master switch into its row. Two surfaces own that
    /// boolean (this row and the sky window's "Takeover" toggle), so the row is a live mirror
    /// rather than a second source of truth: it shows whatever SkySettings.Enabled actually is,
    /// including flips made in the other window and preset applications (which copy Defaults[]
    /// wholesale and must NOT silently re-enable the sky).</summary>
    private static void SyncSkyRow()
    {
        float v = Sky.SkySettings.Enabled ? 1f : 0f;
        if (Values[SkyRow] != v) Values[SkyRow] = v;
    }

    /// <summary>The only direction that writes through: an explicit user click on the row.</summary>
    private static void ApplySkyRow()
    {
        Sky.SkyTakeover.SetMasterEnabled(Values[SkyRow] > 0.5f);
    }

    private static void SyncCloudRow()
    {
        float v = Sky.SkySettings.CloudReshadeEnabled ? 1f : 0f;
        if (Values[CloudRow] != v) Values[CloudRow] = v;
    }

    private static void ApplyCloudRow()
    {
        Sky.SkyTakeover.SetCloudReshadeEnabled(Values[CloudRow] > 0.5f);
    }

    // Rows 50/51 (volumetric fog strength, Tyndall scale) are the one pair of rows stored in
    // TWO independent documents:
    //   quality.json      <- Values[FogRow]/[51], written by GpuAutoConfig's debounced autosave
    //   sky_settings.json <- SkySettings.Fog*, written by SkyTakeover's debounced autosave
    // and they are NOT symmetric: on every init SpikeGpu.ApplySettings pushes Values -> ...
    // verbatim (SpikeGpu.cs:382-391), so quality.json always wins and whatever is in
    // sky_settings.json is overwritten. A write that touches only one of the two documents is
    // therefore silently reverted on the next launch - which is exactly what made the sky
    // editor's "Fog" toggle come back on after a restart. Both UIs now go through these.
    private static float _fogStrengthMemory = 0.55f;

    private static void SyncFogRows()
    {
        if (Sky.SkySettings.FogStrength > 0.001f)
            _fogStrengthMemory = Sky.SkySettings.FogStrength;
        float fs = Sky.SkySettings.FogEnabled ? Math.Clamp(Sky.SkySettings.FogStrength, 0f, 1f) : 0f;
        if (Values[FogRow] != fs) Values[FogRow] = fs;
        float ft = Math.Clamp(Sky.SkySettings.FogTyndallScale, 0f, 2f);
        if (Values[TyndallRow] != ft) Values[TyndallRow] = ft;
        float fa = Sky.SkySettings.FogAuto ? 1f : 0f;
        if (Values[AutoFogRow] != fa) Values[AutoFogRow] = fa;
    }

    internal static void SetFogAuto(bool auto)
    {
        Values[AutoFogRow] = auto ? 1f : 0f;
        Sky.SkySettings.FogAuto = auto;
        if (auto) Sky.SkySettings.FogEnabled = true;
        Sky.SkyTakeover.SaveAllSoon();
    }

    /// <summary>Write the fog strength to SkySettings and schedule sky_settings.json save.</summary>
    internal static void SetFogStrength(float strength)
    {
        float s = Math.Clamp(strength, 0f, 1f);
        if (s > 0.001f) _fogStrengthMemory = s;
        Values[FogRow] = s;
        Sky.SkySettings.FogStrength = s;
        Sky.SkySettings.FogEnabled = s > 0.001f;
        Sky.SkyTakeover.SaveAllSoon();
    }

    /// <summary>Write the Tyndall scale to SkySettings and schedule sky_settings.json save.</summary>
    internal static void SetFogTyndall(float scale)
    {
        float s = Math.Clamp(scale, 0f, 2f);
        Values[TyndallRow] = s;
        Sky.SkySettings.FogTyndallScale = s;
        Sky.SkyTakeover.SaveAllSoon();
    }

    /// <summary>Strength the sky editor's fog toggle restores when switched back on: 0 means
    /// "fog off", it does not mean "forget how strong it was".</summary>
    internal static float FogStrengthMemory => _fogStrengthMemory > 0.001f ? _fogStrengthMemory : 0.55f;

    private static void UpdateMouseInteraction()
    {
        // Rows 38 and 50..53 mirror SkySettings (sky_settings.json), which SkyTakeover/SkySplineWindow
        // own; sync before any input so the panel never shows a stale state for even one frame.
        SyncSkyRow();
        SyncCloudRow();
        SyncFogRows();

        Vector2 mouse = UiInput.Mouse;
        bool leftDown = UiInput.LeftDown;
        if (!leftDown) CancelDrag();

        _windowDrag.EnsurePlaced(new Vector2(Math.Max(16, ViewW - PanelW - 24), 84), PanelW, PanelH);
        int px = (int)_windowDrag.Pos.X;
        int py = (int)_windowDrag.Pos.Y;

        // Floating editors sit above this panel: unless this panel already owns an active
        // drag, yield whenever the cursor is over them (or they are dragging).
        if (!IsDragging && (Sky.SkySplineWindow.BlocksMouse(mouse) || PathBenchWindow.BlocksMouse(mouse)))
        {
            _hoverTip = DefaultHoverTip;
            return;
        }

        Rectangle panelRect = new(px, py, PanelW, PanelH);
        bool inside = UiKit.Hovered(panelRect, mouse);
        _hoverTip = DefaultHoverTip;

        // Prevent weapon swinging / block placement while interacting with the panel or picking in world
        if (!_matEditorOpen) _matPickMode = false;
        if (_matPickMode && Main.keyState.IsKeyDown(Keys.Escape))
            _matPickMode = false;

        if (inside || IsDragging || _matPickMode)
            UiInput.BlockGameMouse();

        if (_matPickMode && !inside)
        {
            if (TryGetHoveredWorldTile(out int hx, out int hy))
            {
                ReadWorldCell(hx, hy, out bool hasT, out int tType, out int wType, out int lType, out int domMat);
                string cellDesc = tType >= 0
                    ? PbrMaterialRegistry.GetTileDisplayName(tType)
                    : lType >= 0 ? GetLiquidName(lType)
                    : wType > 0 ? PbrMaterialRegistry.GetWallDisplayName(wType) : Tr("UI.Materials.AirValue", "Air");
                _hoverTip = $"{cellDesc} -> #{domMat:D2} {PbrMaterialRegistry.GetMaterialName(domMat)} | {Tr("UI.Materials.CursorPickHint", "LMB: Pick | RMB/ESC: Cancel")}";
                if (UiInput.LeftPressed)
                {
                    UiInput.ConsumeLeftClick();
                    _inspectedValid = true;
                    _inspectedTx = hx;
                    _inspectedTy = hy;
                    _inspectedHasTile = hasT;
                    _inspectedTileType = tType;
                    _inspectedWallType = wType;
                    _inspectedLiquidType = lType;
                    _selectedMatId = domMat;
                    _matGridExpanded = false;
                    CancelDrag();
                    _matPickMode = false;
                    _matStatusMsg = Tr("UI.Materials.StatusPicked", "Picked cell ({0}, {1}) -> #{2:D2} {3}",
                        hx, hy, domMat, PbrMaterialRegistry.GetMaterialName(domMat));
                    _matStatusTimer = 180;
                    return;
                }
            }
            if (UiInput.RightPressed || UiInput.LeftPressed)
            {
                if (UiInput.LeftPressed) UiInput.ConsumeLeftClick();
                if (UiInput.RightPressed) UiInput.ConsumeRightClick();
                _matPickMode = false;
                return;
            }
        }

        // Header buttons & title-bar drag (only when no body control owns the drag)
        if (_dragKind == DragKind.None)
        {
            Rectangle closeRect = CloseButtonRect(px, py);
            Rectangle matRect0 = MaterialButtonRect(px, py);
            Rectangle skyRect = SkyButtonRect(px, py);
            Rectangle headerRect = HeaderDragRect(px, py);

            if (!_windowDrag.Dragging)
            {
                if (UiKit.Hovered(closeRect, mouse))
                {
                    _hoverTip = Tr("UI.CloseTooltip", "Close");
                    if (UiInput.TryConsumeLeftClick(closeRect))
                    {
                        Visible = false;
                        return;
                    }
                }

                if (UiKit.Hovered(matRect0, mouse))
                {
                    _hoverTip = Tr("UI.MaterialEditorButtonTip", "Open Material Editor & World Tile Inspector");
                    if (UiInput.TryConsumeLeftClick(matRect0))
                    {
                        _matEditorOpen = !_matEditorOpen;
                        if (!_matEditorOpen) _matPickMode = false;
                        CancelDrag();
                        return;
                    }
                }

                if (UiKit.Hovered(skyRect, mouse))
                {
                    // The header LED below shows the master-switch state; say it in words here so the
                    // off state cannot be mistaken for "the editor is broken".
                    _hoverTip = Sky.SkySettings.Enabled
                        ? Tr("UI.SkyEditorButtonTip", "Open the 24 h sky & sun spline editor")
                        : Tr("UI.SkyEditorButtonTipOff",
                            "Sky takeover OFF (Visual > Sky takeover). Opens editor anyway");
                    if (UiInput.TryConsumeLeftClick(skyRect))
                    {
                        Sky.SkySplineWindow.Visible = !Sky.SkySplineWindow.Visible;
                        return;
                    }
                }
            }

            if (_windowDrag.Update(headerRect, PanelW, PanelH))
                return;
        }

        // Dual Preset dock & Category Tabs (hidden while Material Editor owns the body)
        if (_dragKind == DragKind.None)
        {
            if (_matEditorOpen)
            {
                Rectangle backBtn = MatBackButtonRect(px, py);
                if (UiKit.Hovered(backBtn, mouse))
                {
                    _hoverTip = Tr("UI.Materials.BackTip", "Return to lighting settings tabs");
                    if (UiInput.TryConsumeLeftClick(backBtn))
                    {
                        _matEditorOpen = false;
                        _matPickMode = false;
                        CancelDrag();
                        return;
                    }
                }
            }
            else
            {
                for (int p = 0; p < PresetCount; p++)
                {
                    Rectangle r = PresetRect(px, py, p);
                    if (UiKit.Hovered(r, mouse))
                    {
                        _hoverTip = GetPresetTip(p);
                        bool enabled = p != CustomStyleIndex || HasCustomStyle;
                        if (enabled && UiInput.TryConsumeLeftClick(r)) ApplyPreset(p);
                    }
                }

                for (int p = 0; p < PerfPresetCount; p++)
                {
                    Rectangle r = PerfSwitchSegRect(px, py, p);
                    if (UiKit.Hovered(r, mouse))
                    {
                        _hoverTip = GetPerfPresetTip(p);
                        if (UiInput.TryConsumeLeftClick(r)) ApplyPerfPreset(p);
                    }
                }

                for (int t = 0; t < TabCount; t++)
                {
                    Rectangle r = TabRect(px, py, t, TabCount);
                    if (UiInput.TryConsumeLeftClick(r))
                    {
                        _matEditorOpen = false;
                        _activeTab = t;
                        _matPickMode = false;
                        CancelDrag();
                        Selected = -1;
                        var firstSec = TabSpecs[_activeTab].BasicSections;
                        if (firstSec.Length > 0 && firstSec[0].Entries.Length > 0)
                            Selected = firstSec[0].Entries[0].RowIdx;
                    }
                }
            }
        }

        // Mouse wheel scroll handling
        int scroll = inside ? UiInput.ScrollDelta : 0;
        if (inside && scroll != 0 && _dragKind == DragKind.None)
        {
            UiInput.ConsumeScroll();
            if (_matEditorOpen)
            {
                if (_matGridExpanded)
                {
                    int totalItems = PbrMaterialRegistry.ActiveMaterialIds.Count + 1;
                    float maxGridScroll = GetMatGridMaxScroll(totalItems);
                    _matGridScrollY = Math.Clamp(_matGridScrollY - Math.Sign(scroll) * 34f, 0f, maxGridScroll);
                }
                else
                {
                    _selectedMatId = CycleActiveMaterial(_selectedMatId, scroll > 0 ? -1 : 1);
                }
            }
            else
            {
                float maxScroll = GetMaxScroll(_activeTab);
                if (maxScroll > 0)
                {
                    float step = 32f;
                    _tabScrollY[_activeTab] = Math.Clamp(_tabScrollY[_activeTab] - Math.Sign(scroll) * step, 0f, maxScroll);
                }
            }
        }

        if (_matEditorOpen)
        {
            UpdateMaterialInteraction(mouse, leftDown, px, py);
        }
        else
        {
            if (_activeTab == TabDiag && _dragKind == DragKind.None)
            {
                // Bottom board buttons (HUD toggle + stats reset + path bench) live on the Diagnostics tab.
                Rectangle board = BottomBoardRect(px, py);
                Rectangle hudBtn = BoardHudButtonRect(board);
                if (UiKit.Hovered(hudBtn, mouse))
                {
                    _hoverTip = Tr("UI.HudToggleTooltip", "Toggle Mini Performance HUD overlay on screen");
                    if (UiInput.TryConsumeLeftClick(hudBtn))
                    {
                        RcProfiler.ShowMiniHud = !RcProfiler.ShowMiniHud;
                    }
                }
                if (Values[RelightViewRow] <= 0.5f)
                {
                    Rectangle rstBtn = BoardResetButtonRect(board);
                    if (UiKit.Hovered(rstBtn, mouse))
                    {
                        _hoverTip = Tr("UI.Telemetry.ResetTooltip", "Reset rolling frame-time / percentile window and diagnostic ring");
                        if (UiInput.TryConsumeLeftClick(rstBtn))
                        {
                            RcProfiler.ResetStats();
                            RcDiag.Reset();
                        }
                    }

                    Rectangle benchBtn = BoardBenchButtonRect(board);
                    if (UiKit.Hovered(benchBtn, mouse))
                    {
                        _hoverTip = Tr("UI.Bench.OpenTooltip", "Open deterministic fixed-path recorder & A/B benchmark window");
                        if (UiInput.TryConsumeLeftClick(benchBtn))
                        {
                            PathBenchWindow.Visible = !PathBenchWindow.Visible;
                        }
                    }
                }
            }

            Rectangle listVp = GetListViewport(_activeTab, px, py);
            int contentH = BuildTabSlots(_activeTab);
            float maxScroll = Math.Max(0f, contentH - listVp.Height);
            _tabScrollY[_activeTab] = Math.Clamp(_tabScrollY[_activeTab], 0f, maxScroll);
            int scrollY = (int)_tabScrollY[_activeTab];

            int rowW = (maxScroll > 0) ? listVp.Width - 12 : listVp.Width;

            // Scrollbar track & thumb interaction
            if (maxScroll > 0)
            {
                Rectangle trackRect = ScrollTrackRect(listVp);
                Rectangle thumbRect = ScrollThumbRect(listVp, trackRect, contentH, _tabScrollY[_activeTab], maxScroll);
                int thumbH = thumbRect.Height;
                int trackH = trackRect.Height;

                if (_dragKind == DragKind.None)
                {
                    if (UiInput.TryConsumeLeftClick(thumbRect))
                    {
                        _dragKind = DragKind.Scrollbar;
                        _dragScrollStartY = mouse.Y;
                        _dragScrollStartVal = _tabScrollY[_activeTab];
                    }
                    else if (UiInput.TryConsumeLeftClick(trackRect))
                    {
                        float frac = Math.Clamp((mouse.Y - trackRect.Y - thumbH * 0.5f) / Math.Max(1f, trackH - thumbH), 0f, 1f);
                        _tabScrollY[_activeTab] = frac * maxScroll;
                        _dragKind = DragKind.Scrollbar;
                        _dragScrollStartY = mouse.Y;
                        _dragScrollStartVal = _tabScrollY[_activeTab];
                    }
                }

                if (_dragKind == DragKind.Scrollbar && leftDown)
                {
                    float dy = mouse.Y - _dragScrollStartY;
                    float scrollPerPx = maxScroll / Math.Max(1f, trackH - thumbH);
                    _tabScrollY[_activeTab] = Math.Clamp(_dragScrollStartVal + dy * scrollPerPx, 0f, maxScroll);
                    return;
                }
            }

            bool mouseInList = UiKit.Hovered(listVp, mouse);
            for (int s = 0; s < _slots.Count; s++)
            {
                LayoutSlot slot = _slots[s];
                if (slot.Kind == SlotKind.Row)
                {
                    int i = slot.RowIdx;
                    ref Row row = ref Rows[i];
                    Rectangle rowRect = RowRectAtY(listVp, rowW, scrollY, slot.Y, slot.Indent);
                    Rectangle ctrlRect = RowCtrlRect(rowRect);

                    bool inView = rowRect.Bottom >= listVp.Y && rowRect.Y <= listVp.Bottom;
                    bool draggingThis = _dragKind == DragKind.RowSlider && _dragTarget == i;

                    if (draggingThis || (_dragKind == DragKind.None && inView && mouseInList && UiKit.Hovered(rowRect, mouse)))
                    {
                        Selected = i;
                        string inactiveTag = slot.IsActive ? "" : $" ({Tr("UI.Common.InactiveParent", "Parent OFF")})";
                        _hoverTip = $"{row.Tooltip}{inactiveTag}  [{Tr("UI.ResetSuffix", "Reset to")}: {FormatRowDisplayValue(i, Defaults[i])}]";

                        if (_dragKind == DragKind.None)
                        {
                            if (UiInput.TryConsumeRightClick(rowRect))
                            {
                                Values[i] = Defaults[i];
                                CommitValue(i);
                            }
                            else if (UiInput.TryConsumeLeftClick(rowRect))
                            {
                                if (row.IsBool || row.EnumLabels != null)
                                {
                                    AdjustRow(i, 1);
                                }
                                else
                                {
                                    // Pressing a locked slider unlocks it immediately, before the drag
                                    // produces a value, so the first pixel of travel is not discarded.
                                    _dragKind = DragKind.RowSlider;
                                    _dragTarget = i;
                                    ClearAuto(i);
                                }
                            }
                        }
                    }

                    if (_dragKind == DragKind.RowSlider && _dragTarget == i && leftDown && !row.IsBool && row.EnumLabels == null)
                    {
                        ClearAuto(i);
                        float t = UiSlider.NormFromMouse(mouse, ctrlRect);
                        float stepped = UiSlider.Quantize(row.Min + t * (row.Max - row.Min), row.Min, row.Max, row.Step);
                        if (i == PrecisionRow) stepped = SnapPrecision((int)MathF.Round(stepped));
                        if (MathF.Abs(Values[i] - stepped) > 1e-4f)
                        {
                            Values[i] = stepped;
                            CommitValue(i);
                        }
                    }
                }
                else if (slot.Kind == SlotKind.Fold)
                {
                    Rectangle foldRect = FoldRowRectAtY(listVp, rowW, scrollY, slot.Y);
                    bool inView = foldRect.Bottom >= listVp.Y && foldRect.Y <= listVp.Bottom;

                    if (_dragKind == DragKind.None && inView && mouseInList && UiKit.Hovered(foldRect, mouse))
                    {
                        Selected = -1;
                        _hoverTip = Tr("UI.AdvancedTip", "Left-Click to toggle Advanced Options | Right-Click to toggle for all tabs");
                        if (UiInput.TryConsumeLeftClick(foldRect))
                        {
                            _tabAdvancedOpen[_activeTab] = !_tabAdvancedOpen[_activeTab];
                            _tabScrollY[_activeTab] = Math.Clamp(_tabScrollY[_activeTab], 0f, GetMaxScroll(_activeTab));
                            break;
                        }
                        else if (UiInput.TryConsumeRightClick(foldRect))
                        {
                            bool target = !_tabAdvancedOpen[_activeTab];
                            for (int t = 0; t < _tabAdvancedOpen.Length; t++)
                            {
                                _tabAdvancedOpen[t] = target;
                                _tabScrollY[t] = Math.Clamp(_tabScrollY[t], 0f, GetMaxScroll(t));
                            }
                            break;
                        }
                    }
                }
            }
        }
    }

    /// <summary>Draw into a batch the caller already began - this is what the tML
    /// interface layer calls, so the panel is composited with the rest of the UI and
    /// the mouse cursor is drawn on top of it.</summary>
    public static void DrawInBatch(SpriteBatch sb)
    {
        UpdateMouseInteraction();
        if (!Visible) return;
        DrawContent(sb);
    }

    private static void DrawContent(SpriteBatch sb)
    {
        var font = FontAssets.MouseText.Value;
        var pxTex = TextureAssets.MagicPixel.Value;
        int x = (int)_windowDrag.Pos.X;
        int y = (int)_windowDrag.Pos.Y;
        Vector2 mouse = MouseUi;

        // Drop shadow + Main Window Frame
        sb.Draw(pxTex, new Rectangle(x + 4, y + 4, PanelW, PanelH), new Color(0, 0, 0, 150));
        UiKit.Box(sb, pxTex, new Rectangle(x, y, PanelW, PanelH), new Color(16, 20, 32, 244), UiPalette.FrameBorder, 2);

        // Header Bar
        sb.Draw(pxTex, new Rectangle(x + 2, y + 2, PanelW - 4, 30), new Color(26, 34, 54));

        // Material editor toggle button left of Sky button
        Rectangle matBtn = MaterialButtonRect(x, y);
        bool matHover = UiKit.Hovered(matBtn, mouse);
        UiKit.Box(sb, pxTex, matBtn,
            _matEditorOpen ? new Color(52, 92, 152) : (matHover ? new Color(46, 76, 118) : new Color(28, 40, 62)),
            _matEditorOpen ? new Color(168, 214, 255) : (matHover ? new Color(145, 215, 255) : new Color(72, 102, 148)), 1);
        UiKit.Centered(sb, font, Tr("UI.MaterialEditorButton", "Materials"), matBtn,
            _matEditorOpen ? UiPalette.TextActive : (matHover ? Color.White : new Color(185, 232, 220)), 0.62f);

        // Sky editor entry: a real header control (not a footer/tooltip row), left of [X].
        Rectangle skyBtn = SkyButtonRect(x, y);
        bool skyHover = UiKit.Hovered(skyBtn, mouse);
        bool skyOpen = Sky.SkySplineWindow.Visible;
        bool skyOn = Sky.SkySettings.Enabled;
        Color skyFill = !skyOn ? (skyHover ? new Color(58, 42, 52) : new Color(36, 28, 38))
            : skyOpen ? new Color(52, 92, 152)
            : skyHover ? new Color(46, 60, 92) : new Color(30, 40, 62);
        UiKit.Box(sb, pxTex, skyBtn, skyFill,
            !skyOn ? new Color(122, 74, 88)
            : skyOpen ? new Color(168, 214, 255) : new Color(72, 92, 132), 1);
        // Master-switch LED: green = the takeover is driving the sky again, red = vanilla.
        // Visible without opening any tab, which the mirror row in the Perf & Debug tab cannot do.
        sb.Draw(pxTex, new Rectangle(skyBtn.X + 3, skyBtn.Y + 7, 3, skyBtn.Height - 14),
            skyOn ? new Color(96, 220, 150) : new Color(214, 92, 92));
        UiKit.Centered(sb, font, Tr("UI.SkyEditorButton", "Sky Edit"), skyBtn,
            !skyOn ? new Color(178, 168, 172)
            : skyOpen ? UiPalette.TextActive : new Color(205, 220, 245), 0.62f);

        // Title yields to the buttons instead of drawing underneath them.
        string headerTitle = Tr("UI.PanelTitle", "Radiance Cascades GI — Control Panel");
        float titleMax = matBtn.X - (x + 12f) - 8f;
        Utils.DrawBorderString(sb, UiKit.FitText(font, headerTitle, titleMax, 0.68f),
            new Vector2(x + 12f, y + 8f), new Color(255, 228, 130), 0.68f);

        // Close Button [X]
        Rectangle closeRect = CloseButtonRect(x, y);
        bool closeHover = UiKit.Hovered(closeRect, mouse);
        UiKit.Box(sb, pxTex, closeRect, closeHover ? new Color(185, 48, 58) : new Color(44, 52, 76), new Color(115, 135, 180), 1);
        Utils.DrawBorderString(sb, "X", new Vector2(closeRect.X + 7f, closeRect.Y + 3f), Color.White, 0.76f);

        if (_matEditorOpen)
        {
            // Explicit Material Editor mode banner so users always know they are in a full-body sub-view
            Rectangle banner = MatBannerRect(x, y);
            UiKit.Box(sb, pxTex, banner, new Color(22, 32, 52), new Color(68, 96, 146), 1);
            Rectangle backBtn = MatBackButtonRect(x, y);
            bool backHover = UiKit.Hovered(backBtn, mouse);
            UiKit.Box(sb, pxTex, backBtn,
                backHover ? new Color(58, 108, 176) : new Color(40, 78, 136),
                backHover ? new Color(168, 218, 255) : new Color(110, 165, 232), 1);
            UiKit.Centered(sb, font, UiKit.FitText(font, Tr("UI.Materials.BackButton", "< Back"), backBtn.Width - 6f, 0.64f),
                backBtn, Color.White, 0.64f);
            string matBannerTitle = UiKit.FitText(font, Tr("UI.Materials.BannerTitle", "Material Editor & World Inspector"),
                backBtn.X - (banner.X + 10f) - 8f, 0.68f);
            Utils.DrawBorderString(sb, matBannerTitle, new Vector2(banner.X + 10f, banner.Y + 5f),
                new Color(185, 232, 220), 0.68f);

            DrawMaterialContent(sb, font, pxTex, x, y, mouse);
        }
        else
        {
            // Row 1: Visual Style Presets (orthogonal to performance tiers)
            Rectangle styleLblRect = StyleLabelRect(x, y);
            Utils.DrawBorderString(sb, UiKit.FitText(font, Tr("UI.Presets.StyleLabel", "Style"), styleLblRect.Width - 2f, 0.66f),
                new Vector2(styleLblRect.X + 2f, styleLblRect.Y + 4f), new Color(165, 185, 215), 0.66f);
            int activeStyle = GetActiveStylePreset();
            for (int p = 0; p < PresetCount; p++)
            {
                Rectangle r = PresetRect(x, y, p);
                bool enabled = p != CustomStyleIndex || HasCustomStyle;
                bool active = enabled && p == activeStyle;
                bool hover = enabled && UiKit.Hovered(r, mouse);
                Color fill = !enabled
                    ? new Color(20, 25, 38)
                    : active
                        ? (hover ? new Color(56, 108, 178) : new Color(44, 88, 150))
                        : (hover ? UiPalette.ButtonHoverFill : UiPalette.ButtonFill);
                Color border = !enabled
                    ? new Color(44, 56, 80)
                    : active
                        ? new Color(156, 212, 255)
                        : (hover ? new Color(145, 198, 255) : new Color(66, 86, 128));
                Color textCol = !enabled
                    ? new Color(105, 118, 145)
                    : (active || hover ? Color.White : new Color(205, 220, 245));
                UiKit.Box(sb, pxTex, r, fill, border, 1);
                UiKit.Centered(sb, font, UiKit.FitText(font, GetPresetName(p), r.Width - 6f, 0.68f), r, textCol, 0.68f);
            }

            // Row 2: Performance Tier Presets (always visible right beneath style presets)
            Rectangle perfLblRect = PerfLabelRect(x, y);
            Utils.DrawBorderString(sb, UiKit.FitText(font, Tr("UI.PerfPresets.PerfLabel", "Perf"), perfLblRect.Width - 2f, 0.66f),
                new Vector2(perfLblRect.X + 2f, perfLblRect.Y + 4f), new Color(155, 212, 185), 0.66f);
            int activePerf = GetActivePerfPreset();
            for (int p = 0; p < PerfPresetCount; p++)
            {
                Rectangle seg = PerfSwitchSegRect(x, y, p);
                bool active = p == activePerf;
                bool hover = UiKit.Hovered(seg, mouse);
                Color segFill = active
                    ? (hover ? new Color(46, 126, 94) : new Color(36, 102, 76))
                    : (hover ? UiPalette.ButtonHoverFill : UiPalette.ButtonFill);
                Color segBorder = active
                    ? new Color(115, 232, 172)
                    : (hover ? new Color(125, 210, 175) : new Color(60, 84, 116));
                UiKit.Box(sb, pxTex, seg, segFill, segBorder, 1);
                UiKit.Centered(sb, font, UiKit.FitText(font, GetPerfPresetName(p), seg.Width - 6f, 0.68f), seg,
                    active || hover ? Color.White : new Color(195, 215, 232), 0.68f);
            }

            // 5 Category Tabs Row
            for (int t = 0; t < TabCount; t++)
            {
                Rectangle r = TabRect(x, y, t, TabCount);
                bool active = t == _activeTab;
                bool hover = UiKit.Hovered(r, mouse);
                UiKit.Box(sb, pxTex, r,
                    active ? new Color(62, 104, 172) : (hover ? new Color(36, 46, 72) : new Color(22, 28, 44)),
                    active ? new Color(168, 214, 255) : new Color(56, 72, 108), 1);
                UiKit.Centered(sb, font, UiKit.FitText(font, GetTabName(t), r.Width - 6f, 0.66f), r,
                    active ? UiPalette.TextActive : new Color(180, 195, 220), 0.66f);
            }

            if (Values[AutoHierarchyRow] > 0.5f &&
                (Main.screenWidth != _lastSolveW || Main.screenHeight != _lastSolveH ||
                 MathF.Abs(Main.GameViewMatrix.Zoom.X - _lastSolveZoom) > 1e-3f))
            {
                _lastSolveW = Main.screenWidth;
                _lastSolveH = Main.screenHeight;
                _lastSolveZoom = Main.GameViewMatrix.Zoom.X;
                AutoSolveHierarchy();
            }

            Rectangle listVp = GetListViewport(_activeTab, x, y);
            int contentH = BuildTabSlots(_activeTab);
            float maxScroll = Math.Max(0f, contentH - listVp.Height);
            _tabScrollY[_activeTab] = Math.Clamp(_tabScrollY[_activeTab], 0f, maxScroll);
            int scrollY = (int)_tabScrollY[_activeTab];
            int rowW = (maxScroll > 0) ? listVp.Width - 12 : listVp.Width;

            // Scissored rows drawing
            _scissorRasterizer ??= new RasterizerState
            {
                CullMode = CullMode.None,
                ScissorTestEnable = true
            };
            var oldScissor = sb.GraphicsDevice.ScissorRectangle;
            bool outerEnded = false;
            bool scissorBegun = false;
            try
            {
                sb.End();
                outerEnded = true;
                sb.GraphicsDevice.ScissorRectangle = GetScreenScissor(sb, listVp);

                sb.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp,
                    DepthStencilState.None, _scissorRasterizer, null, Main.UIScaleMatrix);
                scissorBegun = true;

                bool mouseInList = UiKit.Hovered(listVp, mouse);
                for (int s = 0; s < _slots.Count; s++)
                {
                    LayoutSlot slot = _slots[s];
                    if (slot.Kind == SlotKind.Section)
                    {
                        Rectangle secRect = SectionHeaderRectAtY(listVp, rowW, scrollY, slot.Y);
                        if (secRect.Bottom < listVp.Y || secRect.Y > listVp.Bottom) continue;

                        Color barCol = slot.AdvCount > 0 ? new Color(110, 150, 215) : new Color(92, 178, 255);
                        Color txtCol = slot.AdvCount > 0 ? new Color(152, 172, 206) : new Color(160, 198, 238);
                        sb.Draw(pxTex, new Rectangle(secRect.X + 2, secRect.Y + 4, 3, 11), barCol);
                        string secTitle = UiKit.FitText(font, Tr(slot.TitleKey, slot.TitleFallback), secRect.Width - 14f, 0.64f);
                        Utils.DrawBorderString(sb, secTitle, new Vector2(secRect.X + 9f, secRect.Y + 2f), txtCol, 0.64f);
                        continue;
                    }

                    if (slot.Kind == SlotKind.Fold)
                    {
                        Rectangle foldRect = FoldRowRectAtY(listVp, rowW, scrollY, slot.Y);
                        if (foldRect.Bottom < listVp.Y || foldRect.Y > listVp.Bottom) continue;

                        bool isOpen = _tabAdvancedOpen[_activeTab];
                        bool isHover = mouseInList && UiKit.Hovered(foldRect, mouse);
                        Color bg = isHover ? new Color(34, 46, 75, 230) : new Color(22, 30, 48, 200);
                        Color border = isHover ? new Color(110, 160, 240) : new Color(55, 75, 115);
                        UiKit.Box(sb, pxTex, foldRect, bg, border, 1);

                        string hint = isOpen
                            ? Tr("UI.AdvancedHintOpen", "[Collapse]")
                            : Tr("UI.AdvancedHint", "[Expand]");
                        Vector2 hintSize = font.MeasureString(hint) * 0.62f;

                        string title = isOpen
                            ? Tr("UI.AdvancedOpen", "▼ Advanced Options (Click to collapse)")
                            : Tr("UI.AdvancedClosed", "▶ Advanced Options ({0} items)", slot.AdvCount);
                        float titleMaxW = Math.Max(40f, foldRect.Width - hintSize.X - 24f);
                        Color textColor = isHover ? new Color(255, 235, 140) : (isOpen ? new Color(210, 230, 255) : new Color(175, 195, 225));
                        Utils.DrawBorderString(sb, UiKit.FitText(font, title, titleMaxW, 0.68f),
                            new Vector2(foldRect.X + 10, foldRect.Y + MathF.Max(2f, (foldRect.Height - 16f) * 0.5f)), textColor, 0.68f);

                        Utils.DrawBorderString(sb, hint, new Vector2(foldRect.Right - hintSize.X - 10, foldRect.Y + MathF.Max(2f, (foldRect.Height - 16f) * 0.5f)),
                            isHover ? new Color(255, 220, 120) : new Color(140, 165, 195), 0.62f);
                        continue;
                    }

                    // SlotKind.Row
                    int i = slot.RowIdx;
                    ref Row row = ref Rows[i];
                    Rectangle rowRect = RowRectAtY(listVp, rowW, scrollY, slot.Y, slot.Indent);
                    if (rowRect.Bottom < listVp.Y || rowRect.Y > listVp.Bottom) continue;

                    // Vertical hierarchy guide bar for indented child rows
                    if (slot.Indent > 0)
                    {
                        int guideX = rowRect.X - 6;
                        Color guideCol = slot.IsActive ? new Color(62, 92, 142, 190) : new Color(46, 56, 78, 120);
                        sb.Draw(pxTex, new Rectangle(guideX, rowRect.Y, 2, rowRect.Height), guideCol);
                    }

                    bool hover = mouseInList && UiKit.Hovered(rowRect, mouse);
                    bool sel = i == Selected;
                    bool active = slot.IsActive;
                    bool isTestRow = i == RefRaymarchRow;

                    Color boxBg = !active
                        ? (hover ? new Color(24, 28, 42, 185) : new Color(16, 19, 30, 155))
                        : hover
                            ? new Color(36, 46, 74, 235)
                            : (sel ? new Color(28, 36, 58, 220) : (row.IsAdvanced ? new Color(18, 22, 35, 185) : new Color(22, 26, 40, 195)));
                    Color boxBorder = !active
                        ? (hover ? new Color(74, 88, 118) : new Color(32, 38, 54))
                        : hover
                            ? UiPalette.FocusBorder
                            : isTestRow
                                ? new Color(180, 128, 56)
                                : (sel ? new Color(70, 94, 142) : (row.IsAdvanced ? new Color(35, 46, 68) : new Color(40, 52, 78)));

                    UiKit.Box(sb, pxTex, rowRect, boxBg, boxBorder, 1);

                    Rectangle ctrlRect = RowCtrlRect(rowRect);
                    float labelX = rowRect.X + 9f;
                    float labelMaxW = Math.Max(32f, ctrlRect.X - labelX - 6f);
                    string labelText = UiKit.FitText(font, row.Label, labelMaxW, 0.70f);
                    Color labelColor = !active
                        ? (hover ? new Color(145, 156, 176) : new Color(112, 122, 142))
                        : hover
                            ? Color.White
                            : (sel ? new Color(255, 235, 150) : (row.IsAdvanced ? new Color(195, 205, 222) : new Color(212, 222, 238)));
                    Utils.DrawBorderString(sb, labelText, new Vector2(labelX, rowRect.Y + MathF.Max(3f, (rowRect.Height - 16f) * 0.5f)),
                        labelColor, 0.70f);

                    float val = Values[i];

                    if (row.IsBool)
                    {
                        bool isOn = val > 0.5f;
                        int pillW = (i == AutoFogRow) ? 98 : 74;
                        Rectangle pill = new(ctrlRect.Right - pillW - 2, ctrlRect.Y + 1, pillW, ctrlRect.Height - 2);
                        Color pillFill = !active
                            ? (isOn ? new Color(28, 72, 54) : new Color(42, 30, 38))
                            : (isOn ? new Color(40, 136, 90) : new Color(68, 40, 52));
                        Color pillBorder = !active
                            ? (isOn ? new Color(64, 126, 94) : new Color(84, 56, 68))
                            : (isOn ? new Color(110, 235, 165) : new Color(145, 82, 98));
                        UiKit.Box(sb, pxTex, pill, pillFill, pillBorder, 1);
                        string text = i switch
                        {
                            AutoHierarchyRow => isOn ? Tr("UI.Common.Auto", "AUTO") : Tr("UI.Common.Manual", "MANUAL"),
                            AutoFogRow => isOn ? Tr("UI.Common.AutoRec", "AUTO (Rec)") : Tr("UI.Common.Manual", "MANUAL"),
                            _ => isOn ? Tr("UI.Common.On", "ON") : Tr("UI.Common.Off", "OFF"),
                        };
                        float pillScale = (i == AutoFogRow) ? 0.62f : 0.68f;
                        UiKit.Centered(sb, font, UiKit.FitText(font, text, pill.Width - 6f, pillScale), pill,
                            active ? Color.White : new Color(165, 175, 190), pillScale);
                    }
                    else if (row.EnumLabels != null)
                    {
                        UiKit.Box(sb, pxTex, ctrlRect,
                            active ? new Color(14, 18, 30) : new Color(14, 16, 24),
                            active ? new Color(74, 98, 148) : new Color(48, 58, 82), 1);
                        int idx = Math.Clamp((int)MathF.Round(val), 0, row.EnumLabels.Length - 1);
                        string enumText = UiKit.FitText(font, GetEnumLabel(i, idx), ctrlRect.Width - 8f, 0.66f);
                        UiKit.Centered(sb, font, enumText, ctrlRect,
                            active ? new Color(150, 225, 255) : new Color(112, 136, 160), 0.66f);
                    }
                    else
                    {
                        bool isAutoVal = IsAuto(i);
                        float drawVal = val;
                        if (isAutoVal)
                        {
                            drawVal = Rows[i].Mirror switch
                            {
                                RowMirror.FogStrength => Sky.FogDynamics.LastState.FogStrength,
                                RowMirror.FogTyndall => Sky.FogDynamics.LastState.FogTyndall,
                                _ => val,
                            };
                        }

                        Color barFill = !active ? new Color(44, 62, 92, 130) : new Color(56, 122, 205, 215);
                        Color thumbFill = !active ? new Color(120, 135, 155) : new Color(215, 240, 255);
                        UiSlider.DrawInset(sb, pxTex, ctrlRect, UiSlider.Norm(drawVal, row.Min, row.Max),
                            UiPalette.SunkenFill, active ? UiPalette.TrackBorder : new Color(42, 50, 70),
                            barFill, thumbFill);

                        string valStr = FormatRowDisplayValue(i, drawVal);
                        string displayVal = isAutoVal ? $"{valStr} ({Tr("UI.Common.Auto", "Auto")})" : valStr;
                        Color valColor = !active
                            ? new Color(130, 142, 162)
                            : (isAutoVal ? new Color(130, 230, 255) : Color.White);
                        UiKit.Centered(sb, font, UiKit.FitText(font, displayVal, ctrlRect.Width - 8f, 0.70f), ctrlRect, valColor, 0.70f);
                    }
                }

                // End scissored batch before leaving try so normal flush errors still unwind cleanly
                sb.End();
                scissorBegun = false;
            }
            finally
            {
                if (scissorBegun)
                {
                    try { sb.End(); } catch { }
                }
                sb.GraphicsDevice.ScissorRectangle = oldScissor;
                if (outerEnded)
                {
                    try
                    {
                        sb.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp,
                            DepthStencilState.None, RasterizerState.CullNone, null, Main.UIScaleMatrix);
                    }
                    catch { }
                }
            }

            // Scrollbar (if needed)
            if (maxScroll > 0)
            {
                Rectangle trackRect = ScrollTrackRect(listVp);
                Rectangle thumbRect = ScrollThumbRect(listVp, trackRect, contentH, _tabScrollY[_activeTab], maxScroll);

                bool mouseInList = UiKit.Hovered(listVp, mouse);
                bool thumbHover = mouseInList && UiKit.Hovered(thumbRect, mouse);

                UiKit.Box(sb, pxTex, trackRect, new Color(14, 18, 28, 160), new Color(42, 56, 85, 180), 1);

                bool scrollbarActive = _dragKind == DragKind.Scrollbar;
                Color thumbCol = (scrollbarActive || thumbHover) ? new Color(110, 165, 245) : new Color(68, 96, 148);
                Color thumbBorder = (scrollbarActive || thumbHover) ? new Color(160, 210, 255) : new Color(90, 125, 185);
                UiKit.Box(sb, pxTex, thumbRect, thumbCol, thumbBorder, 1);
            }

            // Bottom board in Diagnostics tab (Debug Legend when Relight view > 0, else Performance Telemetry)
            if (_activeTab == TabDiag)
            {
                if ((int)MathF.Round(Values[RelightViewRow]) > 0)
                    DrawDebugLegend(sb, font, pxTex, BottomBoardRect(x, y));
                else
                    DrawPerfProfilingBoard(sb, font, pxTex, BottomBoardRect(x, y));
            }
        }

        // Footer Tooltip Bar (explicit 2-line wrap so Terraria's DrawBorderString never overflows)
        Rectangle footer = FooterRect(x, y);
        UiKit.Box(sb, pxTex, footer, new Color(12, 15, 24, 242), new Color(50, 64, 96), 1);
        string displayTip = string.IsNullOrEmpty(_hoverTip) ? DefaultHoverTip : _hoverTip;
        Color tipColor = new Color(175, 205, 240);
        if (_matStatusTimer > 0)
        {
            _matStatusTimer--;
            displayTip = _matStatusMsg;
            tipColor = new Color(255, 235, 120);
        }
        UiKit.DrawWrapped(sb, font, displayTip,
            new Rectangle(footer.X + 8, footer.Y + 4, footer.Width - 16, footer.Height - 6),
            tipColor, 0.62f, maxLines: 2, lineGap: 0f);

        if (_matEditorOpen && _matPickMode && !UiKit.Hovered(new Rectangle(x, y, PanelW, PanelH), mouse))
            DrawMatPickOverlay(sb, font, pxTex, mouse);
    }

    private const int MatInspectorY = 294;
    private const int MatInspectorH = 194;
    private static Rectangle MatInspectorRect(int x, int y) => new(x + 12, y + MatInspectorY, PanelW - 24, MatInspectorH);
    private static Rectangle MatPickBtnRect(Rectangle card) => new(card.Right - 148, card.Y + 3, 142, 22);
    private static Rectangle MatTileCardRect(Rectangle card) => new(card.X + 6, card.Y + 30, card.Width - 12, 54);
    private static Rectangle MatWallCardRect(Rectangle card) => new(card.X + 6, card.Y + 88, card.Width - 12, 54);
    private static Rectangle MatCellFooterRect(Rectangle card) => new(card.X + 6, card.Y + 146, card.Width - 12, 42);
    /// <summary>The "Select" button in the cell footer. Single source for both the hit test
    /// (UpdateMaterialInteraction) and the draw pass, which used to repeat the magic numbers.</summary>
    private static Rectangle MatLiquidJumpRect(Rectangle footer) => new(footer.Right - 58, footer.Y + 3, 54, 18);
    private static Rectangle MatSlotJumpRect(Rectangle slot) => new(slot.Right - 178, slot.Bottom - 24, 52, 20);
    private static Rectangle MatSlotBindRect(Rectangle slot) => new(slot.Right - 122, slot.Bottom - 24, 68, 20);
    private static Rectangle MatSlotResetRect(Rectangle slot) => new(slot.Right - 50, slot.Bottom - 24, 46, 20);

    private static bool TryGetHoveredWorldTile(out int tx, out int ty)
    {
        tx = -1; ty = -1;
        if (Main.gameMenu || Main.maxTilesX <= 0 || Main.maxTilesY <= 0)
            return false;
        Vector2 rawScreen = Main.MouseScreen * Math.Max(0.01f, Main.UIScale);
        var vm = Main.GameViewMatrix;
        Vector2 worldPos = vm != null
            ? Vector2.Transform(rawScreen, Matrix.Invert(vm.TransformationMatrix)) + Main.screenPosition
            : rawScreen + Main.screenPosition;
        tx = (int)MathF.Floor(worldPos.X * (1f / 16f));
        ty = (int)MathF.Floor(worldPos.Y * (1f / 16f));
        return (uint)tx < (uint)Main.maxTilesX && (uint)ty < (uint)Main.maxTilesY;
    }

    private static void ReadWorldCell(int tx, int ty,
        out bool hasTile, out int tileType, out int wallType, out int liquidType, out int dominantMat)
    {
        Tile t = Main.tile[tx, ty];
        hasTile = t.HasTile;
        tileType = hasTile ? t.TileType : -1;
        wallType = t.WallType;
        liquidType = t.LiquidAmount > 0 ? t.LiquidType : -1;
        dominantMat = hasTile ? PbrMaterialRegistry.TileMaterial(tileType)
            : liquidType >= 0 ? PbrMaterialRegistry.LiquidMaterial(liquidType)
            : wallType > 0 ? PbrMaterialRegistry.WallMaterial(wallType)
            : (int)PbrMaterialRegistry.MatId.Air;
    }

    private static string GetLiquidName(int kind) => kind switch
    {
        1 => Tr("UI.Materials.LiqLava", "Lava"),
        2 => Tr("UI.Materials.LiqHoney", "Honey"),
        3 => Tr("UI.Materials.LiqShimmer", "Shimmer"),
        _ => Tr("UI.Materials.LiqWater", "Water"),
    };

    private static void DrawMatPickOverlay(SpriteBatch sb, DynamicSpriteFont font, Texture2D pxTex, Vector2 mouse)
    {
        if (!TryGetHoveredWorldTile(out int tx, out int ty)) return;
        var vm = Main.GameViewMatrix;
        if (vm != null)
        {
            float invUi = 1f / Math.Max(0.01f, Main.UIScale);
            Vector2 p0 = Vector2.Transform(new Vector2(tx * 16f, ty * 16f) - Main.screenPosition, vm.TransformationMatrix) * invUi;
            Vector2 p1 = Vector2.Transform(new Vector2((tx + 1) * 16f, (ty + 1) * 16f) - Main.screenPosition, vm.TransformationMatrix) * invUi;
            Rectangle reticle = new(
                (int)MathF.Round(MathF.Min(p0.X, p1.X)),
                (int)MathF.Round(MathF.Min(p0.Y, p1.Y)),
                Math.Max(4, (int)MathF.Round(MathF.Abs(p1.X - p0.X))),
                Math.Max(4, (int)MathF.Round(MathF.Abs(p1.Y - p0.Y))));
            UiKit.Box(sb, pxTex, reticle, new Color(255, 224, 90, 45), new Color(255, 230, 95, 240), 2);
        }

        ReadWorldCell(tx, ty, out _, out int tType, out int wType, out int lType, out int domMat);
        string srcName = tType >= 0
            ? PbrMaterialRegistry.GetTileDisplayName(tType)
            : lType >= 0 ? GetLiquidName(lType)
            : wType > 0 ? PbrMaterialRegistry.GetWallDisplayName(wType) : Tr("UI.Materials.AirValue", "Air");
        string text = $"{srcName} -> #{domMat:D2} {PbrMaterialRegistry.GetMaterialName(domMat)}";
        Vector2 sz = font.MeasureString(text) * 0.62f;
        int bx = Math.Clamp((int)mouse.X + 16, 4, Math.Max(4, ViewW - (int)sz.X - 28));
        int by = Math.Clamp((int)mouse.Y + 18, 4, Math.Max(4, ViewH - 28));
        Rectangle pill = new(bx, by, (int)sz.X + 20, 22);
        UiKit.Box(sb, pxTex, pill, new Color(14, 18, 30, 235), new Color(255, 224, 100), 1);
        var m = PbrMaterialRegistry.GetMaterial(domMat);
        UiKit.Box(sb, pxTex, new Rectangle(pill.X + 5, pill.Y + 5, 10, 12), UiKit.Rgb(m.Albedo), Color.White * 0.7f, 1);
        Utils.DrawBorderString(sb, text, new Vector2(pill.X + 19f, pill.Y + 3f), new Color(255, 242, 165), 0.62f);
    }

    private const int MatGridCols = 4;
    private const int MatGridPanelY = 104;
    private const int MatGridPanelH = 446;
    private const int MatPropStartY = 108;
    private const int MatPropStep = 28;
    private static int MatFlagsY(int propCount) => MatPropStartY + propCount * MatPropStep + 6;
    private static int MatBtnY(int propCount) => MatFlagsY(propCount) + 32;

    private enum MatPropId : byte
    {
        Absorption = 0,
        Roughness = 1,
        EmitScale = 2,
        SkyOpenness = 3,
        AcrylicTint = 4,
    }

    private readonly struct MatPropDesc
    {
        public readonly MatPropId Id;
        public readonly string Name;
        public readonly float Min, Max, Step;
        public readonly Color BarColor;
        public readonly string Tip;

        public MatPropDesc(MatPropId id, string name, float min, float max, float step, Color barColor, string tip)
        {
            Id = id; Name = name; Min = min; Max = max; Step = step; BarColor = barColor; Tip = tip;
        }
    }

    private delegate float MatPropGetter(in PbrMaterialRegistry.SemanticMat m);
    private delegate void MatPropSetter(ref PbrMaterialRegistry.SemanticMat m, float val);

    private readonly struct MatPropSpec
    {
        public readonly MatPropId Id;
        public readonly string NameKey, NameFallback, TipKey, TipFallback;
        public readonly float Min, Max, Step;
        public readonly Color BarColor;
        public readonly MatPropGetter Get;
        public readonly MatPropSetter Set;

        public MatPropSpec(MatPropId id, string nameKey, string nameFallback, float min, float max, float step,
            Color barColor, string tipKey, string tipFallback, MatPropGetter get, MatPropSetter set)
        {
            Id = id; NameKey = nameKey; NameFallback = nameFallback; Min = min; Max = max; Step = step;
            BarColor = barColor; TipKey = tipKey; TipFallback = tipFallback; Get = get; Set = set;
        }
    }

    private static readonly MatPropSpec[] MatPropSpecs =
    [
        new(MatPropId.Absorption, "UI.Materials.PropAbsorption", "Absorption \u03c3", 0.00f, 2.00f, 0.01f,
            new Color(210, 120, 60, 220),
            "UI.Materials.PropAbsorptionTip", "Canonical optical depth in 1/tile: 0 = air, 0.13 = water, 0.25 = platform, 1.15 = solid",
            (in PbrMaterialRegistry.SemanticMat m) => m.Absorption,
            (ref PbrMaterialRegistry.SemanticMat m, float v) => m.Absorption = v),
        new(MatPropId.Roughness, "UI.Materials.PropRoughness", "Rim Damping (Rough)", 0.00f, 1.00f, 0.01f,
            new Color(130, 140, 160, 220),
            "UI.Materials.PropRoughnessTip", "Edge rim-light damping on solid blocks (0.0 = crisp glossy edge, 1.0 = matte diffuse)",
            (in PbrMaterialRegistry.SemanticMat m) => m.Roughness,
            (ref PbrMaterialRegistry.SemanticMat m, float v) => m.Roughness = v),
        new(MatPropId.EmitScale, "UI.Materials.PropEmitScale", "Emission Scale", 0.00f, 3.00f, 0.05f,
            new Color(255, 200, 70, 220),
            "UI.Materials.PropEmitScaleTip", "Self-emission & GI light intensity multiplier for this material (0 = off, 1.0 = vanilla, 3.0 = boost)",
            (in PbrMaterialRegistry.SemanticMat m) => m.EmitScale,
            (ref PbrMaterialRegistry.SemanticMat m, float v) => m.EmitScale = v),
        new(MatPropId.SkyOpenness, "UI.Materials.PropSkyOpenness", "Sky Transmission", 0.00f, 1.00f, 0.01f,
            new Color(100, 190, 255, 220),
            "UI.Materials.PropSkyOpennessTip", "Skylight transmission through background wall (0.0 = opaque sealed wall, 0.88 = glass window, 1.0 = open sky)",
            (in PbrMaterialRegistry.SemanticMat m) => m.SkyOpenness,
            (ref PbrMaterialRegistry.SemanticMat m, float v) => m.SkyOpenness = v),
        new(MatPropId.AcrylicTint, "UI.Materials.PropAcrylicTint", "Acrylic Tint Filter", 0.00f, 1.00f, 0.01f,
            new Color(185, 115, 240, 220),
            "UI.Materials.PropAcrylicTintTip", "How strongly block light passing through tiles takes on their texture tint (0.0 = clear white, 1.0 = saturated filter)",
            (in PbrMaterialRegistry.SemanticMat m) => m.AcrylicTint,
            (ref PbrMaterialRegistry.SemanticMat m, float v) => m.AcrylicTint = v),
    ];

    private static readonly List<MatPropId> _visibleMatProps = new(4);

    private static List<MatPropId> GetVisibleMatProps(int matId, in PbrMaterialRegistry.SemanticMat mat)
    {
        _visibleMatProps.Clear();
        switch (PbrMaterialRegistry.GetEditKind(matId, in mat))
        {
            case PbrMaterialRegistry.MatEditKind.Wall:
                _visibleMatProps.Add(MatPropId.SkyOpenness);
                if (matId == (int)PbrMaterialRegistry.MatId.WallGlow
                    || (mat.Flags & PbrMaterialRegistry.SemanticMat.FlagEmitter) != 0
                    || PbrMaterialRegistry.IsCustomMaterial(matId))
                    _visibleMatProps.Add(MatPropId.EmitScale);
                break;
            case PbrMaterialRegistry.MatEditKind.SolidTile:
                _visibleMatProps.Add(MatPropId.Absorption);
                _visibleMatProps.Add(MatPropId.Roughness);
                _visibleMatProps.Add(MatPropId.AcrylicTint);
                _visibleMatProps.Add(MatPropId.EmitScale);
                break;
            default: // Liquid & NonSolidTile
                _visibleMatProps.Add(MatPropId.Absorption);
                _visibleMatProps.Add(MatPropId.AcrylicTint);
                _visibleMatProps.Add(MatPropId.EmitScale);
                break;
        }
        return _visibleMatProps;
    }

    private static MatPropDesc GetMatPropDesc(MatPropId id)
    {
        var s = MatPropSpecs[(int)id];
        return new(s.Id, Tr(s.NameKey, s.NameFallback), s.Min, s.Max, s.Step, s.BarColor, Tr(s.TipKey, s.TipFallback));
    }

    private static float GetMatPropVal(in PbrMaterialRegistry.SemanticMat m, MatPropId id)
        => MatPropSpecs[(int)id].Get(in m);

    private static void SetMatPropVal(ref PbrMaterialRegistry.SemanticMat m, MatPropId id, float val)
        => MatPropSpecs[(int)id].Set(ref m, val);

    private static Rectangle GetMatGridPanelRect(int x, int y)
        => new(x + 12, y + MatGridPanelY, PanelW - 24, MatGridPanelH);

    private const int MatGridCellH = 31;
    private const int MatGridPad = 6;
    private const int MatGridGapX = 4;
    private const int MatGridGapY = 3;

    private static float GetMatGridMaxScroll(int totalItems)
    {
        int rows = Math.Max(1, (totalItems + MatGridCols - 1) / MatGridCols);
        int contentH = MatGridPad * 2 + rows * MatGridCellH + Math.Max(0, rows - 1) * MatGridGapY;
        return Math.Max(0f, contentH - MatGridPanelH);
    }

    private static Rectangle GetMatGridCellRect(Rectangle gridPanel, int visualIdx, int scrollY)
    {
        int cellW = (gridPanel.Width - MatGridPad * 2 - MatGridGapX * (MatGridCols - 1)) / MatGridCols;
        int col = visualIdx % MatGridCols;
        int row = visualIdx / MatGridCols;
        int extraX = Math.Max(0, (gridPanel.Width - MatGridPad * 2 - (MatGridCols * cellW + (MatGridCols - 1) * MatGridGapX)) / 2);
        return new Rectangle(
            gridPanel.X + MatGridPad + extraX + col * (cellW + MatGridGapX),
            gridPanel.Y + MatGridPad - scrollY + row * (MatGridCellH + MatGridGapY),
            cellW, MatGridCellH);
    }

    private static int CycleActiveMaterial(int currentId, int dir)
    {
        var ids = PbrMaterialRegistry.ActiveMaterialIds;
        if (ids.Count == 0) return 0;
        int curIdx = 0;
        for (int i = 0; i < ids.Count; i++)
        {
            if (ids[i] == currentId) { curIdx = i; break; }
        }
        return ids[(curIdx + dir + ids.Count) % ids.Count];
    }

    private static void CreateAndSelectCustomMaterial()
    {
        int srcId = _selectedMatId;
        int created = PbrMaterialRegistry.CreateCustomMaterial(srcId);
        if (created < 0)
        {
            _matStatusMsg = Tr("UI.Materials.StatusCustomFull", "All 212 custom material slots (#44..#255) are in use!");
            _matStatusTimer = 180;
            return;
        }
        _selectedMatId = created;
        CancelDrag();
        _matGridExpanded = false;
        OnMaterialChanged?.Invoke(created);
        _matStatusMsg = Tr("UI.Materials.StatusCreatedCustom", "Created #{0:D2} {1} (cloned from {2})",
            created, PbrMaterialRegistry.GetMaterialName(created), PbrMaterialRegistry.GetMaterialName(srcId));
        _matStatusTimer = 180;
    }

    private static void DeleteSelectedCustomMaterial()
    {
        int targetId = _selectedMatId;
        if (!PbrMaterialRegistry.IsCustomMaterial(targetId)) return;
        int nextId = CycleActiveMaterial(targetId, -1);
        if (nextId == targetId) nextId = 0;
        int restored = PbrMaterialRegistry.DeleteCustomMaterial(targetId);
        _selectedMatId = nextId;
        CancelDrag();
        if (restored > 0)
            OnMaterialMappingChanged?.Invoke();
        else
            OnMaterialChanged?.Invoke(_selectedMatId);
        _matStatusMsg = Tr("UI.Materials.StatusDeletedCustom", "Deleted #{0:D2} (restored {1} overrides)", targetId, restored);
        _matStatusTimer = 180;
    }

    private static void UpdateMaterialInteraction(Vector2 mouse, bool leftDown, int px, int py)
    {
        var activeIds = PbrMaterialRegistry.ActiveMaterialIds;
        if (!PbrMaterialRegistry.IsCustomMaterial(_selectedMatId) && _selectedMatId >= PbrMaterialRegistry.KnownMaterialCount)
            _selectedMatId = 0;
        var mat = PbrMaterialRegistry.GetMaterial(_selectedMatId);
        var defMat = PbrMaterialRegistry.GetDefaultMaterial(_selectedMatId);
        bool matChanged = false;
        int count = activeIds.Count;
        bool idle = _dragKind == DragKind.None;

        // 1. Selector Bar: [<] [#ID Name | Grid toggle] [>] [+] [x]
        if (idle)
        {
            Rectangle prevBtn = MatPrevRect(px, py);
            Rectangle nextBtn = MatNextRect(px, py);
            Rectangle newBtn = MatNewRect(px, py);
            Rectangle delBtn = MatDelRect(px, py);
            Rectangle selBox = MatSelectorRect(px, py);

            if (UiKit.Hovered(prevBtn, mouse))
            {
                _hoverTip = Tr("UI.Materials.PrevTip", "Previous material (Click or scroll mouse wheel)");
                if (UiInput.TryConsumeLeftClick(prevBtn)) { _selectedMatId = CycleActiveMaterial(_selectedMatId, -1); CancelDrag(); }
            }
            else if (UiKit.Hovered(nextBtn, mouse))
            {
                _hoverTip = Tr("UI.Materials.NextTip", "Next material (Click or scroll mouse wheel)");
                if (UiInput.TryConsumeLeftClick(nextBtn)) { _selectedMatId = CycleActiveMaterial(_selectedMatId, 1); CancelDrag(); }
            }
            else if (UiKit.Hovered(newBtn, mouse))
            {
                _hoverTip = Tr("UI.Materials.BtnNewMatTip", "Create a new Custom material slot (#44..#255) cloned from the current material");
                if (UiInput.TryConsumeLeftClick(newBtn)) { CreateAndSelectCustomMaterial(); return; }
            }
            else if (UiKit.Hovered(delBtn, mouse))
            {
                bool isCustom = PbrMaterialRegistry.IsCustomMaterial(_selectedMatId);
                _hoverTip = isCustom
                    ? Tr("UI.Materials.BtnDelMatTip", "Delete this custom material slot and restore any bound tiles/walls")
                    : Tr("UI.Materials.BtnDelBuiltInTip", "Built-in materials (#00..#43) cannot be deleted");
                if (isCustom && UiInput.TryConsumeLeftClick(delBtn)) { DeleteSelectedCustomMaterial(); return; }
            }
            else if (UiKit.Hovered(selBox, mouse))
            {
                _hoverTip = Tr("UI.Materials.GridExpandTip", "Click to expand/collapse Material Grid ({0} materials)", count);
                if (UiInput.TryConsumeLeftClick(selBox) || UiInput.TryConsumeRightClick(selBox))
                {
                    _matGridExpanded = !_matGridExpanded;
                    _matPickMode = false;
                    CancelDrag();
                }
            }
        }

        // 2. Expanded Grid Picker (replaces sliders while open; L-Click picks & closes, R-Click picks & pins open)
        if (_matGridExpanded)
        {
            CancelDrag();
            Rectangle gridPanel = GetMatGridPanelRect(px, py);
            int totalItems = count + 1;
            float maxGridScroll = GetMatGridMaxScroll(totalItems);
            _matGridScrollY = Math.Clamp(_matGridScrollY, 0f, maxGridScroll);
            int scrollY = (int)_matGridScrollY;

            if (UiKit.Hovered(gridPanel, mouse))
            {
                for (int i = 0; i < totalItems; i++)
                {
                    Rectangle cell = GetMatGridCellRect(gridPanel, i, scrollY);
                    if (cell.Bottom < gridPanel.Y || cell.Y > gridPanel.Bottom) continue;
                    if (!UiKit.Hovered(cell, mouse)) continue;

                    if (i == count)
                    {
                        _hoverTip = Tr("UI.Materials.GridNewCardTip",
                            "Create new Custom material slot cloned from #{0:D2} {1}",
                            _selectedMatId, PbrMaterialRegistry.GetMaterialName(_selectedMatId));
                        if (UiInput.TryConsumeLeftClick(cell)) CreateAndSelectCustomMaterial();
                        break;
                    }

                    int id = activeIds[i];
                    var cellMat = PbrMaterialRegistry.GetMaterial(id);
                    string cellName = PbrMaterialRegistry.GetMaterialName(id);
                    if ((cellMat.Flags & PbrMaterialRegistry.SemanticMat.FlagWall) != 0)
                    {
                        _hoverTip = Tr("UI.Materials.GridCardWallTip",
                            "#{0:D2} {1} | Sky {2:0.00} Emit {3:0.00} [L-Click: Select | R-Click: Pin]",
                            id, cellName, cellMat.SkyOpenness, cellMat.EmitScale);
                    }
                    else
                    {
                        _hoverTip = Tr("UI.Materials.GridCardTip",
                            "#{0:D2} {1} | Abs {2:0.00} Tint {3:0.00} Emit {4:0.00} [L-Click: Select | R-Click: Pin]",
                            id, cellName, cellMat.Absorption, cellMat.AcrylicTint, cellMat.EmitScale);
                    }

                    if (UiInput.TryConsumeLeftClick(cell))
                    {
                        _selectedMatId = id;
                        _matGridExpanded = false;
                    }
                    else if (UiInput.TryConsumeRightClick(cell))
                    {
                        _selectedMatId = id;
                    }
                    break;
                }
            }
            return;
        }

        // 3. Property Sliders (filtered by material kind so walls/liquids only expose real active knobs)
        var visProps = GetVisibleMatProps(_selectedMatId, in mat);
        int propCount = visProps.Count;
        for (int p = 0; p < propCount; p++)
        {
            MatPropId propId = visProps[p];
            MatPropDesc desc = GetMatPropDesc(propId);
            Rectangle rowRect = MatPropRowRect(px, py, p);
            Rectangle ctrlRect = MatPropCtrlRect(rowRect);
            bool draggingThis = _dragKind == DragKind.MatSlider && _dragTarget == (int)propId;

            if (draggingThis || (_dragKind == DragKind.None && UiKit.Hovered(rowRect, mouse)))
            {
                float defVal = GetMatPropVal(in defMat, propId);
                _hoverTip = $"{desc.Name}: {desc.Tip}  [{Tr("UI.ResetSuffix", "Reset to")}: {defVal:0.00}]";
                if (_dragKind == DragKind.None)
                {
                    if (UiInput.TryConsumeRightClick(rowRect))
                    {
                        SetMatPropVal(ref mat, propId, defVal);
                        matChanged = true;
                    }
                    else if (UiInput.TryConsumeLeftClick(rowRect))
                    {
                        _dragKind = DragKind.MatSlider;
                        _dragTarget = (int)propId;
                    }
                }
            }

            if (_dragKind == DragKind.MatSlider && _dragTarget == (int)propId && leftDown)
            {
                float t = UiSlider.NormFromMouse(mouse, ctrlRect);
                float stepped = UiSlider.Quantize(desc.Min + t * (desc.Max - desc.Min),
                    desc.Min, desc.Max, desc.Step);
                SetMatPropVal(ref mat, propId, stepped);
                matChanged = true;
            }
        }

        // 4. Flags Row & 5. Action Buttons & 6. Inspector (only when not dragging a slider)
        if (_dragKind == DragKind.None)
        {
            Rectangle wallRect = MatWallRect(px, py, propCount);

            if (UiKit.Hovered(wallRect, mouse))
            {
                _hoverTip = Tr("UI.Materials.FlagWallTip", "Wall Flag: background wall plane (never occludes foreground rays)");
                if (UiInput.TryConsumeLeftClick(wallRect))
                {
                    mat.Flags ^= PbrMaterialRegistry.SemanticMat.FlagWall;
                    matChanged = true;
                }
            }

            string[] actTips =
            {
                $"{Tr("UI.Materials.BtnSave", "Save JSON")} ({Path.GetFileName(PbrMaterialRegistry.ConfigPath)})",
                $"{Tr("UI.Materials.BtnReload", "Reload")} ({Path.GetFileName(PbrMaterialRegistry.ConfigPath)})",
                $"{Tr("UI.Materials.BtnResetMat", "Reset Mat")} ({PbrMaterialRegistry.GetMaterialName(_selectedMatId)})",
                $"{Tr("UI.Materials.BtnResetAll", "Reset All")} ({PbrMaterialRegistry.KnownMaterialCount})",
            };

            for (int b = 0; b < 4; b++)
            {
                Rectangle r = MatActionRect(px, py, propCount, b);
                if (UiKit.Hovered(r, mouse))
                {
                    _hoverTip = actTips[b];
                    if (UiInput.TryConsumeLeftClick(r))
                    {
                        switch (b)
                        {
                            case 0:
                                if (PbrMaterialRegistry.SaveConfig())
                                {
                                    _matStatusMsg = Tr("UI.Materials.StatusSaved", "Saved to materials.json!");
                                    _matStatusTimer = 180;
                                }
                                break;
                            case 1:
                                if (PbrMaterialRegistry.LoadConfig())
                                {
                                    (OnMaterialMappingChanged ?? (() => OnMaterialChanged?.Invoke(_selectedMatId)))();
                                    _matStatusMsg = Tr("UI.Materials.StatusReloaded", "Reloaded from materials.json!");
                                    _matStatusTimer = 180;
                                }
                                break;
                            case 2:
                                PbrMaterialRegistry.ResetMaterial(_selectedMatId);
                                OnMaterialChanged?.Invoke(_selectedMatId);
                                _matStatusMsg = Tr("UI.Materials.StatusResetMat", "Reset {0} to default!", PbrMaterialRegistry.GetMaterialName(_selectedMatId));
                                _matStatusTimer = 180;
                                break;
                            case 3:
                                PbrMaterialRegistry.ResetAllMaterials();
                                OnMaterialChanged?.Invoke(_selectedMatId);
                                _matStatusMsg = Tr("UI.Materials.StatusResetAll", "Reset all materials to defaults!");
                                _matStatusTimer = 180;
                                break;
                        }
                    }
                }
            }
        }

        if (matChanged)
        {
            PbrMaterialRegistry.SetMaterial(_selectedMatId, mat);
            OnMaterialChanged?.Invoke(_selectedMatId);
        }

        if (_dragKind == DragKind.None)
            UpdateInspectorInteraction(mouse, px, py);
    }

    private static void UpdateInspectorInteraction(Vector2 mouse, int px, int py)
    {
        Rectangle card = MatInspectorRect(px, py);
        Rectangle pickBtn = MatPickBtnRect(card);
        if (UiKit.Hovered(pickBtn, mouse))
        {
            _hoverTip = Tr("UI.Materials.BtnPickTip",
                "Eyedropper: click any tile, wall, or liquid in the world to inspect & select its material");
            if (UiInput.TryConsumeLeftClick(pickBtn))
            {
                _matPickMode = !_matPickMode;
                CancelDrag();
            }
        }

        if (!_inspectedValid) return;

        // Foreground Tile row
        if (_inspectedHasTile && _inspectedTileType >= 0)
        {
            Rectangle slot = MatTileCardRect(card);
            int curMat = PbrMaterialRegistry.TileMaterial(_inspectedTileType);
            bool overridden = PbrMaterialRegistry.IsTileOverridden(_inspectedTileType);
            Rectangle jumpBtn = MatSlotJumpRect(slot);
            Rectangle bindBtn = MatSlotBindRect(slot);
            Rectangle resetBtn = MatSlotResetRect(slot);

            if (UiKit.Hovered(jumpBtn, mouse))
            {
                _hoverTip = Tr("UI.Materials.BtnJumpTip", "Select #{0:D2} {1} in the Material Editor above",
                    curMat, PbrMaterialRegistry.GetMaterialName(curMat));
                if (UiInput.TryConsumeLeftClick(jumpBtn)) { _selectedMatId = curMat; CancelDrag(); }
            }
            else if (UiKit.Hovered(bindBtn, mouse))
            {
                _hoverTip = Tr("UI.Materials.BtnBindTileTip", "Override this Tile to currently selected material #{0:D2} {1}",
                    _selectedMatId, PbrMaterialRegistry.GetMaterialName(_selectedMatId));
                if (curMat != _selectedMatId && UiInput.TryConsumeLeftClick(bindBtn))
                {
                    PbrMaterialRegistry.SetTileOverride(_inspectedTileType, _selectedMatId);
                    OnMaterialMappingChanged?.Invoke();
                    _matStatusMsg = Tr("UI.Materials.StatusBoundTile", "Mapped Tile #{0} -> #{1:D2} {2}",
                        _inspectedTileType, _selectedMatId, PbrMaterialRegistry.GetMaterialName(_selectedMatId));
                    _matStatusTimer = 180;
                }
            }
            else if (overridden && UiKit.Hovered(resetBtn, mouse))
            {
                _hoverTip = Tr("UI.Materials.BtnUnbindTileTip", "Clear custom Tile override and restore automatic classification");
                if (UiInput.TryConsumeLeftClick(resetBtn))
                {
                    PbrMaterialRegistry.ClearTileOverride(_inspectedTileType);
                    OnMaterialMappingChanged?.Invoke();
                    _matStatusMsg = Tr("UI.Materials.StatusUnboundTile", "Restored Tile #{0} default mapping", _inspectedTileType);
                    _matStatusTimer = 180;
                }
            }
        }

        // Background Wall row
        if (_inspectedWallType > 0)
        {
            Rectangle slot = MatWallCardRect(card);
            int curMat = PbrMaterialRegistry.WallMaterial(_inspectedWallType);
            bool overridden = PbrMaterialRegistry.IsWallOverridden(_inspectedWallType);
            Rectangle jumpBtn = MatSlotJumpRect(slot);
            Rectangle bindBtn = MatSlotBindRect(slot);
            Rectangle resetBtn = MatSlotResetRect(slot);

            if (UiKit.Hovered(jumpBtn, mouse))
            {
                _hoverTip = Tr("UI.Materials.BtnJumpTip", "Select #{0:D2} {1} in the Material Editor above",
                    curMat, PbrMaterialRegistry.GetMaterialName(curMat));
                if (UiInput.TryConsumeLeftClick(jumpBtn)) { _selectedMatId = curMat; CancelDrag(); }
            }
            else if (UiKit.Hovered(bindBtn, mouse))
            {
                _hoverTip = Tr("UI.Materials.BtnBindWallTip", "Override this Wall to currently selected material #{0:D2} {1}",
                    _selectedMatId, PbrMaterialRegistry.GetMaterialName(_selectedMatId));
                if (curMat != _selectedMatId && UiInput.TryConsumeLeftClick(bindBtn))
                {
                    PbrMaterialRegistry.SetWallOverride(_inspectedWallType, _selectedMatId);
                    OnMaterialMappingChanged?.Invoke();
                    _matStatusMsg = Tr("UI.Materials.StatusBoundWall", "Mapped Wall #{0} -> #{1:D2} {2}",
                        _inspectedWallType, _selectedMatId, PbrMaterialRegistry.GetMaterialName(_selectedMatId));
                    _matStatusTimer = 180;
                }
            }
            else if (overridden && UiKit.Hovered(resetBtn, mouse))
            {
                _hoverTip = Tr("UI.Materials.BtnUnbindWallTip", "Clear custom Wall override and restore automatic classification");
                if (UiInput.TryConsumeLeftClick(resetBtn))
                {
                    PbrMaterialRegistry.ClearWallOverride(_inspectedWallType);
                    OnMaterialMappingChanged?.Invoke();
                    _matStatusMsg = Tr("UI.Materials.StatusUnboundWall", "Restored Wall #{0} default mapping", _inspectedWallType);
                    _matStatusTimer = 180;
                }
            }
        }

        // Liquid select button inside footer
        if (_inspectedLiquidType >= 0)
        {
            Rectangle foot = MatCellFooterRect(card);
            int liqMat = PbrMaterialRegistry.LiquidMaterial(_inspectedLiquidType);
            Rectangle liqBtn = MatLiquidJumpRect(foot);
            if (UiKit.Hovered(liqBtn, mouse))
            {
                _hoverTip = Tr("UI.Materials.BtnJumpTip", "Select #{0:D2} {1} in the Material Editor above",
                    liqMat, PbrMaterialRegistry.GetMaterialName(liqMat));
                if (UiInput.TryConsumeLeftClick(liqBtn)) { _selectedMatId = liqMat; CancelDrag(); }
            }
        }
    }

    private static void DrawMaterialContent(SpriteBatch sb, DynamicSpriteFont font, Texture2D pxTex, int x, int y, Vector2 mouse)
    {
        var activeIds = PbrMaterialRegistry.ActiveMaterialIds;
        var mat = PbrMaterialRegistry.GetMaterial(_selectedMatId);
        int count = activeIds.Count;
        bool isCustom = PbrMaterialRegistry.IsCustomMaterial(_selectedMatId);

        // 1. Selector Bar (y + 102): [<] [■ #ID Name   Grid ▼ / Close] [>] [+] [x]
        Rectangle prevBtn = MatPrevRect(x, y);
        Rectangle nextBtn = MatNextRect(x, y);
        Rectangle newBtn = MatNewRect(x, y);
        Rectangle delBtn = MatDelRect(x, y);
        Rectangle selBox = MatSelectorRect(x, y);

        bool prevHover = UiKit.Hovered(prevBtn, mouse);
        bool nextHover = UiKit.Hovered(nextBtn, mouse);
        bool newHover = UiKit.Hovered(newBtn, mouse);
        bool delHover = isCustom && UiKit.Hovered(delBtn, mouse);
        bool selHover = UiKit.Hovered(selBox, mouse);

        UiKit.Box(sb, pxTex, prevBtn, prevHover ? UiPalette.ButtonHoverFill : UiPalette.ButtonFill, UiPalette.FocusBorder, 1);
        UiKit.Centered(sb, font, "<", prevBtn, Color.White, 0.76f);

        UiKit.Box(sb, pxTex, nextBtn, nextHover ? UiPalette.ButtonHoverFill : UiPalette.ButtonFill, UiPalette.FocusBorder, 1);
        UiKit.Centered(sb, font, ">", nextBtn, Color.White, 0.76f);

        UiKit.Box(sb, pxTex, newBtn,
            newHover ? new Color(42, 110, 88) : new Color(26, 68, 58),
            newHover ? new Color(130, 240, 195) : new Color(75, 165, 130), 1);
        UiKit.Centered(sb, font, Tr("UI.Materials.BtnNewMat", "+"), newBtn, new Color(215, 255, 235), 0.78f);

        UiKit.Box(sb, pxTex, delBtn,
            !isCustom ? new Color(26, 28, 38) : (delHover ? new Color(145, 56, 58) : new Color(86, 40, 44)),
            !isCustom ? new Color(48, 54, 70) : (delHover ? new Color(255, 160, 160) : new Color(170, 90, 95)), 1);
        UiKit.Centered(sb, font, Tr("UI.Materials.BtnDelMat", "x"), delBtn,
            isCustom ? Color.White : new Color(90, 98, 118), 0.72f);

        string matName = PbrMaterialRegistry.GetMaterialName(_selectedMatId);
        UiKit.Box(sb, pxTex, selBox,
            _matGridExpanded ? new Color(38, 56, 94) : (selHover ? new Color(36, 48, 76) : new Color(22, 28, 44)),
            (_matGridExpanded || selHover) ? new Color(145, 198, 255) : (isCustom ? new Color(115, 220, 185) : new Color(110, 145, 215)), 1);

        Rectangle headerSwatch = new(selBox.X + 7, selBox.Y + 6, 14, 14);
        UiKit.Box(sb, pxTex, headerSwatch, UiKit.Rgb(mat.Albedo), Color.White * 0.85f, 1);

        string toggleHint = _matGridExpanded
            ? Tr("UI.Materials.GridCloseHint", "Close ^")
            : Tr("UI.Materials.GridOpenHint", "Grid \u25bc");
        Vector2 hintSize = font.MeasureString(toggleHint) * 0.64f;
        Rectangle hintPill = new(selBox.Right - (int)hintSize.X - 18, selBox.Y + 4, (int)hintSize.X + 12, 18);
        UiKit.Box(sb, pxTex, hintPill,
            _matGridExpanded ? new Color(56, 92, 152) : new Color(32, 46, 74),
            new Color(120, 165, 235), 1);
        UiKit.Centered(sb, font, toggleHint, hintPill, Color.White, 0.62f);

        float titleBudget = hintPill.X - (headerSwatch.Right + 14);
        string titleStr = UiKit.FitText(font, $"#{_selectedMatId:D2}  {matName}", titleBudget, 0.74f);
        Utils.DrawBorderString(sb, titleStr, new Vector2(headerSwatch.Right + 8f, selBox.Y + 4f),
            isCustom ? new Color(165, 245, 215) : new Color(255, 238, 140), 0.74f);

        // 2. Expanded Material Grid Picker (scrollable when custom slots extend beyond 11 rows)
        if (_matGridExpanded)
        {
            Rectangle gridPanel = GetMatGridPanelRect(x, y);
            UiKit.Box(sb, pxTex, gridPanel, new Color(14, 18, 30, 245), UiPalette.FrameBorder, 1);

            int totalItems = count + 1;
            float maxGridScroll = GetMatGridMaxScroll(totalItems);
            _matGridScrollY = Math.Clamp(_matGridScrollY, 0f, maxGridScroll);
            int scrollY = (int)_matGridScrollY;

            sb.End();
            _scissorRasterizer ??= new RasterizerState { CullMode = CullMode.None, ScissorTestEnable = true };
            var oldScissor = sb.GraphicsDevice.ScissorRectangle;
            bool gridBegun = false;
            try
            {
                sb.GraphicsDevice.ScissorRectangle = GetScreenScissor(sb, gridPanel);
                sb.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp,
                    DepthStencilState.None, _scissorRasterizer, null, Main.UIScaleMatrix);
                gridBegun = true;

                bool gridHover = UiKit.Hovered(gridPanel, mouse);
                for (int i = 0; i < totalItems; i++)
                {
                    Rectangle cell = GetMatGridCellRect(gridPanel, i, scrollY);
                    if (cell.Bottom < gridPanel.Y || cell.Y > gridPanel.Bottom) continue;

                    if (i == count)
                    {
                        bool h = gridHover && UiKit.Hovered(cell, mouse);
                        UiKit.Box(sb, pxTex, cell,
                            h ? new Color(42, 108, 86, 240) : new Color(24, 58, 48, 225),
                            h ? new Color(140, 245, 200) : new Color(75, 165, 130), 1);
                        UiKit.Centered(sb, font, Tr("UI.Materials.GridNewCardLabel", "+ New"), cell,
                            new Color(205, 255, 230), 0.66f);
                        continue;
                    }

                    int id = activeIds[i];
                    bool selected = id == _selectedMatId;
                    bool hovered = gridHover && UiKit.Hovered(cell, mouse);
                    bool cellCustom = PbrMaterialRegistry.IsCustomMaterial(id);

                    Color fill = selected
                        ? new Color(46, 76, 128, 245)
                        : hovered ? new Color(36, 52, 86, 240)
                        : cellCustom ? new Color(22, 36, 46, 230) : new Color(22, 27, 42, 225);
                    Color border = selected
                        ? new Color(255, 224, 115)
                        : hovered ? new Color(135, 195, 255)
                        : cellCustom ? new Color(78, 165, 145) : UiPalette.StripBorder;
                    UiKit.Box(sb, pxTex, cell, fill, border, selected ? 2 : 1);

                    var m = PbrMaterialRegistry.GetMaterial(id);
                    Rectangle swatch = new(cell.X + 4, cell.Y + 4, 5, cell.Height - 8);
                    UiKit.Box(sb, pxTex, swatch, UiKit.Rgb(m.Albedo), Color.White * 0.45f, 1);

                    Utils.DrawBorderString(sb, $"#{id:D2}", new Vector2(cell.X + 12f, cell.Y + 2f),
                        selected ? new Color(255, 228, 130) : (cellCustom ? new Color(130, 230, 195) : new Color(135, 160, 200)), 0.50f);

                    string badge = (m.Flags & PbrMaterialRegistry.SemanticMat.FlagWall) != 0 ? "WALL"
                        : (m.Flags & PbrMaterialRegistry.SemanticMat.FlagLiquid) != 0 ? "LIQ"
                        : (m.Flags & PbrMaterialRegistry.SemanticMat.FlagEmitter) != 0 ? "EMIT"
                        : cellCustom ? "CUST"
                        : (m.Flags & PbrMaterialRegistry.SemanticMat.FlagOccluder) != 0 ? "OCC"
                        : "";
                    if (!string.IsNullOrEmpty(badge))
                    {
                        Color badgeCol = badge == "WALL" ? new Color(120, 185, 255)
                            : badge == "LIQ" ? new Color(90, 225, 255)
                            : badge == "EMIT" ? new Color(255, 205, 95)
                            : badge == "CUST" ? new Color(135, 240, 200)
                            : new Color(125, 220, 155);
                        Vector2 bSz = font.MeasureString(badge) * 0.48f;
                        Utils.DrawBorderString(sb, badge, new Vector2(cell.Right - bSz.X - 4f, cell.Y + 2f), badgeCol, 0.48f);
                    }

                    string name = UiKit.FitText(font, PbrMaterialRegistry.GetMaterialName(id), cell.Width - 15f, 0.62f);
                    Utils.DrawBorderString(sb, name, new Vector2(cell.X + 12f, cell.Y + 13f),
                        selected ? Color.White : hovered ? new Color(235, 245, 255) : new Color(205, 218, 238), 0.62f);
                }
            }
            finally
            {
                // The scissor block owns its own End/restore/re-Begin: an exception anywhere between
                // them used to leave the caller's SpriteBatch ended (and the scissor rect applied to
                // the whole UI layer), which breaks every later draw in the frame.
                if (gridBegun)
                {
                    try { sb.End(); } catch { }
                }
                sb.GraphicsDevice.ScissorRectangle = oldScissor;
                try
                {
                    sb.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp,
                        DepthStencilState.None, RasterizerState.CullNone, null, Main.UIScaleMatrix);
                }
                catch { }
            }
            return;
        }

        // 3. Property Sliders
        var visProps = GetVisibleMatProps(_selectedMatId, in mat);
        int propCount = visProps.Count;

        for (int p = 0; p < propCount; p++)
        {
            MatPropId propId = visProps[p];
            MatPropDesc desc = GetMatPropDesc(propId);
            float val = GetMatPropVal(in mat, propId);
            Rectangle rowRect = MatPropRowRect(x, y, p);
            Rectangle ctrlRect = MatPropCtrlRect(rowRect);
            bool hover = UiKit.Hovered(rowRect, mouse);

            UiKit.Box(sb, pxTex, rowRect,
                hover ? new Color(34, 44, 70, 235) : new Color(22, 26, 40, 195),
                hover ? new Color(90, 126, 190) : new Color(40, 52, 78), 1);

            Utils.DrawBorderString(sb, desc.Name, new Vector2(rowRect.X + 8f, rowRect.Y + 4f),
                hover ? Color.White : new Color(212, 222, 238), 0.72f);

            UiSlider.DrawInset(sb, pxTex, ctrlRect, UiSlider.Norm(val, desc.Min, desc.Max),
                UiPalette.SunkenFill, UiPalette.TrackBorder, desc.BarColor, new Color(225, 245, 255));
            UiKit.Centered(sb, font, val.ToString("0.00"), ctrlRect, Color.White, 0.70f);
        }

        // 4. Flags Row
        Rectangle wallRect = MatWallRect(x, y, propCount);
        bool wallOn = (mat.Flags & PbrMaterialRegistry.SemanticMat.FlagWall) != 0;

        string onStr = Tr("UI.Common.On", "ON");
        string offStr = Tr("UI.Common.Off", "OFF");
        UiKit.Box(sb, pxTex, wallRect,
            wallOn ? new Color(42, 90, 165) : new Color(45, 45, 55),
            wallOn ? new Color(130, 190, 255) : new Color(85, 85, 105), 1);
        UiKit.Centered(sb, font, Tr("UI.Materials.FlagWall", "Wall: {0}", wallOn ? onStr : offStr), wallRect, Color.White, 0.70f);

        // 5. Action Buttons
        string[] actLabels =
        {
            Tr("UI.Materials.BtnSave", "Save JSON"),
            Tr("UI.Materials.BtnReload", "Reload"),
            Tr("UI.Materials.BtnResetMat", "Reset Mat"),
            Tr("UI.Materials.BtnResetAll", "Reset All")
        };
        for (int b = 0; b < 4; b++)
        {
            Rectangle r = MatActionRect(x, y, propCount, b);
            bool hover = UiKit.Hovered(r, mouse);
            UiKit.Box(sb, pxTex, r,
                hover ? UiPalette.ButtonHoverFill : UiPalette.ButtonFill,
                hover ? new Color(145, 198, 255) : new Color(66, 86, 128), 1);
            UiKit.Centered(sb, font, actLabels[b], r, hover ? Color.White : new Color(205, 220, 245), 0.68f);
        }

        // 6. World Inspector & Per-Tile / Per-Wall Override Card
        DrawInspectorCard(sb, font, pxTex, x, y, mouse);
    }

    private static void DrawInspectorCard(SpriteBatch sb, DynamicSpriteFont font, Texture2D pxTex, int x, int y, Vector2 mouse)
    {
        Rectangle card = MatInspectorRect(x, y);
        UiKit.Box(sb, pxTex, card, new Color(14, 18, 30, 232), new Color(54, 74, 115), 1);
        sb.Draw(pxTex, new Rectangle(card.X + 1, card.Y + 1, card.Width - 2, 26), new Color(22, 28, 46));

        int ovrTotal = PbrMaterialRegistry.OverrideCount;
        string headerText = ovrTotal > 0
            ? $"{Tr("UI.Materials.InspectorTitle", "World Inspector & Overrides")} ({ovrTotal})"
            : Tr("UI.Materials.InspectorTitle", "World Inspector & Overrides");
        Rectangle pickBtn = MatPickBtnRect(card);
        Utils.DrawBorderString(sb, UiKit.FitText(font, headerText, pickBtn.X - card.X - 14f, 0.68f),
            new Vector2(card.X + 8f, card.Y + 5f), new Color(175, 215, 255), 0.68f);

        bool pickHover = UiKit.Hovered(pickBtn, mouse);
        string pickText = _matPickMode
            ? Tr("UI.Materials.BtnPickActive", "Picking... (RMB cancel)")
            : Tr("UI.Materials.BtnPick", "Pick Tile");
        UiKit.Box(sb, pxTex, pickBtn,
            _matPickMode ? new Color(135, 92, 26) : (pickHover ? new Color(46, 76, 126) : new Color(32, 46, 76)),
            _matPickMode ? new Color(255, 220, 100) : (pickHover ? new Color(155, 210, 255) : new Color(90, 130, 195)), 1);
        UiKit.Centered(sb, font, pickText, pickBtn, _matPickMode ? new Color(255, 245, 195) : Color.White, 0.64f);

        if (!_inspectedValid)
        {
            string msg1 = Tr("UI.Materials.InspectorEmpty", "Click [Pick Tile] then click any block, wall, or liquid in the world.");
            string msg2 = Tr("UI.Materials.InspectorEmptySub", "Inspects its ID, shows active mapping, and lets you reassign modded or vanilla blocks.");
            Utils.DrawBorderString(sb, UiKit.FitText(font, msg1, card.Width - 20f, 0.66f),
                new Vector2(card.X + 10f, card.Y + 72f), new Color(200, 214, 238), 0.66f);
            Utils.DrawBorderString(sb, UiKit.FitText(font, msg2, card.Width - 20f, 0.60f),
                new Vector2(card.X + 10f, card.Y + 98f), new Color(138, 158, 190), 0.60f);
            return;
        }

        DrawInspectorSlot(sb, font, pxTex, MatTileCardRect(card), mouse,
            hasEntry: _inspectedHasTile && _inspectedTileType >= 0,
            titleText: (_inspectedHasTile && _inspectedTileType >= 0)
                ? $"Tile #{_inspectedTileType}: {PbrMaterialRegistry.GetTileDisplayName(_inspectedTileType)}"
                : Tr("UI.Materials.TileNone", "Tile: (None)"),
            curMat: (_inspectedHasTile && _inspectedTileType >= 0) ? PbrMaterialRegistry.TileMaterial(_inspectedTileType) : 0,
            overridden: _inspectedHasTile && _inspectedTileType >= 0 && PbrMaterialRegistry.IsTileOverridden(_inspectedTileType));

        DrawInspectorSlot(sb, font, pxTex, MatWallCardRect(card), mouse,
            hasEntry: _inspectedWallType > 0,
            titleText: _inspectedWallType > 0
                ? $"Wall #{_inspectedWallType}: {PbrMaterialRegistry.GetWallDisplayName(_inspectedWallType)}"
                : Tr("UI.Materials.WallNone", "Wall: (None)"),
            curMat: _inspectedWallType > 0 ? PbrMaterialRegistry.WallMaterial(_inspectedWallType) : 0,
            overridden: _inspectedWallType > 0 && PbrMaterialRegistry.IsWallOverridden(_inspectedWallType));

        Rectangle foot = MatCellFooterRect(card);
        UiKit.Box(sb, pxTex, foot, new Color(18, 22, 36, 220), new Color(40, 52, 80), 1);
        string liqLabel = _inspectedLiquidType >= 0
            ? $"{GetLiquidName(_inspectedLiquidType)} -> #{PbrMaterialRegistry.LiquidMaterial(_inspectedLiquidType):D2} {PbrMaterialRegistry.GetMaterialName(PbrMaterialRegistry.LiquidMaterial(_inspectedLiquidType))}"
            : Tr("UI.Materials.LiquidNone", "Liquid: None");
        Utils.DrawBorderString(sb, UiKit.FitText(font, $"Cell ({_inspectedTx}, {_inspectedTy}) | {liqLabel}", foot.Width - 70f, 0.60f),
            new Vector2(foot.X + 6f, foot.Y + 4f), new Color(175, 195, 225), 0.60f);
        Utils.DrawBorderString(sb, Tr("UI.Materials.OverrideCountFmt", "Overrides: {0}", ovrTotal),
            new Vector2(foot.X + 6f, foot.Y + 22f), new Color(130, 155, 190), 0.56f);

        if (_inspectedLiquidType >= 0)
        {
            Rectangle liqBtn = MatLiquidJumpRect(foot);
            bool lh = UiKit.Hovered(liqBtn, mouse);
            UiKit.Box(sb, pxTex, liqBtn, lh ? UiPalette.ButtonHoverFill : UiPalette.ButtonFill,
                lh ? new Color(145, 198, 255) : new Color(72, 94, 138), 1);
            UiKit.Centered(sb, font, Tr("UI.Materials.BtnJump", "Select"), liqBtn, Color.White, 0.56f);
        }
    }

    private static void DrawInspectorSlot(SpriteBatch sb, DynamicSpriteFont font, Texture2D pxTex,
        Rectangle slot, Vector2 mouse, bool hasEntry, string titleText, int curMat, bool overridden)
    {
        UiKit.Box(sb, pxTex, slot, new Color(20, 25, 40, 220),
            overridden ? new Color(210, 165, 75) : new Color(44, 58, 92), 1);

        if (!hasEntry)
        {
            Utils.DrawBorderString(sb, titleText, new Vector2(slot.X + 8f, slot.Y + 17f), new Color(110, 122, 146), 0.64f);
            return;
        }

        float titleBudget = slot.Width - (overridden ? 50f : 14f);
        Utils.DrawBorderString(sb, UiKit.FitText(font, titleText, titleBudget, 0.64f),
            new Vector2(slot.X + 7f, slot.Y + 4f), Color.White, 0.64f);

        if (overridden)
        {
            Rectangle badge = new(slot.Right - 40, slot.Y + 3, 34, 15);
            UiKit.Box(sb, pxTex, badge, new Color(120, 82, 22), new Color(245, 195, 95), 1);
            UiKit.Centered(sb, font, Tr("UI.Materials.OverrideBadge", "OVR"), badge, new Color(255, 240, 175), 0.50f);
        }

        var mat = PbrMaterialRegistry.GetMaterial(curMat);
        Rectangle sw = new(slot.X + 7, slot.Bottom - 20, 11, 12);
        UiKit.Box(sb, pxTex, sw, UiKit.Rgb(mat.Albedo), Color.White * 0.65f, 1);

        Rectangle jumpBtn = MatSlotJumpRect(slot);
        Rectangle bindBtn = MatSlotBindRect(slot);
        Rectangle resetBtn = MatSlotResetRect(slot);

        string mapText = $"-> #{curMat:D2} {PbrMaterialRegistry.GetMaterialName(curMat)}";
        Utils.DrawBorderString(sb, UiKit.FitText(font, mapText, jumpBtn.X - sw.Right - 10f, 0.62f),
            new Vector2(sw.Right + 6f, slot.Bottom - 22f), new Color(255, 232, 140), 0.62f);

        bool jh = UiKit.Hovered(jumpBtn, mouse);
        UiKit.Box(sb, pxTex, jumpBtn, jh ? UiPalette.ButtonHoverFill : UiPalette.ButtonFill,
            jh ? new Color(145, 198, 255) : new Color(72, 94, 138), 1);
        UiKit.Centered(sb, font, Tr("UI.Materials.BtnJump", "Select"), jumpBtn, Color.White, 0.56f);

        bool sameMat = curMat == _selectedMatId;
        bool bh = !sameMat && UiKit.Hovered(bindBtn, mouse);
        UiKit.Box(sb, pxTex, bindBtn,
            sameMat ? new Color(26, 32, 46) : (bh ? new Color(52, 98, 158) : new Color(34, 62, 108)),
            sameMat ? new Color(54, 66, 90) : (bh ? new Color(155, 210, 255) : new Color(85, 130, 195)), 1);
        UiKit.Centered(sb, font, Tr("UI.Materials.BtnBind", "Set #{0:D2}", _selectedMatId), bindBtn,
            sameMat ? new Color(110, 125, 150) : Color.White, 0.56f);

        bool rh = overridden && UiKit.Hovered(resetBtn, mouse);
        UiKit.Box(sb, pxTex, resetBtn,
            !overridden ? new Color(24, 28, 40) : (rh ? new Color(138, 62, 62) : new Color(82, 42, 46)),
            !overridden ? new Color(46, 54, 72) : (rh ? new Color(255, 165, 165) : new Color(165, 92, 96)), 1);
        UiKit.Centered(sb, font, Tr("UI.Materials.BtnUnbind", "Reset"), resetBtn,
            overridden ? Color.White : new Color(95, 105, 125), 0.56f);
    }

    private static string Format(float v)
        => MathF.Abs(v - MathF.Round(v)) < 0.001f ? ((int)MathF.Round(v)).ToString() : v.ToString("0.00");

    private static string FormatRowDisplayValue(int idx, float v)
    {
        if (idx == PrecisionRow)
        {
            int p = Math.Clamp((int)MathF.Round(v), 1, 8);
            return (p * p).ToString();
        }
        if (idx == LightMarginRow)
        {
            int m = (int)MathF.Round(v);
            return (m == 12) ? $"{m} (Vanilla)" : (m == 20 ? $"{m} (Default)" : $"{m} tiles");
        }
        if (idx == CascadeAmortMarginRow)
        {
            return $"{(int)MathF.Round(v * 100f)}%";
        }
        return Format(v);
    }

    public static Color GetTurboColor(float x)
    {
        x = Math.Clamp(x, 0f, 1f);
        float r = 0.13572138f + x * (4.61539260f + x * (-42.66032258f + x * (132.13108234f + x * (-152.94239396f + x * 59.28637943f))));
        float g = 0.09140261f + x * (2.19418839f + x * (4.84296658f + x * (-14.18503333f + x * (4.27729857f + x * 2.82956604f))));
        float b = 0.10667330f + x * (12.64194608f + x * (-60.58204836f + x * (110.36275817f + x * (-89.90310912f + x * 27.34824973f))));
        return new Color(Math.Clamp(r, 0f, 1f), Math.Clamp(g, 0f, 1f), Math.Clamp(b, 0f, 1f));
    }

    private static void DrawBoardHudButton(SpriteBatch sb, DynamicSpriteFont font, Texture2D pxTex, Rectangle boardRect)
    {
        Rectangle hudBtn = BoardHudButtonRect(boardRect);
        Vector2 mouse = MouseUi;
        bool hudHover = UiKit.Hovered(hudBtn, mouse);
        bool hudOn = RcProfiler.ShowMiniHud;
        UiKit.Box(sb, pxTex, hudBtn,
            hudOn ? (hudHover ? new Color(44, 140, 88) : new Color(34, 110, 70)) : (hudHover ? new Color(54, 66, 92) : new Color(36, 44, 62)),
            hudOn ? new Color(110, 235, 165) : new Color(85, 105, 145), 1);
        string hudState = hudOn ? Tr("UI.Common.On", "ON") : Tr("UI.Common.Off", "OFF");
        string hudText = Tr("UI.HudButton", "HUD: {0}", hudState);
        UiKit.Centered(sb, font, hudText, hudBtn, Color.White, 0.62f);
    }

    private static void DrawPerfProfilingBoard(SpriteBatch sb, DynamicSpriteFont font, Texture2D pxTex, Rectangle rect)
    {
        UiKit.Box(sb, pxTex, rect, new Color(14, 18, 30, 240), new Color(54, 76, 120), 1);

        // Header
        Rectangle head = new(rect.X + 2, rect.Y + 2, rect.Width - 4, 20);
        sb.Draw(pxTex, head, UiPalette.HeaderBarFill);

        // Clickable Bench + Reset + HUD Buttons
        Rectangle benchBtn = BoardBenchButtonRect(rect);
        bool benchHover = UiKit.Hovered(benchBtn, MouseUi);
        bool benchOpen = PathBenchWindow.Visible || PathBench.IsActive;
        UiKit.Box(sb, pxTex, benchBtn,
            benchOpen ? (benchHover ? new Color(56, 128, 196) : new Color(38, 92, 148))
                      : (benchHover ? new Color(64, 78, 108) : new Color(36, 44, 62)),
            benchOpen ? new Color(135, 215, 255)
                      : (benchHover ? new Color(140, 175, 230) : new Color(85, 105, 145)), 1);
        UiKit.Centered(sb, font, Tr("UI.Bench.OpenButton", "Bench"), benchBtn, Color.White, 0.60f);

        string teleTitle = UiKit.FitText(font, Tr("UI.Telemetry.Title", "Performance Telemetry (Live / Percentiles)"),
            benchBtn.X - (head.X + 8f) - 6f, 0.64f);
        Utils.DrawBorderString(sb, teleTitle,
            new Vector2(head.X + 8f, head.Y + 2f), new Color(255, 232, 140), 0.64f);

        Rectangle rstBtn = BoardResetButtonRect(rect);
        bool rstHover = UiKit.Hovered(rstBtn, MouseUi);
        UiKit.Box(sb, pxTex, rstBtn,
            rstHover ? new Color(64, 78, 108) : new Color(36, 44, 62),
            rstHover ? new Color(140, 175, 230) : new Color(85, 105, 145), 1);
        UiKit.Centered(sb, font, Tr("UI.Telemetry.ResetButton", "Reset"), rstBtn, Color.White, 0.60f);
        DrawBoardHudButton(sb, font, pxTex, rect);

        // Full-width Frame Pacing strip (FPS / 10% Low / 1% Low + P50/P90/P99 frametime)
        var fs = RcProfiler.FrameStats;
        Rectangle fpBar = new(rect.X + 6, rect.Y + 24, rect.Width - 12, 18);
        sb.Draw(pxTex, fpBar, new Color(20, 26, 42, 225));
        sb.Draw(pxTex, new Rectangle(fpBar.X, fpBar.Bottom - 1, fpBar.Width, 1), new Color(48, 66, 102));
        Color fpsCol = fs.Count == 0 ? new Color(185, 205, 230)
            : fs.Low1Fps < 35f ? new Color(255, 110, 110)
            : fs.Low1Fps < 55f ? new Color(255, 220, 100)
            : new Color(130, 255, 155);
        string fpStr = fs.Count > 0
            ? Tr("UI.Telemetry.FramePacing",
                "FPS {0:F1} | 10%L {1:F1} | 1%L {2:F1}   FT p50:{3:F1} p90:{4:F1} p99:{5:F1}ms",
                fs.AvgFps, fs.Low10Fps, fs.Low1Fps, fs.P50Ms, fs.P90Ms, fs.P99Ms)
            : Tr("UI.Telemetry.Collecting", "Collecting frame-time samples...");
        Utils.DrawBorderString(sb, fpStr, new Vector2(fpBar.X + 4, fpBar.Y + 2), fpsCol, 0.56f);

        int colY = rect.Y + 45;
        int colW = (rect.Width - 28) / 2;
        int col1X = rect.X + 8;
        int col2X = rect.X + 16 + colW;

        // Color helper
        static Color GetMetricColor(float ms, float yellowThresh = 3f, float redThresh = 7f)
        {
            if (ms >= redThresh) return new Color(255, 110, 110);
            if (ms >= yellowThresh) return new Color(255, 220, 100);
            return new Color(130, 255, 140);
        }

        var drawSt = RcProfiler.GetCpuDrawStats();
        var updSt = RcProfiler.GetCpuUpdateStats();
        var rtSt = RcProfiler.GetCpuRtStats();
        var gpuSt = RcProfiler.GetGpuTotalStats();
        var rcSt = RcProfiler.GetGpuRcStats();

        float cpuTotal = RcProfiler.GetSmooth(ProfileMetric.Cpu_TotalFrame);
        float updTotal = RcProfiler.GetSmooth(ProfileMetric.Cpu_UpdateFrame);
        float rtTile = RcProfiler.GetSmooth(ProfileMetric.Cpu_RtTile);
        float rtWall = RcProfiler.GetSmooth(ProfileMetric.Cpu_RtWall);
        float rtTile2 = RcProfiler.GetSmooth(ProfileMetric.Cpu_RtTile2);
        float rtWater = RcProfiler.GetSmooth(ProfileMetric.Cpu_RtWater);
        float rtBg = RcProfiler.GetSmooth(ProfileMetric.Cpu_RtBackground);
        float dynLights = RcProfiler.GetSmooth(ProfileMetric.Cpu_DynLights);
        float gbufRaster = RcProfiler.GetSmooth(ProfileMetric.Cpu_GbufferRaster);
        float relightBlit = RcProfiler.GetSmooth(ProfileMetric.Cpu_RelightComposite);

        float fRt = RcProfiler.GetSmooth(ProfileMetric.Cpu_RtFrameTotal);
        float fCap = RcProfiler.GetSmooth(ProfileMetric.Cpu_RtFrameCapture);
        float fUp = RcProfiler.GetSmooth(ProfileMetric.Cpu_RtFrameUpload);
        float fVan = RcProfiler.GetSmooth(ProfileMetric.Cpu_RtFrameVanilla);
        float fCapShare = fRt > 0.01f ? 100f * (fCap + fUp) / fRt : 0f;

        // Column 1: CPU Pipeline
        Utils.DrawBorderString(sb, Tr("UI.Telemetry.CpuPipeline", "CPU Pipeline (Main Thread)"), new Vector2(col1X, colY), new Color(170, 205, 255), 0.60f);

        string cpuTotStr = Tr("UI.Telemetry.CpuDrawP", "Draw: {0:F2}ms (p90 {1:F1} / p99 {2:F1})", cpuTotal, drawSt.P90, drawSt.P99);
        Utils.DrawBorderString(sb, cpuTotStr, new Vector2(col1X + 4, colY + 14), GetMetricColor(cpuTotal, 4f, 8f), 0.56f);

        string updStr = Tr("UI.Telemetry.CpuUpdateP", "Update: {0:F2}ms (p90 {1:F1} / p99 {2:F1})", updTotal, updSt.P90, updSt.P99);
        Utils.DrawBorderString(sb, updStr, new Vector2(col1X + 4, colY + 28), GetMetricColor(updTotal, 4f, 8f), 0.56f);

        string frameRtStr = Tr("UI.Telemetry.FrameRtP", "RT /frame: {0:F2}ms (p90 {1:F1} / p99 {2:F1})", fRt, rtSt.P90, rtSt.P99);
        Utils.DrawBorderString(sb, frameRtStr, new Vector2(col1X + 4, colY + 42), GetMetricColor(fRt, 3f, 6f), 0.56f);

        string frameSplitStr = Tr("UI.Telemetry.FrameSplit", "  van {0:F2} | ours {1:F2} (cap {2:F2}+up {3:F2}, {4:F0}%)", fVan, fCap + fUp, fCap, fUp, fCapShare);
        Utils.DrawBorderString(sb, frameSplitStr, new Vector2(col1X + 4, colY + 56),
            fCapShare > 40f ? new Color(255, 190, 120) : new Color(160, 220, 190), 0.50f);

        string rtSubStr = Tr("UI.Telemetry.RtSub", "T:{0:F1} W:{1:F1} T2:{2:F1} Lq:{3:F1} Bg:{4:F1}", rtTile, rtWall, rtTile2, rtWater, rtBg);
        Utils.DrawBorderString(sb, rtSubStr, new Vector2(col1X + 4, colY + 70), new Color(175, 195, 220), 0.51f);

        string dlStr = Tr("UI.Telemetry.Lights", "Lights: {0:F2}ms ({1} dyn + {2} static, {3} total)", dynLights, DynamicLightCapture.LastDynamicLights, DynamicLightCapture.LastStaticEmitters, DynamicLightCapture.Count);
        Utils.DrawBorderString(sb, dlStr, new Vector2(col1X + 4, colY + 84), new Color(200, 225, 245), 0.50f);

        string gbCompStr = Tr("UI.Telemetry.GbufApply", "GBuf: {0:F2}ms | Apply: {1:F2}ms", gbufRaster, relightBlit);
        Utils.DrawBorderString(sb, gbCompStr, new Vector2(col1X + 4, colY + 98), new Color(200, 225, 245), 0.54f);

        // Column 2: GPU Pipeline
        float gpuTotal = RcProfiler.GetSmooth(ProfileMetric.Gpu_TotalFrame);
        float gpuMerge = RcProfiler.GetSmooth(ProfileMetric.Gpu_GbufferMerge);
        float gpuJfa = RcProfiler.GetSmooth(ProfileMetric.Gpu_JfaSdf);
        float gpuRc = RcProfiler.GetSmooth(ProfileMetric.Gpu_RcCascades);
        float gpuBl = RcProfiler.GetSmooth(ProfileMetric.Gpu_BlockLight);
        float gpuScat = RcProfiler.GetSmooth(ProfileMetric.Gpu_ScatterMip);
        float gpuRelight = RcProfiler.GetSmooth(ProfileMetric.Gpu_RelightComposite);

        Utils.DrawBorderString(sb, Tr("UI.Telemetry.GpuPipeline", "GPU Pipeline (D3D11)"), new Vector2(col2X, colY), new Color(170, 205, 255), 0.60f);

        string gpuTotStr = Tr("UI.Telemetry.GpuTotalP", "Total: {0:F2}ms (p90 {1:F1} / p99 {2:F1})", gpuTotal, gpuSt.P90, gpuSt.P99);
        Utils.DrawBorderString(sb, gpuTotStr, new Vector2(col2X + 4, colY + 14), GetMetricColor(gpuTotal, 4f, 8f), 0.56f);

        string rcStr = Tr("UI.Telemetry.RcCascadesP", "RC Cascades: {0:F2}ms (p99 {1:F1})", gpuRc, rcSt.P99);
        Utils.DrawBorderString(sb, rcStr, new Vector2(col2X + 4, colY + 28), GetMetricColor(gpuRc, 2.5f, 5f), 0.56f);

        string jfaStr = Tr("UI.Telemetry.JfaSdf", "JFA + SDF: {0:F2}ms", gpuJfa);
        Utils.DrawBorderString(sb, jfaStr, new Vector2(col2X + 4, colY + 42), GetMetricColor(gpuJfa, 1.5f, 3.5f), 0.56f);

        string blStr = Tr("UI.Telemetry.BlockLightSSS", "TileLight: {0:F2}ms | SSS: {1:F2}ms", gpuBl, gpuScat);
        Utils.DrawBorderString(sb, blStr, new Vector2(col2X + 4, colY + 56), new Color(200, 225, 245), 0.56f);

        string mergeStr = Tr("UI.Telemetry.GbufMerge", "GBuffer Merge: {0:F2}ms", gpuMerge);
        Utils.DrawBorderString(sb, mergeStr, new Vector2(col2X + 4, colY + 70), new Color(200, 225, 245), 0.56f);

        string relightGpuStr = Tr("UI.Telemetry.RelightGpu", "Relight Composite: {0:F2}ms", gpuRelight);
        Utils.DrawBorderString(sb, relightGpuStr, new Vector2(col2X + 4, colY + 84), new Color(200, 225, 245), 0.56f);

        int rcTop = RcProfiler.LastRcTopCascade;
        if (rcTop >= 0)
        {
            int split = Math.Min(3, rcTop);
            var lvlSb = new System.Text.StringBuilder(48);
            lvlSb.Append("RC:");
            for (int c = 0; c <= split; c++)
                lvlSb.Append($" c{c}:{RcProfiler.GetRcLevelSmooth(c):F2}");
            Utils.DrawBorderString(sb, lvlSb.ToString(), new Vector2(col2X + 4, colY + 98), new Color(175, 215, 240), 0.51f);

            if (rcTop > split)
            {
                lvlSb.Clear();
                lvlSb.Append("   ");
                for (int c = split + 1; c <= rcTop; c++)
                    lvlSb.Append($" c{c}:{RcProfiler.GetRcLevelSmooth(c):F2}");
                Utils.DrawBorderString(sb, lvlSb.ToString(), new Vector2(col2X + 4, colY + 110), new Color(175, 215, 240), 0.51f);
            }
        }

        // Status Footer
        bool isAuto = Values[AutoHierarchyRow] > 0.5f;
        int curMargin = (int)MathF.Round(Values[LightMarginRow]);
        string hierStr = isAuto ? Tr("UI.Common.Auto", "Auto") : Tr("UI.Common.Manual", "Manual");
        string footer = Tr("UI.Telemetry.StatusFooter",
            "Mode: {0} ({1}/s, skip {2}/s) | Margin: {3}t | {4} | stut {5:F1}%",
            ManagedRtDispatcher.Mode, ManagedRtDispatcher.PassesLastSecond, ManagedRtDispatcher.SkippedLastSecond, curMargin, hierStr, fs.StutterPct);
        Utils.DrawBorderString(sb, footer, new Vector2(rect.X + 8, rect.Bottom - 16), new Color(255, 220, 130), 0.54f);
    }

    private static string RelightName(int mode)
        => (mode >= 0 && mode < RelightDbgNames.Length)
            ? Tr($"UI.Enums.RelightDbg.{mode}", RelightDbgNames[mode])
            : mode.ToString();

    /// <summary>One line of a debug legend. <see cref="Args"/> formats <see cref="Fallback"/>
    /// (and the localized text) when the note carries a runtime value.</summary>
    private readonly record struct DebugLegendNote(string LocKey, string Fallback, Color Color,
        object[] Args = null);

    private readonly record struct DebugLegendNotesSpec(
        int Mode,
        string TitleKey,
        string TitleFallback,
        DebugLegendNote[] Notes);

    private static readonly Dictionary<int, DebugLegendNotesSpec> SimpleDebugLegends = new()
    {
        [16] = new(16, "UI.Debug.GiVsBlock.Title",
            "Live dominance comparison: effective CornerLight vs RC GI (Cascade 0):",
            [
                new("UI.Debug.GiVsBlock.NoteBl", "\u2022 Red / Magenta : BlockLight (CornerLight) wins max() here", new(255, 110, 140)),
                new("UI.Debug.GiVsBlock.NoteGi", "\u2022 Green / Cyan  : RC GI (Cascade 0) wins max() here", new(110, 240, 175)),
                new("UI.Debug.GiVsBlock.NoteTip", "\u2022 Tune Tab 1 BL sliders to watch BlockLight recede into solid interiors", new(255, 220, 130)),
            ]),
        [15] = new(15, "UI.Debug.Sss.Title",
            "SSS additive layer: max(0, blur_wide - blur_narrow), material-damped, amplified:",
            [
                new("UI.Debug.Sss.NoteZero", "\u2022 Black is correct on uniformly lit surfaces: the residual is exactly 0 there", new(175, 200, 230)),
                new("UI.Debug.Sss.NoteWhere", "\u2022 Bright = wide-range diffusion block light does not represent (edges, openings)", new(175, 200, 230)),
                new("UI.Debug.Sss.NoteThin", "\u2022 Damped by material optical depth: leaves / water / glass pass, stone does not", new(150, 220, 255)),
                new("UI.Debug.Sss.NoteRow", "\u2022 Row 9 drives the gain and the radius (mip2 -> mip3); 0 = exactly off", new(255, 220, 130)),
            ]),
        [6] = new(6, "UI.Debug.MaterialId.Title",
            "Normalized PBR Material Table index: float3(ID/255, ID/255, 0):",
            [
                new("UI.Debug.MaterialId.NoteRange", "\u2022 Material IDs 0 .. 43 (Air, Dirt, Stone, Wood, Tree, Water, etc.)", new(175, 200, 230)),
                new("UI.Debug.MaterialId.NoteEdit", "\u2022 Switch to Tab 2 (Materials) to inspect and edit properties per ID", new(255, 220, 130)),
            ]),
        [5] = new(5, "UI.Debug.Coverage.Title",
            "G-Buffer subpixel geometric occupancy (MergedG0.R):",
            [
                new("UI.Debug.Coverage.NoteEmpty", "\u2022 0.0 (Black) : Completely empty texel (sky/air)", new(175, 200, 230)),
                new("UI.Debug.Coverage.NoteFull", "\u2022 1.0 (White) : Fully occupied tile geometry texel", new(175, 200, 230)),
            ]),
        [9] = new(9, "UI.Debug.Normal.Title",
            "Screen-space surface normal: float3(N * 0.5 + 0.5):",
            [
                new("UI.Debug.Normal.NoteRed", "\u2022 Red (+X): Surface facing Right", new(255, 120, 120)),
                new("UI.Debug.Normal.NoteGreen", "\u2022 Green (+Y): Surface facing Down", new(120, 255, 120)),
                new("UI.Debug.Normal.NoteBlue", "\u2022 Blue (+Z): Surface facing outward toward camera", new(130, 180, 255)),
            ]),
    };

    private static void DrawDebugLegendNotes(SpriteBatch sb, Rectangle rect, int bodyY,
        string title, ReadOnlySpan<DebugLegendNote> notes)
    {
        Utils.DrawBorderString(sb, title, new Vector2(rect.X + 10f, bodyY), new Color(210, 225, 245), 0.65f);
        int noteY = bodyY + 22;
        for (int k = 0; k < notes.Length; k++)
        {
            var n = notes[k];
            Utils.DrawBorderString(sb, n.Args == null ? Tr(n.LocKey, n.Fallback) : Tr(n.LocKey, n.Fallback, n.Args),
                new Vector2(rect.X + 10f, noteY + k * 18), n.Color, 0.62f);
        }
    }

    private static void DrawDebugLegend(SpriteBatch sb, DynamicSpriteFont font, Texture2D pxTex, Rectangle rect)
    {
        UiKit.Box(sb, pxTex, rect, new Color(14, 18, 30, 240), new Color(54, 76, 120), 1);

        int relightMode = Math.Clamp((int)MathF.Round(Values[RelightViewRow]), 0, RelightDbgNames.Length - 1);
        string modeName = RelightName(relightMode);

        // Header
        Rectangle head = new(rect.X + 2, rect.Y + 2, rect.Width - 4, 22);
        sb.Draw(pxTex, head, UiPalette.HeaderBarFill);
        Rectangle hudBtn = BoardHudButtonRect(rect);
        string legendTitle = UiKit.FitText(font, Tr("UI.Debug.LegendTitle", "Diagnostic Legend: {0}", modeName),
            hudBtn.X - (head.X + 8f) - 6f, 0.70f);
        Utils.DrawBorderString(sb, legendTitle,
            new Vector2(head.X + 8f, head.Y + 3f), new Color(255, 232, 140), 0.70f);
        DrawBoardHudButton(sb, font, pxTex, rect);

        int bodyY = rect.Y + 28;
        int bodyW = rect.Width - 20;

        if (SimpleDebugLegends.TryGetValue(relightMode, out var simpleSpec))
        {
            DrawDebugLegendNotes(sb, rect, bodyY, Tr(simpleSpec.TitleKey, simpleSpec.TitleFallback), simpleSpec.Notes);
            return;
        }

        switch (relightMode)
        {
            case 8: // Material Absorption
            {
                Utils.DrawBorderString(sb, Tr("UI.Debug.Absorption.Title",
                        "Optical depth \u03c3_t [1/tile] mapped via Turbo colormap [0.0 .. 2.0+]:"),
                    new Vector2(rect.X + 10f, bodyY), new Color(210, 225, 245), 0.65f);

                int barY = bodyY + 18;
                int barH = 16;
                UiKit.Gradient(sb, pxTex, new Rectangle(rect.X + 10, barY, bodyW, barH), 40, GetTurboColor);
                UiKit.Box(sb, pxTex, new Rectangle(rect.X + 9, barY - 1, bodyW + 2, barH + 2), Color.Transparent, new Color(80, 100, 140), 1);

                // Ticks & annotations under bar
                int tickY = barY + barH + 3;
                Utils.DrawBorderString(sb, Tr("UI.Debug.Absorption.TickAir", "0.0 Air / Wall"), new Vector2(rect.X + 10f, tickY), new Color(160, 180, 210), 0.60f);
                Utils.DrawBorderString(sb, Tr("UI.Debug.Absorption.TickCanopy", "0.3 Canopy"), new Vector2(rect.X + 10f + bodyW * 0.15f - 10f, tickY), new Color(100, 225, 255), 0.60f);
                Utils.DrawBorderString(sb, Tr("UI.Debug.Absorption.TickSemi", "0.8 Semi"), new Vector2(rect.X + 10f + bodyW * 0.40f - 15f, tickY), new Color(120, 245, 140), 0.60f);
                Utils.DrawBorderString(sb, Tr("UI.Debug.Absorption.TickTerrain", "1.2 Dirt/Stone"), new Vector2(rect.X + 10f + bodyW * 0.60f - 25f, tickY), new Color(255, 200, 60), 0.60f);
                Utils.DrawBorderString(sb, Tr("UI.Debug.Absorption.TickDense", "2.0+ Dense"), new Vector2(rect.X + 10f + bodyW - 55f, tickY), new Color(255, 100, 100), 0.60f);

                // Explanation notes
                int noteY = tickY + 18;
                Utils.DrawBorderString(sb, Tr("UI.Debug.Absorption.NoteFoliage",
                        "\u2022 Foliage/Canopy (0.30): Soft light penetration into leaves"),
                    new Vector2(rect.X + 10f, noteY), new Color(175, 200, 230), 0.62f);
                Utils.DrawBorderString(sb, Tr("UI.Debug.Absorption.NoteTerrain",
                        "\u2022 Dirt (1.15) / Stone (1.20): Standard opaque terrain (blocks rays)"),
                    new Vector2(rect.X + 10f, noteY + 16), new Color(175, 200, 230), 0.62f);
                Utils.DrawBorderString(sb, Tr("UI.Debug.Absorption.NoteTuning",
                        "\u2022 Tuning: Modify absorption on Tab 2 (Materials) or in materials.json"),
                    new Vector2(rect.X + 10f, noteY + 32), new Color(255, 220, 130), 0.62f);
                break;
            }
            case 7: // Layer Tag
            {
                Utils.DrawBorderString(sb, Tr("UI.Debug.LayerTag.Title",
                        "Companion G-Buffer structural layer tag (rasterized per layer):"),
                    new Vector2(rect.X + 10f, bodyY), new Color(210, 225, 245), 0.65f);

                (Color c, string tag, string desc)[] layers =
                {
                    (new Color(51, 128, 255), "Tag 1 - Wall", "Background walls (cascade GI + soft penumbra)"),
                    (new Color(51, 242, 102), "Tag 2 - Non-Solid", "Decorations, furniture, trees, torches, flora"),
                    (new Color(255, 230, 51), "Tag 3 - Solid", "Terrain tiles, blocks, slopes (dual-grid light blockers)"),
                    (new Color(38, 217, 255), "Tag 4 - Water", "Liquids (water, honey, lava)"),
                    (new Color(191, 115, 255), "Tag 5 - TransSolid", "Light-passing solids (glass, clouds, ice, slime)"),
                };

                for (int l = 0; l < layers.Length; l++)
                {
                    int rowY = bodyY + 20 + l * 20;
                    Rectangle swatch = new(rect.X + 12, rowY + 2, 14, 14);
                    UiKit.Box(sb, pxTex, swatch, layers[l].c, Color.White * 0.7f, 1);
                    Utils.DrawBorderString(sb, Tr($"UI.Debug.LayerTag.Tag.{l}", layers[l].tag), new Vector2(swatch.Right + 8f, rowY), layers[l].c, 0.64f);
                    Utils.DrawBorderString(sb, "—  " + Tr($"UI.Debug.LayerTag.Desc.{l}", layers[l].desc), new Vector2(swatch.Right + 120f, rowY), new Color(185, 205, 230), 0.60f);
                }
                break;
            }
            case 12: // Emissive Strength
            {
                Utils.DrawBorderString(sb, Tr("UI.Debug.Emissive.Title",
                        "Companion G-Buffer Alpha: Intrinsic emissive source luminance:"),
                    new Vector2(rect.X + 10f, bodyY), new Color(210, 225, 245), 0.65f);

                int barY = bodyY + 22;
                int barH = 16;
                UiKit.Gradient(sb, pxTex, new Rectangle(rect.X + 10, barY, bodyW, barH), 30,
                    t => t <= 0.8f ? new Color(t, t, t) : Color.Lerp(Color.White, new Color(255, 180, 50), (t - 0.8f) / 0.2f));
                UiKit.Box(sb, pxTex, new Rectangle(rect.X + 9, barY - 1, bodyW + 2, barH + 2), Color.Transparent, new Color(80, 100, 140), 1);

                int tickY = barY + barH + 4;
                Utils.DrawBorderString(sb, Tr("UI.Debug.Emissive.TickUnlit", "0.0 Unlit"), new Vector2(rect.X + 10f, tickY), new Color(160, 180, 210), 0.60f);
                Utils.DrawBorderString(sb, Tr("UI.Debug.Emissive.TickTorch", "1.0 Unit Torch (1 Td)"), new Vector2(rect.X + 10f + bodyW * 0.7f - 40f, tickY), Color.White, 0.60f);
                Utils.DrawBorderString(sb, Tr("UI.Debug.Emissive.TickOverdrive", ">1.0 Overdrive"), new Vector2(rect.X + 10f + bodyW - 75f, tickY), new Color(255, 200, 80), 0.60f);

                int noteY = tickY + 20;
                Utils.DrawBorderString(sb, Tr("UI.Debug.Emissive.NoteEmitters",
                        "\u2022 Torches, campfires, lava, glowmasks, glowing mushrooms"),
                    new Vector2(rect.X + 10f, noteY), new Color(175, 200, 230), 0.62f);
                Utils.DrawBorderString(sb, Tr("UI.Debug.Emissive.NoteInjection",
                        "\u2022 Injected into Cascade 0 & BlockLight at RAD_PER_UNIT_EMIT (2.00)"),
                    new Vector2(rect.X + 10f, noteY + 16), new Color(175, 200, 230), 0.62f);
                break;
            }
            default:
            {
                DrawDebugLegendNotes(sb, rect, bodyY,
                    Tr("UI.Debug.Default.Title", "Full-screen diagnostic pass currently rendering on primary RT."),
                    [
                        new("UI.Debug.Default.NoteMode", "\u2022 Current mode: {0}", new(255, 230, 140), new object[] { modeName }),
                        new("UI.Debug.Default.NoteDrag", "\u2022 Drag the 'Relight view' slider to cycle diagnostic buffers", new(175, 200, 230)),
                        new("UI.Debug.Default.NotePick", "\u2022 Select 7 (Layer Tag) or 8 (Absorption) for G-Buffer diagnostics", new(150, 220, 255)),
                    ]);
                break;
            }
        }
    }
}
