// ============================================================================
// Units.hlsli — Two-World Photometric Bridge & Canonical Optical Depth System
//
// 1. TWO-WORLD PHOTOMETRIC BRIDGE (Vanilla Max-Light <-> Physical Radiance GI)
//    - World A (Vanilla Terraria & Mods):
//        Uses `max()` propagation (10 torches in a room still = 1.0) and unbounded
//        RGB intensities (Torch = 1.0, White Torch = 1.4, Cursed Torch = 1.6, Mod > 2.0).
//    - World B (Radiance Cascades + BlockLight GI):
//        Integrates radiance over 2*pi directions and sums multiple emitters.
//    - Bridge Rules:
//        (a) Sub-linear Hue-Preserving Source Compression (`CompressTrSourceRgb`):
//            Linear 1:1 toe for dim/medium lights (p <= 0.50) and C1 rational shoulder
//            for bright/over-unity lights (p > 0.50 -> asymptotic 1.35).
//        (b) Dual-Channel Energy Calibration:
//            * `RAD_PER_UNIT_EMIT = 2.00` in SdfTex/RcCascade compensates for the 2*pi
//              angular subtense (~0.45) of a 1-tile emitter so 1-tile irradiance = 1.0 Td.
//            * `BLOCK_PER_UNIT_EMIT = 1.15` in BlockLight seeds isotropic tile illuminance
//              directly in [Td] (no 2*pi angular dilution).
//        (c) Kirchhoff Ray Self-Saturation & Multi-Light Field Compression:
//            Prevents multi-tile emitters (3x4 Pylons, Lava pools) or 10-torch rooms
//            from linearly summing to 5x..10x whiteout.
//        (d) Emissive-Diffuse Mutual Exclusion in Relight:
//            Emissive sprite cores lerp toward `SELF_GLOW_PER_UNIT` instead of adding
//            `volume + selfGlow` (eliminating self-illumination double exposure).
//
// 2. SPATIAL & OPTICAL DEPTH UNITS (sigma_t in 1/tile = Nepers per 16x16 world tile)
//    - 1 tile = 16 world pixels = uPrecisionScale GI texels.
//    - Beer-Lambert transmittance across distance `distTiles` (in tiles):
//        T(distTiles) = exp(-sigma_t * uAbsorptionScale * distTiles)
// ============================================================================

#ifndef RC_UNITS_HLSLI
#define RC_UNITS_HLSLI

#include "GbufferContract.hlsli"

// Rec.709 linear luminance weights
static const float3 LUMA_REC709 = float3(0.2126, 0.7152, 0.0722);

// ----------------------------------------------------------------------------
// Canonical Optical Depth Constants (unit: 1 / tile = Nepers per 16x16 tile)
// ----------------------------------------------------------------------------
static const float SIGMA_MIN_TILE          = 0.02;   // Minimum non-zero material extinction floor
static const float SIGMA_AIR_OCC_THRESHOLD = 0.03;   // Solid-layer plane occlusion threshold
static const float SIGMA_AIR_TILE          = 0.0943; // -ln(0.91): Terraria native 91% per-tile air decay
static const float SIGMA_DECOR_OCC_MIN     = 0.22;   // Layer 2 (platforms 0.25, crystals 0.24) soft-occluder cutoff
static const float SIGMA_SOLID_CORNER_MIN  = 0.85;   // Full solid block threshold for dual-grid diagonal pinch
static const float SIGMA_MAX_CLAMP         = 4.00;   // Safety clamp for extreme absorption multipliers
static const float BLOCK_DIFFUSION_HOP     = 0.25;   // Effective tile step per LDS relaxation iteration (4 hops = 1 tile)

// ----------------------------------------------------------------------------
// Canonical Photometric & Radiometric Constants (unit: 1.0 Td reference light)
// ----------------------------------------------------------------------------
static const float TR_SOURCE_KNEE          = 0.50;   // Linear 1:1 toe threshold for vanilla light sources
static const float TR_SOURCE_SHOULDER      = 0.85;   // Rational shoulder span above knee
static const float TR_SOURCE_MAX_PEAK      = 1.35;   // Asymptotic compressed peak (TR_SOURCE_KNEE + TR_SOURCE_SHOULDER)

static const float RAD_PER_UNIT_EMIT       = 2.00;   // Angular source radiance in SdfTex / RcCascade per 1.0 Td unit
static const float BLOCK_PER_UNIT_EMIT     = 1.15;   // Direct isotropic tile illuminance in BlockLight per 1.0 Td unit
static const float SELF_GLOW_PER_UNIT      = 1.15;   // Emissive sprite core luminance target in Relight (mutual-exclusion lerp)
static const float SKY_HEMISPHERE_FACTOR   = 0.50;   // Upper-hemisphere sky dome integral factor (E_sky = 0.50 * L_sun)
static const float3 LANTERN_UNIT_COLOR     = float3(1.08, 0.86, 0.55); // Warm player lantern normalized chromaticity

// ----------------------------------------------------------------------------
// Canonical SDF Band Encoding Constants
//   Positive sdfVal (> 0): Euclidean distance to nearest block/emitter in GI texels.
//   Negative sdfVal (< 0): Encodes emitter/block band + canonical sigma_t (1/tile):
//     * Band 0a (-4.5 < sdf < 0.0)   : Tile primary emitter          -> -sigmaTile (or -0.005 in air)
//     * Band 0b (-9.5 < sdf <= -5.0) : Projectile/dust AddLight emit -> -(5.0 + sigmaTile) (0 self-absorption!)
//     * Band 1  (-50.0 < sdf <= -10) : Surface bounce block          -> -(10.0 + sigmaTile)
//     * Band 2  (sdf <= -50.0)       : Deep-core block (>2px)        -> -(100.0 + sigmaTile)
// ----------------------------------------------------------------------------
static const float SDF_DYN_EMIT_OFFSET     = 5.0;
static const float SDF_PRIMARY_EMIT_FLOOR  = -9.5;
static const float SDF_BOUNCE_OFFSET       = 10.0;
static const float SDF_DEEPCORE_CUTOFF     = -50.0;
static const float SDF_DEEPCORE_OFFSET     = 100.0;

/// Universal Beer-Lambert transmittance across `distTiles` (in 16x16 world tiles):
///   T = exp(-sigmaTile * distTiles)
float BeerLambertTransmittance(float sigmaTile, float distTiles)
{
    return exp(-max(0.0, sigmaTile * distTiles));
}

/// C1-continuous sub-linear compression mapping raw Vanilla/Mod light intensity [0, inf)
/// into canonical compressed source intensity [0, TR_SOURCE_MAX_PEAK = 1.35]:
///   - p <= 0.50: exact 1:1 linear (preserves dim mushrooms, moss, ambient glow)
///   - p >  0.50: rational shoulder (Torch 1.0 -> 0.82, White Torch 1.4 -> 0.94, Cursed 1.6 -> 0.98)
float CompressTrSourcePeak(float rawPeak)
{
    float p = max(0.0, rawPeak);
    if (p <= TR_SOURCE_KNEE) {
        return p;
    }
    float excess = p - TR_SOURCE_KNEE;
    return TR_SOURCE_KNEE + TR_SOURCE_SHOULDER * (excess / (TR_SOURCE_SHOULDER + excess));
}

/// Hue-preserving sub-linear source compression for 3-channel RGB emitters.
float3 CompressTrSourceRgb(float3 rawRgb)
{
    float3 c = max(float3(0.0, 0.0, 0.0), rawRgb);
    float peak = max(c.r, max(c.g, c.b));
    if (peak <= 1e-5) {
        return float3(0.0, 0.0, 0.0);
    }
    float compressedPeak = CompressTrSourcePeak(peak);
    return c * (compressedPeak / peak);
}

/// Decodes 8-bit G-buffer alpha [0, 1] back into compressed source intensity [0, 1.35].
float DecodeG0Emission(float g0Alpha)
{
    return saturate(g0Alpha) * TR_SOURCE_MAX_PEAK;
}

/// C1-continuous soft-saturation limiter on the angularly integrated Cascade 0 irradiance field.
/// Keeps single-light and normal daylight fields (<= 0.90 Td) strictly 1:1 linear while
/// preventing multi-light rooms (e.g. 10 torches in a 5x5 room) from summing to whiteout.
float3 SoftCompressField(float3 rad, float knee, float shoulder)
{
    float3 c = max(float3(0.0, 0.0, 0.0), rad);
    float peak = max(c.r, max(c.g, c.b));
    float safeKnee = max(0.01, knee);
    float safeShoulder = max(0.01, shoulder);
    if (peak <= safeKnee) {
        return c;
    }
    float excess = peak - safeKnee;
    float mappedPeak = safeKnee + safeShoulder * (excess / (safeShoulder + excess));
    return c * (mappedPeak / peak);
}

float3 SoftCompressField(float3 rad)
{
    return SoftCompressField(rad, 1.15, 1.05);
}

/// Packs canonical material optical depth `sigmaTile` (1/tile) and classification flags
/// into the signed distance channel of SdfTex.
/// - Pure-air non-occluding emitters (`sigmaTile < SIGMA_MIN_TILE`) encode zero optical depth
///   so they never attenuate background sky rays (`result.w`) or darken `ScatterMip`.
/// - Projectile & dust dynamic lights (`!isTileEmitter`) use Band 0b (`-SDF_DYN_EMIT_OFFSET`)
///   so they never trigger Kirchhoff ray self-absorption.
float PackSdfBlock(float sigmaTile, bool isPrimaryEmitter, bool isTileEmitter, bool isNearAir2)
{
    bool hasOcclusion = (sigmaTile >= SIGMA_MIN_TILE);
    float sOcc = hasOcclusion ? clamp(sigmaTile, SIGMA_MIN_TILE, SIGMA_MAX_CLAMP) : 0.0;
    if (isPrimaryEmitter) {
        if (isTileEmitter) {
            return hasOcclusion ? -sOcc : -0.005;
        }
        return -(SDF_DYN_EMIT_OFFSET + sOcc);
    }
    float sBlock = clamp(sigmaTile, SIGMA_MIN_TILE, SIGMA_MAX_CLAMP);
    // Only truly opaque solids (sigma >= 0.60) enter SDF_DEEPCORE; semi-transparent media
    // (water 0.13, shimmer 0.15, ice 0.22, honey 0.45, leaves 0.35) must stay marchable.
    return (isNearAir2 || sBlock < 0.60) ? -(SDF_BOUNCE_OFFSET + sBlock) : -(SDF_DEEPCORE_OFFSET + sBlock);
}

/// Unpacks a negative SdfTex sample into canonical optical depth `sigmaTile` (1/tile, 0.0 for air emitters),
/// surface bounce-only flag, deep-core (>2 GI texels from air) flag, and tile-emitter vs projectile/dust flag.
void UnpackSdfBlock(float sdfVal, out float sigmaTile, out bool isBounceOnly, out bool isDeepCore, out bool isTileEmitter)
{
    isDeepCore     = (sdfVal <= SDF_DEEPCORE_CUTOFF);
    isBounceOnly   = (!isDeepCore) && (sdfVal <= -SDF_BOUNCE_OFFSET);
    bool isDynEmit = (!isDeepCore) && (!isBounceOnly) && (sdfVal <= -(SDF_DYN_EMIT_OFFSET - 0.25));
    isTileEmitter  = (!isDeepCore) && (!isBounceOnly) && (!isDynEmit);

    float raw;
    if (isDeepCore) {
        raw = abs(sdfVal) - SDF_DEEPCORE_OFFSET;
    } else if (isBounceOnly) {
        raw = abs(sdfVal) - SDF_BOUNCE_OFFSET;
    } else if (isDynEmit) {
        raw = abs(sdfVal) - SDF_DYN_EMIT_OFFSET;
    } else {
        raw = abs(sdfVal);
    }
    sigmaTile = (raw >= SIGMA_MIN_TILE * 0.75) ? clamp(raw, SIGMA_MIN_TILE, SIGMA_MAX_CLAMP) : 0.0;
}

void UnpackSdfBlock(float sdfVal, out float sigmaTile, out bool isBounceOnly, out bool isDeepCore)
{
    bool dummyTileEmit;
    UnpackSdfBlock(sdfVal, sigmaTile, isBounceOnly, isDeepCore, dummyTileEmit);
}

/// Chromaticity + luminance signal separating glowing emitter cores (flames, crystals,
/// mushroom caps) from dark or desaturated structural pixels in the same sprite (beige candle wax,
/// wooden torch handles, chains, stone furnace walls, 1px black outlines).
float SpriteCoreSignal(float3 rgb)
{
    float luma = dot(rgb, LUMA_REC709);
    float peak = max(rgb.r, max(rgb.g, rgb.b));
    float mn   = min(rgb.r, min(rgb.g, rgb.b));
    float sat  = (peak > 0.01) ? (peak - mn) / peak : 0.0;
    float whiteCore  = smoothstep(0.86, 0.98, mn) * luma * 0.35;
    float chromaCore = max(peak * sat * 1.25, luma * saturate(sat * 2.2));
    return max(whiteCore, chromaCore);
}

/// Saturation-boosted chromatic weight so flames with a 2x2 white center and colored rim
/// (e.g. Water Candle, Cursed Torch, Ice Torch) emit their true saturated flame hue.
float EmitterChromaWeight(float3 rgb)
{
    float peak = max(rgb.r, max(rgb.g, rgb.b));
    float mn   = min(rgb.r, min(rgb.g, rgb.b));
    float sat  = (peak > 0.01) ? (peak - mn) / peak : 0.0;
    return 0.10 + 2.50 * sat * sat;
}

float SpriteCoreMask(float3 rgb)
{
    return smoothstep(0.46, 0.72, SpriteCoreSignal(rgb));
}

float SpriteCoreMaskForLayer(float3 rgb, bool isSolidOrLiquid)
{
    float sig = SpriteCoreSignal(rgb);
    return isSolidOrLiquid ? smoothstep(0.30, 0.66, sig) : smoothstep(0.46, 0.72, sig);
}

/// Looks up authoritative TileLightScanner RGB + inverse emit strength at world-aligned tile `blTc`.
/// Fast path returns on the first L1-cached Load whenever `blTc` owns the emission; only falls back
/// to the brightest 3x3 neighbor when a swaying Dynamic fixture or multi-tile glowmask crosses a
/// tile boundary into an adjacent non-emitting cell.
float4 LoadStaticEmitWithFallback(Texture2D<float4> staticEmitTex, int2 blTc, int2 maxBlTile)
{
    int2 c = clamp(blTc, int2(0, 0), maxBlTile);
    float4 s = staticEmitTex.Load(int3(c, 0));
    if (abs(s.a) > 0.001) {
        return s;
    }
    float4 best = float4(0.0, 0.0, 0.0, 0.0);
    float bestPeak = 0.0;
    [loop]
    for (int dy = -1; dy <= 1; dy++) {
        [loop]
        for (int dx = -1; dx <= 1; dx++) {
            if (dx == 0 && dy == 0) continue;
            int2 nb = clamp(c + int2(dx, dy), int2(0, 0), maxBlTile);
            float4 ns = staticEmitTex.Load(int3(nb, 0));
            if (abs(ns.a) > 0.001) {
                float p = max(ns.r, max(ns.g, ns.b));
                if (p > bestPeak) {
                    bestPeak = p;
                    best = ns;
                }
            }
        }
    }
    return best;
}

/// Google Turbo polynomial colormap for [0, 1] scalar diagnostic heatmaps (e.g. Absorption sigma_t).
float3 TurboColormap(float x)
{
    float t = saturate(x);
    const float4 kRedVec4   = float4(0.13572138, 4.61539260, -42.66032258, 132.13108234);
    const float4 kGreenVec4 = float4(0.09140261, 2.19418839,   4.84296658, -14.18503333);
    const float4 kBlueVec4  = float4(0.10667330, 12.64194608, -60.58204836, 110.36276771);
    const float2 kRedVec2   = float2(-152.94239396, 59.28637943);
    const float2 kGreenVec2 = float2(4.27729857, 2.82956604);
    const float2 kBlueVec2  = float2(-89.90310912, 27.34824973);

    float4 v4 = float4(1.0, t, t * t, t * t * t);
    float2 v2 = v4.zw * v4.z;
    return saturate(float3(
        dot(v4, kRedVec4)   + dot(v2, kRedVec2),
        dot(v4, kGreenVec4) + dot(v2, kGreenVec2),
        dot(v4, kBlueVec4)  + dot(v2, kBlueVec2)
    ));
}

// ----------------------------------------------------------------------------
// Shared Hue-Preserving HDR Highlight Rolloff & Scene Tone Mappers
// ----------------------------------------------------------------------------
float3 SoftHighlightRoll(float3 x, float knee, float bleedStart, float bleedSlope)
{
    float3 cx = max(x, float3(0.0, 0.0, 0.0));
    float peak = max(cx.r, max(cx.g, cx.b));
    if (peak <= 0.0001) return float3(0.0, 0.0, 0.0);
    float mappedPeak;
    if (peak <= knee) {
        mappedPeak = peak;
    } else {
        float excess = peak - knee;
        mappedPeak = knee + (1.0 - knee) * (excess / (excess + (1.0 - knee) * 1.05));
    }
    float3 scaled = cx * (mappedPeak / peak);
    float whiteBleed = saturate((peak - bleedStart) * bleedSlope);
    return lerp(saturate(scaled), float3(mappedPeak, mappedPeak, mappedPeak), whiteBleed);
}

float3 acesToneMap(float3 x)
{
    return clamp((x * (2.51 * x + 0.03)) / (x * (2.43 * x + 0.59) + 0.14),
        float3(0.0, 0.0, 0.0), float3(1.0, 1.0, 1.0));
}

float3 reinhardToneMap(float3 x) { return x / (1.0 + x); }

float3 punchyFilmicToneMap(float3 x)
{
    float3 c = max(float3(0.0, 0.0, 0.0), x - 0.004);
    return clamp((c * (6.2 * c + 0.5)) / (c * (6.2 * c + 1.7) + 0.06), 0.0, 1.0);
}

float3 terrariaNaturalToneMap(float3 x)
{
    return SoftHighlightRoll(x, 0.86, 1.15, 0.22);
}

float3 tonemap(float3 x, float mode)
{
    float3 cx = max(x, float3(0.0, 0.0, 0.0));
    if (mode < 0.5) return terrariaNaturalToneMap(cx);
    if (mode < 1.5) return reinhardToneMap(cx);
    if (mode < 2.5) return acesToneMap(cx);
    return punchyFilmicToneMap(cx);
}

/// 1-LSB triangular-PDF Interleaved Gradient Noise dithering for 8-bit UNorm output.
/// Erases concentric 8-bit quantization banding in dark GI gradients while keeping pure black exact.
float3 DitherUnorm8(uint2 px, float3 srgb)
{
    float n1 = frac(52.9829189 * frac(dot((float2)px, float2(0.06711056, 0.00583715))));
    float n2 = frac(52.9829189 * frac(dot((float2)px + float2(17.0, 31.0), float2(0.06711056, 0.00583715))));
    float tri = (n1 + n2 - 1.0) * (1.0 / 255.0);
    float3 mask = step(float3(1e-5, 1e-5, 1e-5), srgb);
    return saturate(srgb + tri * mask);
}

#endif // RC_UNITS_HLSLI
