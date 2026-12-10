// Radiance Cascades compute shader — Specialized Compile-Time Variants + Fused 4B MarchField (Opt B2) + 2-Pass Indirect Adaptive Bilinear 4x (Opt A2)
// Compile-time specialization macros (set by .csproj fxc targets):
//   RC_CONE_EMIT : 0 = legacy SDF-emitter path, 1 = ConeEmit MarchField path
//                  (-1 is only the file default when no define is passed)
//   RC_VARIANT   : 0 = Top cascade (isFinalPass), 1 = Mode 0 / non-subdividing,
//                  2 = Mode 1 (classic Bilinear 4x), 3 = Mode 2/3 (Interlaced / Nearest 1x), 4 = Mode 4 (TileClamp 1x),
//                  5 = Mode 1 Pass 1 (Adaptive 1-ray + Append HardPixelList), 6 = Mode 1 Pass 2 (Indirect compacted 4-ray)
//                  MANDATORY: the old RC_VARIANT == -1 "uber fallback" PSO was never built by
//                  RadianceCascadesTML.csproj and its branches have been deleted.
#if !defined(RC_VARIANT) || RC_VARIANT < 0 || RC_VARIANT > 6
#error RcCascade.hlsl requires an explicit /D RC_VARIANT=0..6; the uber fallback was removed.
#endif
#ifndef RC_CONE_EMIT
#define RC_CONE_EMIT -1
#endif
#ifndef RC_PROBE_COHERENT
#define RC_PROBE_COHERENT 0
#endif
#ifndef RC_NO_TANG
#define RC_NO_TANG 0
#endif
#ifndef RC_BARY3
#define RC_BARY3 0
#endif
#ifndef RC_C0
#define RC_C0 0
#endif
// Compile-time invariants matching GiRenderer.Frame.cs dispatch rules:
// - Cross-fade (fadeInLen / fadeOutLen) is ONLY non-zero for ConeEmit with MergeFixMode 0 or 4 (and generic Top).
//   Variants 2 (M1), 3 (M23), 5 (M1P1), 6 (M1P2), and TopPC (RC_VARIANT==0 && RC_PROBE_COHERENT==1) NEVER have cross-fade tails.
// - Adaptive 2-pass variants 5 (M1P1), 6 (M1P2), and TopPC ONLY dispatch for cascadeId >= 1.
#define RC_HAS_XFADE   (RC_CONE_EMIT != 0 && ((RC_VARIANT == 0 && RC_PROBE_COHERENT == 0) || RC_VARIANT == 1 || RC_VARIANT == 4))
#define RC_NON_C0      (RC_VARIANT == 5 || RC_VARIANT == 6 || (RC_VARIANT == 0 && RC_PROBE_COHERENT == 1))
#define RC_PRELOAD_MF0 (RC_CONE_EMIT == 1 && (RC_NON_C0 || (RC_VARIANT == 2 && RC_C0 && RC_BARY3)))

#include "Common.hlsli"

cbuffer StepU : register(b1)
{
    float4 S_Ints;     // [0]: cascadeId, effShift, nextEffShift, isFinalPass
    float4 S_Floats;   // [1]: tMin, segLen, fadeInLen, fadeOutLen
    float4 S_Reproj;   // [2]: prevDeltaGi.xy, z = hasSkyInDomain, w = hasHellInDomain
    float4 S_ExpSky;   // [3]: eSky0, eSky1Full, eSun0, eSun1Full
    float4 S_ExpWall;  // [4]: eWall0, eWall1Full, invGiW, invGiH
    float4 S_Grid0;    // [5]: sqrtNDirection, nProbe.x, nProbe.y, nextSqrtN
    float4 S_Grid1;    // [6]: nextNProbe.x, nextNProbe.y, parentCellSize.x, parentCellSize.y
    float4 S_LevelPre; // [7]: effMaxSteps, cascadeStep, tubeSlopeBase, dOmega
    float4 S_ExpRates; // [8]: -log2(e)/(prec*D_sky), -log2(e)/(prec*D_sun), -log2(e)/(prec*D_wall), invPrec
    float4 S_OptPre;   // [9]: minGrazing, semiStepPx, invOnePlusTube, semiAbsScale
    float4 S_OptPre2;  // [10]: effAbsScale, nonOccStepPx, tubeEndThresh, adaptConeStepOn
};

static const float INV_TWO_PI = 0.15915494309189535;

struct HardPixel
{
    uint packedPosMask; // [11:0] ip.x | [23:12] ip.y | [27:24] hardMask (4 bits)
    float3 easyAcc;
};

Texture2D<float4> SdfTex          : register(t0);
Texture2D<float4> LastCascadeTex  : register(t1);
Texture2D<float2> SkyWinTex       : register(t2); // R: skyOpenSum, G: pure-occluder distance (>= 0)
Texture2D<float4> SkyPhaseLut     : register(t3);
Texture2D<float4> EmitMipTex      : register(t4); // Mip 0 volumetric air emission density RGB (RGBA16F)
Texture2D<float2> MarchFieldTex   : register(t5); // R16G16F: R = occDist (>0 air, <=0 occ), G = conservative EmitDist (GI px)
Texture2D<float4> WallEmitTex     : register(t8); // RGB: Z-slab glowing background wall radiance
#if RC_VARIANT == 6
StructuredBuffer<HardPixel> HardPixelListIn : register(t6);
ByteAddressBuffer HardCountBuf              : register(t7);
#endif
SamplerState LinearSampler        : register(s0);
SamplerState SkyLutSampler        : register(s1);
RWTexture2D<float4> OutCascadeUAV : register(u0);
#if RC_VARIANT == 2 && RC_C0 && RC_CONE_EMIT == 1 && RC_BARY3
groupshared float3 sC0Acc[96];
#endif
#if RC_VARIANT == 0 && RC_PROBE_COHERENT == 1
groupshared float3 sTopAcc[64];
#endif
#if RC_VARIANT == 5
RWStructuredBuffer<HardPixel> HardPixelList : register(u1);
RWByteAddressBuffer HardCountUAV            : register(u2);
#if RC_PROBE_COHERENT == 1 || RC_PROBE_COHERENT == 2
groupshared float4 sP1Lane[64];
groupshared uint sHardBits;
groupshared uint sBaseOffset;
#else
groupshared uint sMaskLo;
groupshared uint sMaskHi;
groupshared uint sBaseOffset;
#endif
#endif
#if RC_VARIANT == 6
#if RC_BARY3
groupshared float3 sDirAcc[96];
#else
groupshared float3 sDirAcc[64];
#endif
#endif

float3 SampleEmitterFast(float2 x, float2 invSize)
{
    return SdfTex.SampleLevel(LinearSampler, x * invSize, 0.0).yzw;
}

// Conservative emptiness test along segment [o, o + len * d] for arbitrary segment length.
bool IsEmitFreeSegment(float2 o, float2 d, float len, float2 invSize)
{
    if (len <= 0.01) {
        return true;
    }
    if (len <= 64.0) {
        return MarchFieldTex.SampleLevel(LinearSampler, (o + (0.5 * len) * d) * invSize, 0.0).y > (0.5 * len + 1.5);
    }
    float q = 0.25 * len;
    float r = q + 1.5;
    [branch]
    if (MarchFieldTex.SampleLevel(LinearSampler, (o + q * d) * invSize, 0.0).y <= r) {
        return false;
    }
    return MarchFieldTex.SampleLevel(LinearSampler, (o + (0.75 * len) * d) * invSize, 0.0).y > r;
}

// ============================================================================
// 2.5D Z-SLAB SKY WINDOW ESCAPE (Telescoping Partition of Unity)
// All dispatch-invariant exponentials and domain flags live in StepU (cb1) -> 0 VGPRs.
// ============================================================================
float2 SampleOpenSkyWindowFast(float2 giPos, float worldY, bool inBoundsKnown, bool aboveSkyKnown, bool canHitSky, bool canHitHell, float skyLineMin, float invSkyFade)
{
    float aboveSurface = 0.0;
    if (canHitSky) {
        if (aboveSkyKnown) {
            aboveSurface = 1.0;
        } else {
            float u = saturate((worldY - skyLineMin) * invSkyFade);
            aboveSurface = u * u * (3.0 - 2.0 * u);
        }
    }

    float inHell = 0.0;
    [branch]
    if (canHitHell) {
        float u = saturate((worldY - G_HellDome.w) * 0.125);
        inHell = 1.0 - u * u * (3.0 - 2.0 * u);
    }

    if (aboveSurface <= 0.001 && inHell <= 0.001) {
        return float2(0.0, 0.0);
    }

    if (!inBoundsKnown && (giPos.x < 0.0 || giPos.y < 0.0 || giPos.x >= G_SizeAndWorld.x || giPos.y >= G_SizeAndWorld.y)) {
        return float2(aboveSurface, inHell);
    }

    float openWin = SkyWinTex.SampleLevel(LinearSampler, giPos * S_ExpWall.zw, 0.0).r;
    return float2(aboveSurface * openWin, inHell * openWin);
}

float3 EvaluateSkyPhaseRadianceLut(float uAngle, float dirY, float wSky, float wSun, float wHell)
{
    float3 res = float3(0.0, 0.0, 0.0);
    if (wSky > 1e-5) {
        res += wSky * SkyPhaseLut.SampleLevel(SkyLutSampler, float2(uAngle, 0.25), 0.0).rgb;
    }
    if (wSun > 1e-5) {
        res += wSun * SkyPhaseLut.SampleLevel(SkyLutSampler, float2(uAngle, 0.75), 0.0).rgb;
    }
    if (wHell > 1e-5) {
        // Underworld magma dome: slightly warmer from below (dirY < 0), exact 2*pi mean = 1.0.
        res += (wHell * (1.0 - 0.20 * dirY)) * G_HellDome.xyz;
    }
    return res;
}

float2 SampleWindowVisibility(
    float2 probeOrigin,
    float2 d,
    float tStartGi,
    float tEndGi)
{
    float2 startGiPos = probeOrigin + tStartGi * d;
    float2 endGiPos   = probeOrigin + tEndGi * d;
    float startWorldY = G_GiWorldRect.y + (startGiPos.y * S_ExpWall.w) * G_GiWorldRect.w;
    float endWorldY   = G_GiWorldRect.y + (endGiPos.y   * S_ExpWall.w) * G_GiWorldRect.w;

    float skyLine = G_SkyAndMisc.x;
    float skyFade = max(1.0, G_SkyAndMisc.y);
    float invSkyFade = 1.0 / skyFade;
    float skyLineMin = skyLine - skyFade;
    float hellLineMax = G_HellDome.w + 8.0;

    bool canHitSky  = (S_Reproj.z > 0.5) && (max(startWorldY, endWorldY) > skyLineMin);
    bool canHitHell = (S_Reproj.w > 0.5) && (min(startWorldY, endWorldY) < hellLineMax);
    if (!canHitSky && !canHitHell) {
        return float2(0.0, 0.0);
    }

    bool inBoundsKnown = (min(startGiPos.x, endGiPos.x) >= 0.0 &&
                          min(startGiPos.y, endGiPos.y) >= 0.0 &&
                          max(startGiPos.x, endGiPos.x) < G_SizeAndWorld.x &&
                          max(startGiPos.y, endGiPos.y) < G_SizeAndWorld.y);
    bool aboveSkyKnown = (min(startWorldY, endWorldY) >= skyLine);

    float2 giSpan = endGiPos - startGiPos;
    float ySpan = endWorldY - startWorldY;
    int skyTaps = (dot(giSpan, giSpan) < 1.0) ? 1 : clamp((int)G_RcSolid.y, 1, 3);
    float2 windowVis = SampleOpenSkyWindowFast(startGiPos + giSpan * 0.55, startWorldY + ySpan * 0.55, inBoundsKnown, aboveSkyKnown, canHitSky, canHitHell, skyLineMin, invSkyFade);
    [branch]
    if (skyTaps >= 2) {
        windowVis += SampleOpenSkyWindowFast(startGiPos + giSpan * 0.25, startWorldY + ySpan * 0.25, inBoundsKnown, aboveSkyKnown, canHitSky, canHitHell, skyLineMin, invSkyFade);
        if (skyTaps >= 3) {
            windowVis += SampleOpenSkyWindowFast(startGiPos + giSpan * 0.85, startWorldY + ySpan * 0.85, inBoundsKnown, aboveSkyKnown, canHitSky, canHitHell, skyLineMin, invSkyFade);
            windowVis *= 0.33333334;
        } else {
            windowVis *= 0.5;
        }
    }
    return saturate(windowVis * G_SkyEscape.z);
}

float3 ComputeZSlabSkySegmentWeights(
    float2 probeOrigin,
    float2 d,
    float tStartGi,
    float tEndGi,
    bool fullUnoccluded)
{
    if (max(S_ExpSky.x, S_ExpSky.z) <= 1e-4 || tEndGi <= tStartGi + 0.01) {
        return float3(0.0, 0.0, 0.0);
    }

    float2 windowVis = SampleWindowVisibility(probeOrigin, d, tStartGi, tEndGi);
    if (max(windowVis.x, windowVis.y) <= 0.001) {
        return float3(0.0, 0.0, 0.0);
    }

    float segSky;
    float segSun;
    [branch]
    if (fullUnoccluded) {
        segSky = max(0.0, S_ExpSky.x - S_ExpSky.y);
        segSun = max(0.0, S_ExpSky.z - S_ExpSky.w);
    } else {
        segSky = (S_ExpSky.x > 1e-4) ? max(0.0, S_ExpSky.x - exp2(tEndGi * S_ExpRates.x)) : 0.0;
        segSun = (S_ExpSky.z > 1e-4) ? max(0.0, S_ExpSky.z - exp2(tEndGi * S_ExpRates.y)) : 0.0;
    }

    return float3(segSky * windowVis.x, segSun * windowVis.x, segSky * windowVis.y);
}

// Evaluates the remaining tail at `isFinalPass == 1` so an infinite unoccluded ray sums to 1.0
float3 ComputeZSlabSkyFinalTailWeights(
    float2 probeOrigin,
    float2 d,
    float tReachedGi,
    float tMaxGi,
    float endTransmittance,
    float remSkyBase,
    float remSunBase)
{
    if (saturate(G_SkyAndMisc.z) <= 0.001 || endTransmittance <= 0.001) {
        return float3(0.0, 0.0, 0.0);
    }

    float2 farGiPos = probeOrigin + tMaxGi * d;
    float farWorldY = G_GiWorldRect.y + (farGiPos.y * S_ExpWall.w) * G_GiWorldRect.w;

    float skyLine = G_SkyAndMisc.x;
    float skyFade = max(1.0, G_SkyAndMisc.y);
    float invSkyFade = 1.0 / skyFade;
    float skyLineMin = skyLine - skyFade;
    float hellLine = G_HellDome.w;
    bool canHitSky = (S_Reproj.z > 0.5);
    bool canHitHell = (S_Reproj.w > 0.5);
    float skyVis = canHitSky ? smoothstep(skyLineMin, skyLine, farWorldY) : 0.0;
    float hellVis = canHitHell ? (1.0 - smoothstep(hellLine, hellLine + 8.0, farWorldY)) : 0.0;
    if (max(skyVis, hellVis) <= 0.001) {
        return float3(0.0, 0.0, 0.0);
    }

    float2 windowVis = float2(skyVis, hellVis) * saturate(G_SkyEscape.z);
    if (max(windowVis.x, windowVis.y) <= 0.001) {
        return float3(0.0, 0.0, 0.0);
    }
    if (farGiPos.x >= 0.0 && farGiPos.y >= 0.0 && farGiPos.x < G_SizeAndWorld.x && farGiPos.y < G_SizeAndWorld.y) {
        windowVis *= SampleOpenSkyWindowFast(farGiPos, farWorldY, true, farWorldY >= skyLine, canHitSky, canHitHell, skyLineMin, invSkyFade);
        if (max(windowVis.x, windowVis.y) <= 0.001) {
            return float3(0.0, 0.0, 0.0);
        }
    }
    // If step cap truncated the ray before tMaxGi, do not let the infinite tail jump across a wall
    if (tReachedGi < tMaxGi - 0.25) {
        float2 reachGiPos = probeOrigin + tReachedGi * d;
        float reachWorldY = G_GiWorldRect.y + (reachGiPos.y * S_ExpWall.w) * G_GiWorldRect.w;
        windowVis *= SampleOpenSkyWindowFast(reachGiPos, reachWorldY, false, reachWorldY >= skyLine, canHitSky, canHitHell, skyLineMin, invSkyFade);
        if (max(windowVis.x, windowVis.y) <= 0.001) {
            return float3(0.0, 0.0, 0.0);
        }
    }

    return endTransmittance * float3(remSkyBase * windowVis.x, remSunBase * windowVis.x, remSkyBase * windowVis.y);
}

float3 SampleWallEmitFast(float2 giPos)
{
    return WallEmitTex.SampleLevel(LinearSampler, giPos * S_ExpWall.zw, 0.0).rgb;
}

float3 EvaluateZSlabWallSegment(
    float2 probeOrigin,
    float2 d,
    float tStartGi,
    float tEndGi,
    bool fullUnoccluded)
{
    if (S_ExpWall.x <= 1e-4 || tEndGi <= tStartGi + 0.01) {
        return float3(0.0, 0.0, 0.0);
    }

    float2 startGiPos = probeOrigin + tStartGi * d;
    float2 endGiPos   = probeOrigin + tEndGi * d;
    float2 giSpan     = endGiPos - startGiPos;
    int taps = (dot(giSpan, giSpan) < 1.0) ? 1 : clamp((int)G_RcSolid.y, 1, 3);

    float3 wallEmit = SampleWallEmitFast(startGiPos + giSpan * 0.55);
    if (taps >= 2) {
        wallEmit += SampleWallEmitFast(startGiPos + giSpan * 0.25);
        if (taps >= 3) {
            wallEmit += SampleWallEmitFast(startGiPos + giSpan * 0.85);
            wallEmit *= 0.33333334;
        } else {
            wallEmit *= 0.5;
        }
    }
    if (max(wallEmit.r, max(wallEmit.g, wallEmit.b)) <= 0.001) {
        return float3(0.0, 0.0, 0.0);
    }

    float e1;
    [branch]
    if (fullUnoccluded) {
        e1 = S_ExpWall.y;
    } else {
        e1 = exp2(tEndGi * S_ExpRates.z);
    }
    return wallEmit * max(0.0, S_ExpWall.x - e1);
}

float3 EvaluateZSlabWallFinalTail(
    float2 probeOrigin,
    float2 d,
    float tReachedGi,
    float tMaxGi,
    float endTransmittance,
    float remWallBase)
{
    if (G_SkyEscape.w <= 0.01 || endTransmittance <= 0.001 || remWallBase <= 1e-6) {
        return float3(0.0, 0.0, 0.0);
    }
    float2 farGiPos = probeOrigin + tMaxGi * d;
    float3 wallEmit = SampleWallEmitFast(farGiPos);
    if (tReachedGi < tMaxGi - 0.25) {
        wallEmit = min(wallEmit, SampleWallEmitFast(probeOrigin + tReachedGi * d));
    }
    return wallEmit * (endTransmittance * remWallBase);
}

// Returns float4(radiance.xyz, transmittance.w) along interval [o, o + segLen * d].
// In RC_VARIANT == 5 (Pass 1): tubeSlope > 0 enables exact SDF ray-tube clearance (returns x = -1 on wall graze).
float4 RadianceIntervalEx(
    float2 o, float2 d, float uAngle, float rayDOmega, float segLen,
#if !RC_PRELOAD_MF0
    float4 preloadedP0, bool hasPreloadedP0,
#else
    float2 preloadedMf0,
#endif
    bool evalSkyNow, out float3 outSkyWeights, out float outSkyEndGi
#if RC_VARIANT == 5
    , float tubeSlope
#endif
)
{
    float2 uSize = G_SizeAndWorld.xy;
    float tOffsetGi = S_Floats.x;
    float tSkyMinGi = S_Floats.x;
    float tSkyMaxGi = S_Floats.x + S_Floats.y;
    outSkyWeights = float3(0.0, 0.0, 0.0);
    outSkyEndGi = tSkyMinGi;
#if !(RC_CONE_EMIT == 1 && (RC_VARIANT == 5 || (RC_VARIANT == 2 && RC_C0 && RC_BARY3)))
    if (o.x < 0.0 || o.y < 0.0 || o.x >= uSize.x || o.y >= uSize.y) {
        return float4(0.0, 0.0, 0.0, 1.0);
    }
#endif

#if RC_CONE_EMIT == 1
    const bool coneEmitMode = true;
#elif RC_CONE_EMIT == 0
    const bool coneEmitMode = false;
#else
    bool coneEmitMode = (G_BlockTileOrigin.z > 0.5);
#endif
#if RC_HAS_XFADE
    float fadeInLen  = coneEmitMode ? max(0.0, S_Floats.z) : 0.0;
    float fadeOutLen = coneEmitMode ? max(0.0, S_Floats.w) : 0.0;
    float totalLen   = segLen + fadeOutLen;
#else
    const float fadeInLen  = 0.0;
    const float fadeOutLen = 0.0;
    float totalLen         = segLen;
#endif
    int2 maxCoord = (int2)uSize - int2(1, 1);
    int2 i0 = clamp((int2)floor(o), int2(0, 0), maxCoord);
    // Distance along ray before leaving the GI domain [0, uSize]: allows O(1) open-air early-out
    // even when a far cascade ray exits the GI box before segLen/totalLen.
    float txExit = (abs(d.x) > 1e-5) ? (((d.x > 0.0 ? uSize.x : 0.0) - o.x) / d.x) : 1e9;
    float tyExit = (abs(d.y) > 1e-5) ? (((d.y > 0.0 ? uSize.y : 0.0) - o.y) / d.y) : 1e9;
    float boxExitDist = max(0.0, min(txExit, tyExit));

    float4 result = float4(0.0, 0.0, 0.0, 1.0);
    float t = 0.0;
    float tAirReached = 0.0;
    float lastOccDist = 1024.0;
    bool hitSolid = false;
    bool leftBounds = false;
    bool earlyClear = false;
#if RC_VARIANT == 5
    bool tubeAborted = false;
#endif

#if RC_CONE_EMIT == 1
#if RC_PRELOAD_MF0
    float2 mf0 = preloadedMf0;
#else
    float2 mf0 = MarchFieldTex.Load(int3(i0, 0));
#endif
#if !(RC_VARIANT == 5 || (RC_VARIANT == 2 && RC_C0 && RC_BARY3))
    if (mf0.x <= SDF_DEEPCORE_CUTOFF) {
#if RC_PRELOAD_MF0
        float3 dcEmit = SdfTex.Load(int3(i0, 0)).yzw;
#else
        float3 dcEmit = hasPreloadedP0 ? preloadedP0.yzw : SdfTex.Load(int3(i0, 0)).yzw;
#endif
        return float4(dcEmit, 0.0);
    }
#endif
    {
    float occ0 = mf0.x;
    float effTotalLen = min(totalLen, boxExitDist);
#if RC_VARIANT == 5
    float tubeEarlyMargin = (tubeSlope > 0.0) ? (effTotalLen * tubeSlope) : 0.0;
#else
    const float tubeEarlyMargin = 0.0;
#endif
    bool startOccClear = (occ0 > effTotalLen + tubeEarlyMargin + 1.85);
    [branch]
    if (startOccClear) {
        if (IsEmitFreeSegment(o, d, effTotalLen, S_ExpWall.zw)) {
            bool fullSeg = (occ0 > totalLen + tubeEarlyMargin + 1.85) || (effTotalLen >= segLen - 0.02);
            t = totalLen;
            tAirReached = fullSeg ? segLen : effTotalLen;
            earlyClear = true;
        }
    }
#if RC_VARIANT == 5
    else if (tubeSlope > 0.0 && effTotalLen > 4.0) {
#if !(RC_PROBE_COHERENT == 1 || RC_PROBE_COHERENT == 2)
        // Exact O(1) endpoint necessary condition (where tube is widest): rejects doomed marches
        // before entering the loop; borderline rejections strictly promote to exact 3-ray Pass 2.
        // Probe-coherent Pass 1 variants already ran this exact check prior to RadianceIntervalEx.
        if (effTotalLen >= segLen - 0.02) {
            int2 iEnd = clamp((int2)floor(o + effTotalLen * d), int2(0, 0), maxCoord);
            if (MarchFieldTex.Load(int3(iEnd, 0)).x <= S_OptPre2.z) {
                tubeAborted = true;
                earlyClear = true;
            }
        }
#endif
        if (!earlyClear) {
            // Lean O(1) midpoint necessary/sufficient tube filter (zero extra sky code):
            float halfLen = 0.5 * effTotalLen;
            float2 mfMid = MarchFieldTex.SampleLevel(LinearSampler, (o + halfLen * d) * S_ExpWall.zw, 0.0);
            if (mfMid.x <= halfLen * tubeSlope + 0.75) {
                tubeAborted = true;
                earlyClear = true;
            } else if (mfMid.x > effTotalLen * (0.5 + tubeSlope) + 1.85 && mfMid.y > halfLen + 3.0) {
                bool fullSeg = (effTotalLen >= segLen - 0.02);
                t = totalLen;
                tAirReached = fullSeg ? segLen : effTotalLen;
                earlyClear = true;
            }
        }
    }
#endif
    }
#else
    float4 p0 = hasPreloadedP0 ? preloadedP0 : SdfTex.Load(int3(i0, 0));
    if (p0.x <= SDF_DEEPCORE_CUTOFF) {
#if RC_VARIANT == 5
        if (tubeSlope > 0.0) return float4(-1.0, 0.0, 0.0, 0.0);
#endif
        return float4(p0.yzw, 0.0);
    }
    if (!coneEmitMode) {
        float effSegLen = min(segLen, boxExitDist);
#if RC_VARIANT == 5
        float tubeEarlyMarginL = (tubeSlope > 0.0) ? (effSegLen * tubeSlope) : 0.0;
#else
        const float tubeEarlyMarginL = 0.0;
#endif
        if (p0.x > effSegLen + tubeEarlyMarginL + 1.85) {
            bool fullSeg = (p0.x > segLen + tubeEarlyMarginL + 1.85);
            t = totalLen;
            tAirReached = fullSeg ? segLen : effSegLen;
            earlyClear = true;
        }
    }
#if RC_CONE_EMIT != 0
    float2 mf0 = float2(0.0, 0.0);
    if (coneEmitMode) {
        mf0 = MarchFieldTex.Load(int3(i0, 0));
        float occ0 = mf0.x;
        float effTotalLen = min(totalLen, boxExitDist);
#if RC_VARIANT == 5
        float tubeEarlyMarginC = (tubeSlope > 0.0) ? (effTotalLen * tubeSlope) : 0.0;
#else
        const float tubeEarlyMarginC = 0.0;
#endif
        [branch]
        if (occ0 > effTotalLen + tubeEarlyMarginC + 1.85) {
            if (IsEmitFreeSegment(o, d, effTotalLen, S_ExpWall.zw)) {
                bool fullSeg = (occ0 > totalLen + tubeEarlyMarginC + 1.85) || (effTotalLen >= segLen - 0.02);
                t = totalLen;
                tAirReached = fullSeg ? segLen : effTotalLen;
                earlyClear = true;
            }
        }
    }
#endif
#endif

    if (!earlyClear) {
        int cascadeId = (int)S_Ints.x;
        float emitTrans = 1.0; // Legacy path self-saturation along collinear emitters
#if RC_HAS_XFADE
        bool tailHitEmit = false;
#endif
        float invPrec = S_ExpRates.w;
        float2 invSize = S_ExpWall.zw;
        int effMaxSteps = (int)S_LevelPre.x;
#if RC_CONE_EMIT == 1
        float2 mf = mf0;
#endif

        [loop]
        for (int i = 0; i < 80; i++) {
            if (i >= effMaxSteps || t >= totalLen) {
                break;
            }
#if RC_HAS_XFADE
            bool inTail = coneEmitMode && (t >= segLen - 1e-4);
            if (inTail && (fadeOutLen <= 0.001 || result.w <= 0.001)) {
                break;
            }
#else
            const bool inTail = false;
#endif
            float2 x = o + t * d;
            if (x.x < 0.0 || x.y < 0.0 || x.x >= uSize.x || x.y >= uSize.y) {
                leftBounds = true;
                break;
            }

            int2 ix = clamp((int2)floor(x), int2(0, 0), maxCoord);

#if RC_CONE_EMIT == 1
            // Option B2: single 4-byte R16G16F MarchFieldTex Load gives BOTH occDist (.x) AND tight
            // full-GI-res conservative emitDist (.y). SdfTex (8 B) is ONLY loaded on an actual occluder hit.
            // On i == 0 reuse preloaded mf0 directly without issuing a redundant Load or pinning mf0 separately.
            [branch]
            if (i > 0) {
                mf = MarchFieldTex.Load(int3(ix, 0));
            }
            if (mf.x <= SDF_DEEPCORE_CUTOFF) {
#if RC_VARIANT == 5
                if (tubeSlope > 0.0) {
                    tubeAborted = true;
                    break;
                }
#endif
                if (!inTail) {
                    hitSolid = true;
                    result.w = 0.0;
                }
                break;
            }
            float occDist = mf.x;
            lastOccDist = occDist;
#if RC_VARIANT == 5
            if (tubeSlope > 0.0) {
                if (occDist <= t * tubeSlope + 0.75) {
                    tubeAborted = true;
                    break;
                }
            }
#endif
            [branch]
            if (occDist > 0.01) {
                if ((G_BlockTileOrigin.w > 0.5) && occDist < 3.0) {
                    float smoothOcc = SkyWinTex.SampleLevel(LinearSampler, x * invSize, 0.0).g;
                    occDist = min(occDist, smoothOcc);
                }
#if RC_NON_C0
                const float minAirStep = 0.75;
#elif RC_C0
                const float minAirStep = 0.55;
#else
                float minAirStep = (cascadeId == 0) ? 0.55 : 0.75;
#endif
                float minGrazing = S_OptPre.x;

                float remTotal = totalLen - t;
#if RC_NO_TANG
                const float wNow = 1.0;
                const float tangMargin = 0.0;
#else
                float wNow = clamp((tOffsetGi + t) * rayDOmega, 1.0, 4.2);
                float tangMargin = (wNow > 1.15) ? 1.35 : 0.0;
#endif
                float nearFloor = (occDist < minAirStep) ? max(occDist * 0.85, minGrazing) : minAirStep;

                float emitClear = mf.y - (tangMargin + 0.5);
                if (emitClear >= nearFloor) {
#if RC_VARIANT == 5
                    float tubeJumpMargin = (tubeSlope > 0.0) ? (S_OptPre2.z - 0.75) : 0.0;
#else
                    const float tubeJumpMargin = 0.0;
#endif
                    if (occDist > remTotal + tubeJumpMargin + 1.85 && emitClear > remTotal + 0.5) {
                        t = totalLen;
                        if (!hitSolid && !inTail) tAirReached = segLen;
                        break;
                    }
                    float stepAir = max(min(occDist, emitClear) * 0.94, nearFloor);
#if RC_VARIANT == 5
                    if (tubeSlope > 0.0) {
                        float maxTubeStep = max(nearFloor * 0.5, (occDist - (t * tubeSlope + 0.75)) * S_OptPre.z);
                        stepAir = min(stepAir, maxTubeStep);
                    }
#endif
                    t += min(stepAir, remTotal + 0.02);
                    if (!hitSolid && !inTail) tAirReached = min(t, segLen);
                    continue;
                }

                // Clamp step at segLen so no step straddles the main-interval / soft-tail boundary.
                float segStop = inTail ? totalLen : segLen;
                float emitStep = nearFloor;
                if (S_OptPre2.w > 0.5) {
#if RC_NO_TANG
                    float targetStep = S_LevelPre.y;
#else
                    float targetStep = max(wNow * 0.55, S_LevelPre.y);
#endif
                    emitStep = max(nearFloor, min(occDist * 0.85, targetStep));
                }
                float ds = min(emitStep, segStop - t);
#if RC_VARIANT == 5
                if (tubeSlope > 0.0) {
                    float maxTubeDs = max(nearFloor * 0.5, (occDist - (t * tubeSlope + 0.75)) * S_OptPre.z);
                    ds = min(ds, maxTubeDs);
                    if ((t + ds) >= segLen - 0.001 && (occDist - ds) <= S_OptPre2.z) {
                        tubeAborted = true;
                        break;
                    }
                }
#endif
                if (ds <= 0.001) {
#if RC_HAS_XFADE
                    if (!inTail && fadeOutLen > 0.001 && result.w > 0.001) {
                        t = segLen;
                        if (!hitSolid) tAirReached = segLen;
                        continue;
                    }
#endif
                    break;
                }

                float tMid = t + ds * 0.5;
                float2 xMid = o + tMid * d;
#if RC_NO_TANG
                float3 coneEmit = EmitMipTex.SampleLevel(LinearSampler, xMid * invSize, 0.0).rgb;
#else
                float wMid = clamp((tOffsetGi + tMid) * rayDOmega, 1.0, 4.2);

                float3 c0 = EmitMipTex.SampleLevel(LinearSampler, xMid * invSize, 0.0).rgb;
                float3 coneEmit = c0;
                if (wMid > 1.15) {
                    bool wide = (wMid > 2.5);
                    float rawOff = (wide ? wMid : (wMid - 1.0)) * 0.32;
                    // 1-Lipschitz SDF lower bound: if occDist - 0.5*ds >= rawOff + 0.55,
                    // maxTapOff >= rawOff identically without sampling SkyWinTex.
                    float maxTapOff;
                    [branch]
                    if (occDist - ds * 0.5 >= rawOff + 0.55) {
                        maxTapOff = rawOff;
                    } else {
                        maxTapOff = max(0.0, SkyWinTex.SampleLevel(LinearSampler, xMid * invSize, 0.0).g - 0.55);
                    }
                    if (maxTapOff > 0.12) {
                        float2 perp = float2(-d.y, d.x);
                        float off = min(rawOff, maxTapOff);
                        float3 cp = EmitMipTex.SampleLevel(LinearSampler, (xMid + perp * off) * invSize, 0.0).rgb;
                        float3 cm = EmitMipTex.SampleLevel(LinearSampler, (xMid - perp * off) * invSize, 0.0).rgb;
                        float bw = wide ? 0.66666667 : saturate((wMid - 1.15) * 1.8181818);
                        coneEmit = lerp(c0, (cp + cm) * 0.5, bw);
                    }
                }
#endif

#if RC_HAS_XFADE
                float win = 1.0;
                if (fadeInLen > 0.001 && tMid < fadeInLen) {
                    win *= saturate(tMid / fadeInLen);
                }
                if (inTail && fadeOutLen > 0.001) {
                    win *= saturate((totalLen - tMid) / fadeOutLen);
                }
                if (inTail && max(coneEmit.r, max(coneEmit.g, coneEmit.b)) > 0.005) {
                    tailHitEmit = true;
                }
                result.xyz += result.w * coneEmit * (win * ds * invPrec);
#else
                result.xyz += result.w * coneEmit * (ds * invPrec);
#endif
                t += ds;
                if (!hitSolid && !inTail) tAirReached = min(t, segLen);
                continue;
            }
#if RC_HAS_XFADE
            if (inTail) {
                float tailAbs;
                bool tailBounce, tailDeep, tailTileEmit;
                UnpackSdfBlock(mf.x, tailAbs, tailBounce, tailDeep, tailTileEmit);
                float occOverlap = min(fadeOutLen * 0.35, 3.0);
                if ((G_RcSolid.x > 0.5) && !tailHitEmit && (t - segLen) <= occOverlap && (tailAbs * max(0.0, G_GiParams.y) >= 0.60)) {
                    result.w = 0.0;
                }
                break;
            }
#endif
#if RC_PRELOAD_MF0
            float4 p = SdfTex.Load(int3(ix, 0));
#else
            float4 p = (i == 0 && hasPreloadedP0) ? preloadedP0 : SdfTex.Load(int3(ix, 0));
#endif
#else
            float4 p = (i == 0) ? p0 : SdfTex.Load(int3(ix, 0));

            if (p.x <= SDF_DEEPCORE_CUTOFF) {
                if (!inTail) {
                    hitSolid = true;
                    result.w = 0.0;
                }
                break;
            }

#if RC_CONE_EMIT != 0
            if (coneEmitMode) {
                float2 mf = (i == 0) ? mf0 : MarchFieldTex.Load(int3(ix, 0));
                float occDist = mf.x;
                lastOccDist = occDist;
                if (occDist > 0.01) {
                    if ((G_BlockTileOrigin.w > 0.5) && occDist < 3.0) {
                        float smoothOcc = SkyWinTex.SampleLevel(LinearSampler, x * invSize, 0.0).g;
                        occDist = min(occDist, smoothOcc);
                    }
                    float minAirStep = (cascadeId == 0) ? 0.55 : 0.75;
                    float remTotal = totalLen - t;
                    float wNow = clamp((tOffsetGi + t) * rayDOmega, 1.0, 4.2);
                    float tangMargin = (wNow > 1.15) ? 1.35 : 0.0;
                    float minGrazing = (G_GiParams.x < 1.5) ? 0.45 : ((cascadeId == 0) ? 0.55 : 0.70);
                    float nearFloor = (occDist < minAirStep) ? max(occDist * 0.85, minGrazing) : minAirStep;

                    float emitClear = mf.y - (tangMargin + 0.5);
                    if (emitClear >= nearFloor) {
                        if (occDist > remTotal + 1.85 && emitClear > remTotal + 0.5) {
                            t = totalLen;
                            if (!hitSolid && !inTail) tAirReached = segLen;
                            break;
                        }
                        float stepAir = max(min(occDist, emitClear) * 0.94, nearFloor);
                        t += min(stepAir, remTotal + 0.02);
                        if (!hitSolid && !inTail) tAirReached = min(t, segLen);
                        continue;
                    }

                    float segStop = inTail ? totalLen : segLen;
                    float emitStep = nearFloor;
                    if ((((uint)(G_SubpixelCtrl.w + 0.5)) & 1u) != 0u) {
                        float targetStep = max(wNow * 0.55, S_LevelPre.y);
                        emitStep = max(nearFloor, min(occDist * 0.85, targetStep));
                    }
                    float ds = min(emitStep, segStop - t);
                    if (ds <= 0.001) {
#if RC_HAS_XFADE
                        if (!inTail && fadeOutLen > 0.001 && result.w > 0.001) {
                            t = segLen;
                            if (!hitSolid) tAirReached = segLen;
                            continue;
                        }
#endif
                        break;
                    }

                    float tMid = t + ds * 0.5;
                    float2 xMid = o + tMid * d;
                    float wMid = clamp((tOffsetGi + tMid) * rayDOmega, 1.0, 4.2);

                    float3 c0 = EmitMipTex.SampleLevel(LinearSampler, xMid * invSize, 0.0).rgb;
                    float3 coneEmit = c0;
                    if (wMid > 1.15) {
                        float occMid = SkyWinTex.SampleLevel(LinearSampler, xMid * invSize, 0.0).g;
                        float maxTapOff = max(0.0, occMid - 0.55);
                        if (maxTapOff > 0.12) {
                            float2 perp = float2(-d.y, d.x);
                            bool wide = (wMid > 2.5);
                            float off = min((wide ? wMid : (wMid - 1.0)) * 0.32, maxTapOff);
                            float3 cp = EmitMipTex.SampleLevel(LinearSampler, (xMid + perp * off) * invSize, 0.0).rgb;
                            float3 cm = EmitMipTex.SampleLevel(LinearSampler, (xMid - perp * off) * invSize, 0.0).rgb;
                            float bw = wide ? 0.66666667 : saturate((wMid - 1.15) * 1.8181818);
                            coneEmit = lerp(c0, (cp + cm) * 0.5, bw);
                        }
                    }

#if RC_HAS_XFADE
                    float win = 1.0;
                    if (fadeInLen > 0.001 && tMid < fadeInLen) win *= saturate(tMid / fadeInLen);
                    if (inTail && fadeOutLen > 0.001) win *= saturate((totalLen - tMid) / fadeOutLen);
                    if (inTail && max(coneEmit.r, max(coneEmit.g, coneEmit.b)) > 0.005) tailHitEmit = true;
                    result.xyz += result.w * coneEmit * (win * ds * invPrec);
#else
                    result.xyz += result.w * coneEmit * (ds * invPrec);
#endif
                    t += ds;
                    if (!hitSolid && !inTail) tAirReached = min(t, segLen);
                    continue;
                }
#if RC_HAS_XFADE
                if (inTail) {
                    float tailAbs;
                    bool tailBounce, tailDeep, tailTileEmit;
                    UnpackSdfBlock(p.x, tailAbs, tailBounce, tailDeep, tailTileEmit);
                    float occOverlap = min(fadeOutLen * 0.35, 3.0);
                    if ((G_RcSolid.x > 0.5) && !tailHitEmit && (t - segLen) <= occOverlap && (tailAbs * max(0.0, G_GiParams.y) >= 0.60)) {
                        result.w = 0.0;
                    }
                    break;
                }
#endif
            }
#endif
#endif

#if RC_CONE_EMIT != 1
            if (p.x > 0.0) {
                lastOccDist = p.x;
                if (p.x > (segLen - t) + 1.85) {
                    t = segLen;
                    if (!hitSolid) tAirReached = segLen;
                    break;
                }
                if (cascadeId <= 1 && p.x < 2.25) {
                    float4 nearCheck = SdfTex.Load(int3(clamp((int2)floor(x + d * p.x), int2(0, 0), maxCoord), 0));
                    if (nearCheck.x > SDF_PRIMARY_EMIT_FLOOR) {
                        float3 grazeEmit = SampleEmitterFast(x, invSize);
                        float grazeEnergySq = dot(grazeEmit, grazeEmit);
                        if (grazeEnergySq > 0.85) {
                            float primaryGrazing = smoothstep(0.85, 1.65, grazeEnergySq);
                            float coneWeight = smoothstep(2.25, 0.12, p.x) * 0.34 * primaryGrazing;
                            result.xyz += result.w * grazeEmit * coneWeight;
                        }
                    }
                }
#if RC_NON_C0
                const float minAirStep = 0.75;
#else
                float minAirStep = (cascadeId == 0) ? 0.55 : 0.75;
#endif
                float stepAir = max(p.x * 0.94, minAirStep);
                t += min(stepAir, segLen - t + 0.02);
                if (!hitSolid) tAirReached = min(t, segLen);
            } else
#endif
            {
                float rawAbs;
                bool isBounceOnly, isDeepCore, isTileEmitter;
                UnpackSdfBlock(p.x, rawAbs, isBounceOnly, isDeepCore, isTileEmitter);
                bool hasPhysicalOcclusion = (rawAbs >= SIGMA_MIN_TILE);
#if RC_NON_C0
                const bool isSelfSurfaceStart = false;
#elif RC_C0
                bool isSelfSurfaceStart = (i == 0 && isBounceOnly);
#else
                bool isSelfSurfaceStart = (i == 0 && cascadeId == 0 && isBounceOnly);
#endif
                if (hasPhysicalOcclusion) {
                    float effAbs = rawAbs * S_OptPre2.x;
                    bool isOpaqueSolid = (G_RcSolid.x > 0.5) && (effAbs >= 0.60);
                    if (isOpaqueSolid && !isSelfSurfaceStart) {
                        hitSolid = true;
                        float3 emitA = max(p.yzw, SampleEmitterFast(x, invSize));
                        if (dot(emitA, emitA) > 0.0001) {
                            result.xyz += result.w * emitA * (float)emitTrans;
                        }
                        result.w = 0.0;
                        break;
                    }
                    hitSolid = true;
                }
                float absorption = hasPhysicalOcclusion ? (rawAbs * S_OptPre.w) : 0.0;

#if RC_CONE_EMIT == 1
                float rawStepPx = S_OptPre.y;
#else
                float rawStepPx = hasPhysicalOcclusion ? S_OptPre.y : S_OptPre2.y;
#endif
                float stepPx = min(rawStepPx, max(0.0, segLen - t));
                if (stepPx <= 0.001) {
                    break;
                }
                float stepBlocks = stepPx * invPrec;
                float startOccScale = isSelfSurfaceStart ? 0.25 : 1.0;
                float stepTrans = hasPhysicalOcclusion
                    ? BeerLambertTransmittance(absorption, stepBlocks * startOccScale)
                    : 1.0;

                if (!isSelfSurfaceStart) {
                    float3 emitSample = max(p.yzw, SampleEmitterFast(x, invSize));
                    float emitEnergySq = dot(emitSample, emitSample);
                    [branch]
                    if (emitEnergySq > 0.0001) {
                        [branch]
                        if (isBounceOnly) {
                            float emitGain = clamp(1.10 - stepTrans * 0.28, 0.72, 1.05);
                            result.xyz += result.w * emitSample * (emitGain * emitTrans);
                        } else if (!isTileEmitter) {
                            float uEmitterSelfSat = G_AnchorDelta.z;
                            [branch]
                            if (uEmitterSelfSat > 0.5) {
                                float alpha = (1.0 - exp(-0.70 * stepBlocks));
                                result.xyz += result.w * emitTrans * emitSample * alpha;
                                emitTrans *= max(0.0, 1.0 - alpha);
                            } else {
                                float dynGain = clamp(stepBlocks * 0.72, 0.15, 0.65);
                                result.xyz += result.w * emitSample * dynGain;
                            }
                        } else {
                            float emitGain = max(1.0 - stepTrans, clamp(stepBlocks * 2.25, 0.55, 1.0));
                            float effGain = emitGain * emitTrans;
                            result.xyz += result.w * emitSample * effGain;

                            float uEmitterSelfSat = G_AnchorDelta.z;
                            [branch]
                            if (uEmitterSelfSat > 0.5) {
                                float emitNorm = saturate(max(emitSample.r, max(emitSample.g, emitSample.b)) / RAD_PER_UNIT_EMIT);
                                emitTrans *= max(0.0, 1.0 - emitGain * emitNorm * 0.65 * uEmitterSelfSat);
                            }
                        }
                    }
                }
                result.w *= stepTrans;
                if (result.w < 0.035) {
                    result.w = 0.0;
                    break;
                }
                t += stepPx;
            }
        }
    }

#if RC_VARIANT == 5
    if (tubeAborted || (tubeSlope > 0.0 && !leftBounds && t < segLen - 0.05)) {
        return float4(-1.0, 0.0, 0.0, 0.0);
    }
#endif

    if (!hitSolid && !leftBounds && t < segLen - 0.5 && lastOccDist < 3.0) {
        // Grazing ray hit effMaxSteps before finishing segLen: never leave result.w == 1.0
        // to connect blindly across an unchecked solid wall into a bright parent cascade.
        result.w = 0.0;
    }

    float2 probeOrigin = o - tOffsetGi * d;
    bool fullUnoccluded = !hitSolid && abs(tAirReached - segLen) <= 0.02;
    float skyEndGi = fullUnoccluded ? tSkyMaxGi : clamp(tOffsetGi + tAirReached, tSkyMinGi, tSkyMaxGi);
    outSkyEndGi = skyEndGi;
    if (S_ExpWall.x > 1e-4) {
        result.xyz += EvaluateZSlabWallSegment(probeOrigin, d, tSkyMinGi, skyEndGi, fullUnoccluded);
    }
    float3 segW = ComputeZSlabSkySegmentWeights(probeOrigin, d, tSkyMinGi, skyEndGi, fullUnoccluded);
    if (evalSkyNow) {
        float3 zSkyAdd = EvaluateSkyPhaseRadianceLut(uAngle, d.y, segW.x, segW.y, segW.z);
        return float4((float3)result.xyz + zSkyAdd, (float)result.w);
    }
    outSkyWeights = segW;
    return float4((float3)result.xyz, (float)result.w);
}

float4 RadianceInterval(
    float2 o, float2 d, float uAngle, float rayDOmega, float segLen,
#if !RC_PRELOAD_MF0
    float4 preloadedP0, bool hasPreloadedP0
#else
    float2 preloadedMf0
#endif
)
{
    float dummyEndGi;
    float3 dummySkyW;
#if RC_VARIANT == 5
    return RadianceIntervalEx(o, d, uAngle, rayDOmega, segLen,
#if !RC_PRELOAD_MF0
        preloadedP0, hasPreloadedP0,
#else
        preloadedMf0,
#endif
        true, dummySkyW, dummyEndGi, 0.0);
#else
    return RadianceIntervalEx(o, d, uAngle, rayDOmega, segLen,
#if !RC_PRELOAD_MF0
        preloadedP0, hasPreloadedP0,
#else
        preloadedMf0,
#endif
        true, dummySkyW, dummyEndGi);
#endif
}

float4 RadianceIntervalNoSky(
    float2 o, float2 d, float uAngle, float rayDOmega, float segLen,
#if !RC_PRELOAD_MF0
    float4 preloadedP0, bool hasPreloadedP0,
#else
    float2 preloadedMf0,
#endif
    out float3 outSkyWeights, out float outSkyEndGi)
{
#if RC_VARIANT == 5
    return RadianceIntervalEx(o, d, uAngle, rayDOmega, segLen,
#if !RC_PRELOAD_MF0
        preloadedP0, hasPreloadedP0,
#else
        preloadedMf0,
#endif
        false, outSkyWeights, outSkyEndGi, 0.0);
#else
    return RadianceIntervalEx(o, d, uAngle, rayDOmega, segLen,
#if !RC_PRELOAD_MF0
        preloadedP0, hasPreloadedP0,
#else
        preloadedMf0,
#endif
        false, outSkyWeights, outSkyEndGi);
#endif
}

// Nearest-3 exact barycentric vs classic 4-corner bilinear parent-probe stencil.
// On a 2x cascade grid, drops the 1/16 farthest diagonal corner -> exact linear weights (0.50, 0.25, 0.25),
// CoM == (u, v) identically, zero light-leaking, -25% rays everywhere.
void BuildReprojStencil(
    float2 o, float2 invSize, float2 nextNProbe, bool bary3,
    out int2 p0, out int2 p1, out int2 p2, out int2 p3,
    out float w0, out float w1, out float w2, out float w3,
    out int mCount)
{
    float2 parentSt = (o * invSize) * nextNProbe - float2(0.5, 0.5);
    int2 baseP = (int2)floor(parentSt);
    float2 wBilin = clamp(parentSt - (float2)baseP, float2(0.0, 0.0), float2(1.0, 1.0));
    int2 minP = int2(0, 0);
    int2 maxP = max(int2(0, 0), (int2)nextNProbe - int2(1, 1));
    int2 p00 = clamp(baseP + int2(0, 0), minP, maxP);
    int2 p10 = clamp(baseP + int2(1, 0), minP, maxP);
    int2 p01 = clamp(baseP + int2(0, 1), minP, maxP);
    int2 p11 = clamp(baseP + int2(1, 1), minP, maxP);
#if RC_BARY3
    {
        bool rx = (wBilin.x > 0.5);
        bool by = (wBilin.y > 0.5);
        float du = rx ? (1.0 - wBilin.x) : wBilin.x;
        float dv = by ? (1.0 - wBilin.y) : wBilin.y;
        p0 = rx ? (by ? p11 : p10) : (by ? p01 : p00);
        p1 = rx ? (by ? p01 : p00) : (by ? p11 : p10);
        p2 = rx ? (by ? p10 : p11) : (by ? p00 : p01);
        p3 = p0;
        w0 = 1.0 - du - dv;
        w1 = du;
        w2 = dv;
        w3 = 0.0;
        mCount = 3;
    }
#else
    if (bary3) {
        bool rx = (wBilin.x > 0.5);
        bool by = (wBilin.y > 0.5);
        float du = rx ? (1.0 - wBilin.x) : wBilin.x;
        float dv = by ? (1.0 - wBilin.y) : wBilin.y;
        p0 = rx ? (by ? p11 : p10) : (by ? p01 : p00);
        p1 = rx ? (by ? p01 : p00) : (by ? p11 : p10);
        p2 = rx ? (by ? p10 : p11) : (by ? p00 : p01);
        p3 = p0;
        w0 = 1.0 - du - dv;
        w1 = du;
        w2 = dv;
        w3 = 0.0;
        mCount = 3;
    } else {
        p0 = p00; p1 = p10; p2 = p01; p3 = p11;
        w0 = (1.0 - wBilin.x) * (1.0 - wBilin.y);
        w1 =        wBilin.x  * (1.0 - wBilin.y);
        w2 = (1.0 - wBilin.x) *        wBilin.y;
        w3 =        wBilin.x  *        wBilin.y;
        mCount = 4;
    }
#endif
}

float3 FetchLastCascade(int k, float2 offset, int nextSqrtNDirection, float2 uSize)
{
    float2 nProbe = floor(uSize / (float)nextSqrtNDirection);
    float2 safeMin = min(float2(0.5, 0.5), nProbe * 0.5);
    float2 safeMax = max(safeMin, nProbe - float2(0.5, 0.5));
    float2 deltaProbe = S_Reproj.xy * (nProbe / uSize);
    float2 cascadeOffset = clamp(offset * 0.5 + float2(0.25, 0.25) + deltaProbe, safeMin, safeMax);
    uint uk = (uint)k;
    uint us = (uint)nextSqrtNDirection;
    float2 ij = float2((float)(uk % us), (float)(uk / us));
    float2 cascadeOrigin = ij * nProbe;
    float2 uv = (cascadeOrigin + cascadeOffset) / uSize;
    return LastCascadeTex.SampleLevel(LinearSampler, uv, 0.0).xyz;
}

/// AUTHORITATIVE "bilinear fix" (Sannikov, Radiance Cascades - cascade merge).
///
/// The parent atlas packs directions as tiles: [sqrtN x sqrtN] tiles of nProbe x nProbe
/// probes. Hardware bilinear on that atlas is only correct while the 2x2 footprint stays
/// inside one tile; at a tile border it blends probe (nProbe-1, y) of direction k with probe
/// (0, y) of a DIFFERENT direction, which is what leaks radiance between directions and shows
/// up as bright seams along probe-grid boundaries.
///
/// The fix is to interpolate in software, with all four taps clamped inside THIS direction's
/// tile, i.e. a probe at the tile border blends with the clamped edge probe of the same
/// direction instead of with the neighbouring direction. Costs 4 texel loads and no ray.
struct TileBilinearCtx
{
    bool insideTile;
    float2 nProbe;
    float2 nextCascadeOffset;
    float2 f;
    int2 ca;
    int2 cb;
    int2 maxCoord;
};

TileBilinearCtx BuildTileBilinearCtx(float2 offset, float2 nProbe, float2 uSize)
{
    TileBilinearCtx ctx;
    ctx.nProbe = nProbe;
    ctx.nextCascadeOffset = offset * 0.5 + float2(0.25, 0.25) + S_Reproj.xy * (nProbe / uSize);
    float2 tpos = ctx.nextCascadeOffset - float2(0.5, 0.5);
    float2 t0f = floor(tpos);
    ctx.f = clamp(tpos - t0f, float2(0.0, 0.0), float2(1.0, 1.0));
    int2 lo = int2(0, 0);
    int2 hi = (int2)nProbe - int2(1, 1);
    int2 a = (int2)t0f;
    int2 b = a + int2(1, 1);
    ctx.insideTile = (a.x >= 0 && a.y >= 0 && b.x <= hi.x && b.y <= hi.y);
    ctx.ca = clamp(a, lo, hi);
    ctx.cb = clamp(b, lo, hi);
    ctx.maxCoord = (int2)uSize - int2(1, 1);
    return ctx;
}

float3 FetchLastCascadeTilewiseFast(int k, int nextSqrtNDirection, in TileBilinearCtx ctx, float2 invSize)
{
    uint uk = (uint)k;
    uint nShift = (uint)S_Ints.z;
    float2 ij = float2((float)(uk & ((1u << nShift) - 1u)), (float)(uk >> nShift));
    float2 origin = ij * ctx.nProbe;
    float3 res;
    [branch]
    if (ctx.insideTile) {
        res = LastCascadeTex.SampleLevel(LinearSampler, (origin + ctx.nextCascadeOffset) * invSize, 0.0).xyz;
    } else {
        int2 o2 = (int2)origin;
        float3 s00 = LastCascadeTex.Load(int3(clamp(o2 + int2(ctx.ca.x, ctx.ca.y), int2(0, 0), ctx.maxCoord), 0)).xyz;
        float3 s10 = LastCascadeTex.Load(int3(clamp(o2 + int2(ctx.cb.x, ctx.ca.y), int2(0, 0), ctx.maxCoord), 0)).xyz;
        float3 s01 = LastCascadeTex.Load(int3(clamp(o2 + int2(ctx.ca.x, ctx.cb.y), int2(0, 0), ctx.maxCoord), 0)).xyz;
        float3 s11 = LastCascadeTex.Load(int3(clamp(o2 + int2(ctx.cb.x, ctx.cb.y), int2(0, 0), ctx.maxCoord), 0)).xyz;
        res = lerp(lerp(s00, s10, ctx.f.x), lerp(s01, s11, ctx.f.x), ctx.f.y);
    }
    return res;
}

float3 FetchSameResolutionCascade(int k, float2 offset, int currSqrtNDirection, float2 uSize)
{
    float2 nProbe = S_Grid0.yz;
    float2 safeMin = min(float2(0.5, 0.5), nProbe * 0.5);
    float2 safeMax = max(safeMin, nProbe - float2(0.5, 0.5));
    float2 deltaProbe = S_Reproj.xy * (nProbe * S_ExpWall.zw);
    float2 cascadeOffset = clamp(offset + float2(0.5, 0.5) + deltaProbe, safeMin, safeMax);
    uint uk = (uint)k;
    uint cShift = (uint)S_Ints.y;
    float2 ij = float2((float)(uk & ((1u << cShift) - 1u)), (float)(uk >> cShift));
    float2 cascadeOrigin = ij * nProbe;
    float2 uv = (cascadeOrigin + cascadeOffset) * S_ExpWall.zw;
    return LastCascadeTex.SampleLevel(LinearSampler, uv, 0.0).xyz;
}

float3 FetchParentProbeSingle(int k, int2 pIdx, int nextSqrtNDirection, float2 nextNProbe, float2 uSize)
{
    uint uk = (uint)k;
    uint nShift = (uint)S_Ints.z;
    int2 ij = int2((int)(uk & ((1u << nShift) - 1u)), (int)(uk >> nShift));
    int2 texCoord = ij * (int2)nextNProbe + pIdx;
    int2 maxCoord = (int2)uSize - int2(1, 1);
    return LastCascadeTex.Load(int3(clamp(texCoord, int2(0, 0), maxCoord), 0)).xyz;
}

#if RC_VARIANT == 6
#if RC_BARY3
[numthreads(96, 1, 1)]
void main(uint3 wgId : SV_GroupID, uint3 lid : SV_GroupThreadID)
{
    // ---- Option A2 Pass 2: 3-Warp 12-Lane Cooperative Barycentric 3-Ray Reprojection ----
    // 8 hard pixels x 4 directions x 3 barycentric corners = 96 threads = 3 exact 32-lane warps:
    //   Warp 0 (lid  0..31): m = 0 (p00), 8 consecutive pixels x 4 consecutive angles
    //   Warp 1 (lid 32..63): m = 1 (p10), 8 consecutive pixels x 4 consecutive angles
    //   Warp 2 (lid 64..95): m = 2 (p01), 8 consecutive pixels x 4 consecutive angles
    // Each thread marches EXACTLY ONE ray (zero m-loop serialization, minimal VGPRs, max SM occupancy).
    float2 uSize = G_SizeAndWorld.xy;
    int giW = (int)uSize.x;
    int giH = (int)uSize.y;
    int cascadeId = (int)S_Ints.x;
    uint effShift = (uint)S_Ints.y;
    float tMin = S_Floats.x;
    float segLen = S_Floats.y;
    int sqrtNDirection = (int)S_Grid0.x;
    float2 nProbe = S_Grid0.yz;
    int2 maxCoord = int2(giW - 1, giH - 1);

    uint hardCount = HardCountBuf.Load(0);
    uint m = lid.x >> 5;           // 0, 1, 2 (warp index = barycentric corner)
    uint inWarp = lid.x & 31u;
    uint pixLocal = inWarp >> 2;   // 0..7
    uint dirI = inWarp & 3u;       // 0..3
    uint itemIdx = (wgId.x << 3) | pixLocal;
    bool validItem = (itemIdx < hardCount);

    int2 ip = int2(0, 0);
    float3 easyAcc = float3(0.0, 0.0, 0.0);
    float3 rayContrib = float3(0.0, 0.0, 0.0);

    if (validItem) {
        HardPixel hardItem = HardPixelListIn[itemIdx];
        ip = int2((int)(hardItem.packedPosMask & 0xFFFu), (int)((hardItem.packedPosMask >> 12) & 0xFFFu));
        uint hardMask = (hardItem.packedPosMask >> 24) & 0xFu;
        easyAcc = hardItem.easyAcc;

        if ((hardMask & (1u << dirI)) != 0u) {
            float2 id = (float2)ip;
            float2 ij = min(floor(id / nProbe), float2((float)(sqrtNDirection - 1), (float)(sqrtNDirection - 1)));
            int k = (int)ij.y * sqrtNDirection + (int)ij.x;
            float2 cascadeOrigin = ij * nProbe;
            float2 cascadeOffset = clamp(id - cascadeOrigin, float2(0.0, 0.0), nProbe - float2(1.0, 1.0));
            float2 o = ((cascadeOffset + float2(0.5, 0.5)) / nProbe) * uSize;

            int nextSqrtN = (int)S_Grid0.w;
            float2 nextNProbe = S_Grid1.xy;
            float2 parentCellSize = S_Grid1.zw;
            float2 prevDeltaGi = S_Reproj.xy;
            float2 oPrev = o + prevDeltaGi;

            int2 p00, p10, p01, p11;
            float w00, w10, w01, w11;
            int mCount;
            BuildReprojStencil(oPrev, S_ExpWall.zw, nextNProbe, true, p00, p10, p01, p11, w00, w10, w01, w11, mCount);
            int2 pIdx = (m == 0u) ? p00 : ((m == 1u) ? p10 : p01);
            float wm  = (m == 0u) ? w00 : ((m == 1u) ? w10 : w01);

            if (wm > 0.0001) {
                int kk = k * 4 + (int)dirI;
                float extraPhase = (cascadeId > (int)effShift) ? (float)(cascadeId - (int)effShift) * 0.618034 : 0.0;
                float dOmega = S_LevelPre.w;
                float omega = ((float)kk + 0.5 + extraPhase) * dOmega;
                float uAngle = omega * INV_TWO_PI;
                float2 d;
                sincos(omega, d.y, d.x);

                float2 rayStart = o + tMin * d;
#if RC_CONE_EMIT == 1
                float2 preMf0 = MarchFieldTex.Load(int3(clamp((int2)floor(rayStart), int2(0, 0), maxCoord), 0));
#else
                bool validP0 = (rayStart.x >= 0.0 && rayStart.y >= 0.0 && rayStart.x < uSize.x && rayStart.y < uSize.y);
                float4 preP0 = validP0 ? SdfTex.Load(int3(clamp((int2)floor(rayStart), int2(0, 0), maxCoord), 0)) : float4(0.0, 0.0, 0.0, 0.0);
                bool hasPreP0 = validP0;
#endif
                float2 parentProbePos = ((float2)pIdx + float2(0.5, 0.5)) * parentCellSize - prevDeltaGi;
                float2 rayEnd = parentProbePos + (tMin + segLen) * d;
                float2 rayVec = rayEnd - rayStart;
                float rayLen = length(rayVec);
                float2 rayDir = (rayLen > 0.001) ? (rayVec / rayLen) : d;

                float3 segW;
                float dummySkyEnd;
                float4 ri = RadianceIntervalNoSky(
                    rayStart, rayDir, uAngle, dOmega, rayLen,
#if RC_CONE_EMIT == 1
                    preMf0,
#else
                    preP0, hasPreP0,
#endif
                    segW, dummySkyEnd);
                float3 farRad = (ri.w > 0.001)
                    ? FetchParentProbeSingle(kk, pIdx, nextSqrtN, nextNProbe, uSize)
                    : float3(0.0, 0.0, 0.0);
                float3 skyRad = EvaluateSkyPhaseRadianceLut(uAngle, d.y, segW.x, segW.y, segW.z);
                rayContrib = (ri.xyz + ri.w * farRad + skyRad) * wm;
            }
        }
    }

    sDirAcc[lid.x] = rayContrib;
    GroupMemoryBarrierWithGroupSync();

    if (validItem && m == 0u && dirI == 0u) {
        uint b = pixLocal << 2;
        float3 s0 = sDirAcc[b]       + sDirAcc[b + 1u]  + sDirAcc[b + 2u]  + sDirAcc[b + 3u];
        float3 s1 = sDirAcc[32u + b] + sDirAcc[33u + b] + sDirAcc[34u + b] + sDirAcc[35u + b];
        float3 s2 = sDirAcc[64u + b] + sDirAcc[65u + b] + sDirAcc[66u + b] + sDirAcc[67u + b];
        OutCascadeUAV[ip] = float4((easyAcc + s0 + s1 + s2) * 0.25, 1.0);
    }
}
#else
[numthreads(64, 1, 1)]
void main(uint3 gid : SV_DispatchThreadID, uint3 lid : SV_GroupThreadID)
{
    // ---- Option A2 Pass 2: 4-Lane Cooperative Fallback (for Bary3=OFF 4-ray Bilinear Fix) ----
    float2 uSize = G_SizeAndWorld.xy;
    int giW = (int)uSize.x;
    int giH = (int)uSize.y;
    int cascadeId = (int)S_Ints.x;
    uint effShift = (uint)S_Ints.y;
    float tMin = S_Floats.x;
    float segLen = S_Floats.y;
    int sqrtNDirection = (int)S_Grid0.x;
    float2 nProbe = S_Grid0.yz;
    int2 maxCoord = int2(giW - 1, giH - 1);

    uint hardCount = HardCountBuf.Load(0);
    uint itemIdx = gid.x >> 2;
    uint dirI = gid.x & 3u;
    bool validItem = (itemIdx < hardCount);

    int2 ip = int2(0, 0);
    float3 easyAcc = float3(0.0, 0.0, 0.0);
    float3 dirAcc = float3(0.0, 0.0, 0.0);

    if (validItem) {
        HardPixel hardItem = HardPixelListIn[itemIdx];
        ip = int2((int)(hardItem.packedPosMask & 0xFFFu), (int)((hardItem.packedPosMask >> 12) & 0xFFFu));
        uint hardMask = (hardItem.packedPosMask >> 24) & 0xFu;
        easyAcc = hardItem.easyAcc;

        if ((hardMask & (1u << dirI)) != 0u) {
            float2 id = (float2)ip;
            float2 ij = min(floor(id / nProbe), float2((float)(sqrtNDirection - 1), (float)(sqrtNDirection - 1)));
            int k = (int)ij.y * sqrtNDirection + (int)ij.x;
            float2 cascadeOrigin = ij * nProbe;
            float2 cascadeOffset = clamp(id - cascadeOrigin, float2(0.0, 0.0), nProbe - float2(1.0, 1.0));
            float2 o = ((cascadeOffset + float2(0.5, 0.5)) / nProbe) * uSize;

            int kk = k * 4 + (int)dirI;
            float extraPhase = (cascadeId > (int)effShift) ? (float)(cascadeId - (int)effShift) * 0.618034 : 0.0;
            float dOmega = S_LevelPre.w;
            float omega = ((float)kk + 0.5 + extraPhase) * dOmega;
            float uAngle = omega * INV_TWO_PI;
            float2 d;
            sincos(omega, d.y, d.x);

            float2 rayStart = o + tMin * d;
#if RC_CONE_EMIT == 1
            float2 preMf0 = MarchFieldTex.Load(int3(clamp((int2)floor(rayStart), int2(0, 0), maxCoord), 0));
#else
            bool validP0 = (rayStart.x >= 0.0 && rayStart.y >= 0.0 && rayStart.x < uSize.x && rayStart.y < uSize.y);
            float4 preP0 = validP0 ? SdfTex.Load(int3(clamp((int2)floor(rayStart), int2(0, 0), maxCoord), 0)) : float4(0.0, 0.0, 0.0, 0.0);
            bool hasPreP0 = validP0;
#endif
            bool bary3 = ((((uint)(G_SubpixelCtrl.w + 0.5)) & 2u) != 0u);
            int nextSqrtN = (int)S_Grid0.w;
            float2 nextNProbe = S_Grid1.xy;
            float2 parentCellSize = S_Grid1.zw;
            float2 prevDeltaGi = S_Reproj.xy;
            float2 oPrev = o + prevDeltaGi;
            int2 p00, p10, p01, p11;
            float w00, w10, w01, w11;
            int mCount;
            BuildReprojStencil(oPrev, S_ExpWall.zw, nextNProbe, bary3, p00, p10, p01, p11, w00, w10, w01, w11, mCount);

            float2 targetEndOffset = (tMin + segLen) * d;
            float3 skyWAcc = float3(0.0, 0.0, 0.0);

            [loop]
            for (int m = 0; m < mCount; m++) {
                int2 pIdx = (m == 0) ? p00 : (m == 1) ? p10 : (m == 2) ? p01 : p11;
                float wm  = (m == 0) ? w00 : (m == 1) ? w10 : (m == 2) ? w01 : w11;
                if (wm <= 0.0001) continue;
                float2 parentProbePos = ((float2)pIdx + float2(0.5, 0.5)) * parentCellSize - prevDeltaGi;
                float2 rayEnd = parentProbePos + targetEndOffset;
                float2 rayVec = rayEnd - rayStart;
                float rayLen = length(rayVec);
                float2 rayDir = (rayLen > 0.001) ? (rayVec / rayLen) : d;

                float3 segW;
                float dummySkyEnd;
                float4 ri = RadianceIntervalNoSky(
                    rayStart, rayDir, uAngle, dOmega, rayLen,
#if RC_CONE_EMIT == 1
                    preMf0,
#else
                    preP0, hasPreP0,
#endif
                    segW, dummySkyEnd);
                skyWAcc += segW * wm;
                float3 farRad = (ri.w > 0.001)
                    ? FetchParentProbeSingle(kk, pIdx, nextSqrtN, nextNProbe, uSize)
                    : float3(0.0, 0.0, 0.0);
                dirAcc += (ri.xyz + ri.w * farRad) * wm;
            }
            dirAcc += EvaluateSkyPhaseRadianceLut(uAngle, d.y, skyWAcc.x, skyWAcc.y, skyWAcc.z);
        }
    }

    sDirAcc[lid.x] = dirAcc;
    GroupMemoryBarrierWithGroupSync();

    if (validItem && dirI == 0u) {
        uint b = lid.x;
        float3 acc = easyAcc + sDirAcc[b] + sDirAcc[b + 1u] + sDirAcc[b + 2u] + sDirAcc[b + 3u];
        OutCascadeUAV[ip] = float4(acc * 0.25, 1.0);
    }
}
#endif
#elif RC_VARIANT == 5
#if RC_PROBE_COHERENT == 1 || RC_PROBE_COHERENT == 2
[numthreads(64, 1, 1)]
void main(uint3 wgId : SV_GroupID, uint3 lid : SV_GroupThreadID)
{
    // ---- Option A2 Pass 1: 4-Lane Cooperative Probe-Coherent 1-Ray-Per-Thread ----
    // 16 pixels x 4 directions = 64 threads (2 exact warps, zero outer i-loop, minimal VGPRs):
    //   RC_PROBE_COHERENT=1 (effShift >= 2: c2/c3/c4): 1 probe x 16 consecutive pixels x 4 dirs (64 consecutive angles!)
    //   RC_PROBE_COHERENT=2 (effShift == 1: c1):       2x2 adjacent probes x 4 pixels x 4 dirs = 64 threads
    float2 uSize = G_SizeAndWorld.xy;
    int giW = (int)uSize.x;
    int giH = (int)uSize.y;
    int cascadeId = (int)S_Ints.x;
    uint effShift = (uint)S_Ints.y;
    float tMin = S_Floats.x;
    float segLen = S_Floats.y;
    float2 nProbe = S_Grid0.yz;
    int nextSqrtN = (int)S_Grid0.w;
    float2 nextNProbe = S_Grid1.xy;
    int2 maxCoord = int2(giW - 1, giH - 1);

    uint pixLocal = lid.x >> 2; // 0..15
    uint dirI = lid.x & 3u;     // 0..3

#if RC_PROBE_COHERENT == 1
    uint px = wgId.y;
    uint py = wgId.z;
    uint uk = (wgId.x << 4) | pixLocal;
    uint ijX = uk & ((1u << effShift) - 1u);
    uint ijY = uk >> effShift;
#else
    uint pLocal = pixLocal >> 2; // 0..3 (2x2 probe tile)
    uint uk = pixLocal & 3u;     // 0..3 (all 4 pixels of this c1 probe)
    uint px = (wgId.x << 1) | (pLocal & 1u);
    uint py = (wgId.y << 1) | (pLocal >> 1);
    uint ijX = uk & 1u;
    uint ijY = uk >> 1;
#endif
    int2 ip = int2((int)(ijX * (uint)nProbe.x + px), (int)(ijY * (uint)nProbe.y + py));
    float2 cascadeOffset = float2((float)px, (float)py);
    float2 o = ((cascadeOffset + float2(0.5, 0.5)) / nProbe) * uSize;
    int2 oCoord = clamp((int2)floor(o), int2(0, 0), maxCoord);
    float2 probeMf = MarchFieldTex.Load(int3(oCoord, 0));

    float tSkyMin = tMin;
    float tSkyMax = tMin + segLen;
    int kk = (int)((uk << 2) | dirI);
    float extraPhase = (cascadeId > (int)effShift) ? (float)(cascadeId - (int)effShift) * 0.618034 : 0.0;
    float dOmega = S_LevelPre.w;
    float omega = ((float)kk + 0.5 + extraPhase) * dOmega;
    float uAngle = omega * INV_TWO_PI;
    float2 d;
    sincos(omega, d.y, d.x);

    float parentCellSpan = length(S_Grid1.zw);
    float openMargin = tMin + segLen + parentCellSpan * 0.52 + 1.25;
    bool isDeepCore = (probeMf.x <= SDF_DEEPCORE_CUTOFF);
    bool isOpenAir = (!isDeepCore) && (probeMf.x > openMargin) && (probeMf.y > openMargin + 1.5);

#if RC_PROBE_COHERENT == 1
    // Single-probe uniform early-outs (zero barrier cost on deep-core, 1 barrier on open-air):
    if (isDeepCore) {
        if (dirI == 0u) {
            OutCascadeUAV[ip] = float4(SdfTex.Load(int3(oCoord, 0)).yzw, 1.0);
        }
        return;
    }
    if (isOpenAir) {
        TileBilinearCtx tb = BuildTileBilinearCtx(cascadeOffset, nextNProbe, uSize);
        float3 farRad = FetchLastCascadeTilewiseFast(kk, nextSqrtN, tb, S_ExpWall.zw);
        float3 segW = ComputeZSlabSkySegmentWeights(o, d, tSkyMin, tSkyMax, true);
        float3 zSkyRad = EvaluateSkyPhaseRadianceLut(uAngle, d.y, segW.x, segW.y, segW.z);
        float3 zWallRad = (S_ExpWall.x > 1e-4) ? EvaluateZSlabWallSegment(o, d, tSkyMin, tSkyMax, true) : float3(0.0, 0.0, 0.0);
        sP1Lane[lid.x] = float4(farRad + zSkyRad + zWallRad, 0.0);
        GroupMemoryBarrierWithGroupSync();
        if (dirI == 0u) {
            uint b = pixLocal << 2;
            float3 acc = sP1Lane[b].xyz + sP1Lane[b + 1u].xyz + sP1Lane[b + 2u].xyz + sP1Lane[b + 3u].xyz;
            OutCascadeUAV[ip] = float4(acc * 0.25, 1.0);
        }
        return;
    }
#endif

    if (lid.x == 0u) { sHardBits = 0u; }

    float4 laneVal = float4(0.0, 0.0, 0.0, 0.0);
#if RC_PROBE_COHERENT == 2
    if (isDeepCore) {
        laneVal = float4(SdfTex.Load(int3(oCoord, 0)).yzw, 0.0);
    } else if (isOpenAir) {
        TileBilinearCtx tb = BuildTileBilinearCtx(cascadeOffset, nextNProbe, uSize);
        float3 farRad = FetchLastCascadeTilewiseFast(kk, nextSqrtN, tb, S_ExpWall.zw);
        float3 segW = ComputeZSlabSkySegmentWeights(o, d, tSkyMin, tSkyMax, true);
        float3 zSkyRad = EvaluateSkyPhaseRadianceLut(uAngle, d.y, segW.x, segW.y, segW.z);
        float3 zWallRad = (S_ExpWall.x > 1e-4) ? EvaluateZSlabWallSegment(o, d, tSkyMin, tSkyMax, true) : float3(0.0, 0.0, 0.0);
        laneVal = float4(farRad + zSkyRad + zWallRad, 0.0);
    } else
#endif
    {
        float2 rayStart = o + tMin * d;
        bool validP0 = (rayStart.x >= 0.0 && rayStart.y >= 0.0 && rayStart.x < uSize.x && rayStart.y < uSize.y);
        bool doneEarly = false;
        float occClearM1 = 0.0;
        float2 preMf0 = float2(0.0, 0.0);
        if (validP0) {
            int2 r0 = clamp((int2)floor(rayStart), int2(0, 0), maxCoord);
            preMf0 = MarchFieldTex.Load(int3(r0, 0));
            float r0Occ = preMf0.x;
            if (r0Occ <= SDF_DEEPCORE_CUTOFF) {
                laneVal = float4(SdfTex.Load(int3(r0, 0)).yzw, 0.0);
                doneEarly = true;
            } else if ((G_RcSolid.x > 0.5) && r0Occ <= 0.0) {
                float p0Abs;
                bool p0Bounce, p0Deep, p0TileEmit;
                UnpackSdfBlock(r0Occ, p0Abs, p0Bounce, p0Deep, p0TileEmit);
                if (p0Abs * max(0.0, G_GiParams.y) >= 0.60) {
                    float3 sEmit = SdfTex.Load(int3(r0, 0)).yzw;
                    laneVal = float4(max(sEmit, SampleEmitterFast(rayStart, S_ExpWall.zw)), 0.0);
                    doneEarly = true;
                }
            }
            occClearM1 = r0Occ;
        }

        if (!doneEarly) {
            float2 oPrev = o + S_Reproj.xy;
            int2 p00, p10, p01, p11;
            float w00, w10, w01, w11;
            int mCount;
            BuildReprojStencil(oPrev, S_ExpWall.zw, nextNProbe, true, p00, p10, p01, p11, w00, w10, w01, w11, mCount);

            float3 f00 = FetchParentProbeSingle(kk, p00, nextSqrtN, nextNProbe, uSize);
            float3 f10 = FetchParentProbeSingle(kk, p10, nextSqrtN, nextNProbe, uSize);
            float3 f01 = FetchParentProbeSingle(kk, p01, nextSqrtN, nextNProbe, uSize);
            float3 fBilin = f00 * w00 + f10 * w10 + f01 * w01;

            if (!validP0) {
                laneVal = float4(fBilin, 0.0);
            } else {
                float3 wDev = abs(f00 - fBilin) * w00 + abs(f10 - fBilin) * w10 + abs(f01 - fBilin) * w01;
                float3 fMax = max(max(f00, f10), f01);
                float maxDiff = 2.0 * max(wDev.r, max(wDev.g, wDev.b));
                float maxVal = max(fMax.r, max(fMax.g, fMax.b));
                bool easyByDiff = (maxDiff <= 0.008 + 0.04 * maxVal);

                bool sdfTubeOn = ((((uint)(G_SubpixelCtrl.w + 0.5)) & 4u) != 0u);
                bool prevInBounds = (oPrev.x >= 0.0 && oPrev.y >= 0.0 && oPrev.x < uSize.x && oPrev.y < uSize.y);
                float tubeSlopeBase = S_LevelPre.z;
                bool trySdfTube = (!easyByDiff) && sdfTubeOn && prevInBounds && (occClearM1 > 2.0);
                if (trySdfTube) {
                    // Exact O(1) endpoint clearance pre-check (matches tube bound + 0.75): skips doomed
                    // wall-approaching marches in 1 Load BEFORE RadianceIntervalEx (no duplicate Load inside).
                    float2 rayEnd = rayStart + segLen * d;
                    if (rayEnd.x >= 0.0 && rayEnd.y >= 0.0 && rayEnd.x < uSize.x && rayEnd.y < uSize.y) {
                        float occEnd = MarchFieldTex.Load(int3(clamp((int2)floor(rayEnd), int2(0, 0), maxCoord), 0)).x;
                        if (occEnd <= segLen * tubeSlopeBase + 0.75) {
                            trySdfTube = false;
                        }
                    }
                }

                if (easyByDiff || trySdfTube) {
                    float pass1TubeSlope = trySdfTube ? tubeSlopeBase : 0.0;
                    float3 dummySkyW;
                    float dummyEndGi;
                    float4 ri = RadianceIntervalEx(
                        rayStart, d, uAngle, dOmega, segLen, preMf0, true, dummySkyW, dummyEndGi, pass1TubeSlope);
                    if (ri.x >= 0.0) {
                        laneVal = float4(ri.xyz + ri.w * fBilin, 0.0);
                    } else {
                        laneVal = float4(0.0, 0.0, 0.0, 1.0);
                    }
                } else {
                    laneVal = float4(0.0, 0.0, 0.0, 1.0);
                }
            }
        }
    }

    sP1Lane[lid.x] = laneVal;
    GroupMemoryBarrierWithGroupSync();

    uint hardMask = 0u;
    float3 easyAcc = float3(0.0, 0.0, 0.0);
    if (dirI == 0u) {
        uint b = pixLocal << 2;
        float4 d0 = sP1Lane[b];
        float4 d1 = sP1Lane[b + 1u];
        float4 d2 = sP1Lane[b + 2u];
        float4 d3 = sP1Lane[b + 3u];
        hardMask = (d0.w > 0.5 ? 1u : 0u) | (d1.w > 0.5 ? 2u : 0u)
                 | (d2.w > 0.5 ? 4u : 0u) | (d3.w > 0.5 ? 8u : 0u);
        easyAcc = d0.xyz + d1.xyz + d2.xyz + d3.xyz;
        if (hardMask == 0u) {
            OutCascadeUAV[ip] = float4(easyAcc * 0.25, 1.0);
        } else {
            InterlockedOr(sHardBits, 1u << pixLocal);
        }
    }
    GroupMemoryBarrierWithGroupSync();

    uint hb = sHardBits;
    if (hb != 0u) {
        if (lid.x == 0u) {
            HardCountUAV.InterlockedAdd(0, countbits(hb), sBaseOffset);
        }
        GroupMemoryBarrierWithGroupSync();
        if (dirI == 0u && hardMask != 0u) {
            uint localIdx = countbits(hb & ((1u << pixLocal) - 1u));
            HardPixel hp;
            hp.packedPosMask = ((uint)ip.x) | (((uint)ip.y) << 12) | (hardMask << 24);
            hp.easyAcc = easyAcc;
            HardPixelList[sBaseOffset + localIdx] = hp;
        }
    }
}
#else
[numthreads(8, 8, 1)]
void main(uint3 gid : SV_DispatchThreadID, uint lIdx : SV_GroupIndex)
{
    // ---- Option A2 Pass 1: Spatial 8x8 Fallback + Workgroup-Batched Bitmask Compaction ----
    float2 uSize = G_SizeAndWorld.xy;
    int giW = (int)uSize.x;
    int giH = (int)uSize.y;
    int cascadeId = (int)S_Ints.x;
    uint effShift = (uint)S_Ints.y;
    float tMin = S_Floats.x;
    float segLen = S_Floats.y;
    int sqrtNDirection = (int)S_Grid0.x;
    float2 nProbe = S_Grid0.yz;
    int nextSqrtN = (int)S_Grid0.w;
    float2 nextNProbe = S_Grid1.xy;
    int2 maxCoord = int2(giW - 1, giH - 1);

    if (lIdx == 0u) { sMaskLo = 0u; sMaskHi = 0u; }
    GroupMemoryBarrierWithGroupSync();

    int2 ip = (int2)gid.xy;
    bool inBounds = (ip.x < giW && ip.y < giH);
    float3 acc = float3(0.0, 0.0, 0.0);
    uint hardMask = 0u;

    if (inBounds) {
        float2 id = (float2)ip;
        float2 ij = min(floor(id / nProbe), float2((float)(sqrtNDirection - 1), (float)(sqrtNDirection - 1)));
        int k = (int)ij.y * sqrtNDirection + (int)ij.x;
        float2 cascadeOrigin = ij * nProbe;
        float2 cascadeOffset = clamp(id - cascadeOrigin, float2(0.0, 0.0), nProbe - float2(1.0, 1.0));
        float2 o = ((cascadeOffset + float2(0.5, 0.5)) / nProbe) * uSize;
        int2 oCoord = clamp((int2)floor(o), int2(0, 0), maxCoord);

#if RC_CONE_EMIT == 1
        float2 probeMf = MarchFieldTex.Load(int3(oCoord, 0));
        bool isDeepCore = (probeMf.x <= SDF_DEEPCORE_CUTOFF);
#else
        float4 sdfProbe = SdfTex.Load(int3(oCoord, 0));
        bool isDeepCore = (sdfProbe.x <= SDF_DEEPCORE_CUTOFF);
#endif
        if (isDeepCore) {
#if RC_CONE_EMIT == 1
            OutCascadeUAV[ip] = float4(SdfTex.Load(int3(oCoord, 0)).yzw, 1.0);
#else
            OutCascadeUAV[ip] = float4(sdfProbe.yzw, 1.0);
#endif
        } else {
            float tSkyMin = tMin;
            float tSkyMax = tMin + segLen;
            int kkBase = k * 4;
            float extraPhase = (cascadeId > (int)effShift) ? (float)(cascadeId - (int)effShift) * 0.618034 : 0.0;
            float dOmega = S_LevelPre.w;
            float omega0 = ((float)kkBase + 0.5 + extraPhase) * dOmega;

            float parentCellSpan = length(S_Grid1.zw);
            float openMargin = tMin + segLen + parentCellSpan * 0.52 + 1.25;
#if RC_CONE_EMIT == 1
            bool isGuaranteedOpenAir = (probeMf.x > openMargin) && (probeMf.y > openMargin + 1.5);
#else
            bool isGuaranteedOpenAir = (sdfProbe.x > openMargin);
#endif
            if (isGuaranteedOpenAir) {
                TileBilinearCtx tb = BuildTileBilinearCtx(cascadeOffset, nextNProbe, uSize);
                [loop]
                for (int i = 0; i < 4; i++) {
                    int kk = kkBase + i;
                    float omega = omega0 + (float)i * dOmega;
                    float uAngle = omega * INV_TWO_PI;
                    float2 d;
                    sincos(omega, d.y, d.x);
                    float3 farRad = FetchLastCascadeTilewiseFast(kk, nextSqrtN, tb, S_ExpWall.zw);
                    float3 segW = ComputeZSlabSkySegmentWeights(o, d, tSkyMin, tSkyMax, true);
                    float3 zSkyRad = EvaluateSkyPhaseRadianceLut(uAngle, d.y, segW.x, segW.y, segW.z);
                    float3 zWallRad = (S_ExpWall.x > 1e-4) ? EvaluateZSlabWallSegment(o, d, tSkyMin, tSkyMax, true) : float3(0.0, 0.0, 0.0);
                    acc += farRad + zSkyRad + zWallRad;
                }
                OutCascadeUAV[ip] = float4(acc * 0.25, 1.0);
            } else {
                uint rcOptBits = (uint)(G_SubpixelCtrl.w + 0.5);
#if RC_BARY3
                const bool bary3 = true;
#else
                bool bary3 = (rcOptBits & 2u) != 0u;
#endif
                bool sdfTubeOn = (rcOptBits & 4u) != 0u;
                float tubeSlopeBase = S_LevelPre.z;
                float2 oPrev = o + S_Reproj.xy;
                bool prevInBounds = (oPrev.x >= 0.0 && oPrev.y >= 0.0 && oPrev.x < uSize.x && oPrev.y < uSize.y);
                int2 p00, p10, p01, p11;
                float w00, w10, w01, w11;
                int mCount;
                BuildReprojStencil(oPrev, S_ExpWall.zw, nextNProbe, bary3, p00, p10, p01, p11, w00, w10, w01, w11, mCount);

                [loop]
                for (int i = 0; i < 4; i++) {
                    int kk = kkBase + i;
                    float omega = omega0 + (float)i * dOmega;
                    float uAngle = omega * INV_TWO_PI;
                    float2 d;
                    sincos(omega, d.y, d.x);
                    float2 rayStart = o + tMin * d;
                    bool validP0 = (rayStart.x >= 0.0 && rayStart.y >= 0.0 && rayStart.x < uSize.x && rayStart.y < uSize.y);
                    float occClearM1 = 0.0;
#if RC_CONE_EMIT == 1
                    float2 preMf0 = float2(0.0, 0.0);
#else
                    float4 preP0 = float4(0.0, 0.0, 0.0, 0.0);
#endif
                    if (validP0) {
                        int2 r0 = clamp((int2)floor(rayStart), int2(0, 0), maxCoord);
#if RC_CONE_EMIT == 1
                        preMf0 = MarchFieldTex.Load(int3(r0, 0));
                        float r0Occ = preMf0.x;
                        if (r0Occ <= SDF_DEEPCORE_CUTOFF) {
                            acc += SdfTex.Load(int3(r0, 0)).yzw;
                            continue;
                        }
                        if ((G_RcSolid.x > 0.5) && r0Occ <= 0.0) {
                            float p0Abs;
                            bool p0Bounce, p0Deep, p0TileEmit;
                            UnpackSdfBlock(r0Occ, p0Abs, p0Bounce, p0Deep, p0TileEmit);
                            if (p0Abs * max(0.0, G_GiParams.y) >= 0.60) {
                                float3 sEmit = SdfTex.Load(int3(r0, 0)).yzw;
                                acc += max(sEmit, SampleEmitterFast(rayStart, S_ExpWall.zw));
                                continue;
                            }
                        }
                        occClearM1 = r0Occ;
#else
                        preP0 = SdfTex.Load(int3(r0, 0));
                        if (preP0.x <= SDF_DEEPCORE_CUTOFF) {
                            acc += preP0.yzw;
                            continue;
                        }
                        if ((G_RcSolid.x > 0.5) && preP0.x <= 0.0) {
                            float p0Abs;
                            bool p0Bounce, p0Deep, p0TileEmit;
                            UnpackSdfBlock(preP0.x, p0Abs, p0Bounce, p0Deep, p0TileEmit);
                            if (p0Abs * max(0.0, G_GiParams.y) >= 0.60) {
                                acc += max(preP0.yzw, SampleEmitterFast(rayStart, S_ExpWall.zw));
                                continue;
                            }
                        }
                        occClearM1 = preP0.x;
#endif
                    }

                    float3 f00 = FetchParentProbeSingle(kk, p00, nextSqrtN, nextNProbe, uSize);
                    float3 f10 = FetchParentProbeSingle(kk, p10, nextSqrtN, nextNProbe, uSize);
                    float3 f01 = FetchParentProbeSingle(kk, p01, nextSqrtN, nextNProbe, uSize);
#if RC_BARY3
                    float3 fBilin = f00 * w00 + f10 * w10 + f01 * w01;
                    float3 wDev = abs(f00 - fBilin) * w00 + abs(f10 - fBilin) * w10 + abs(f01 - fBilin) * w01;
                    float3 fMax = max(max(f00, f10), f01);
#else
                    float3 f11 = bary3 ? f00 : FetchParentProbeSingle(kk, p11, nextSqrtN, nextNProbe, uSize);
                    float3 fBilin = f00 * w00 + f10 * w10 + f01 * w01 + f11 * w11;
                    float3 wDev = abs(f00 - fBilin) * w00 + abs(f10 - fBilin) * w10
                                + abs(f01 - fBilin) * w01 + abs(f11 - fBilin) * w11;
                    float3 fMax = max(max(f00, f10), max(f01, f11));
#endif
                    float maxDiff = 2.0 * max(wDev.r, max(wDev.g, wDev.b));
                    float maxVal = max(fMax.r, max(fMax.g, fMax.b));
                    bool easyByDiff = (maxDiff <= 0.008 + 0.04 * maxVal);
                    if (!validP0) {
                        acc += fBilin;
                        continue;
                    }

                    bool trySdfTube = (!easyByDiff) && sdfTubeOn && prevInBounds && (occClearM1 > 2.0);
                    if (easyByDiff || trySdfTube) {
                        float pass1TubeSlope = trySdfTube ? tubeSlopeBase : 0.0;
                        float3 dummySkyW;
                        float dummyEndGi;
                        float4 ri = RadianceIntervalEx(
                            rayStart, d, uAngle, dOmega, segLen,
#if RC_CONE_EMIT == 1
                            preMf0,
#else
                            preP0, true,
#endif
                            true, dummySkyW, dummyEndGi, pass1TubeSlope);
                        if (ri.x >= 0.0) {
                            acc += ri.xyz + ri.w * fBilin;
                        } else {
                            hardMask |= (1u << (uint)i);
                        }
                    } else {
                        hardMask |= (1u << (uint)i);
                    }
                }

                if (hardMask == 0u) {
                    OutCascadeUAV[ip] = float4(acc * 0.25, 1.0);
                }
            }
        }
    }

    // Workgroup-local 2-word bitmask compaction -> 1 global atomic/group + monotonic angle order!
    if (hardMask != 0u) {
        if (lIdx < 32u) InterlockedOr(sMaskLo, 1u << lIdx);
        else            InterlockedOr(sMaskHi, 1u << (lIdx - 32u));
    }
    GroupMemoryBarrierWithGroupSync();
    uint loCnt = countbits(sMaskLo);
    uint totCnt = loCnt + countbits(sMaskHi);
    if (lIdx == 0u && totCnt > 0u) {
        HardCountUAV.InterlockedAdd(0, totCnt, sBaseOffset);
    }
    GroupMemoryBarrierWithGroupSync();
    if (hardMask != 0u) {
        uint localIdx = (lIdx < 32u)
            ? countbits(sMaskLo & ((1u << lIdx) - 1u))
            : (loCnt + countbits(sMaskHi & ((1u << (lIdx - 32u)) - 1u)));
        HardPixel hp;
        hp.packedPosMask = ((uint)ip.x) | (((uint)ip.y) << 12) | (hardMask << 24);
        hp.easyAcc = acc;
        HardPixelList[sBaseOffset + localIdx] = hp;
    }
}
#endif
#elif RC_VARIANT == 0 && RC_PROBE_COHERENT == 1
[numthreads(64, 1, 1)]
void main(uint3 wgId : SV_GroupID, uint3 lid : SV_GroupThreadID)
{
    // ---- Top Cascade: 4-Lane Cooperative Probe-Coherent 1-Ray-Per-Thread ----
    // 16 consecutive pixels x 4 dirs = 64 consecutive angles of 1 single probe (2.8 deg/warp on c5!).
    // Zero outer i-loop, RC_NON_C0=1, RC_HAS_XFADE=0 -> minimum VGPRs & max SM occupancy.
    float2 uSize = G_SizeAndWorld.xy;
    int giW = (int)uSize.x;
    int giH = (int)uSize.y;
    int cascadeId = (int)S_Ints.x;
    uint effShift = (uint)S_Ints.y;
    float tMin = S_Floats.x;
    float segLen = S_Floats.y;
    float2 nProbe = S_Grid0.yz;
    int2 maxCoord = int2(giW - 1, giH - 1);

    uint px = wgId.y;
    uint py = wgId.z;
    uint pixLocal = lid.x >> 2;
    uint dirI = lid.x & 3u;
    uint uk = (wgId.x << 4) | pixLocal;
    uint ijX = uk & ((1u << effShift) - 1u);
    uint ijY = uk >> effShift;
    int2 ip = int2((int)(ijX * (uint)nProbe.x + px), (int)(ijY * (uint)nProbe.y + py));
    float2 cascadeOffset = float2((float)px, (float)py);
    float2 o = ((cascadeOffset + float2(0.5, 0.5)) / nProbe) * uSize;
    int2 oCoord = clamp((int2)floor(o), int2(0, 0), maxCoord);

    if (MarchFieldTex.Load(int3(oCoord, 0)).x <= SDF_DEEPCORE_CUTOFF) {
        if (dirI == 0u) {
            OutCascadeUAV[ip] = float4(SdfTex.Load(int3(oCoord, 0)).yzw, 1.0);
        }
        return;
    }

    uint kk = (uk << 2) | dirI;
    float extraPhase = (cascadeId > (int)effShift) ? (float)(cascadeId - (int)effShift) * 0.618034 : 0.0;
    float dOmega = S_LevelPre.w;
    float omega = ((float)kk + 0.5 + extraPhase) * dOmega;
    float uAngle = omega * INV_TWO_PI;
    float2 d;
    sincos(omega, d.y, d.x);

    float2 rayStart = o + tMin * d;
    float2 preMf0 = MarchFieldTex.Load(int3(clamp((int2)floor(rayStart), int2(0, 0), maxCoord), 0));
    float3 segW;
    float skyEndGi;
    float4 ri = RadianceIntervalNoSky(rayStart, d, uAngle, dOmega, segLen, preMf0, segW, skyEndGi);

    float tSkyMax = tMin + segLen;
    float3 tailW = ComputeZSlabSkyFinalTailWeights(o, d, skyEndGi, tSkyMax, ri.w, S_ExpSky.y, S_ExpSky.w);
    float3 totalW = segW + tailW;
    sTopAcc[lid.x] = ri.xyz + EvaluateSkyPhaseRadianceLut(uAngle, d.y, totalW.x, totalW.y, totalW.z)
                   + EvaluateZSlabWallFinalTail(o, d, skyEndGi, tSkyMax, ri.w, S_ExpWall.y);
    GroupMemoryBarrierWithGroupSync();

    if (dirI == 0u) {
        uint b = pixLocal << 2;
        float3 acc = sTopAcc[b] + sTopAcc[b + 1u] + sTopAcc[b + 2u] + sTopAcc[b + 3u];
        OutCascadeUAV[ip] = float4(acc * 0.25, 1.0);
    }
}
#elif RC_VARIANT == 2 && RC_C0 && RC_CONE_EMIT == 1 && RC_BARY3
[numthreads(96, 1, 1)]
void main(uint3 wgId : SV_GroupID, uint3 lid : SV_GroupThreadID)
{
    // ---- Cascade 0: 3-Warp 12-Lane Cooperative Barycentric 3-Ray Reprojection ----
    // 8 pixels (4x2 tile) x 4 directions x 3 barycentric corners = 96 threads (3 exact warps):
    //   Warp 0 (lid  0..31): m = 0 (p00), 8 pixels x 4 directions
    //   Warp 1 (lid 32..63): m = 1 (p10), 8 pixels x 4 directions
    //   Warp 2 (lid 64..95): m = 2 (p01), 8 pixels x 4 directions
    // Eliminates the 4x3 nested loop per thread -> cuts VGPRs ~34 -> ~20 and parallelizes all 12 rays.
    float2 uSize = G_SizeAndWorld.xy;
    int giW = (int)uSize.x;
    int giH = (int)uSize.y;
    float segLen = S_Floats.y;
    int nextSqrtN = (int)S_Grid0.w;
    float2 nextNProbe = S_Grid1.xy;
    float2 parentCellSize = S_Grid1.zw;
    float2 prevDeltaGi = S_Reproj.xy;

    uint m = lid.x >> 5;           // 0, 1, 2 (barycentric corner)
    uint inWarp = lid.x & 31u;
    uint pixLocal = inWarp >> 2;   // 0..7 (4x2 tile)
    uint dirI = inWarp & 3u;       // 0..3 (direction)

    int2 ip = int2((int)((wgId.x << 2) | (pixLocal & 3u)), (int)((wgId.y << 1) | (pixLocal >> 2)));
    bool inBounds = (ip.x < giW && ip.y < giH);

    bool earlyWritten = false;
    float3 rayContrib = float3(0.0, 0.0, 0.0);

    if (inBounds) {
        float2 o = (float2)ip + float2(0.5, 0.5);
        float2 probeMf = MarchFieldTex.Load(int3(ip, 0));

        if (probeMf.x <= SDF_DEEPCORE_CUTOFF) {
            if (m == 0u && dirI == 0u) {
                float3 dcEmit = SdfTex.Load(int3(ip, 0)).yzw;
                if (G_AnchorDelta.w > 0.5) {
                    dcEmit = SoftCompressField(dcEmit, G_SoftCapCtrl.x, G_SoftCapCtrl.y);
                }
                OutCascadeUAV[ip] = float4(dcEmit, 1.0);
            }
            earlyWritten = true;
        } else {
            bool opaqueSolid = false;
            if ((G_RcSolid.x > 0.5) && probeMf.x <= 0.0) {
                float p0Abs;
                bool p0Bounce, p0Deep, p0TileEmit;
                UnpackSdfBlock(probeMf.x, p0Abs, p0Bounce, p0Deep, p0TileEmit);
                opaqueSolid = (p0Abs * max(0.0, G_GiParams.y) >= 0.60) && !p0Bounce;
            }
            if (opaqueSolid) {
                if (m == 0u && dirI == 0u) {
                    float3 outSolid = max(SdfTex.Load(int3(ip, 0)).yzw, SampleEmitterFast(o, S_ExpWall.zw));
                    if (G_AnchorDelta.w > 0.5) {
                        outSolid = SoftCompressField(outSolid, G_SoftCapCtrl.x, G_SoftCapCtrl.y);
                    }
                    OutCascadeUAV[ip] = float4(outSolid, 1.0);
                }
                earlyWritten = true;
            } else {
                float parentCellSpan = length(parentCellSize);
                float openMargin = segLen + parentCellSpan * 0.52 + 1.25;
                bool isGuaranteedOpenAir = (probeMf.x > openMargin) && (probeMf.y > openMargin + 1.5);

                float dOmega = S_LevelPre.w;
                float omega = ((float)dirI + 0.5) * dOmega;
                float uAngle = omega * INV_TWO_PI;
                float2 d;
                sincos(omega, d.y, d.x);

                if (isGuaranteedOpenAir) {
                    if (m == 0u) {
                        TileBilinearCtx tb = BuildTileBilinearCtx((float2)ip, nextNProbe, uSize);
                        float3 farRad = FetchLastCascadeTilewiseFast((int)dirI, nextSqrtN, tb, S_ExpWall.zw);
                        float3 segW = ComputeZSlabSkySegmentWeights(o, d, 0.0, segLen, true);
                        float3 zSkyRad = EvaluateSkyPhaseRadianceLut(uAngle, d.y, segW.x, segW.y, segW.z);
                        float3 zWallRad = (S_ExpWall.x > 1e-4) ? EvaluateZSlabWallSegment(o, d, 0.0, segLen, true) : float3(0.0, 0.0, 0.0);
                        rayContrib = farRad + zSkyRad + zWallRad;
                    }
                } else {
                    float2 oPrev = o + prevDeltaGi;
                    int2 p00, p10, p01, p11;
                    float w00, w10, w01, w11;
                    int mCount;
                    BuildReprojStencil(oPrev, S_ExpWall.zw, nextNProbe, true, p00, p10, p01, p11, w00, w10, w01, w11, mCount);
                    int2 pIdx = (m == 0u) ? p00 : ((m == 1u) ? p10 : p01);
                    float wm  = (m == 0u) ? w00 : ((m == 1u) ? w10 : w01);

                    if (wm > 0.0001) {
                        float2 parentProbePos = ((float2)pIdx + float2(0.5, 0.5)) * parentCellSize - prevDeltaGi;
                        float2 rayVec = (parentProbePos + segLen * d) - o;
                        float rayLen = length(rayVec);
                        float2 rayDir = (rayLen > 0.001) ? (rayVec / rayLen) : d;

                        float3 segW;
                        float dummySkyEnd;
                        float4 ri = RadianceIntervalNoSky(
                            o, rayDir, uAngle, dOmega, rayLen,
                            probeMf, segW, dummySkyEnd);
                        float3 farRad = (ri.w > 0.001)
                            ? FetchParentProbeSingle((int)dirI, pIdx, nextSqrtN, nextNProbe, uSize)
                            : float3(0.0, 0.0, 0.0);
                        float3 skyRad = EvaluateSkyPhaseRadianceLut(uAngle, d.y, segW.x, segW.y, segW.z);
                        rayContrib = (ri.xyz + ri.w * farRad + skyRad) * wm;
                    }
                }
            }
        }
    }

    sC0Acc[lid.x] = rayContrib;
    GroupMemoryBarrierWithGroupSync();

    if (inBounds && !earlyWritten && m == 0u && dirI == 0u) {
        uint b = pixLocal << 2;
        float3 s0 = sC0Acc[b]       + sC0Acc[b + 1u]  + sC0Acc[b + 2u]  + sC0Acc[b + 3u];
        float3 s1 = sC0Acc[32u + b] + sC0Acc[33u + b] + sC0Acc[34u + b] + sC0Acc[35u + b];
        float3 s2 = sC0Acc[64u + b] + sC0Acc[65u + b] + sC0Acc[66u + b] + sC0Acc[67u + b];
        float3 outRad = (s0 + s1 + s2) * 0.25;
        if (G_AnchorDelta.w > 0.5) {
            outRad = SoftCompressField(outRad, G_SoftCapCtrl.x, G_SoftCapCtrl.y);
        }
        OutCascadeUAV[ip] = float4(outRad, 1.0);
    }
}
#else
[numthreads(8, 8, 1)]
void main(uint3 gid : SV_DispatchThreadID)
{
    float2 uSize = G_SizeAndWorld.xy;
    int giW = (int)uSize.x;
    int giH = (int)uSize.y;
    int cascadeId = (int)S_Ints.x;
    uint effShift = (uint)S_Ints.y;
    uint nextEffShift = (uint)S_Ints.z;
    float tMin = S_Floats.x;
    float segLen = S_Floats.y;
#if RC_VARIANT == 3
    // Mode 2/3 share one PSO and pick Interlaced vs Nearest at runtime.
    int mergeMode = (int)G_RcFlags.x; // 0 = off, 1 = Bilinear 4x, 2 = Interlaced 1x, 3 = Nearest 1x, 4 = TileClamp 1x
#endif

    int sqrtNDirection = (int)S_Grid0.x;
    float2 nProbe = S_Grid0.yz;

    int2 ip = (int2)gid.xy;
    if (ip.x >= giW || ip.y >= giH) {
        return;
    }
    float2 id = (float2)ip;
    float2 ij = min(floor(id / nProbe), float2((float)(sqrtNDirection - 1), (float)(sqrtNDirection - 1)));
    int k = (int)ij.y * sqrtNDirection + (int)ij.x;
    float2 cascadeOrigin = ij * nProbe;
    float2 cascadeOffset = clamp(id - cascadeOrigin, float2(0.0, 0.0), nProbe - float2(1.0, 1.0));
    float2 o = ((cascadeOffset + float2(0.5, 0.5)) / nProbe) * uSize;

    int2 maxCoord = int2(giW - 1, giH - 1);
#if RC_CONE_EMIT == 1 && RC_VARIANT == 0
    // Top cascade (c >= 2, tMin > 0): check deep-core via 4B MarchFieldTex without pinning 4 VGPRs for sdfProbe!
    int2 oCoord = clamp((int2)floor(o), int2(0, 0), maxCoord);
    if (MarchFieldTex.Load(int3(oCoord, 0)).x <= SDF_DEEPCORE_CUTOFF) {
        OutCascadeUAV[ip] = float4(SdfTex.Load(int3(oCoord, 0)).yzw, 1.0);
        return;
    }
#else
    float4 sdfProbe = SdfTex.Load(int3(clamp((int2)floor(o), int2(0, 0), maxCoord), 0));

    // 【核心提速 1】全级联深层实心物块 O(1) 早退：
    // 距离空气 >= 3 格的深埋物块 (sdfProbe.x <= SDF_DEEPCORE_CUTOFF) 在所有 Cascade 层直接 O(1) 退出！
    if (sdfProbe.x <= SDF_DEEPCORE_CUTOFF) {
        float3 dcEmit = sdfProbe.yzw;
        if (cascadeId == 0 && G_AnchorDelta.w > 0.5) {
            dcEmit = SoftCompressField(dcEmit, G_SoftCapCtrl.x, G_SoftCapCtrl.y);
        }
        OutCascadeUAV[ip] = float4(dcEmit, 1.0);
        return;
    }
#endif

    float tSkyMin = tMin;
    float tSkyMax = tMin + segLen;
    bool startAtProbe = (tMin <= 0.0001);

    float3 acc = float3(0.0, 0.0, 0.0);
    int kkBase = k * 4;
    float extraPhase = (cascadeId > (int)effShift) ? (float)(cascadeId - (int)effShift) * 0.618034 : 0.0;
    float dOmega = S_LevelPre.w;
    float omega0 = ((float)kkBase + 0.5 + extraPhase) * dOmega;

#if RC_VARIANT == 0
    {
        float eSky1 = S_ExpSky.y;
        float eSun1 = S_ExpSky.w;
        float eWall1 = S_ExpWall.y;
        [loop]
        for (int i = 0; i < 4; i++) {
            float omega = omega0 + (float)i * dOmega;
            float uAngle = omega * INV_TWO_PI;
            float2 d;
            sincos(omega, d.y, d.x);
            float3 segW;
            float skyEndGi;
#if RC_CONE_EMIT == 1
            float4 ri = RadianceIntervalNoSky(o + tMin * d, d, uAngle, dOmega, segLen, float4(0.0, 0.0, 0.0, 0.0), false, segW, skyEndGi);
#else
            float4 ri = RadianceIntervalNoSky(o + tMin * d, d, uAngle, dOmega, segLen, sdfProbe, startAtProbe, segW, skyEndGi);
#endif
            // Add remaining infinite tail (1 - W(tMax)) so total unoccluded sky energy telescopes to 1.0
            float3 tailW = ComputeZSlabSkyFinalTailWeights(o, d, skyEndGi, tSkyMax, ri.w, eSky1, eSun1);
            float3 totalW = segW + tailW;
            acc += ri.xyz + EvaluateSkyPhaseRadianceLut(uAngle, d.y, totalW.x, totalW.y, totalW.z)
                + EvaluateZSlabWallFinalTail(o, d, skyEndGi, tSkyMax, ri.w, eWall1);
        }
    }
#else
    {
#if RC_VARIANT == 2 || RC_VARIANT == 3 || RC_VARIANT == 4
        const bool subdivides = true;
#else
        bool subdivides = nextEffShift > effShift;
#endif
        int nextSqrtN = (int)S_Grid0.w;
        float2 nextNProbe = S_Grid1.xy;
#if RC_VARIANT == 1
        float3 sameProbeFar = float3(0.0, 0.0, 0.0);
        if (!subdivides) {
            sameProbeFar = FetchSameResolutionCascade(k, cascadeOffset, sqrtNDirection, uSize);
        }
#endif

        float parentCellSpan = length(S_Grid1.zw);
        float tubeRadius = parentCellSpan * 0.52 + 1.25;
#if RC_CONE_EMIT == 1
        const bool coneEmitMode = true;
#elif RC_CONE_EMIT == 0
        const bool coneEmitMode = false;
#else
        bool coneEmitMode = (G_BlockTileOrigin.z > 0.5);
#endif
#if RC_HAS_XFADE
        float fadeOutMain = coneEmitMode ? max(0.0, S_Floats.w) : 0.0;
#else
        const float fadeOutMain = 0.0;
#endif
        float openMargin = tMin + segLen + fadeOutMain + tubeRadius;
#if RC_CONE_EMIT == 1
        float2 probeMf = MarchFieldTex.Load(int3(clamp((int2)floor(o), int2(0, 0), maxCoord), 0));
        bool isGuaranteedOpenAir = (probeMf.x > openMargin) && (probeMf.y > openMargin + 1.5);
#elif RC_CONE_EMIT == 0
        bool isGuaranteedOpenAir = (sdfProbe.x > openMargin);
#else
        float2 probeMf = coneEmitMode ? MarchFieldTex.Load(int3(clamp((int2)floor(o), int2(0, 0), maxCoord), 0)) : float2(0.0, 0.0);
        bool isGuaranteedOpenAir = coneEmitMode
            ? ((probeMf.x > openMargin) && (probeMf.y > openMargin + 1.5))
            : (sdfProbe.x > openMargin);
#endif

        if (isGuaranteedOpenAir) {
#if RC_VARIANT != 1
            TileBilinearCtx tb = BuildTileBilinearCtx(cascadeOffset, nextNProbe, uSize);
#endif
            [loop]
            for (int i = 0; i < 4; i++) {
                int kk = kkBase + i;
                float omega = omega0 + (float)i * dOmega;
                float uAngle = omega * INV_TWO_PI;
                float2 d;
                sincos(omega, d.y, d.x);
#if RC_VARIANT == 1
                float3 farRad = subdivides
                    ? FetchLastCascade(kk, cascadeOffset, nextSqrtN, uSize)
                    : sameProbeFar;
#elif RC_VARIANT == 2 || RC_VARIANT == 3 || RC_VARIANT == 4
                float3 farRad = FetchLastCascadeTilewiseFast(kk, nextSqrtN, tb, S_ExpWall.zw);
#endif
                float3 segW = ComputeZSlabSkySegmentWeights(o, d, tSkyMin, tSkyMax, true);
                float3 zSkyRad = EvaluateSkyPhaseRadianceLut(uAngle, d.y, segW.x, segW.y, segW.z);
                float3 zWallRad = (S_ExpWall.x > 1e-4) ? EvaluateZSlabWallSegment(o, d, tSkyMin, tSkyMax, true) : float3(0.0, 0.0, 0.0);
                acc += farRad + zSkyRad + zWallRad;
            }
        }
#if RC_VARIANT == 2
        else
        {
            // ---- Classic Bilinear 4x / Barycentric 3x Fix (radiance.wiki/techniques/bilinear-fix) ----
            // Pure unbloated reprojection PSO (used for c0 and when AdaptiveBilinear4x is OFF).
#if RC_C0 && RC_CONE_EMIT == 1
            // Dedicated c0 fast path (cascadeId==0, tMin==0, rayStart==o, bary3==1):
            // hoist invariant opaque-solid check out of the 4-direction loop (O(1) exit!).
            bool solidHardCutoffM1 = (G_RcSolid.x > 0.5);
            float absScaleM1 = max(0.0, G_GiParams.y);
            if (solidHardCutoffM1 && probeMf.x <= 0.0) {
                float p0Abs;
                bool p0Bounce, p0Deep, p0TileEmit;
                UnpackSdfBlock(probeMf.x, p0Abs, p0Bounce, p0Deep, p0TileEmit);
                if (p0Abs * absScaleM1 >= 0.60 && !p0Bounce) {
                    float3 outSolid = max(sdfProbe.yzw, SampleEmitterFast(o, S_ExpWall.zw));
                    if (G_AnchorDelta.w > 0.5) {
                        outSolid = SoftCompressField(outSolid, G_SoftCapCtrl.x, G_SoftCapCtrl.y);
                    }
                    OutCascadeUAV[ip] = float4(outSolid, 1.0);
                    return;
                }
            }
            float2 parentCellSize = S_Grid1.zw;
            float2 prevDeltaGi = S_Reproj.xy;
            float2 oPrev = o + prevDeltaGi;
            int2 p00, p10, p01, p11;
            float w00, w10, w01, w11;
            int mCount;
            BuildReprojStencil(oPrev, S_ExpWall.zw, nextNProbe, true, p00, p10, p01, p11, w00, w10, w01, w11, mCount);

            [loop]
            for (int i = 0; i < 4; i++) {
                float omega = omega0 + (float)i * dOmega;
                float uAngle = omega * INV_TWO_PI;
                float2 d;
                sincos(omega, d.y, d.x);
                float2 targetEndOffset = segLen * d;
                float3 skyWAcc = float3(0.0, 0.0, 0.0);

                [loop]
                for (int m = 0; m < 3; m++) {
                    int2 pIdx = (m == 0) ? p00 : ((m == 1) ? p10 : p01);
                    float wm  = (m == 0) ? w00 : ((m == 1) ? w10 : w01);
                    if (wm <= 0.0001) continue;
                    float2 parentProbePos = ((float2)pIdx + float2(0.5, 0.5)) * parentCellSize - prevDeltaGi;
                    float2 rayVec = (parentProbePos + targetEndOffset) - o;
                    float rayLen = length(rayVec);
                    float2 rayDir = (rayLen > 0.001) ? (rayVec / rayLen) : d;

                    float3 segW;
                    float dummySkyEnd;
                    float4 ri = RadianceIntervalNoSky(
                        o, rayDir, uAngle, dOmega, rayLen,
                        sdfProbe, true, segW, dummySkyEnd);
                    skyWAcc += segW * wm;
                    float3 farRad = (ri.w > 0.001)
                        ? FetchParentProbeSingle(i, pIdx, nextSqrtN, nextNProbe, uSize)
                        : float3(0.0, 0.0, 0.0);
                    acc += (ri.xyz + ri.w * farRad) * wm;
                }
                acc += EvaluateSkyPhaseRadianceLut(uAngle, d.y, skyWAcc.x, skyWAcc.y, skyWAcc.z);
            }
#else
            bool bary3 = ((((uint)(G_SubpixelCtrl.w + 0.5)) & 2u) != 0u);
            float2 parentCellSize = S_Grid1.zw;
            float2 prevDeltaGi = S_Reproj.xy;
            float2 oPrev = o + prevDeltaGi;
            int2 p00, p10, p01, p11;
            float w00, w10, w01, w11;
            int mCount;
            BuildReprojStencil(oPrev, S_ExpWall.zw, nextNProbe, bary3, p00, p10, p01, p11, w00, w10, w01, w11, mCount);
            bool solidHardCutoffM1 = (G_RcSolid.x > 0.5);
            float absScaleM1 = max(0.0, G_GiParams.y);

            [loop]
            for (int i = 0; i < 4; i++) {
                int kk = kkBase + i;
                float omega = omega0 + (float)i * dOmega;
                float uAngle = omega * INV_TWO_PI;
                float2 d;
                sincos(omega, d.y, d.x);
                float2 rayStart = o + tMin * d;
                bool validP0 = (rayStart.x >= 0.0 && rayStart.y >= 0.0 && rayStart.x < uSize.x && rayStart.y < uSize.y);
#if RC_CONE_EMIT == 1
                float4 preP0 = startAtProbe ? sdfProbe : float4(0.0, 0.0, 0.0, 0.0);
                bool hasPreP0 = startAtProbe;
                if (validP0) {
                    int2 r0 = clamp((int2)floor(rayStart), int2(0, 0), maxCoord);
                    float r0Occ = startAtProbe ? probeMf.x : MarchFieldTex.Load(int3(r0, 0)).x;
                    if (r0Occ <= SDF_DEEPCORE_CUTOFF) {
                        acc += startAtProbe ? sdfProbe.yzw : SdfTex.Load(int3(r0, 0)).yzw;
                        continue;
                    }
                    if (solidHardCutoffM1 && r0Occ <= 0.0) {
                        float p0Abs;
                        bool p0Bounce, p0Deep, p0TileEmit;
                        UnpackSdfBlock(r0Occ, p0Abs, p0Bounce, p0Deep, p0TileEmit);
                        if (p0Abs * absScaleM1 >= 0.60 && !(cascadeId == 0 && p0Bounce)) {
                            float3 sEmit = startAtProbe ? sdfProbe.yzw : SdfTex.Load(int3(r0, 0)).yzw;
                            acc += max(sEmit, SampleEmitterFast(rayStart, S_ExpWall.zw));
                            continue;
                        }
                    }
                }
#else
                float4 preP0 = startAtProbe
                    ? sdfProbe
                    : (validP0 ? SdfTex.Load(int3(clamp((int2)floor(rayStart), int2(0, 0), maxCoord), 0)) : float4(0.0, 0.0, 0.0, 0.0));
                bool hasPreP0 = validP0;
                if (validP0 && preP0.x <= SDF_DEEPCORE_CUTOFF) {
                    acc += preP0.yzw;
                    continue;
                }
                if (validP0 && solidHardCutoffM1 && preP0.x <= 0.0) {
                    float p0Abs;
                    bool p0Bounce, p0Deep, p0TileEmit;
                    UnpackSdfBlock(preP0.x, p0Abs, p0Bounce, p0Deep, p0TileEmit);
                    if (p0Abs * absScaleM1 >= 0.60 && !(cascadeId == 0 && p0Bounce)) {
                        acc += max(preP0.yzw, SampleEmitterFast(rayStart, S_ExpWall.zw));
                        continue;
                    }
                }
#endif
                float2 targetEndOffset = (tMin + segLen) * d;
                float3 skyWAcc = float3(0.0, 0.0, 0.0);

                [loop]
                for (int m = 0; m < mCount; m++) {
                    int2 pIdx = (m == 0) ? p00 : (m == 1) ? p10 : (m == 2) ? p01 : p11;
                    float wm  = (m == 0) ? w00 : (m == 1) ? w10 : (m == 2) ? w01 : w11;
                    if (wm <= 0.0001) continue;
                    float2 parentProbePos = ((float2)pIdx + float2(0.5, 0.5)) * parentCellSize - prevDeltaGi;
                    float2 rayEnd = parentProbePos + targetEndOffset;
                    float2 rayVec = rayEnd - rayStart;
                    float rayLen = length(rayVec);
                    float2 rayDir = (rayLen > 0.001) ? (rayVec / rayLen) : d;

                    float3 segW;
                    float dummySkyEnd;
                    float4 ri = RadianceIntervalNoSky(
                        rayStart, rayDir, uAngle, dOmega, rayLen,
                        preP0, hasPreP0, segW, dummySkyEnd);
                    skyWAcc += segW * wm;
                    float3 farRad = (ri.w > 0.001)
                        ? FetchParentProbeSingle(kk, pIdx, nextSqrtN, nextNProbe, uSize)
                        : float3(0.0, 0.0, 0.0);
                    acc += (ri.xyz + ri.w * farRad) * wm;
                }
                acc += EvaluateSkyPhaseRadianceLut(uAngle, d.y, skyWAcc.x, skyWAcc.y, skyWAcc.z);
            }
#endif
        }
#endif
#if RC_VARIANT == 3
        else
        {
            // ---- 1-ray reprojection fixes (GMShaders: 2 = Interlaced 1x, 3 = Nearest 1x) ----
            int2 minP = int2(0, 0);
            int2 maxP = max(int2(0, 0), (int2)nextNProbe - int2(1, 1));
            float2 prevDeltaGi = S_Reproj.xy;
            float2 oPrev = o + prevDeltaGi;
            int2 pIdx;
            if (mergeMode == 3) {
                pIdx = clamp((int2)floor((oPrev * S_ExpWall.zw) * nextNProbe), minP, maxP);
            } else {
                int2 baseP = (int2)floor((oPrev * S_ExpWall.zw) * nextNProbe - float2(0.5, 0.5));
                int2 ipProbe = (int2)cascadeOffset;
                int slot = (ipProbe.x * 2 + ipProbe.y) & 3;
                int2 off = (slot == 0) ? int2(0, 1)
                         : (slot == 1) ? int2(1, 0)
                         : (slot == 2) ? int2(0, 0)
                                       : int2(1, 1);
                pIdx = clamp(baseP + off, minP, maxP);
            }
            float2 parentProbePos = ((float2)pIdx + float2(0.5, 0.5)) * S_Grid1.zw - prevDeltaGi;

            [loop]
            for (int i = 0; i < 4; i++) {
                int kk = kkBase + i;
                float omega = omega0 + (float)i * dOmega;
                float uAngle = omega * INV_TWO_PI;
                float2 d;
                sincos(omega, d.y, d.x);
                float2 rayStart = o + tMin * d;
                bool validP0 = (rayStart.x >= 0.0 && rayStart.y >= 0.0 && rayStart.x < uSize.x && rayStart.y < uSize.y);
#if RC_CONE_EMIT == 1
                float4 preP0 = startAtProbe ? sdfProbe : float4(0.0, 0.0, 0.0, 0.0);
                bool hasPreP0 = startAtProbe;
                if (!validP0) {
                    acc += FetchParentProbeSingle(kk, pIdx, nextSqrtN, nextNProbe, uSize);
                    continue;
                }
                {
                    int2 r0 = clamp((int2)floor(rayStart), int2(0, 0), maxCoord);
                    float r0Occ = startAtProbe ? probeMf.x : MarchFieldTex.Load(int3(r0, 0)).x;
                    if (r0Occ <= SDF_DEEPCORE_CUTOFF) {
                        acc += startAtProbe ? sdfProbe.yzw : SdfTex.Load(int3(r0, 0)).yzw;
                        continue;
                    }
                    if ((G_RcSolid.x > 0.5) && r0Occ <= 0.0) {
                        float p0Abs;
                        bool p0Bounce, p0Deep, p0TileEmit;
                        UnpackSdfBlock(r0Occ, p0Abs, p0Bounce, p0Deep, p0TileEmit);
                        if (p0Abs * max(0.0, G_GiParams.y) >= 0.60 && !(cascadeId == 0 && p0Bounce)) {
                            float3 sEmit = startAtProbe ? sdfProbe.yzw : SdfTex.Load(int3(r0, 0)).yzw;
                            acc += max(sEmit, SampleEmitterFast(rayStart, S_ExpWall.zw));
                            continue;
                        }
                    }
                }
#else
                float4 preP0 = startAtProbe
                    ? sdfProbe
                    : (validP0 ? SdfTex.Load(int3(clamp((int2)floor(rayStart), int2(0, 0), maxCoord), 0)) : float4(0.0, 0.0, 0.0, 0.0));
                bool hasPreP0 = validP0;
#endif

                float2 rayEnd = parentProbePos + (tMin + segLen) * d;
                float2 rayVec = rayEnd - rayStart;
                float rayLen = length(rayVec);
                float2 rayDir = (rayLen > 0.001) ? (rayVec / rayLen) : d;

                float4 ri = RadianceInterval(
                    rayStart, rayDir, uAngle, dOmega, rayLen,
                    preP0, hasPreP0);
                acc += ri.xyz;
                if (ri.w > 0.001) {
                    acc += ri.w * FetchParentProbeSingle(kk, pIdx, nextSqrtN, nextNProbe, uSize);
                }
            }
        }
#endif
#if RC_VARIANT == 4
        else
        {
            // ---- TileClamp 1x: 1 ray + hardware bilinear clamped inside direction tile ----
            TileBilinearCtx tb = BuildTileBilinearCtx(cascadeOffset, nextNProbe, uSize);
            [loop]
            for (int i = 0; i < 4; i++) {
                int kk = kkBase + i;
                float omega = omega0 + (float)i * dOmega;
                float uAngle = omega * INV_TWO_PI;
                float2 d;
                sincos(omega, d.y, d.x);
                float2 rayStart = o + tMin * d;
                bool validP0 = (rayStart.x >= 0.0 && rayStart.y >= 0.0 && rayStart.x < uSize.x && rayStart.y < uSize.y);
                float4 preP0 = startAtProbe
                    ? sdfProbe
                    : (validP0 ? SdfTex.Load(int3(clamp((int2)floor(rayStart), int2(0, 0), maxCoord), 0)) : float4(0.0, 0.0, 0.0, 0.0));
                float4 ri = RadianceInterval(
                    rayStart, d, uAngle, dOmega, segLen,
                    preP0, validP0);
                acc += ri.xyz;
                if (ri.w > 0.001) {
                    acc += ri.w * FetchLastCascadeTilewiseFast(kk, nextSqrtN, tb, S_ExpWall.zw);
                }
            }
        }
#endif
#if RC_VARIANT == 1
        else {
            int subRayCount = (cascadeId == 0) ? 2 : 1;
            float invSubRays = 1.0 / (float)subRayCount;

            [loop]
            for (int i = 0; i < 4; i++) {
                int kk = kkBase + i;
                float omega = omega0 + (float)i * dOmega;
                float uAngle = omega * INV_TWO_PI;
                float2 d;
                sincos(omega, d.y, d.x);
                float3 dirRad = float3(0.0, 0.0, 0.0);
                float dirW = 0.0;
                [loop]
                for (int s = 0; s < 2; s++) {
                    if (s >= subRayCount) {
                        break;
                    }
                    float2 ds;
                    float uAngleS;
                    if (subRayCount == 1) {
                        ds = d;
                        uAngleS = uAngle;
                    } else {
                        float subOffset = ((float)s + 0.5) * 0.5;
                        float omegaS = ((float)kk + subOffset + extraPhase) * dOmega;
                        sincos(omegaS, ds.y, ds.x);
                        uAngleS = omegaS * INV_TWO_PI;
                    }
                    float4 ri = RadianceInterval(o + tMin * ds, ds, uAngleS, dOmega * invSubRays, segLen, sdfProbe, startAtProbe);
                    dirRad += ri.xyz;
                    dirW += ri.w;
                }
                if (dirW > 0.001) {
                    float3 farRad = subdivides ? FetchLastCascade(kk, cascadeOffset, nextSqrtN, uSize) : sameProbeFar;
                    dirRad += dirW * farRad;
                }
                acc += dirRad * invSubRays;
            }
        }
#endif
    }
#endif

    float3 outRad = acc * 0.25;
#if !RC_NON_C0
    if (cascadeId == 0 && G_AnchorDelta.w > 0.5) {
        outRad = SoftCompressField(outRad, G_SoftCapCtrl.x, G_SoftCapCtrl.y);
    }
#endif
    OutCascadeUAV[ip] = float4(outRad, 1.0);
}
#endif
