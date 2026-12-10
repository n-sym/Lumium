using System;
using System.Numerics;
using System.Runtime.InteropServices;

namespace RadianceCascadesTML.Gpu;

/// <summary>
/// 1:1 HLSL cbuffer ABI structs (Pack = 4, 16-byte register aligned).
/// Replaces raw float[] index packing and hand-counted byte sizes.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct GiFrameCb
{
    public Vector4 G_SizeAndWorld;     // [0]: giW, giH, TILES_X, TILES_Y
    public Vector4 G_GiWorldRect;      // [1]: rectX, rectY, rectW, rectH
    public Vector4 G_PrevGiWorldRect;  // [2]: prevRectX, prevRectY, prevRectW, prevRectH
    public Vector4 G_LanternLight;     // [3]: lanternX, lanternY, radius, enabled
    public Vector4 G_SunColorAndDir;   // [4]: sunColor.rgb, sunDirection
    public Vector4 G_AmbientAndTime;   // [5]: ambientFloor.rgb, timeSeconds
    public Vector4 G_GiParams;         // [6]: precisionScale, absorptionScale, blockExtinction, temporalWeight
    public Vector4 G_RcFlags;          // [7]: mergeFixMode, maxRaySteps, coldBlockStart, diffuseBounceScale
    public Vector4 G_PlayerRect;       // [8]: player.x, player.y, playerW, playerH
    public Vector4 G_PlayerAnim;       // [9]: facing, walkDistance (always 0), lantern flag (2/0), 0
    public Vector4 G_SkyAndMisc;       // [10]: skyLineGridY, skyFadeTiles, sunSkyScale, skyPhaseActive
    public Vector4 G_AnchorDelta;      // [11]: deltaX, deltaY, uEmitterSelfSat, uFieldSoftCap
    public Vector4 G_G0AndCorner;      // [12]: g0W-1, g0H-1, cornerW (tilesX+2), cornerH (tilesY+2)
    public Vector4 G_SkyZenith;        // [13]: zenith.rgb, betaR
    public Vector4 G_SkyHorizon;       // [14]: horizon.rgb, betaM
    public Vector4 G_SkyAmbientAniso;  // [15]: ambient.rgb, g
    public Vector4 G_RcSolid;          // [16]: solidAnalytic, skyTaps, 0, marchCapScale
    public Vector4 G_SkyEscape;        // [17]: skyEscapeDepth, sunEscapeDepth, skyWindowGain, wallEscapeDepth (0 = no lit walls)
    public Vector4 G_BlockAlign;       // [18]: offX, offY, deltaBlX, deltaBlY
    public Vector4 G_BlockTileOrigin;  // [19]: blTileX, blTileY, coneEmitMode, classic4xMode
    public Vector4 G_BlockLightCtrl;   // [20]: blEmitScale, blMipMix, blAirSpread, blPersistence
    public Vector4 G_BlockLightMask;   // [21]: blGain, blAirWallMask, blDecoEntMask, blSolidSurfMask
    public Vector4 G_SubpixelCtrl;     // [22]: subpixelEmitFilter, sigmaGi, blSolidSpread, 3-bit option mask
    public Vector4 G_HellDome;         // [23]: hellDome.rgb (linear Td), hellLineGridY
    public Vector4 G_SoftCapCtrl;      // [24]: multiLightKnee, multiLightShoulder, 0, 0
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct StepCb
{
    public float S0, S1, S2, S3;
    public float S4, S5, S6, S7;
    // [2] S_Reproj: prevDeltaGi.xy (curr GI -> cached prev GI), z = hasSkyInDomain, w = hasHellInDomain
    public float S8, S9, S10, S11;
    // [3] S_ExpSky: eSky0, eSky1Full, eSun0, eSun1Full (precomputed per-cascade on CPU -> 0 VGPRs)
    public float S12, S13, S14, S15;
    // [4] S_ExpWall: eWall0, eWall1Full, invGiW, invGiH
    public float S16, S17, S18, S19;
    // [5] S_Grid0: sqrtNDirection, nProbe.x, nProbe.y, nextSqrtN
    public float S20, S21, S22, S23;
    // [6] S_Grid1: nextNProbe.x, nextNProbe.y, parentCellSize.x, parentCellSize.y
    public float S24, S25, S26, S27;
    // [7] S_LevelPre: effMaxSteps, cascadeStep, tubeSlopeBase, dOmega
    public float S28, S29, S30, S31;
    // [8] S_ExpRates: -log2(e)/(prec*D_sky), -log2(e)/(prec*D_sun), -log2(e)/(prec*D_wall), invPrec
    public float S32, S33, S34, S35;
    // [9] S_OptPre: minGrazing, semiStepPx, invOnePlusTube, semiAbsScale (CPU-precomputed -> 0 VGPRs)
    public float S36, S37, S38, S39;
    // [10] S_OptPre2: effAbsScale, nonOccStepPx, tubeEndThresh, adaptConeStepOn
    public float S40, S41, S42, S43;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct DbgCb
{
    public float W, H, Fmt, Alpha;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct GiLayersCb
{
    public float WallOffX, WallOffY, Tile2OffX, Tile2OffY;
    public float TileOffX, TileOffY, WaterOffX, WaterOffY;
    public float WallGX, WallGY, Tile2GX, Tile2GY;
    public float TileGX, TileGY, WaterGX, WaterGY;
    public float RtW, RtH, DynEnabled, WriteStaticCache;
    public float DynBaseX, DynBaseY, DynScale, AnchorMod4;
    public float ScreenW, ScreenH, DynOffX, DynOffY;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct RelightCb
{
    // EXACTLY 60 floats = 240 B = 15 x 16-byte constant registers, including the explicit
    // tail pad. sizeof(RelightCb) == 240 == the rounded-up dynamic CB size, so the single
    // Map(WriteDiscard) in SetCb writes every byte the shader can read. Field order and
    // length must stay identical to cbuffer RelightU in Shaders/Relight.hlsl.
    // R_SpecularScale was deleted: it was declared in both places but no HLSL variant
    // (Relight / Relight_Prod / Relight_ProdHdr) ever read it.
    public float R_RtMinGX, R_RtTopGY, R_TileScale, R_RtW;
    public float R_RtH, R_GridW, R_GridH, R_LightScale;
    public float R_Dbg, R_AmbientR, R_AmbientG, R_AmbientB;
    public float R_AbsorptionScale, R_BlockExtinction, R_SunAngle;
    public float R_SunR, R_SunG, R_SunB, R_Exposure;
    public float R_ToneMap, R_Time, R_ConservativeFusion, R_GiRectX;
    public float R_GiRectY, R_GiRectW, R_GiRectH, R_ScatterWeight;
    public float R_ProbeX, R_ProbeY, R_SkyLine, R_SwapRB;
    public float R_SelfGlowLerp, R_Bloom, R_GiW;
    public float R_GiH, R_CornerW, R_CornerH, R_RimLightScale;
    public float R_FilterBgLocalGi, R_LinearHdrOut, R_WeatherActive, R_WeatherFogWeight;
    public float R_BlOffX, R_BlOffY, R_BlGain, R_BlAirWallMask;
    public float R_BlDecoEntMask, R_BlSolidSurfMask, R_BgWeatherActive, R_SubpixelEmitFilter;
    public float R_HellLine, R_HellR, R_HellG, R_HellB;
    public float R_WaterCaustics, R_BlTileModX, R_BlTileModY;
    public float _pad0, _pad1, _pad2;   // explicit tail pad: 57 live + 3 pad = 60 floats (240 B)
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct FogCb
{
    public float F_RtMinGX, F_RtTopGY, F_TileScale, F_RtW;
    public float F_RtH, F_GridW, F_GridH, F_GiW;
    public float F_GiH, F_SkyLine, F_SwapRB, F_LightScale;
    public float F_FogSigma, F_FogKnee, F_FogAlbR, F_FogAlbG;
    public float F_FogAlbB, F_FogStrength, F_FogDepth, F_TyndallScale;
    public float F_OpenSunR, F_OpenSunG, F_OpenSunB, F_SunAngle;
    public float F_Exposure, F_ToneMap, F_LinearHdrIn, F_Bloom;
    public float F_PreSample, F_GiRectX, F_GiRectY, F_HellLine;
}

public readonly record struct LayerMergeOffsets(int AlbedoX, int AlbedoY, int GeoX, int GeoY);

internal readonly record struct SkyPhaseLutKey(
    Vector4 SunColorAndDir,
    float SunSkyScale,
    float SkyPhaseActive,
    Vector4 SkyZenith,
    Vector4 SkyHorizon,
    Vector4 SkyAmbientAniso);
