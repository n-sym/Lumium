// ============================================================================
// Stage 6 - deferred world composite.
//
// The captured world image is PURE ALBEDO: every vanilla light query returns white
// (VanillaLightStripper + LightingSystem's GetColor family hooks) and blackTarget is
// cleared, so tiles/walls carry only albedo while sky/parallax keeps its vanilla tint
// (Branch A uses normalized penumbra modulation rather than multiplying by sun colour).
//
// Shading is chosen per pixel from the merged G-buffer's 3-bit structural layer tag:
//   0 = Sky          -> PHYSICAL PENUMBRA ONLY (no tonemap so clear sky matches vanilla)
//   1 = Wall         -> cascade + scatter + ambient (soft penumbra on walls)
//   2 = NonSolid     -> BlockLight + cascade + scatter (furniture, torches, trees, canopies, flora)
//   3 = Solid        -> BlockLight + cascade + PBR (opaque terrain, blocks, slopes, half bricks)
//   4 = Liquid       -> fluid absorption & depth (water, lava, honey, shimmer, waterfalls)
//   5 = TransSolid   -> solid collision plane without opaque dark core (glass, clouds, ice, slime)
// ============================================================================

#ifndef RELIGHT_PROD
#define RELIGHT_PROD 0
#endif
// RELIGHT_HDR: -1 = runtime (debug/generic), 0 = SDR UNorm8 display output, 1 = linear HDR intermediate output (default gameplay with FogComposite)
#ifndef RELIGHT_HDR
#define RELIGHT_HDR -1
#endif
#ifndef RELIGHT_PS
#define RELIGHT_PS 0
#endif

#include "Units.hlsli"

Texture2D<float4> AlbedoTex     : register(t0); // captured world image (premultiplied alpha)
Texture2D<float4> TileG0        : register(t1); // MergedG0: R cov, G mat/255, B (shape|layer<<4)/255, A emit
Texture2D<float4> BlockLightTex : register(t2); // tile-grid smoothed light (grid space, y-up)
Texture2D<float4> Cascade0Tex   : register(t3); // temporal-resolved radiance cascade 0
Texture2D<float4> SdfTex        : register(t4); // signed distance + emitter radiance
Texture2D<float4> ScatterMip1   : register(t5);
Texture2D<float4> ScatterMip2     : register(t6);
Texture2D<float4> ScatterMip3     : register(t7);
Texture2D<float4> MaterialLut     : register(t8); // 256x3: row0 albedo.rgb+roughness, row1 emitScale+absorption, row2 castsShadow+rimStyle
Texture2D<float4> DynamicLightTex : register(t9); // Deferred Lighting.AddLight radial RT (giW x giH)
Texture2D<float4> CornerLightTex  : register(t10); // Dual-grid corner light LUT (tilesX+2 x tilesY+2)
Texture2D<float4> EntityTex       : register(t11); // Dedicated entity layer G-buffer (R8G8: R cov, G emit)
Texture2D<float4> BloomTex        : register(t12); // Pre-composited 3-level bloom pyramid (GiW/2 x GiH/2)
Texture2D<float4> WeatherTex      : register(t13); // Dedicated transparent rain/dust screen capture (premultiplied)
Texture2D<float4> FogVolTex       : register(t14); // GI-res volumetric mist + Tyndall shafts (RGB = in-scatter)
Texture2D<float4> StaticEmitTex   : register(t15); // World-aligned (tilesX+1 x tilesY+1) static emit RGB + invStrength
Texture2D<float4> BgWeatherTex    : register(t16); // Behind-solid cloud rain/snow capture (premultiplied)

cbuffer RelightU : register(b0)
{
    float R_RtMinGX;
    float R_RtTopGY;
    float R_TileScale;
    float R_RtW;
    float R_RtH;
    float R_GridW;
    float R_GridH;
    float R_LightScale;
    float R_Dbg;
    float R_AmbientR;
    float R_AmbientG;
    float R_AmbientB;
    float R_AbsorptionScale;
    float R_BlockExtinction;
    float R_SunAngle;
    float R_SunR;
    float R_SunG;
    float R_SunB;
    float R_Exposure;
    float R_ToneMap;
    float R_Time;
    float R_ConservativeFusion;
    float R_GiRectX;
    float R_GiRectY;
    float R_GiRectW;
    float R_GiRectH;
    float R_ScatterWeight;
    float R_ProbeX, R_ProbeY;
    float R_SkyLine;
    float R_SwapRB;
    float R_SelfGlowLerp;
    // ---- bloom / GI-size block (appended with the bloom port)
    float R_Bloom;              // Fast Dual-Kawase multi-mip HDR bloom strength (0 = off)
    float R_GiW, R_GiH;         // GI FBO size, for the mip tent-texel sizes
    // ---- appended 2026-11-12 with the corner LUT. 0 width = LUT not built this frame: the
    // generic Relight PSO falls back to the inline evalDualCornerLight() below, while the
    // Prod variants compile that fallback out and simply keep cornerLight = 0.
    float R_CornerW, R_CornerH; // live DualCorner LUT size = (tilesX+2, tilesY+2) (see G_G0AndCorner.zw)
    // ---- appended for Option A block & canopy rim lighting
    float R_RimLightScale;      // GI-driven rim light multiplier (0 = off)
    float R_FilterBgLocalGi;    // 0 = off, 1 = isolate above horizon (world.y >= R_SkyLine), 2 = isolate all gbLayer == 0
    float R_LinearHdrOut;       // 1 = output unclamped linear HDR RGBA16F (pre-tonemap/pre-fog)
    // ---- RelightU is EXACTLY 60 floats = 240 B = 15 x 16-byte registers, INCLUDING the
    // explicit tail pad. sizeof(RelightCb) in CbStructs.cs is 240 too, so the single
    // Map(WriteDiscard) that fills this buffer initialises every readable byte. Keep the
    // declaration order and count identical on both sides.
    float R_WeatherActive;      // 1 = composite translucent rain/dust WeatherTex layer
    float R_WeatherFogWeight;   // volumetric Tyndall beam illumination scale on weather particles
    float R_BlOffX, R_BlOffY;   // shift from GI grid to world-16px BlockLight grid (tiles)
    float R_BlGain, R_BlAirWallMask;
    float R_BlDecoEntMask, R_BlSolidSurfMask;
    float R_BgWeatherActive, R_SubpixelEmitFilter;
    float R_HellLine, R_HellR, R_HellG, R_HellB;
    float R_WaterCaustics, R_BlTileModX, R_BlTileModY;
    float _pad0, _pad1, _pad2;  // tail pad to the 16-byte register boundary (never read)
};

#if !RELIGHT_PS
RWTexture2D<float4> LitOut : register(u0);
#endif
SamplerState LinearSampler : register(s0);

static const float3 LUM = float3(0.2126, 0.7152, 0.0722);

float4 LoadAlbedo(uint2 px)
{
    float4 c = AlbedoTex.Load(int3(px, 0));
    if (R_SwapRB > 0.5) c = c.bgra;
    return c;
}

/// 5-tap hardware-bilinear Catmull-Rom interpolation on Cascade0Tex.
/// Cancels bilinear half-texel Nyquist damping at sub-texel corners (cuts near-field peak
/// breathing from ~14% to ~4.5% with zero extra passes).
float3 SampleCascade0CatmullRom(float2 guv)
{
    float2 giDim = float2(max(1.0, R_GiW), max(1.0, R_GiH));
    float2 invDim = 1.0 / giDim;
    float2 uvMin = invDim * 0.5;
    float2 uvMax = 1.0 - uvMin;

    float2 samplePos = guv * giDim - 0.5;
    float2 texPos1 = floor(samplePos);
    float2 f = samplePos - texPos1;
    float2 f2 = f * f;
    float2 f3 = f2 * f;

    float2 w0 = f2 - 0.5 * (f3 + f);
    float2 w1 = 1.5 * f3 - 2.5 * f2 + 1.0;
    float2 w3 = 0.5 * (f3 - f2);
    float2 w2 = 1.0 - w0 - w1 - w3;
    float2 w12 = w1 + w2;
    float2 off12 = w2 / max(w12, float2(1e-5, 1e-5));

    float2 uv0  = clamp((texPos1 - 0.5) * invDim, uvMin, uvMax);
    float2 uv12 = clamp((texPos1 + 0.5 + off12) * invDim, uvMin, uvMax);
    float2 uv3  = clamp((texPos1 + 2.5) * invDim, uvMin, uvMax);

    float wC = w12.x * w12.y;
    float wL = w0.x  * w12.y;
    float wR = w3.x  * w12.y;
    float wT = w12.x * w0.y;
    float wB = w12.x * w3.y;
    float wSum = wC + wL + wR + wT + wB;

    float3 acc =
        Cascade0Tex.SampleLevel(LinearSampler, uv12, 0.0).rgb * wC +
        Cascade0Tex.SampleLevel(LinearSampler, float2(uv0.x, uv12.y), 0.0).rgb * wL +
        Cascade0Tex.SampleLevel(LinearSampler, float2(uv3.x, uv12.y), 0.0).rgb * wR +
        Cascade0Tex.SampleLevel(LinearSampler, float2(uv12.x, uv0.y), 0.0).rgb * wT +
        Cascade0Tex.SampleLevel(LinearSampler, float2(uv12.x, uv3.y), 0.0).rgb * wB;
    return max(float3(0.0, 0.0, 0.0), acc / max(wSum, 1e-4));
}

float4 LoadWeather(uint2 px)
{
    float4 c = WeatherTex.Load(int3(px, 0));
    if (R_SwapRB > 0.5) c = c.bgra;
    return c;
}

float4 LoadBgWeather(uint2 px)
{
    float4 c = BgWeatherTex.Load(int3(px, 0));
    if (R_SwapRB > 0.5) c = c.bgra;
    return c;
}

float3 EvaluateParticleIrradiance(float3 airUnion, float3 dynDirect, float3 scattered, float2 guv)
{
    float3 fogInScatter = (R_WeatherFogWeight > 0.001)
        ? FogVolTex.SampleLevel(LinearSampler, guv, 0.0).rgb * R_WeatherFogWeight
        : float3(0.0, 0.0, 0.0);
    return (max(airUnion, dynDirect) + scattered * (R_ScatterWeight * 0.16) + fogInScatter * 1.15) * R_LightScale;
}

float3 ShadeAndBlendWeather(float4 w, float3 bgLin, float3 particleIrr, float exposureScale)
{
    float wA = saturate(w.a);
    // Preserve pure additive embers/sparkles (Dust 6, 15, 59..64, 156, 230, etc. where rgb > alpha),
    // while rain/snow/sand/debris (rgb <= alpha) receive full physical GI + Tyndall lighting.
    float3 wAdd = max(float3(0.0, 0.0, 0.0), w.rgb - wA * 1.08);
    float3 wBasePremul = saturate(w.rgb - wAdd);
    float3 wSrgb = (wA > 0.002) ? saturate(wBasePremul / wA) : float3(0.0, 0.0, 0.0);
    float3 wLin = pow(wSrgb, float3(2.2, 2.2, 2.2));
    float3 wAddLin = pow(saturate(wAdd), float3(2.2, 2.2, 2.2));
    return bgLin * (1.0 - wA) + (wLin * particleIrr * exposureScale) * wA + wAddLin * 0.90;
}

float3 ApplyWeatherLayers(float3 sceneLin, bool showBgW, float4 bgW, bool showFgW, float4 fgW, float3 pIrr)
{
    if (showBgW) sceneLin = ShadeAndBlendWeather(bgW, sceneLin, pIrr, R_Exposure);
    if (showFgW) sceneLin = ShadeAndBlendWeather(fgW, sceneLin, pIrr, R_Exposure);
    return sceneLin;
}

float4 FormatPx(uint2 px, float3 rgb, float a)
{
    // Linear HDR intermediate buffers (ScreenRelit) are always RGBA16F/R11G11B10F; apply 1-LSB triangular IGN
    // dithering and RB swap only when writing 8-bit UNorm display targets (or debug views).
#if RELIGHT_HDR == 1
    return float4(rgb, a);
#else
#if RELIGHT_HDR == 0
    rgb = DitherUnorm8(px, rgb);
    if (R_SwapRB > 0.5) rgb = rgb.bgr;
#else
    bool isUnorm8 = (R_LinearHdrOut < 0.5 || R_Dbg >= 0.5);
    if (isUnorm8) {
        rgb = DitherUnorm8(px, rgb);
        if (R_SwapRB > 0.5) rgb = rgb.bgr;
    }
#endif
    return float4(rgb, a);
#endif
}

#if RELIGHT_PS
#define EMIT_PX(px, rgb, a) return FormatPx(px, rgb, a)
#else
#define EMIT_PX(px, rgb, a) { LitOut[px] = FormatPx(px, rgb, a); return; }
#endif

// ------------------------------------------------------------------ bloom
// Soft-knee quadratic HDR highlight extraction (Web: extractSoftKneeHdrBloom).
// Everything below `threshold` contributes nothing; the knee makes the transition C1 so
// a light crossing it does not pop.
float3 extractSoftKneeHdrBloom(float3 hdrCol, float threshold, float knee)
{
    float peak = max(hdrCol.r, max(hdrCol.g, hdrCol.b));
    float soft = clamp(peak - threshold + knee, 0.0, 2.0 * knee);
    soft = (soft * soft) / (4.0 * knee + 0.0001);
    float contrib = max(soft, peak - threshold) / max(0.0001, peak);
    return max(float3(0.0, 0.0, 0.0), hdrCol * contrib);
}

/// Global Dual-Kawase HDR bloom: samples pre-composited BloomTex (GiW/2 x GiH/2) once
/// per pixel instead of running 15 tent taps per screen pixel, plus local highlight glow.
float3 evaluateFastDualKawaseBloom(float2 giUV, float3 finalLinear, float mipWeight)
{
    if (R_Bloom <= 0.001) {
        return float3(0.0, 0.0, 0.0);
    }

    // 1. Local HDR highlight glow (specular, flames, crystals, lantern core)
    float3 highlightBloom = extractSoftKneeHdrBloom(finalLinear, 0.92, 0.42) * 0.28;

    // 2. Pre-composited 3-level tent pyramid sampled once from BloomTex
    float3 mipComposite = BloomTex.SampleLevel(LinearSampler, giUV, 0.0).rgb * mipWeight;

    return (highlightBloom + mipComposite) * R_Bloom;
}

// Tonemap functions (SoftHighlightRoll, acesToneMap, reinhardToneMap, punchyFilmicToneMap,
// terrariaNaturalToneMap, tonemap) live in Units.hlsli.

// Strictly symmetric dual-grid corner evaluator: depends ONLY on the dual-grid corner
// integer coordinate `cornerId` (shared identically by all 4 tiles meeting at that vertex).
// This guarantees C0/C1 continuity across every 16x16 tile border without step seams.
float3 evalDualCornerLight(int2 cornerId, int2 maxTile)
{
    int2 t00 = clamp(cornerId + int2(-1, -1), int2(0, 0), maxTile);
    int2 t10 = clamp(cornerId + int2( 0, -1), int2(0, 0), maxTile);
    int2 t01 = clamp(cornerId + int2(-1,  0), int2(0, 0), maxTile);
    int2 t11 = clamp(cornerId + int2( 0,  0), int2(0, 0), maxTile);

    float4 s00 = BlockLightTex.Load(int3(t00, 0));
    float4 s10 = BlockLightTex.Load(int3(t10, 0));
    float4 s01 = BlockLightTex.Load(int3(t01, 0));
    float4 s11 = BlockLightTex.Load(int3(t11, 0));

    // Smooth transmittance weight: air and slopes/half-bricks naturally illuminate the
    // shared boundary vertex of an adjacent solid block, while 4 identical cells weight equally.
    float w00 = BeerLambertTransmittance(s00.a, 0.52);
    float w10 = BeerLambertTransmittance(s10.a, 0.52);
    float w01 = BeerLambertTransmittance(s01.a, 0.52);
    float w11 = BeerLambertTransmittance(s11.a, 0.52);
    float wSum = max(w00 + w10 + w01 + w11, 1e-4);
    float3 avgLight = (s00.rgb * w00 + s10.rgb * w10 + s01.rgb * w01 + s11.rgb * w11) / wSum;

    // Diagonal corner-pinch only when two diagonally opposite cells are full solid blocks
    // (a > SIGMA_SOLID_CORNER_MIN = 0.85, excluding 45-degree slopes whose coverage-weighted alpha is ~0.58).
    float occ00 = saturate((s00.a - SIGMA_SOLID_CORNER_MIN) * 2.0);
    float occ10 = saturate((s10.a - SIGMA_SOLID_CORNER_MIN) * 2.0);
    float occ01 = saturate((s01.a - SIGMA_SOLID_CORNER_MIN) * 2.0);
    float occ11 = saturate((s11.a - SIGMA_SOLID_CORNER_MIN) * 2.0);
    float pinchDiag1 = min(occ00, occ11) * (1.0 - 0.5 * (occ10 + occ01));
    float pinchDiag2 = min(occ10, occ01) * (1.0 - 0.5 * (occ00 + occ11));
    float cornerPinch = 1.0 - 0.22 * max(pinchDiag1, pinchDiag2);

    return avgLight * cornerPinch;
}

float EvaluateSolidDeepCore(bool isEntity, bool texelCovered, int gbLayer, float2 giUV)
{
    if (isEntity || !texelCovered || IsBackgroundLayer(gbLayer)) {
        return 0.0;
    }
    int2 sdfDim = max(int2(1, 1), int2((int)R_GiW, (int)R_GiH));
    int2 sdfCoord = clamp((int2)floor(saturate(giUV) * float2(sdfDim)), int2(0, 0), sdfDim - int2(1, 1));
    float sdfVal = SdfTex.Load(int3(sdfCoord, 0)).x;
    return (sdfVal < SDF_DEEPCORE_CUTOFF)
        ? smoothstep(SDF_DEEPCORE_CUTOFF, -(SDF_DEEPCORE_OFFSET + 5.0), sdfVal)
        : 0.0;
}

float ComputeBlockLightMask(int gbLayer, bool isEntity, float deepCoreFactor)
{
    if (!isEntity && IsBackgroundLayer(gbLayer)) {
        return saturate(R_BlAirWallMask) * ((gbLayer == GBLAYER_SKY) ? 0.92 : 0.95);
    }
    if (!isEntity && gbLayer == GBLAYER_ACTUATED) {
        // Movable actuated blocks transmit block light like air, not like buried solid rock.
        return saturate(R_BlAirWallMask);
    }
    if (!isEntity && UsesSolidDeepLighting(gbLayer)) {
        return lerp(saturate(R_BlSolidSurfMask), 1.0, deepCoreFactor);
    }
    return saturate(R_BlDecoEntMask);
}

// Foreground silhouette occupancy for rim edge extraction (1 = same body, 0 = exposed outside).
// Distinguishes foreground silhouettes from background walls (MergedG0 carries wall coverage behind tiles).
float SampleRimOcc(int2 coord, int2 maxG0Coord, int selfRimStyle)
{
    float4 g = TileG0.Load(int3(clamp(coord, int2(0, 0), maxG0Coord), 0));
    int nbLayer, nbShape, nbMat;
    bool nbWall;
    DecodeG0Full(g, nbLayer, nbShape, nbMat, nbWall);
    float covMask = saturate((g.r - 0.15) * 1.4);
    if (selfRimStyle == RIM_STYLE_SOLID_PBR) {
        if (IsSolidPlaneLayer(nbLayer)) return covMask;
        if (nbLayer == GBLAYER_LIQUID) return 0.35 * covMask;
        return 0.0;
    }
    if (IsSolidPlaneLayer(nbLayer)) return covMask;
    return (nbLayer == GBLAYER_NONSOLID && LoadMatRimStyle(MaterialLut, nbMat) == RIM_STYLE_FOLIAGE) ? covMask : 0.0;
}

float3 SampleGiWorld(float2 worldPos)
{
    float2 uv = clamp((worldPos - float2(R_GiRectX, R_GiRectY)) /
        float2(max(1.0, R_GiRectW), max(1.0, R_GiRectH)),
        float2(0.002, 0.002), float2(0.998, 0.998));
    return max(Cascade0Tex.SampleLevel(LinearSampler, uv, 0.0).rgb,
               DynamicLightTex.SampleLevel(LinearSampler, uv, 0.0).rgb);
}

bool IsCausticLiquidMat(int layer, int matId)
{
    // MatId.Water = 32, MatId.Shimmer = 35 (exclude Lava = 33, Honey = 34)
    return (layer == GBLAYER_LIQUID) && (matId == 32 || matId == 35);
}

// Finds the exact (~1 px) distance from a submerged solid pixel to the nearest adjacent
// water/shimmer pixel above or diagonally above, returning a C1-smooth [0, 1] surface weight
// so caustic projection fades seamlessly into solid blocks with zero hard step edges.
float ProbeAdjacentWaterWeight(int2 g0Coord, int2 maxG0Coord, out int2 outWaterOrigin, out int outWaterMat)
{
    outWaterOrigin = g0Coord;
    outWaterMat = 0;

    static const int2 kDirs[3] = { int2(0, -1), int2(-1, -1), int2(1, -1) };
    static const int  kSteps[3] = { 3, 7, 12 };

    float bestUpperDist = 1e6;
    int bestDir = -1;
    int bestLo = 0;
    int bestHi = 0;
    int2 bestHiP = g0Coord;
    int bestHiMat = 0;

    [loop]
    for (int d = 0; d < 3; d++) {
        int2 dir = kDirs[d];
        float dirLen = (d == 0) ? 1.0 : 1.41421356;
        int prevR = 0;
        [loop]
        for (int s = 0; s < 3; s++) {
            int r = kSteps[s];
            int2 pTry = clamp(g0Coord + dir * r, int2(0, 0), maxG0Coord);
            int ul, us, um;
            bool uw;
            DecodeG0Full(TileG0.Load(int3(pTry, 0)), ul, us, um, uw);
            if (IsCausticLiquidMat(ul, um)) {
                float approxDist = 0.5 * (float)(prevR + r) * dirLen;
                if (approxDist < bestUpperDist) {
                    bestUpperDist = approxDist;
                    bestDir = d;
                    bestLo = prevR;
                    bestHi = r;
                    bestHiP = pTry;
                    bestHiMat = um;
                }
                break;
            }
            prevR = r;
        }
    }

    if (bestDir < 0) {
        return 0.0;
    }

    int2 dir = kDirs[bestDir];
    float dirLen = (bestDir == 0) ? 1.0 : 1.41421356;
    int lo = bestLo;
    int hi = bestHi;
    int2 hiP = bestHiP;
    int hiMat = bestHiMat;
    [loop]
    for (int b = 0; b < 2; b++) {
        int mid = (lo + hi) >> 1;
        int2 pMid = clamp(g0Coord + dir * mid, int2(0, 0), maxG0Coord);
        int ml, ms, mm;
        bool mw;
        DecodeG0Full(TileG0.Load(int3(pMid, 0)), ml, ms, mm, mw);
        if (IsCausticLiquidMat(ml, mm)) {
            hi = mid;
            hiP = pMid;
            hiMat = mm;
        } else {
            lo = mid;
        }
    }

    outWaterOrigin = hiP;
    outWaterMat = hiMat;
    float bestDist = 0.5 * (float)(lo + hi) * dirLen;
    return smoothstep(11.5, 1.0, bestDist);
}

// Continuous water-surface probe: 8-step expanding scan + 3-step binary refinement
// yields ~1-2 px depth accuracy with zero discrete banding steps.
void ProbeWaterSurface(int2 probeOrigin, int2 maxG0Coord, out float depthPx, out float topOpen)
{
    static const int kScanY[8] = { 2, 8, 20, 38, 64, 98, 144, 224 };
    int lo = 0;
    int hi = 224;
    bool hitSurface = false;

    [loop]
    for (int i = 0; i < 8; i++) {
        int cy = kScanY[i];
        int li, si, mi;
        bool wi;
        DecodeG0Full(TileG0.Load(int3(clamp(probeOrigin + int2(0, -cy), int2(0, 0), maxG0Coord), 0)), li, si, mi, wi);
        if (!IsCausticLiquidMat(li, mi)) {
            hi = cy;
            hitSurface = true;
            break;
        }
        lo = cy;
    }

    if (!hitSurface) {
        depthPx = 224.0;
        topOpen = 1.0;
        return;
    }

    // Refine surface boundary to ~1-2 px precision
    [loop]
    for (int b = 0; b < 3; b++) {
        int mid = (lo + hi) >> 1;
        int li, si, mi;
        bool wi;
        DecodeG0Full(TileG0.Load(int3(clamp(probeOrigin + int2(0, -mid), int2(0, 0), maxG0Coord), 0)), li, si, mi, wi);
        if (IsCausticLiquidMat(li, mi)) {
            lo = mid;
        } else {
            hi = mid;
        }
    }

    depthPx = 0.5 * (float)(lo + hi);
    int al, as_, am;
    bool aw;
    DecodeG0Full(TileG0.Load(int3(clamp(probeOrigin + int2(0, -(hi + 3)), int2(0, 0), maxG0Coord), 0)), al, as_, am, aw);
    topOpen = (al == GBLAYER_SOLID || al == GBLAYER_TRANSSOLID) ? 0.0 : 1.0;
}

// Soft, organically fanning underwater crepuscular shafts (world-locked period 64 tiles).
// Two cross-refracted beam layers with gentle depth spreading avoid stiff parallel vertical bars
// even when the sun is directly overhead at noon.
float EvaluateWaterShafts(float wx, float depthTiles, float slant, float t)
{
    const float k64 = 6.28318530718 / 64.0;
    // Slight cross-refraction angles from surface wave slopes + natural solar slant
    float xA = (wx + (slant + 0.16) * depthTiles) * k64;
    float xB = (wx + (slant - 0.13) * depthTiles) * k64;

    float wA = 0.5 + 0.5 * sin(xA * 4.0 + t * 0.24 + 0.35 * sin(xA * 2.0 - t * 0.15));
    float wB = 0.5 + 0.5 * sin(xB * 5.0 - t * 0.19 + 0.30 * sin(xB * 3.0 + t * 0.12));
    float broad = 0.5 + 0.5 * sin((wx + slant * depthTiles) * k64 * 2.0 + t * 0.11);

    // Broaden and soften smoothly with depth (real water forward-scattering diffusion)
    float soften = saturate(depthTiles * 0.045);
    float sA = smoothstep(0.42 - 0.10 * soften, 0.96, wA);
    float sB = smoothstep(0.46 - 0.10 * soften, 0.96, wB);
    float combined = max(sA * 0.85, sB * 0.65) * lerp(0.55, 1.0, broad);
    return combined * lerp(1.0, 0.72, soften);
}

// Pixel-snapped (2x2 art-pixel grid = 1/8 tile) meniscus wave glint at the water/air interface.
float EvaluatePixelMeniscusGlint(float wx, float t)
{
    const float k64 = 6.28318530718 / 64.0;
    float wxPix = floor(wx * 8.0) * 0.125;
    float qx = wxPix * k64;
    float g1 = 0.5 + 0.5 * sin(qx * 13.0 + t * 1.35 + 0.75 * sin(qx * 5.0 - t * 0.60));
    float g2 = 0.5 + 0.5 * sin(qx * 23.0 - t * 1.05);
    return smoothstep(0.66, 0.95, g1 * 0.62 + g2 * 0.38);
}

// Pixel-snapped (2x2 art-pixel grid = 1/8 tile) broad, gentle caustic light patches
// projected strictly onto submerged surfaces (seabed, entities, submerged walls) — never empty water.
float EvaluatePixelCausticPatch(float2 pWorld, float t)
{
    const float k64 = 6.28318530718 / 64.0;
    float2 pPix = floor(pWorld * 8.0) * 0.125;
    float2 q = pPix * k64;
    float a = sin(q.x * 8.0 + q.y * 5.0 + t * 0.92);
    float b = sin(q.x * -11.0 + q.y * 7.0 - t * 0.74 + 0.55 * a);
    float c = sin(q.x * 6.0 - q.y * 9.0 + t * 0.60);
    float patch = saturate((a * 0.34 + b * 0.44 + c * 0.22) * 0.5 + 0.5);
    return smoothstep(0.28, 0.84, patch);
}

// Exact 3x3 (8-neighbor + center) zero-coverage test via 4-corner hardware bilinear sampling.
// For UNorm8 coverage > 0.004 (>= 2/255), any covered texel in the 3x3 block yields >= 0.25 * 2/255 = 0.00196 > 0.0005.
bool IsClearBg3x3(int2 gCoord, float2 invG0)
{
    float2 gBase = (float2)gCoord;
    float2 uv00 = gBase * invG0;
    float2 uv11 = (gBase + float2(1.0, 1.0)) * invG0;
    float2 uv10 = float2(uv11.x, uv00.y);
    float2 uv01 = float2(uv00.x, uv11.y);

    float tileCov = max(
        max(TileG0.SampleLevel(LinearSampler, uv00, 0.0).r, TileG0.SampleLevel(LinearSampler, uv11, 0.0).r),
        max(TileG0.SampleLevel(LinearSampler, uv10, 0.0).r, TileG0.SampleLevel(LinearSampler, uv01, 0.0).r));
    [branch]
    if (tileCov > 0.0005) return false;
    float entCov = max(
        max(EntityTex.SampleLevel(LinearSampler, uv00, 0.0).r, EntityTex.SampleLevel(LinearSampler, uv11, 0.0).r),
        max(EntityTex.SampleLevel(LinearSampler, uv10, 0.0).r, EntityTex.SampleLevel(LinearSampler, uv01, 0.0).r));
    return entCov <= 0.0005;
}

// Finds the nearest covered texel in the 3x3 G-buffer neighborhood around a sky pixel.
// Uses IsClearBg3x3 to halve texture fetches on open sky, falling back to the exact 3x3 loop
// only on true silhouette edges.
bool FindEdgeGbufferCandidate(
    float2 g0Pos, int2 g0Coord, int2 maxG0Coord,
    out int2 bestCoord, out float4 bestGb, out float4 bestEnt)
{
    bestCoord = g0Coord;
    bestGb = float4(0.0, 0.0, 0.0, 0.0);
    bestEnt = float4(0.0, 0.0, 0.0, 0.0);

    float2 invG0 = 1.0 / (float2(maxG0Coord) + float2(1.0, 1.0));
    if (IsClearBg3x3(g0Coord, invG0)) {
        return false;
    }

    float bestScore = 1e9;
    bool found = false;

    [loop]
    for (int dy = -1; dy <= 1; dy++) {
        [loop]
        for (int dx = -1; dx <= 1; dx++) {
            if (dx == 0 && dy == 0) continue;
            int2 nb = clamp(g0Coord + int2(dx, dy), int2(0, 0), maxG0Coord);
            float4 nbGb = TileG0.Load(int3(nb, 0));
            float4 nbEnt = EntityTex.Load(int3(nb, 0));
            int nbLayer = DecodeG0Layer(nbGb);
            bool hasEnt = nbEnt.r > 0.004;
            bool hasTile = nbGb.r > 0.004 && nbLayer >= GBLAYER_WALL;
            if (!hasEnt && !hasTile) continue;

            float2 d = (float2(nb) + float2(0.5, 0.5)) - g0Pos;
            bool isFg = hasEnt || !IsBackgroundLayer(nbLayer);
            // Slightly prefer foreground layers / entities over background walls on exact ties.
            float score = dot(d, d) - (isFg ? 0.25 : 0.0);
            if (score < bestScore) {
                bestScore = score;
                bestCoord = nb;
                bestGb = nbGb;
                bestEnt = nbEnt;
                found = true;
            }
        }
    }
    return found;
}

// Estimates whether a missed G-buffer boundary pixel in ScreenIn belongs to foreground/wall
// albedo, true sky/parallax, or a bilinearly blended mixture of both.
void EvaluateEdgeForegroundBlend(
    uint2 px, float2 g0Pos, int2 maxG0Coord,
    float3 baseAlbedo, float3 openSky, float3 airUnion, float worldY,
    out float fgWeight, out float3 skyRefAlbedo, out float3 fgRefAlbedo)
{
    fgWeight = 0.0;
    skyRefAlbedo = baseAlbedo;
    fgRefAlbedo = baseAlbedo;

    float g0Step = R_TileScale * 16.0;
    float2 invG0 = 1.0 / (float2(maxG0Coord) + float2(1.0, 1.0));
    int outerPx = max(2, (int)ceil(1.999 / max(g0Step, 0.25)));
    int2 maxPx = int2((int)R_RtW - 1, (int)R_RtH - 1);

    float dFgSq = 1e18;
    float dBgSq = 1e18;
    float3 fgCol = baseAlbedo;
    float3 bgCol = baseAlbedo;
    bool hasFg = false;
    bool hasBg = false;

    [loop]
    for (int dy = -2; dy <= 2; dy++) {
        int oy = (dy == -2) ? -outerPx : ((dy == 2) ? outerPx : dy);
        [loop]
        for (int dx = -2; dx <= 2; dx++) {
            if (dx == 0 && dy == 0) continue;
            int ox = (dx == -2) ? -outerPx : ((dx == 2) ? outerPx : dx);
            int2 ns = clamp(int2(px) + int2(ox, oy), int2(0, 0), maxPx);
            float4 na = LoadAlbedo((uint2)ns);
            if (na.a < 0.004) continue;
            float3 nCol = saturate(na.rgb / max(na.a, 1.0 / 255.0));
            float3 diff = nCol - baseAlbedo;
            float dSq = dot(diff, diff);
            bool wantFg = !hasFg || dSq < dFgSq;
            bool wantBg = !hasBg || dSq < dBgSq;
            if (!wantFg && !wantBg) continue;

            int2 ng = clamp((int2)floor(g0Pos + float2((float)ox, (float)oy) * g0Step),
                int2(0, 0), maxG0Coord);
            bool nDirect = (EntityTex.Load(int3(ng, 0)).r > 0.004)
                        || (TileG0.Load(int3(ng, 0)).r > 0.004);

            if (nDirect) {
                if (wantFg) {
                    dFgSq = dSq;
                    fgCol = nCol;
                    hasFg = true;
                }
            } else {
                if (!wantBg) continue;
                // Only treat neighbors whose full 3x3 G-buffer neighborhood (including diagonals)
                // is empty as clean background references, so a missed 1px diagonal foliage corner
                // can never poison bgCol with foreground albedo.
                if (IsClearBg3x3(ng, invG0)) {
                    dBgSq = dSq;
                    bgCol = nCol;
                    hasBg = true;
                }
            }
        }
    }

    float dFg = hasFg ? sqrt(dFgSq) : 1e9;
    float dBg = hasBg ? sqrt(dBgSq) : 1e9;

    if (hasFg && hasBg) {
        float3 seg = fgCol - bgCol;
        float segLenSq = dot(seg, seg);
        float segLen = sqrt(segLenSq);
        if (segLen > 0.06) {
            float t = saturate(dot(baseAlbedo - bgCol, seg) / max(segLenSq, 1e-5));
            float perp = length((baseAlbedo - bgCol) - t * seg);
            if (perp < 0.08) {
                fgWeight = t;
                skyRefAlbedo = bgCol;
                fgRefAlbedo = fgCol;
            } else if (dFg + 0.015 < dBg && dFg < 0.14) {
                fgWeight = 1.0;
            }
        }
    } else if (hasFg && !hasBg && dFg < 0.12) {
        fgWeight = 1.0;
    }

    // Dark-scene safeguard: in nighttime surface or dark caverns, foreground sprites carry full
    // daytime unlit albedo while true sky/background is already dark. Any outlier pixel on the
    // boundary much brighter than its surrounding clear sky/cave background is unlit foreground.
    float surfBlend = smoothstep(R_SkyLine - 1.0, R_SkyLine, worldY);
    float hellBlend = 1.0 - smoothstep(R_HellLine, R_HellLine + 8.0, worldY);
    float openBgBlend = max(surfBlend, hellBlend);
    float sunLum = dot(max(float3(R_SunR, R_SunG, R_SunB), float3(0.0, 0.0, 0.0)), LUM) * surfBlend
                 + dot(max(float3(R_HellR, R_HellG, R_HellB), float3(0.0, 0.0, 0.0)), LUM) * hellBlend;
    bool lowAmbientScene = (sunLum < 0.25) || (openBgBlend < 0.5 && dot(airUnion, LUM) < 0.12);
    [branch]
    if (lowAmbientScene) {
        float curLum = dot(pow(max(baseAlbedo, float3(0.0, 0.0, 0.0)), float3(2.2, 2.2, 2.2)), LUM);
        if (hasBg) {
            float bgLum = dot(pow(max(bgCol, float3(0.0, 0.0, 0.0)), float3(2.2, 2.2, 2.2)), LUM);
            if (dBg > 0.08 && curLum > bgLum * 2.0 + 0.005) {
                fgWeight = 1.0;
                fgRefAlbedo = baseAlbedo;
            }
        } else if (curLum > max(dot(openSky, LUM) * openBgBlend, 0.01) * 1.5) {
            fgWeight = 1.0;
            fgRefAlbedo = baseAlbedo;
        }
    }
}

// Symmetric counterpart to EvaluateEdgeForegroundBlend for zoomed/rotated 1px foliage silhouettes:
// when 1:1 Dynamic TileG0 covers a rotated edge texel whose zoomed ScreenIn sub-pixel actually
// landed on pure sky, detect the exact sky-color match and return it to the sky branch so it is
// not relit as sunlit foreground foliage.
bool IsOvercoveredSkyEdge(uint2 px, float2 g0Pos, int2 maxG0Coord, float3 baseAlbedo, float worldY)
{
    float g0Step = R_TileScale * 16.0;
    float2 invG0 = 1.0 / (float2(maxG0Coord) + float2(1.0, 1.0));
    int outerPx = max(2, (int)ceil(1.999 / max(g0Step, 0.25)));
    int2 maxPx = int2((int)R_RtW - 1, (int)R_RtH - 1);

    float surfBlend = smoothstep(R_SkyLine - 1.0, R_SkyLine, worldY);
    float hellBlend = 1.0 - smoothstep(R_HellLine, R_HellLine + 8.0, worldY);
    float sunLum = dot(max(float3(R_SunR, R_SunG, R_SunB), float3(0.0, 0.0, 0.0)), LUM) * surfBlend
                 + dot(max(float3(R_HellR, R_HellG, R_HellB), float3(0.0, 0.0, 0.0)), LUM) * hellBlend;
    bool lowAmbientScene = (sunLum < 0.25);

    float dFgSq = 1e18;
    float dBgSq = 1e18;
    float minBgSrgbLum = 1e9;
    float3 minBgCol = baseAlbedo;
    bool hasFg = false;
    bool hasBg = false;

    [loop]
    for (int dy = -2; dy <= 2; dy++) {
        int oy = (dy == -2) ? -outerPx : ((dy == 2) ? outerPx : dy);
        [loop]
        for (int dx = -2; dx <= 2; dx++) {
            if (dx == 0 && dy == 0) continue;
            int ox = (dx == -2) ? -outerPx : ((dx == 2) ? outerPx : dx);
            int2 ns = clamp(int2(px) + int2(ox, oy), int2(0, 0), maxPx);
            float4 na = LoadAlbedo((uint2)ns);
            if (na.a < 0.004) continue;
            float3 nCol = saturate(na.rgb / max(na.a, 1.0 / 255.0));
            float3 diff = nCol - baseAlbedo;
            float dSq = dot(diff, diff);
            float nLum = dot(nCol, LUM);
            bool wantFg = !hasFg || dSq < dFgSq;
            bool wantBg = !hasBg || dSq < dBgSq || (lowAmbientScene && nLum < minBgSrgbLum);
            if (!wantFg && !wantBg) continue;

            int2 ng = clamp((int2)floor(g0Pos + float2((float)ox, (float)oy) * g0Step),
                int2(0, 0), maxG0Coord);
            float cSelf = TileG0.Load(int3(ng, 0)).r;
            bool eSelf = EntityTex.Load(int3(ng, 0)).r > 0.004;

            if (!eSelf && cSelf <= 0.004) {
                if (!wantBg) continue;
                if (IsClearBg3x3(ng, invG0)) {
                    if (!hasBg || dSq < dBgSq) {
                        dBgSq = dSq;
                    }
                    if (nLum < minBgSrgbLum) {
                        minBgSrgbLum = nLum;
                        minBgCol = nCol;
                    }
                    hasBg = true;
                }
            } else if (cSelf > 0.45) {
                if (!wantFg) continue;
                bool solidFg =
                    (TileG0.Load(int3(clamp(ng + int2(-1,  0), int2(0, 0), maxG0Coord), 0)).r > 0.45) &&
                    (TileG0.Load(int3(clamp(ng + int2( 1,  0), int2(0, 0), maxG0Coord), 0)).r > 0.45) &&
                    (TileG0.Load(int3(clamp(ng + int2( 0, -1), int2(0, 0), maxG0Coord), 0)).r > 0.45) &&
                    (TileG0.Load(int3(clamp(ng + int2( 0,  1), int2(0, 0), maxG0Coord), 0)).r > 0.45);
                if (solidFg) {
                    dFgSq = dSq;
                    hasFg = true;
                }
            }
        }
    }

    if (!hasBg || !hasFg || (dBgSq >= 0.032 * 0.032)) {
        return false;
    }
    float dBg = sqrt(dBgSq);
    float dFg = sqrt(dFgSq);
    if (dFg <= dBg * 3.0 + 0.08) {
        return false;
    }

    // Dark-scene safeguard: in nighttime/low-ambient scenes, true sky is dark while unlit
    // foreground foliage carries bright daytime albedo. Never downgrade a bright covered
    // foreground texel to sky if it stands far above the darkest clean sky reference.
    [branch]
    if (lowAmbientScene) {
        float curLum = dot(pow(max(baseAlbedo, float3(0.0, 0.0, 0.0)), float3(2.2, 2.2, 2.2)), LUM);
        float minBgLum = dot(pow(max(minBgCol, float3(0.0, 0.0, 0.0)), float3(2.2, 2.2, 2.2)), LUM);
        if (curLum > minBgLum * 2.0 + 0.005) {
            return false;
        }
    }
    return true;
}

#if RELIGHT_PS
float4 PSMain(float4 svPos : SV_Position) : SV_Target0
{
    uint2 id = (uint2)svPos.xy;
#else
[numthreads(8, 8, 1)]
void main(uint3 tid : SV_DispatchThreadID)
{
    uint2 id = tid.xy;
    if (id.x >= (uint)R_RtW || id.y >= (uint)R_RtH) return;
#endif

    float4 albedo = float4(0.0, 0.0, 0.0, 0.0);
#if RELIGHT_PROD
    const bool isNormalRelight = true;
#else
    bool isNormalRelight = (R_Dbg < 0.5);
#endif
    if (isNormalRelight) {
        albedo = LoadAlbedo(id.xy);
        if (albedo.a < 0.004) {
            EMIT_PX(id.xy, albedo.rgb, albedo.a);
        }
    }

    // RT pixel -> grid coords (RT row 0 is the top of the screen; the grid is y-up)
    float2 world = float2(R_RtMinGX, R_RtTopGY) + float2((float)id.x, -(float)id.y) * R_TileScale;
    int2 maxTile = int2((int)R_GridW - 1, (int)R_GridH - 1);
    int2 tc = clamp((int2)floor(world), int2(0, 0), maxTile);
    float2 subTile = frac(world);

    // BlockLight & CornerLight live on a world-16px-aligned grid ((R_GridW+1) x (R_GridH+1)).
    float2 blWorld = clamp(world + float2(R_BlOffX, R_BlOffY),
        float2(0.0, 0.0), float2(R_GridW + 0.9999, R_GridH + 0.9999));
    int2 maxBlTile = int2((int)R_GridW, (int)R_GridH);
    int2 blTc = clamp((int2)floor(blWorld), int2(0, 0), maxBlTile);
    float2 blSubTile = frac(blWorld);

    // ---- deferred G-buffer (same GI-domain pixel grid as this pass) -------------
    int2 maxG0Coord = int2((int)R_GridW * 16 - 1, (int)R_GridH * 16 - 1);
    float2 g0Pos = float2(world.x * 16.0, (R_GridH - world.y) * 16.0);
    int2 g0Coord = clamp((int2)floor(g0Pos), int2(0, 0), maxG0Coord);
    float4 gb = TileG0.Load(int3(g0Coord, 0));
    int gbLayer, gbShape, gbMaterial;
    bool gbHasWall;
    DecodeG0Full(gb, gbLayer, gbShape, gbMaterial, gbHasWall);
    float emitStrength = saturate(gb.a);

    bool texelCovered = gb.r > 0.004;
    bool texelOccupied = gb.r > 0.45;
    float4 entGb = EntityTex.Load(int3(g0Coord, 0));
    bool isEntity = entGb.r > 0.004;

    float2 giUV = (world - float2(R_GiRectX, R_GiRectY)) /
        float2(max(1.0, R_GiRectW), max(1.0, R_GiRectH));
    float2 guv = clamp(giUV, float2(0.002, 0.002), float2(0.998, 0.998));

    // ---- albedo (normal relight already loaded it at the top early-out) --------
#if !RELIGHT_PROD
    if (!isNormalRelight) {
        albedo = LoadAlbedo(id.xy);
    }
#endif
    float invA = 1.0 / max(albedo.a, 1.0 / 255.0);
    float3 baseAlbedo = saturate(albedo.rgb * invA);

    float surfaceFactor = smoothstep(R_SkyLine - 1.0, R_SkyLine, world.y);
    float hellFactor = 1.0 - smoothstep(R_HellLine, R_HellLine + 8.0, world.y);
    float openBgFactor = max(surfaceFactor, hellFactor);
    float isolateBg = 0.0;
    if (R_FilterBgLocalGi > 1.5) {
        isolateBg = 1.0;
    } else if (R_FilterBgLocalGi > 0.5) {
        isolateBg = openBgFactor;
    }

#if RELIGHT_HDR == 1
    const bool hdrOut = true;
#elif RELIGHT_HDR == 0
    const bool hdrOut = false;
#else
    bool hdrOut = (R_LinearHdrOut > 0.5) && isNormalRelight;
#endif
    bool weatherOn = (R_WeatherActive > 0.5) && isNormalRelight;
    bool bgWeatherOn = (R_BgWeatherActive > 0.5) && isNormalRelight;

    // ---- Sub-pixel rotated foliage over-coverage guard (GBLAYER_NONSOLID bordering sky) ----
    bool overcoveredSky = false;
    [branch]
    if (gbLayer == GBLAYER_NONSOLID && !isEntity && isNormalRelight && openBgFactor > 0.5) {
        bool touchesSky =
            (TileG0.Load(int3(clamp(g0Coord + int2(-1,  0), int2(0, 0), maxG0Coord), 0)).r <= 0.004) ||
            (TileG0.Load(int3(clamp(g0Coord + int2( 1,  0), int2(0, 0), maxG0Coord), 0)).r <= 0.004) ||
            (TileG0.Load(int3(clamp(g0Coord + int2( 0, -1), int2(0, 0), maxG0Coord), 0)).r <= 0.004) ||
            (TileG0.Load(int3(clamp(g0Coord + int2( 0,  1), int2(0, 0), maxG0Coord), 0)).r <= 0.004);
        if (touchesSky && IsOvercoveredSkyEdge(id.xy, g0Pos, maxG0Coord, baseAlbedo, world.y)) {
            gbLayer = GBLAYER_SKY;
            texelCovered = false;
            texelOccupied = false;
            overcoveredSky = true;
        }
    }

    // ---- Zero-loss isolated pure-sky early-out (BEFORE CornerLight + 5-tap Catmull-Rom + DynamicLight) ----
    // Uses IsClearBg3x3 (4 bilinear taps) instead of caching full FindEdgeGbufferCandidate outputs across
    // the middle of the shader (which pinned 12 scalar VGPRs for <0.5% silhouette edge pixels).
    [branch]
    if (gbLayer == GBLAYER_SKY && !isEntity && isNormalRelight && isolateBg > 0.999) {
        bool blockedByWeather = false;
        [branch]
        if (weatherOn) {
            float4 tw = LoadWeather(id.xy);
            blockedByWeather = (tw.a > 0.002) || (max(tw.r, max(tw.g, tw.b)) > 0.002);
        }
        [branch]
        if (!blockedByWeather && bgWeatherOn) {
            float4 tbw = LoadBgWeather(id.xy);
            blockedByWeather = (tbw.a > 0.002) || (max(tbw.r, max(tbw.g, tbw.b)) > 0.002);
        }
        if (!blockedByWeather) {
            float2 invG0Early = 1.0 / (float2(maxG0Coord) + float2(1.0, 1.0));
            if (overcoveredSky || IsClearBg3x3(g0Coord, invG0Early)) {
                float3 skyBloom = (R_Bloom > 0.001)
                    ? BloomTex.SampleLevel(LinearSampler, guv, 0.0).rgb * R_Bloom
                    : float3(0.0, 0.0, 0.0);
                float3 isolatedOut = hdrOut
                    ? (pow(max(baseAlbedo, float3(0.0, 0.0, 0.0)), float3(2.2, 2.2, 2.2)) + skyBloom * 0.22)
                    : saturate(baseAlbedo + skyBloom * 0.22 * (1.0 - 0.70 * baseAlbedo));
                EMIT_PX(id.xy, isolatedOut, albedo.a);
            }
        }
    }

    // ---- light sources (seam-free symmetric dual-grid interpolation) ------------
    // Note: tc is y-up; c00 is bottom-left (subTile = (0,0)), c11 is top-right (subTile = (1,1)).
    // Lightly blended Hermite-linear parameter avoids zero-derivative Mach banding at 16x16 borders.
    // Standard pixels use 1 hardware bilinear sample over the FP16 LUT; 4 individual corners are
    // loaded only when specular/normal debug explicitly needs finite-difference light gradients.
    float2 u = lerp(blSubTile, smoothstep(float2(0.0, 0.0), float2(1.0, 1.0), blSubTile), 0.20);
#if !RELIGHT_PROD
    bool needCornerGrad = (R_Dbg > 8.5 && R_Dbg < 9.5);
    float3 c00 = float3(0.0, 0.0, 0.0), c10 = float3(0.0, 0.0, 0.0), c01 = float3(0.0, 0.0, 0.0), c11 = float3(0.0, 0.0, 0.0);
#endif
    float3 cornerLight = float3(0.0, 0.0, 0.0);
    // Water-proximity gate for the caustic seabed scan below. ONLY the dual-grid corner LUT
    // carries this flag (corner alpha = max of the four WaterTileTex taps); the inline
    // evalDualCornerLight() fallback used when there is no LUT cannot produce it. Default
    // false on purpose: with BlockLight disabled (R_CornerW < 1.0) there is no cheap
    // prefilter, and the old `true` made EVERY solid pixel of every frame run the 12-step
    // ProbeAdjacentWaterWeight() scan (P1-1 Prod full-screen water sweep) for no caustics.
    bool tileNearWater = false;
    [branch]
    if (R_CornerW >= 1.0) {
#if !RELIGHT_PROD
        if (needCornerGrad) {
            int2 maxCorner = int2((int)R_CornerW - 1, (int)R_CornerH - 1);
            c00 = CornerLightTex.Load(int3(clamp(blTc + int2(0, 0), int2(0, 0), maxCorner), 0)).rgb;
            c10 = CornerLightTex.Load(int3(clamp(blTc + int2(1, 0), int2(0, 0), maxCorner), 0)).rgb;
            c01 = CornerLightTex.Load(int3(clamp(blTc + int2(0, 1), int2(0, 0), maxCorner), 0)).rgb;
            c11 = CornerLightTex.Load(int3(clamp(blTc + int2(1, 1), int2(0, 0), maxCorner), 0)).rgb;
            cornerLight = lerp(lerp(c00, c10, u.x), lerp(c01, c11, u.x), u.y);
        } else
#endif
        {
            float2 cornerDim = float2(R_CornerW, R_CornerH);
            float2 cornerCoord = clamp((float2)blTc + u, float2(0.0, 0.0), cornerDim - float2(1.0, 1.0));
            float4 cornerSample = CornerLightTex.SampleLevel(LinearSampler, (cornerCoord + float2(0.5, 0.5)) / cornerDim, 0.0);
            cornerLight = cornerSample.rgb;
            tileNearWater = (cornerSample.a > 0.001);
        }
    }
#if !RELIGHT_PROD
    else {
        float3 i00 = evalDualCornerLight(blTc + int2(0, 0), maxBlTile);
        float3 i10 = evalDualCornerLight(blTc + int2(1, 0), maxBlTile);
        float3 i01 = evalDualCornerLight(blTc + int2(0, 1), maxBlTile);
        float3 i11 = evalDualCornerLight(blTc + int2(1, 1), maxBlTile);
        c00 = i00; c10 = i10; c01 = i01; c11 = i11;
        cornerLight = lerp(lerp(i00, i10, u.x), lerp(i01, i11, u.x), u.y);
    }
#endif

    // Deep-core solid pre-check: buried solid pixels (>= 3 GI px from any air) sit strictly
    // inside uniform deep-core terrain, so they skip 5-tap Catmull-Rom (1-tap bilinear is
    // equivalent) and 4-tap rim occlusion checks (outerExposure is identically 0).
    bool preSolidDeep = (gbLayer == GBLAYER_SOLID && !isEntity && texelOccupied && isNormalRelight);
    float preDeepCoreFactor = preSolidDeep ? EvaluateSolidDeepCore(false, true, GBLAYER_SOLID, giUV) : 0.0;

    // Cascade 0, SDF & zero-lag DynamicLight sampled directly (both in 1.0 Td reference units)
    // Note: EvaluateSolidDeepCore maps deep-core sdfVal (-(100+sigma)) to [0.976..1.0] and non-deep-core
    // to 0.0, so 0.5 cleanly separates buried deep-core terrain (typical stone/dirt = 0.985 < 0.99!).
    float3 dynDirect = DynamicLightTex.SampleLevel(LinearSampler, guv, 0.0).rgb;
    float3 cas0Raw;
    [branch]
    if (R_SubpixelEmitFilter > 0.5 && preDeepCoreFactor < 0.5) {
        cas0Raw = SampleCascade0CatmullRom(guv);
    } else {
        cas0Raw = Cascade0Tex.SampleLevel(LinearSampler, guv, 0.0).rgb;
    }
    float3 cascade = max(cas0Raw, dynDirect);

    // ============================================================================
    // Shared open-sky reference & local non-sky emitter irradiance across all layers.
    //   Computing this uniformly before layer branching eliminates any step-edge ("gate")
    //   between open air (gbLayer == 0), background walls (gbLayer == 1), and blocks (gbLayer >= 2).
    // ============================================================================
    float3 cornerScaled = cornerLight * max(0.0, R_BlGain);
    float3 airUnion = max(cascade, cornerScaled * (saturate(R_BlAirWallMask) * 0.92));

    float3 openSurf = max(float3(R_SunR, R_SunG, R_SunB) * SKY_HEMISPHERE_FACTOR, float3(0.003, 0.003, 0.004));
    float3 openHell = max(float3(R_HellR, R_HellG, R_HellB), float3(0.003, 0.003, 0.004));
    float3 openSky = lerp(openSurf, openHell, hellFactor);

    // ============================================================================
    // Branch A - sky, surface parallax backgrounds, and underground unwalled caves.
    //   Evaluated BEFORE ScatterMip/SSS so pure surface sky pixels skip all three
    //   ScatterMip fetches and the SSS/MaterialLut work.
    // ============================================================================
    bool edgeAdopted = false;
    float edgeFgWeight = 0.0;
    float3 edgeSkyRefAlbedo = baseAlbedo;
    float3 edgeFgRefAlbedo = baseAlbedo;
    float3 edgeSkyOut = baseAlbedo;

    [branch]
    if (gbLayer == GBLAYER_SKY && !isEntity && isNormalRelight) {
        int2 nbrCoord = g0Coord;
        float4 nbrGb = gb;
        float4 nbrEnt = entGb;
        bool hasEdgeCand = (!overcoveredSky)
            && FindEdgeGbufferCandidate(g0Pos, g0Coord, maxG0Coord, nbrCoord, nbrGb, nbrEnt);
        [branch]
        if (hasEdgeCand) {
            EvaluateEdgeForegroundBlend(id.xy, g0Pos, maxG0Coord, baseAlbedo, openSky, airUnion,
                world.y, edgeFgWeight, edgeSkyRefAlbedo, edgeFgRefAlbedo);
        }

        if (edgeFgWeight < 0.999) {
            float3 skyEvalAlbedo = (edgeFgWeight > 0.02) ? edgeSkyRefAlbedo : baseAlbedo;
            float3 skyBloom = (R_Bloom > 0.001)
                ? BloomTex.SampleLevel(LinearSampler, guv, 0.0).rgb * R_Bloom
                : float3(0.0, 0.0, 0.0);
            float3 isolatedOut = hdrOut
                ? (pow(max(skyEvalAlbedo, float3(0.0, 0.0, 0.0)), float3(2.2, 2.2, 2.2)) + skyBloom * 0.22)
                : saturate(skyEvalAlbedo + skyBloom * 0.22 * (1.0 - 0.70 * skyEvalAlbedo));
            edgeSkyOut = isolatedOut;
            [branch]
            if (isolateBg <= 0.999) {
                float3 surfOut = isolatedOut;
                [branch]
                if (openBgFactor > 0.001) {
                    float lumaOpenA = dot(openSky, LUM);
                    float lumaGiA = dot(airUnion, LUM);
                    float skyShadowA = saturate(lumaGiA / max(lumaOpenA, 0.001));
                    float skyPenumbra = lerp(1.0, skyShadowA, 0.85);
                    float3 giChroma = airUnion / max(lumaGiA, 0.001);
                    float3 openChroma = openSky / max(lumaOpenA, 0.001);
                    float3 penumbraTint = clamp(giChroma / max(openChroma, float3(0.05, 0.05, 0.05)), 0.72, 1.32);
                    float penumbraMask = 4.0 * skyShadowA * (1.0 - skyShadowA);
                    float3 skyPenumbraRgb = skyPenumbra * lerp(float3(1.0, 1.0, 1.0), penumbraTint, penumbraMask * 0.65);

                    float3 surfLocalIrr = max(float3(0.0, 0.0, 0.0), airUnion - openSky * skyShadowA * 1.04) * R_LightScale;
                    float3 surfBase = saturate(skyEvalAlbedo * (skyPenumbraRgb + surfLocalIrr) + surfLocalIrr * 0.045);
                    float3 surfSrgb = saturate(surfBase);
                    surfOut = hdrOut
                        ? (pow(max(surfSrgb, float3(0.0, 0.0, 0.0)), float3(2.2, 2.2, 2.2)) + skyBloom * 0.22)
                        : saturate(surfSrgb + skyBloom * 0.22 * (1.0 - 0.70 * surfSrgb));
                }

                // Underground cavern background (R_HellLine < world.y < R_SkyLine): vanilla DrawBackground()
                // draws unlit background * 0.9 * local tile light with zero time-of-day coupling.
                // Shade in linear space matching Branch B (GBLAYER_WALL) so walls and unwalled
                // cave backgrounds stay seamless and time-independent.
                float3 ugOut = isolatedOut;
                [branch]
                if (openBgFactor < 0.999) {
                    float hasExtA = clamp(R_BlockExtinction * 8.0, 0.0, 1.0);
                    float3 blockAmbA = float3(R_AmbientR, R_AmbientG, R_AmbientB) * (0.85 * (1.0 - hasExtA));
                    float3 ugAlbLin = pow(max(skyEvalAlbedo, float3(0.0, 0.0, 0.0)), float3(2.2, 2.2, 2.2));
                    float ugAlbLuma = max(dot(ugAlbLin, LUM), 0.012);
                    float3 ugSurfAlb = lerp(ugAlbLin, max(ugAlbLin, float3(ugAlbLuma, ugAlbLuma, ugAlbLuma)), 0.06);
                    float3 ugSheenTint = lerp(ugAlbLin, float3(ugAlbLuma, ugAlbLuma, ugAlbLuma), 0.25);
                    float3 ugLight = (R_ConservativeFusion > 0.5)
                        ? max(airUnion, blockAmbA)
                        : (cascade + cornerScaled * (saturate(R_BlAirWallMask) * 0.85) + blockAmbA);
                    float3 ugLin = ugSurfAlb * (ugLight * R_LightScale) + airUnion * ugSheenTint * (0.045 * R_LightScale);
                    float3 ugBloom = (R_Bloom > 0.001)
                        ? (extractSoftKneeHdrBloom(ugLin, 0.92, 0.42) * 0.28 * R_Bloom + skyBloom)
                        : float3(0.0, 0.0, 0.0);
                    ugLin += ugBloom;

                    if (hdrOut) {
                        ugOut = max(ugLin * R_Exposure, float3(0.0, 0.0, 0.0));
                    } else {
                        ugOut = pow(saturate(tonemap(ugLin * R_Exposure, R_ToneMap)), float3(1.0 / 2.2, 1.0 / 2.2, 1.0 / 2.2));
                    }
                }

                float3 unisolatedOut = lerp(ugOut, surfOut, openBgFactor);
                edgeSkyOut = lerp(unisolatedOut, isolatedOut, isolateBg);
            }
        }

        if (edgeFgWeight <= 0.001) {
            [branch]
            if (weatherOn || bgWeatherOn) {
                float4 wPx = weatherOn ? LoadWeather(id.xy) : float4(0.0, 0.0, 0.0, 0.0);
                float4 bgWPx = bgWeatherOn ? LoadBgWeather(id.xy) : float4(0.0, 0.0, 0.0, 0.0);
                bool hasW = weatherOn && ((wPx.a > 0.002) || (max(wPx.r, max(wPx.g, wPx.b)) > 0.002));
                bool hasBgW = bgWeatherOn && ((bgWPx.a > 0.002) || (max(bgWPx.r, max(bgWPx.g, bgWPx.b)) > 0.002));
                if (hasBgW || hasW) {
                    float3 sm1 = ScatterMip1.SampleLevel(LinearSampler, guv, 0.0).rgb;
                    float3 sm2 = ScatterMip2.SampleLevel(LinearSampler, guv, 0.0).rgb;
                    float3 sm3 = ScatterMip3.SampleLevel(LinearSampler, guv, 0.0).rgb;
                    float3 skyScattered = sm1 * 0.52 + sm2 * 0.32 + sm3 * 0.16;
                    float3 pIrr = EvaluateParticleIrradiance(airUnion, dynDirect, skyScattered, guv);
                    if (hdrOut) {
                        edgeSkyOut = ApplyWeatherLayers(edgeSkyOut, hasBgW, bgWPx, hasW, wPx, pIrr);
                    } else {
                        float3 skyLin = pow(max(edgeSkyOut, float3(0.0, 0.0, 0.0)), float3(2.2, 2.2, 2.2));
                        float3 blended = ApplyWeatherLayers(skyLin, hasBgW, bgWPx, hasW, wPx, pIrr);
                        edgeSkyOut = pow(saturate(SoftHighlightRoll(blended, 0.98, 1.15, 0.25)), float3(1.0 / 2.2, 1.0 / 2.2, 1.0 / 2.2));
                    }
                }
            }
            EMIT_PX(id.xy, edgeSkyOut, albedo.a);
        }

        edgeAdopted = true;
        g0Coord = nbrCoord;
        gb = nbrGb;
        entGb = nbrEnt;
        DecodeG0Full(gb, gbLayer, gbShape, gbMaterial, gbHasWall);
        emitStrength = saturate(gb.a);
        texelCovered = gb.r > 0.004;
        texelOccupied = gb.r > 0.45;
        isEntity = entGb.r > 0.004;
    }

    float hasExtinction = clamp(R_BlockExtinction * 8.0, 0.0, 1.0);
    float3 blockAmbient = float3(R_AmbientR, R_AmbientG, R_AmbientB) * (0.85 * (1.0 - hasExtinction));
    float lumaOpen = dot(openSky, LUM);
    float lumaGi = dot(airUnion, LUM);
    float skyShadow = saturate(lumaGi / max(lumaOpen, 0.001));
    float3 localIrr = max(float3(0.0, 0.0, 0.0), airUnion - openSky * (skyShadow * 1.04 * openBgFactor));

    // The three scatter mips are sampled ONCE here and shared by the scattered field,
    // SSS band-pass residual, additive field, and weather particle irradiance.
    float3 mip1 = ScatterMip1.SampleLevel(LinearSampler, guv, 0.0).rgb;
    float3 mip2 = ScatterMip2.SampleLevel(LinearSampler, guv, 0.0).rgb;
    float3 mip3 = ScatterMip3.SampleLevel(LinearSampler, guv, 0.0).rgb;
    float3 scattered = mip1 * 0.52 + mip2 * 0.32 + mip3 * 0.16;

    // ============================================================================
    // SSS as an ADDITIVE band-pass layer.
    // ============================================================================
    static const float SSS_GAIN       = 1.5;   // ceiling on the additive residual
    static const float SSS_MAT_DEPTH  = 0.6;   // 1/tile: how fast a material damps the layer
    float  sssR01      = saturate(R_ScatterWeight * 0.5);   // 0 at weight 0, 1 at weight 2
    float  sssGain     = saturate(R_ScatterWeight) * SSS_GAIN;
    float3 sssNarrow   = mip1;
    float3 sssOuter    = lerp(mip2, mip3, sssR01);
    // Canonical sigma & emitScale from the material table (shared with deep-core Beer-Lambert and self-glow below).
    float  sssSigma     = 0.0;
    float  matEmitScale = 1.0;
    if (!isEntity && (!IsBackgroundLayer(gbLayer) || emitStrength > 0.004)) {
        float4 matRow1 = MaterialLut.Load(int3(gbMaterial, MATLUT_ROW_OPTICS, 0));
        if (!IsBackgroundLayer(gbLayer)) {
            sssSigma = max(0.0, matRow1.a);
        }
        matEmitScale = max(0.0, matRow1.r);
    }
    float  sssTransmit = exp(-sssSigma * SSS_MAT_DEPTH);
    float3 sssLayer    = max(float3(0.0, 0.0, 0.0), sssOuter - sssNarrow) * (sssGain * sssTransmit);

    // ---- debug views -----------------------------------------------------------
#if !RELIGHT_PROD
    [branch]
    if (R_Dbg >= 0.5) {
    if (R_Dbg < 1.5) { // 1: GI radiance
        float dbgCore = EvaluateSolidDeepCore(isEntity, texelCovered, gbLayer, giUV);
        float3 dbgCorner = cornerScaled * ComputeBlockLightMask(gbLayer, isEntity, dbgCore);
        EMIT_PX(id.xy, pow(saturate(tonemap(max(cascade, dbgCorner), R_ToneMap)), 1.0 / 2.2), 1.0);
    }
    if (R_Dbg < 2.5) { // 2: unlit albedo (what Relight actually receives)
        EMIT_PX(id.xy, baseAlbedo, albedo.a);
    }
    if (R_Dbg < 3.5) { // 3: block light
        EMIT_PX(id.xy, saturate(BlockLightTex.Load(int3(blTc, 0)).rgb * R_LightScale), 1.0);
    }
    if (R_Dbg < 4.5) { // 4: scattered GI
        EMIT_PX(id.xy, saturate(scattered * R_LightScale), 1.0);
    }
    if (R_Dbg < 5.5) { // 5: coverage
        EMIT_PX(id.xy, float3(gb.r, gb.r, gb.r), 1.0);
    }
    if (R_Dbg < 6.5) { // 6: material id
        EMIT_PX(id.xy, float3((float)gbMaterial / 255.0, (float)gbMaterial / 255.0, 0.0), 1.0);
    }
    if (R_Dbg < 7.5) { // 7: layer tag (coverage-weighted)
        float3 skyBg = float3(0.04, 0.04, 0.06);
        float3 lc = skyBg;                                                  // 0: sky / empty
        if (gbLayer == GBLAYER_WALL)            lc = float3(0.20, 0.50, 1.00); // 1: wall (bright blue)
        else if (gbLayer == GBLAYER_NONSOLID)   lc = float3(0.20, 0.95, 0.40); // 2: non solid / deco / trees (green)
        else if (gbLayer == GBLAYER_SOLID)      lc = float3(1.00, 0.90, 0.20); // 3: solid block (yellow)
        else if (gbLayer == GBLAYER_LIQUID)     lc = float3(0.15, 0.85, 1.00); // 4: water / liquid (cyan)
        else if (gbLayer == GBLAYER_TRANSSOLID) lc = float3(0.75, 0.45, 1.00); // 5: translucent solid (violet)
        else if (gbLayer == GBLAYER_ACTUATED)   lc = float3(0.20, 0.85, 0.72); // 6: actuated solid (teal)
        float3 outTag = (gbLayer == GBLAYER_SKY) ? skyBg : lerp(skyBg, lc, saturate(gb.r));
        if (isEntity) {
            outTag = lerp(outTag, float3(1.00, 0.55, 0.15), saturate(entGb.r)); // entity overlay (orange)
        }
        EMIT_PX(id.xy, outTag, 1.0);
    }
    if (R_Dbg < 8.5) { // 8: material absorption (heatmap 0..2.0)
        float absorptionDbg = (isEntity || IsBackgroundLayer(gbLayer)) ? 0.0 : max(0.0, MaterialLut.Load(int3(gbMaterial, MATLUT_ROW_OPTICS, 0)).a);
        float3 col = float3(0.02, 0.02, 0.03); // air / empty / 0-absorption wall / entity
        if (absorptionDbg > 0.005 && !isEntity && !IsBackgroundLayer(gbLayer)) {
            float t = saturate(absorptionDbg / 2.0);
            col = TurboColormap(t);
            if (absorptionDbg > 2.0) {
                col = lerp(col, float3(1.0, 1.0, 1.0), saturate((absorptionDbg - 2.0) / 1.0));
            }
        }
        EMIT_PX(id.xy, col, 1.0);
    }
    if (R_Dbg < 9.5) { // 9: surface normal
        float2 gradDbg = float2(
            dot((c10 + c11) - (c00 + c01), float3(0.3333, 0.3333, 0.3333)),
            dot((c01 + c11) - (c00 + c10), float3(0.3333, 0.3333, 0.3333)));
        float3 N = normalize(float3(gradDbg * 10.0, 1.0));
        EMIT_PX(id.xy, N * 0.5 + 0.5, 1.0);
    }
    if (R_Dbg > 10.5 && R_Dbg < 11.5) { // 11: alignment probe
        float2 probeDist = abs(world - float2(R_ProbeX, R_ProbeY));
        float probeCross = step(min(probeDist.x, probeDist.y), 0.06);
        float2 gridEdge = abs(subTile - 0.5);
        float gridLines = step(0.48, max(gridEdge.x, gridEdge.y));
        float3 probeRgb = lerp(baseAlbedo * 0.3, float3(1.0, 0.2, 0.2), probeCross);
        probeRgb = lerp(probeRgb, float3(0.2, 0.8, 1.0), gridLines * 0.5);
        EMIT_PX(id.xy, probeRgb, 1.0);
    }
    if (R_Dbg > 11.5 && R_Dbg < 12.5) { // 12: emissive strength
        float decodedEmit = DecodeG0Emission(isEntity ? saturate(entGb.g) : emitStrength) * matEmitScale;
        float3 emitCol = float3(decodedEmit, decodedEmit, decodedEmit);
        if (decodedEmit > 1.0) {
            emitCol = float3(decodedEmit, decodedEmit * 0.85, 0.25);
        }
        EMIT_PX(id.xy, saturate(emitCol), 1.0);
    }
    if (R_Dbg > 12.5 && R_Dbg < 13.5) { // 13: corner LUT parity - black == LUT path bit-identical to inline
        float3 i00 = evalDualCornerLight(blTc + int2(0, 0), maxBlTile);
        float3 i10 = evalDualCornerLight(blTc + int2(1, 0), maxBlTile);
        float3 i01 = evalDualCornerLight(blTc + int2(0, 1), maxBlTile);
        float3 i11 = evalDualCornerLight(blTc + int2(1, 1), maxBlTile);
        float3 cornerInline = lerp(lerp(i00, i10, u.x), lerp(i01, i11, u.x), u.y);
        // x2000: an 8-bit-visible difference would be 0.004, which shows as 1.0 here.
        EMIT_PX(id.xy, saturate(abs(cornerInline - cornerLight) * 2000.0), 1.0);
    }
    if (R_Dbg > 15.5 && R_Dbg < 16.5) { // 16: GI vs BlockLight dominance (Green/Cyan = RC GI wins, Red/Magenta = BlockLight wins)
        float dbgCore = EvaluateSolidDeepCore(isEntity, texelCovered, gbLayer, giUV);
        float3 effCorner = cornerScaled * ComputeBlockLightMask(gbLayer, isEntity, dbgCore);
        float lCas = dot(cascade, LUM);
        float lBlk = dot(effCorner, LUM);
        float3 domVis = (lBlk > lCas + 0.002)
            ? float3(1.00, 0.18, 0.35) * saturate((lBlk - lCas) * 2.5 + 0.32)
            : float3(0.12, 0.92, 0.55) * saturate(lCas * 1.1 + 0.16);
        EMIT_PX(id.xy, saturate(baseAlbedo * 0.18 + domVis), 1.0);
    }
    }
#endif

    float3 fgEvalAlbedo = (edgeAdopted && edgeFgWeight > 0.02 && edgeFgWeight < 0.999)
        ? edgeFgRefAlbedo
        : baseAlbedo;
    float3 albedoLin = pow(max(fgEvalAlbedo, float3(0.0, 0.0, 0.0)), float3(2.2, 2.2, 2.2));

    // ============================================================================
    // Branch B - background walls and cave backgrounds (layer 1).
    //   Walls never block plane light, so they receive 100% of the incident cascade
    //   and cornerLight union continuously with adjacent air and foreground blocks.
    // ============================================================================
    float3 light;
    float deepCoreFactor = 0.0;

    if (gbLayer == GBLAYER_WALL && !isEntity) {
        float3 wallDirect = max(cascade, cornerScaled * (saturate(R_BlAirWallMask) * 0.95));
        // Floor on the DIRECT term first, then add the SSS layer: max(light, blockAmbient)
        // at the end would have swallowed exactly the dark pixels the layer exists for.
        if (R_ConservativeFusion > 0.5) {
            light = max(wallDirect, blockAmbient);
        } else {
            light = cascade + cornerScaled * (saturate(R_BlAirWallMask) * 0.85) + blockAmbient;
        }
        light += sssLayer;
    }
    else {
        // ========================================================================
        // Branch C - foreground solids, non-solids, liquids, dynamic layer, and entities.
        //   Partition-of-Unity energy-conserving fusion of Cascade0, dual-grid
        //   BlockLight, and multi-mip Scatter (when R_ConservativeFusion > 0.5):
        //   - A uniform 1.0 Td light field (cascade = 1, cornerLight = 1, scattered = 1)
        //     evaluates to EXACT 1.0 Td (zero double-dipping inflation),
        //   - while BlockLight smoothly takes over inside blocks (cornerLight > cascade)
        //     and ScatterMip bleeds into penumbrae/translucent edges (scattered > directUnion).
        // ========================================================================
        deepCoreFactor = preSolidDeep
            ? preDeepCoreFactor
            : EvaluateSolidDeepCore(isEntity, texelCovered, gbLayer, giUV);
        float3 maskedCorner = cornerScaled * ComputeBlockLightMask(gbLayer, isEntity, deepCoreFactor);
        float3 directUnion = max(cascade, maskedCorner);
        if (R_ConservativeFusion > 0.5) {
            light = max(directUnion, blockAmbient);
        } else {
            light = maskedCorner + cascade + blockAmbient;
        }
        // Pure superposition: this term never competes with the direct field, so block
        // light's corner LUT cannot suppress it.
        light += sssLayer;
        // Smooth bilinear backlighting for opaque solids placed directly over a glowing wall
        // (e.g. StoneSlab / Bricks over DiamondGemsparkWall): non-occluding foreground layers
        // (Grate, Platforms, Beams, Leaves, Actuated) already receive full smooth GI via the
        // Z-Slab + local EmitMip0 partition-of-unity, so they need no per-tile floor step.
        if (!isEntity && texelCovered && UsesSolidDeepLighting(gbLayer)) {
            float2 stPos = blWorld - float2(0.5, 0.5);
            int2 st0 = (int2)floor(stPos);
            float2 stF = saturate(stPos - (float2)st0);
            float4 s00 = StaticEmitTex.Load(int3(clamp(st0 + int2(0, 0), int2(0, 0), maxBlTile), 0));
            float4 s10 = StaticEmitTex.Load(int3(clamp(st0 + int2(1, 0), int2(0, 0), maxBlTile), 0));
            float4 s01 = StaticEmitTex.Load(int3(clamp(st0 + int2(0, 1), int2(0, 0), maxBlTile), 0));
            float4 s11 = StaticEmitTex.Load(int3(clamp(st0 + int2(1, 1), int2(0, 0), maxBlTile), 0));
            float3 b00 = (s00.a < -0.001) ? s00.rgb : float3(0.0, 0.0, 0.0);
            float3 b10 = (s10.a < -0.001) ? s10.rgb : float3(0.0, 0.0, 0.0);
            float3 b01 = (s01.a < -0.001) ? s01.rgb : float3(0.0, 0.0, 0.0);
            float3 b11 = (s11.a < -0.001) ? s11.rgb : float3(0.0, 0.0, 0.0);
            float3 bgEmit = lerp(lerp(b00, b10, stF.x), lerp(b01, b11, stF.x), stF.y);
            light = max(light, bgEmit * 0.30);
        }
    }

#if !RELIGHT_PROD
    if (R_Dbg > 9.5 && R_Dbg < 10.5) { // 10: reserved (removed specular term)
        EMIT_PX(id.xy, float3(0.0, 0.0, 0.0), 1.0);
    }
#endif

    // Smooth surface & interior volume response:
    // BlockLight and RcCascade already attenuate light with canonical optical depth per tile,
    // so exterior lit block faces (deepCoreFactor == 0) receive 100% of incident light with
    // zero boundary step, while deep block interiors (> 2 GI texels from air) smoothly darken.
    float3 volume = light;
    if (!isEntity && texelCovered && !IsBackgroundLayer(gbLayer)) {
        float absorption = sssSigma;
        float sigma = clamp(absorption * R_AbsorptionScale, 0.0, SIGMA_MAX_CLAMP);
        float dynMask = saturate(max(dynDirect.r, max(dynDirect.g, dynDirect.b)));
        float depthWeight = (0.38 * deepCoreFactor * hasExtinction) * (1.0 - 0.85 * dynMask);
        volume = light * BeerLambertTransmittance(sigma, depthWeight);
    }
    volume *= R_LightScale;

    // ---- Pixel-Art-Aligned Water Scattering, Sparse Volumetric Shafts & Surface Caustics ----
    float3 waterScatterAdd = float3(0.0, 0.0, 0.0);
    [branch]
    if (R_WaterCaustics > 0.001) {
        bool inWaterBody = IsCausticLiquidMat(gbLayer, gbMaterial);
        float seabedWeight = 0.0;
        int waterMat = gbMaterial;
        int2 waterProbeOrigin = g0Coord;

        if (!inWaterBody && tileNearWater && !isEntity && deepCoreFactor < 0.85
            && (gbLayer == GBLAYER_SOLID || gbLayer == GBLAYER_TRANSSOLID || gbLayer == GBLAYER_NONSOLID)) {
            seabedWeight = ProbeAdjacentWaterWeight(g0Coord, maxG0Coord, waterProbeOrigin, waterMat);
        }

        if (inWaterBody || seabedWeight > 0.001) {
            float depthPx, topOpen;
            ProbeWaterSurface(waterProbeOrigin, maxG0Coord, depthPx, topOpen);
            float depthTiles = depthPx * (1.0 / 16.0);

            bool isShimmer = (waterMat == 35);
            // P2: chromatic residual on top of the 0.055/tile scalar water extinction, matching
            // vanilla's ~ (0.88, 0.96, 1.015) per-tile underwater shift. Red is absorbed fastest,
            // green is the reference channel, blue is mildly scattered back in open sunlit water.
            if (!isShimmer) {
                float dClamp = min(depthTiles, 12.0);
                float3 waterChroma = float3(
                    exp(-0.072 * dClamp),
                    1.0,
                    lerp(1.0, min(1.38, exp(0.052 * dClamp)), saturate(topOpen + 0.15))
                );
                volume *= lerp(float3(1.0, 1.0, 1.0), waterChroma, inWaterBody ? 1.0 : seabedWeight);
            }

            float wx = R_BlTileModX + blWorld.x;
            float wy = R_BlTileModY + (R_GridH - blWorld.y);
            float slant = clamp(cos(R_SunAngle) * 0.50, -0.42, 0.42) * surfaceFactor;
            float2 pC = float2(wx + slant * depthTiles, wy);

            // Shallow turquoise-aqua shifts smoothly to marine blue with depth (zero double-extinction!)
            float3 shallowTint = isShimmer ? float3(0.95, 0.58, 1.18) : float3(0.18, 0.82, 0.94);
            float3 deepTint    = isShimmer ? float3(0.62, 0.34, 1.04) : float3(0.08, 0.36, 0.82);
            float3 waterTint   = lerp(shallowTint, deepTint, saturate(depthTiles * 0.085));
            float3 shaftTint   = isShimmer ? float3(1.02, 0.72, 1.20) : float3(0.42, 0.92, 1.02);
            float3 causticTint = isShimmer ? float3(1.12, 0.82, 1.24) : float3(0.74, 1.04, 1.08);

            float wc = saturate(R_WaterCaustics);
            float openSunMask = topOpen * surfaceFactor;
            // Gentle secondary envelope: `volume` already carries RcCascade's physical Beer-Lambert water extinction
            float gentleDepth = exp(-depthTiles * 0.045);

            [branch]
            if (inWaterBody && !isEntity) {
                // Clean open water: NO floating caustic web!
                // 1. Smooth shallow aqua clarity + depth-graded chromatic scattering
                float clarity = exp(-depthTiles * 0.075) * lerp(0.35, 1.0, topOpen);
                float3 volScatter = volume * waterTint * (0.22 * clarity);

                // 2. Soft cross-refracted underwater crepuscular shafts (smoothly tied to surface, never clipped flat)
                float shaft = EvaluateWaterShafts(wx, depthTiles, slant, R_Time);
                float shaftEnv = smoothstep(0.0, 0.45, depthTiles) * exp(-depthTiles * 0.065) * openSunMask;
                float shaftTerm = shaft * shaftEnv;
                volume *= lerp(1.0, 0.96 + 0.14 * shaftTerm, wc);
                float3 shaftScatter = volume * shaftTint * (0.16 * shaftTerm);

                // 3. Pixel-snapped (2x2) subtle shimmer right along the top water-air meniscus
                float surfBand = smoothstep(3.8, 0.6, depthPx) * topOpen;
                float glint = 0.0;
                [branch]
                if (surfBand > 0.001) {
                    glint = EvaluatePixelMeniscusGlint(wx, R_Time) * surfBand;
                }
                float3 surfGlint = volume * causticTint * (0.36 * glint);

                // 4. Subtle pixel-snapped caustic patches ONLY when a background wall sits behind the water
                float3 wallCaustic = float3(0.0, 0.0, 0.0);
                [branch]
                if (gbHasWall && depthTiles < 14.0) {
                    float wPatch = EvaluatePixelCausticPatch(pC, R_Time);
                    float wMask = gentleDepth * lerp(0.35, 1.0, topOpen) * wc;
                    volume *= lerp(float3(1.0, 1.0, 1.0), 0.93 + wPatch * causticTint * 0.24, wMask);
                    wallCaustic = volume * causticTint * (0.04 * wPatch * wMask);
                }

                waterScatterAdd = (volScatter + shaftScatter + surfGlint) * wc + wallCaustic;
            } else if (inWaterBody && isEntity) {
                // Swimming player / aquatic NPCs catch gentle pixel-snapped caustic patches
                float patch = EvaluatePixelCausticPatch(pC, R_Time);
                float entMask = gentleDepth * lerp(0.35, 1.0, topOpen) * wc;
                volume *= lerp(float3(1.0, 1.0, 1.0), 0.88 + patch * causticTint * 0.42, entMask);
                waterScatterAdd = volume * waterTint * (0.08 * entMask);
            } else {
                // Submerged seabed (sand, reefs, coral, shells): strictly continuous surface-only
                // caustic modulation driven purely by the physical GI field (no artificial luminance jump
                // or hue discontinuity inside solid blocks).
                float submergeFade = smoothstep(0.0, 6.0, depthPx);
                float bedSurface = seabedWeight * submergeFade * saturate(1.0 - deepCoreFactor);
                float patch = EvaluatePixelCausticPatch(pC, R_Time);
                float bedMask = bedSurface * gentleDepth * lerp(0.30, 1.0, topOpen) * wc;
                float3 patchCol = isShimmer ? float3(1.08, 0.86, 1.16) : float3(0.92, 1.02, 1.04);
                // Energy-neutral around ~1.0 so dry-to-wet and surface-to-interior stay seamless
                volume *= lerp(float3(1.0, 1.0, 1.0), 0.88 + patch * patchCol * 0.42, bedMask);
                waterScatterAdd = volume * patchCol * (0.05 * patch * bedMask);
            }
        }
    }

    // Broadband microfacet diffuse floor + continuous local-light surface sheen:
    // Prevents cross-hue lights (e.g. cyan Water Candle on purple Dungeon Brick, or yellow
    // Torch on dark purple Wall) from multiplying orthogonal RGB channels to black, while
    // matching the subtle 0.045 atmospheric scatter in gbLayer == 0 so light flows seamlessly
    // across air, background walls, and foreground blocks.
    float albLuma = max(dot(albedoLin, LUM), 0.012);
    float3 surfaceAlbedo = isEntity
        ? albedoLin
        : lerp(albedoLin, max(albedoLin, float3(albLuma, albLuma, albLuma)), 0.06);
    float3 sheenTint = lerp(albedoLin, float3(albLuma, albLuma, albLuma), 0.25);
    float3 localSurfaceSheen = localIrr * sheenTint * (0.045 * R_LightScale * (1.0 - 0.75 * deepCoreFactor));

    // Emissive-Diffuse Mutual Exclusion on glowing sprite cores (Two-World Bridge Stage 5):
    // When R_SelfGlowLerp > 0.5, glowing cores (torch flame, pylon crystal, lantern wick, furnace fire,
    // mushroom grass mycelium) transition smoothly to their intrinsic self-emission target via `lerp`
    // instead of adding `volume + selfGlow` (which double-exposes emitters and washes out pixel-art hue).
    float effEmit = isEntity ? saturate(entGb.g) : emitStrength;
    float emitWeightScale = isEntity ? 1.0 : saturate(matEmitScale * 4.0);
    float coreMask = 0.0;
    float3 trueEmit = float3(0.0, 0.0, 0.0);
    float coreWeight = 0.0;

    [branch]
    if (effEmit > 0.004 && (isEntity || matEmitScale > 0.001)) {
        if (!isEntity) {
            float4 st = LoadStaticEmitWithFallback(StaticEmitTex, blTc, maxBlTile);
            // Negative alpha is an occluded wall emitter (full cell); keep only the magnitude.
            float stInvStr = abs(st.a);
            if (stInvStr > 0.001) {
                float subMask = saturate(effEmit * stInvStr);
                float stPeak = max(st.r, max(st.g, st.b));
                coreMask = subMask;
                if (matEmitScale > 0.001) {
                    // Continuous plane emitters (walls, solids, liquids, trans-solids, actuated blocks)
                    // already carry authoritative canonical Td and a painted hue: multiply the surface
                    // albedo by the emitted luminance instead of blending 50% paint-blind white emission
                    // (which washed DiamondGemspark walls and actuated Gemspark blocks into flat gray/white).
                    bool isWallPlane = IsBackgroundLayer(gbLayer);
                    bool planeEmitter = IsPlaneEmitterLayer(gbLayer);
                    bool isActuatedTrans = (gbLayer == GBLAYER_ACTUATED) && !LoadMatCastsShadow(MaterialLut, gbMaterial);
                    if (isWallPlane || isActuatedTrans) {
                        // Exposed glowing walls and actuated translucent Gemspark blocks:
                        // sRGB->linear photometric match keeps rich saturated hue without pastel overexposure.
                        trueEmit = albedoLin * (pow(max(stPeak, 0.0), 1.85) * subMask);
                    } else if (gbLayer == GBLAYER_TRANSSOLID) {
                        // Active translucent solid emitters (e.g. Gemspark blocks): Vanilla draws these
                        // fullbright; multiplying albedoLin preserves painted hue while keeping crisp
                        // self-luminance matching Vanilla instead of dimming to grey.
                        trueEmit = albedoLin * (stPeak * SELF_GLOW_PER_UNIT * subMask);
                    } else if (planeEmitter) {
                        trueEmit = albedoLin * (stPeak * subMask);
                    } else {
                        // Sprite emitters keep the crisp pixel-art flame/core detail blend:
                        // bright saturated glass bulbs / flames preserve their own vivid sprite hue
                        // instead of washing out toward a whiter TileLightScanner st.rgb.
                        float albPeak = max(albedoLin.r, max(albedoLin.g, albedoLin.b));
                        float stMix = lerp(0.50, 0.16, saturate(albPeak * 1.4));
                        trueEmit = lerp(albedoLin * stPeak, st.rgb, stMix) * (subMask * SELF_GLOW_PER_UNIT);
                    }
                }
                coreWeight = saturate(subMask * saturate(stPeak * 1.45) * emitWeightScale);
            } else {
                coreMask = IsBackgroundLayer(gbLayer) ? 1.0 : SpriteCoreMaskForLayer(fgEvalAlbedo, HasLowEmitterCoreThreshold(gbLayer));
                float emitLum = DecodeG0Emission(effEmit) * SELF_GLOW_PER_UNIT * matEmitScale;
                float dynPeak = max(dynDirect.r, max(dynDirect.g, dynDirect.b));
                float3 fallbackSelf = albedoLin * emitLum;
                float3 dynSelf = dynDirect * (effEmit * SELF_GLOW_PER_UNIT);
                float dynRatio = saturate(dynPeak / max(0.05, DecodeG0Emission(effEmit) * matEmitScale));
                float dynSelfMix = (matEmitScale > 0.001 && dynPeak > 0.002)
                    ? smoothstep(0.05, 0.45, dynRatio) * smoothstep(0.002, 0.04, dynPeak)
                    : 0.0;
                trueEmit = (matEmitScale <= 0.001)
                    ? float3(0.0, 0.0, 0.0)
                    : lerp(fallbackSelf, dynSelf, dynSelfMix);
                coreWeight = saturate(effEmit * coreMask * 1.35 * emitWeightScale);
            }
        } else {
            coreMask = 1.0;
            float emitLum = DecodeG0Emission(effEmit) * SELF_GLOW_PER_UNIT;
            trueEmit = albedoLin * emitLum;
            coreWeight = saturate(effEmit * 1.35);
        }
    }

    // ---- Illuminant Coating (GB_SHAPE_FULLBRIGHT): vanilla draws the coated sprite unlit. ----
    // Purely a display-space passthrough: it never feeds RC/BlockLight and never adds bloom, but
    // it still receives the foreground/bg weather overlays so rain and snow draw over it.
    [branch]
    if (isNormalRelight && !isEntity && !edgeAdopted && (gbShape & GB_SHAPE_FULLBRIGHT) != 0) {
        float3 coated = hdrOut
            ? pow(max(baseAlbedo, float3(0.0, 0.0, 0.0)), float3(2.2, 2.2, 2.2))
            : baseAlbedo;
        if (hdrOut) coated = max(coated * R_Exposure, float3(0.0, 0.0, 0.0));

        [branch]
        if (weatherOn || bgWeatherOn) {
            float bgSolidOcc = OccludesBgWeather(gbLayer) ? saturate(gb.r) : 0.0;
            float bgWeatherVis = 1.0 - bgSolidOcc;
            float4 wPx = weatherOn ? LoadWeather(id.xy) : float4(0.0, 0.0, 0.0, 0.0);
            float4 bgWPx = bgWeatherOn ? LoadBgWeather(id.xy) : float4(0.0, 0.0, 0.0, 0.0);
            bool hasW = weatherOn && ((wPx.a > 0.002) || (max(wPx.r, max(wPx.g, wPx.b)) > 0.002));
            bool hasBgW = bgWeatherOn && ((bgWPx.a > 0.002) || (max(bgWPx.r, max(bgWPx.g, bgWPx.b)) > 0.002));
            float4 bgW = bgWPx * bgWeatherVis;
            bool showBgWeather = hasBgW && bgWeatherVis > 0.002;
            if (showBgWeather || hasW) {
                float3 pIrr = EvaluateParticleIrradiance(airUnion, dynDirect, scattered, guv);
                if (hdrOut) {
                    coated = ApplyWeatherLayers(coated, showBgWeather, bgW, hasW, wPx, pIrr);
                } else {
                    float3 coatedLin = pow(max(coated, float3(0.0, 0.0, 0.0)), float3(2.2, 2.2, 2.2));
                    coatedLin = ApplyWeatherLayers(coatedLin, showBgWeather, bgW, hasW, wPx, pIrr);
                    coated = pow(saturate(coatedLin), float3(1.0 / 2.2, 1.0 / 2.2, 1.0 / 2.2));
                }
            }
        }
        EMIT_PX(id.xy, coated, albedo.a);
    }

    // ---- Option A: GI-driven normal-offset block & foliage rim lighting --------
    // Driven orthogonally by MaterialLut Row 2 .g (RIM_STYLE_SOLID_PBR / RIM_STYLE_FOLIAGE)
    // instead of layer numbers, so hanging lanterns never inherit foliage rim while trees stay unified.
    float3 rimLight = float3(0.0, 0.0, 0.0);
#if RELIGHT_PROD
    bool wantRim = (R_RimLightScale > 0.001);
#else
    bool wantRim = (R_RimLightScale > 0.001) || (R_Dbg > 13.5 && R_Dbg < 14.5);
#endif
    int rimStyle = (!isEntity && gbLayer != GBLAYER_ACTUATED && texelOccupied && gbMaterial > 0 && deepCoreFactor < 0.5)
        ? LoadMatRimStyle(MaterialLut, gbMaterial)
        : RIM_STYLE_NONE;
    [branch]
    if (wantRim && rimStyle != RIM_STYLE_NONE) {
        float occL2 = SampleRimOcc(g0Coord + int2(-2,  0), maxG0Coord, rimStyle);
        float occR2 = SampleRimOcc(g0Coord + int2( 2,  0), maxG0Coord, rimStyle);
        float occU2 = SampleRimOcc(g0Coord + int2( 0, -2), maxG0Coord, rimStyle);
        float occD2 = SampleRimOcc(g0Coord + int2( 0,  2), maxG0Coord, rimStyle);
        float minOcc2 = min(min(occL2, occR2), min(occU2, occD2));
        float outerExposure = 1.0 - minOcc2;
        if (outerExposure > 0.01) {
            float occL1 = SampleRimOcc(g0Coord + int2(-1,  0), maxG0Coord, rimStyle);
            float occR1 = SampleRimOcc(g0Coord + int2( 1,  0), maxG0Coord, rimStyle);
            float occU1 = SampleRimOcc(g0Coord + int2( 0, -1), maxG0Coord, rimStyle);
            float occD1 = SampleRimOcc(g0Coord + int2( 0,  1), maxG0Coord, rimStyle);
            float innerExposure = 1.0 - min(min(occL1, occR1), min(occU1, occD1));
            float edgeMask = lerp(0.45 * outerExposure, outerExposure, saturate(innerExposure * 1.25));

            // Outward 2D normal (y-up, pointing from solid body into exposed air/wall)
            float2 grad2 = float2(occL2 - occR2, occD2 - occU2);
            float2 grad1 = float2(occL1 - occR1, occD1 - occU1);
            float2 rawGrad = grad2 + grad1 * 0.5;
            float gradLen = length(rawGrad);

            float giTexelTiles = R_GiRectW / max(1.0, R_GiW);
            float sampleDist = max(0.60, 1.25 * giTexelTiles);
            float3 rimGi;
            if (gradLen > 1e-4) {
                float2 outNormal = rawGrad / gradLen;
                const float c25 = 0.9063078;
                const float s25 = 0.4226183;
                float2 dirA = float2(outNormal.x * c25 - outNormal.y * s25,
                                     outNormal.x * s25 + outNormal.y * c25);
                float2 dirB = float2(outNormal.x * c25 + outNormal.y * s25,
                                    -outNormal.x * s25 + outNormal.y * c25);
                rimGi = (SampleGiWorld(world + dirA * sampleDist) +
                         SampleGiWorld(world + dirB * sampleDist)) * 0.5;
            } else {
                // Thin 1-2px filament open on opposite sides: sample perpendicular to strand
                float2 perpDir = (occU2 + occD2 < occL2 + occR2) ? float2(0.0, 1.0) : float2(1.0, 0.0);
                rimGi = (SampleGiWorld(world + perpDir * sampleDist) +
                         SampleGiWorld(world - perpDir * sampleDist)) * 0.5;
            }
            rimGi *= R_LightScale;

            float rimLum = dot(rimGi, LUM);
            float surfLum = dot(volume, LUM);
            float contrastWeight = saturate(0.32 + max(0.0, rimLum - surfLum * 0.65) / max(0.18, rimLum + surfLum) * 0.95);
#if RELIGHT_PROD
            float rimScale = R_RimLightScale;
#else
            float rimScale = (R_Dbg > 13.5 && R_Dbg < 14.5) ? max(R_RimLightScale, 1.0) : R_RimLightScale;
#endif

            if (rimStyle == RIM_STYLE_SOLID_PBR) {
                float roughness = saturate(MaterialLut.Load(int3(gbMaterial, MATLUT_ROW_PBR, 0)).a);
                float fresnelMix = lerp(0.82, 0.24, roughness);
                float matGain = lerp(1.30, 0.52, roughness);
                float3 surfTint = lerp(albedoLin * 1.55 + float3(0.04, 0.04, 0.04), float3(1.0, 1.0, 1.0), fresnelMix);
                rimLight = rimGi * surfTint * (edgeMask * contrastWeight * matGain * 0.55 * rimScale * (1.0 - coreWeight));
            } else {
                float3 foliageTint = max(albedoLin * 1.85, fgEvalAlbedo * 0.35);
                rimLight = rimGi * foliageTint * (edgeMask * contrastWeight * 0.48 * rimScale * (1.0 - coreWeight));
            }
        }
    }

#if !RELIGHT_PROD
    if (R_Dbg > 13.5 && R_Dbg < 14.5) { // 14: block rim light
        float3 rimVis = pow(saturate(tonemap(rimLight * 1.6, R_ToneMap)), float3(1.0 / 2.2, 1.0 / 2.2, 1.0 / 2.2));
        EMIT_PX(id.xy, saturate(baseAlbedo * 0.14 + rimVis), 1.0);
    }

    if (R_Dbg > 14.5 && R_Dbg < 15.5) { // 15: SSS additive layer
        // The residual exactly as the composite adds it (material damping folded in, then
        // amplified). Zero here means the layer is genuinely contributing nothing at that
        // pixel - which for this formulation is correct on uniformly lit surfaces.
        float3 sssVis = pow(saturate(tonemap(sssLayer * 8.0, R_ToneMap)), float3(1.0 / 2.2, 1.0 / 2.2, 1.0 / 2.2));
        EMIT_PX(id.xy, saturate(baseAlbedo * 0.07 + sssVis), 1.0);
    }
#endif

    float3 finalLinear;
    if (R_SelfGlowLerp > 0.5) {
        float3 litSurface = surfaceAlbedo * volume + localSurfaceSheen + waterScatterAdd;
        float3 selfTarget = max(litSurface, trueEmit);
        finalLinear = lerp(litSurface, selfTarget, coreWeight) + rimLight;
    } else {
        float3 selfGlow = trueEmit * coreMask;
        finalLinear = surfaceAlbedo * volume + localSurfaceSheen + waterScatterAdd + rimLight + selfGlow;
    }
    // 5E. Global post-processing Dual-Kawase multi-mip HDR bloom (on by default; toggled via
    // BloomEnabled for compatibility with other post-processing mods). Entities keep subtle
    // ambient veil weighting (0.35) so nearby torches/lava bleed softly over sharp pixel art.
    finalLinear += evaluateFastDualKawaseBloom(guv, finalLinear, isEntity ? 0.35 : 1.0);

    float4 wPx = float4(0.0, 0.0, 0.0, 0.0);
    float4 bgW = float4(0.0, 0.0, 0.0, 0.0);
    bool hasWeather = false;
    bool showBgWeather = false;
    [branch]
    if (weatherOn || bgWeatherOn) {
        if (weatherOn) {
            wPx = LoadWeather(id.xy);
            hasWeather = (wPx.a > 0.002) || (max(wPx.r, max(wPx.g, wPx.b)) > 0.002);
        }
        if (bgWeatherOn) {
            float fgMask = edgeAdopted ? edgeFgWeight : 1.0;
            float bgSolidOcc = OccludesBgWeather(gbLayer) ? saturate(gb.r) * fgMask : 0.0;
            float bgEntOcc = isEntity ? saturate(entGb.r) * fgMask : 0.0;
            float bgWeatherVis = (1.0 - bgSolidOcc) * (1.0 - bgEntOcc);
            if (bgWeatherVis > 0.002) {
                float4 bgWPx = LoadBgWeather(id.xy);
                bool hasBgW = (bgWPx.a > 0.002) || (max(bgWPx.r, max(bgWPx.g, bgWPx.b)) > 0.002);
                if (hasBgW) {
                    bgW = bgWPx * bgWeatherVis;
                    showBgWeather = true;
                }
            }
        }
    }
    bool needWeatherIrr = showBgWeather || hasWeather;

    float3 outCol;
#if RELIGHT_HDR == 1
    {
        outCol = max(finalLinear * R_Exposure, float3(0.0, 0.0, 0.0));
        if (edgeAdopted && edgeFgWeight < 0.999) {
            outCol = lerp(edgeSkyOut, outCol, edgeFgWeight);
        }
        [branch]
        if (needWeatherIrr) {
            float3 pIrr = EvaluateParticleIrradiance(airUnion, dynDirect, scattered, guv);
            outCol = ApplyWeatherLayers(outCol, showBgWeather, bgW, hasWeather, wPx, pIrr);
        }
    }
#elif RELIGHT_HDR == 0
    {
        float3 linearScene = finalLinear * R_Exposure;
        bool blendEdgeSky = edgeAdopted && edgeFgWeight < 0.999;
        [branch]
        if (needWeatherIrr && !blendEdgeSky) {
            float3 pIrr = EvaluateParticleIrradiance(airUnion, dynDirect, scattered, guv);
            linearScene = ApplyWeatherLayers(linearScene, showBgWeather, bgW, hasWeather, wPx, pIrr);
        }
        float3 mapped = tonemap(linearScene, R_ToneMap);
        outCol = pow(saturate(mapped), float3(1.0 / 2.2, 1.0 / 2.2, 1.0 / 2.2));
        [branch]
        if (blendEdgeSky) {
            outCol = lerp(edgeSkyOut, outCol, edgeFgWeight);
            if (needWeatherIrr) {
                float3 pIrr = EvaluateParticleIrradiance(airUnion, dynDirect, scattered, guv);
                float3 edgeLin = pow(max(outCol, float3(0.0, 0.0, 0.0)), float3(2.2, 2.2, 2.2));
                edgeLin = ApplyWeatherLayers(edgeLin, showBgWeather, bgW, hasWeather, wPx, pIrr);
                outCol = pow(saturate(tonemap(edgeLin, R_ToneMap)), float3(1.0 / 2.2, 1.0 / 2.2, 1.0 / 2.2));
            }
        }
    }
#else
    [branch]
    if (hdrOut) {
        outCol = max(finalLinear * R_Exposure, float3(0.0, 0.0, 0.0));
        if (edgeAdopted && edgeFgWeight < 0.999) {
            outCol = lerp(edgeSkyOut, outCol, edgeFgWeight);
        }
        if (needWeatherIrr) {
            float3 pIrr = EvaluateParticleIrradiance(airUnion, dynDirect, scattered, guv);
            outCol = ApplyWeatherLayers(outCol, showBgWeather, bgW, hasWeather, wPx, pIrr);
        }
    } else {
        float3 linearScene = finalLinear * R_Exposure;
        bool blendEdgeSky = edgeAdopted && edgeFgWeight < 0.999;
        if (needWeatherIrr && !blendEdgeSky) {
            float3 pIrr = EvaluateParticleIrradiance(airUnion, dynDirect, scattered, guv);
            linearScene = ApplyWeatherLayers(linearScene, showBgWeather, bgW, hasWeather, wPx, pIrr);
        }
        float3 mapped = tonemap(linearScene, R_ToneMap);
        outCol = pow(saturate(mapped), float3(1.0 / 2.2, 1.0 / 2.2, 1.0 / 2.2));
        if (blendEdgeSky) {
            outCol = lerp(edgeSkyOut, outCol, edgeFgWeight);
            if (needWeatherIrr) {
                float3 pIrr = EvaluateParticleIrradiance(airUnion, dynDirect, scattered, guv);
                float3 edgeLin = pow(max(outCol, float3(0.0, 0.0, 0.0)), float3(2.2, 2.2, 2.2));
                edgeLin = ApplyWeatherLayers(edgeLin, showBgWeather, bgW, hasWeather, wPx, pIrr);
                outCol = pow(saturate(tonemap(edgeLin, R_ToneMap)), float3(1.0 / 2.2, 1.0 / 2.2, 1.0 / 2.2));
            }
        }
    }
#endif

    EMIT_PX(id.xy, outCol, albedo.a);
}
