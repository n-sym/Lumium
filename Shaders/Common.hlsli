// ============================================================================
// Aetheria SharpPort — shared HLSL (translated 1:1 from WGSL_SHARED_STRUCTS)
// GiFrameUniforms cbuffer = 25 * float4 (400 B), bound as constant buffer b0.
// The size must match GiFrameCb in CbStructs.cs, because the C# side maps the
// buffer with WriteDiscard and copies sizeof(GiFrameCb) bytes: anything short
// leaves the tail fields undefined rather than zero.
// ============================================================================

#include "Units.hlsli"

cbuffer GiFrame : register(b0)
{
    float4 G_SizeAndWorld;     // [0]: giW, giH, TILES_X, TILES_Y
    float4 G_GiWorldRect;      // [1]: rectX, rectY, rectW, rectH
    float4 G_PrevGiWorldRect;  // [2]: prevRectX, prevRectY, prevRectW, prevRectH
    float4 G_LanternLight;     // [3]: lanternX, lanternY, radius(0.38), enabled
    float4 G_SunColorAndDir;   // [4]: sunColor.rgb, sunDirection
    float4 G_AmbientAndTime;   // [5]: ambientFloor.rgb, timeSeconds
    float4 G_GiParams;         // [6]: precisionScale, absorptionScale, blockExtinction, temporalWeight
    float4 G_RcFlags;          // [7]: mergeFixMode (0=off,1=Bilinear4x,2=Interlaced1x,3=Nearest1x,4=TileClamp1x), maxRaySteps, coldBlockStart, diffuseBounceScale
    float4 G_PlayerRect;       // [8]: player.x, player.y, playerW, playerH
    float4 G_PlayerAnim;       // [9]: x = facing (+1 / -1). y = walkDistance, currently always 0.
                               //      z = lantern flag (2 = on, 0 = off); EvaluatePlayerSubpixelOcclusion
                               //      reads bit0 of z as "flying", so that bit is 0 every frame today.
                               //      w = unused (always 0).
    float4 G_SkyAndMisc;       // [10]: skyLineGridY, skyFadeTiles, sunSkyScale, skyPhaseActive
    float4 G_AnchorDelta;      // [11]: (deltaX, deltaY, uEmitterSelfSat, uFieldSoftCap).
                               //       deltaX/Y: grid-tile shift of the GI origin since the previous
                               //       frame. z: Stage 3a tile-emitter ray self-saturation switch (1/0).
                               //       w: Stage 3b Cascade 0 multi-light field soft-cap switch (1/0).
    float4 G_G0AndCorner;      // [12]: (g0W-1, g0H-1, cornerW, cornerH).
                               //       xy: last valid MergedG0 texel, so SampleOpenSkyWindow can
                               //       clamp without a per-call TileG0.GetDimensions (resinfo) in
                               //       the sphere-trace loop.
                               //       zw: DualCorner LUT allocation (tilesX+2, tilesY+2), matching
                               //       EnsureCornerTexture(); Relight reads the LIVE size from
                               //       R_CornerW/H instead (0 = no LUT built this frame).
    float4 G_SkyZenith;        // [13]: zenith.rgb, betaR (Rayleigh density)
    float4 G_SkyHorizon;       // [14]: horizon.rgb, betaM (Aerosol Mie density)
    float4 G_SkyAmbientAniso;  // [15]: ambient.rgb, g (Mie anisotropy)
    float4 G_RcSolid;          // [16]: x = solid-interior A/B switch.
                               //       0 = stepwise Beer-Lambert inside solid texels (A, old)
                               //       1 = ONE analytic exp() over the remaining interval (B)
                               //       y = skyTaps, 1..3 taps per unoccluded Z-slab segment
                               //           (SampleWindowVisibility / EvaluateZSlabWallSegment)
                               //       z = unused, always 0
                               //       w = marchCapScale, multiplier on the per-cascade step cap
    float4 G_SkyEscape;        // [17]: 2.5D Z-slab sky escape (see RcCascade.hlsl).
                               //       x: D_sky, characteristic escape depth of the diffuse sky
                               //          dome, in TILES (2.8 = shipped). Smaller = a narrow
                               //          courtyard has to be wider before its centre lights up.
                               //       y: D_sun, escape depth of the directional sun beam, in
                               //          TILES (12.0 = shipped). Smaller = softer, shorter
                               //          shadows under overhangs and cliffs.
                               //       z: skylight transmission of the window (0..1, 1 = shipped).
                               //          <= 1 so the telescoping sum can never exceed 1.0 and
                               //          an open sky keeps its brightness.
                               //       w: D_wall, Z-slab escape depth for glowing background
                               //          walls in TILES (0 = no lit walls in view, early-out).
    float4 G_BlockAlign;       // [18]: World-16px aligned BlockLight grid (tilesX+1 x tilesY+1).
                               //       xy = (offX, offY) shift in tiles from GI origin to BlockLight grid.
                               //       zw = (deltaBlX, deltaBlY) exact integer tile delta for PrevLightTex.Load.
    float4 G_BlockTileOrigin;  // [19]: xy = (blTileX, blTileY) world tile origin of BlockLight grid,
                               //       z = coneEmitMode (1 = pure-occluder JFA + tangential EmitMip RC, 0 = legacy),
                               //       w = classic4xMode (1 = ~4x full-diagonal cascades + smooth bilinear SDF stepping).
    float4 G_BlockLightCtrl;   // [20]: blEmitScale, blMipMix, blAirSpread, blPersistence
    float4 G_BlockLightMask;   // [21]: blGain, blAirWallMask, blDecoEntMask, blSolidSurfMask
    float4 G_SubpixelCtrl;     // [22]: x = subpixelEmitFilter (1/0), y = sigmaGi (0.90),
                               //       z = blSolidSpread, w = 3-bit option mask:
                               //       bit0 = adaptiveConeStep, bit1 = barycentric3x,
                               //       bit2 = sdfTubeClearance (see GiRenderer.Frame.cs).
    float4 G_HellDome;         // [23]: xyz = Underworld open-background radiance (linear Td), w = hellLineGridY
    float4 G_SoftCapCtrl;      // [24]: x = multiLightKnee, y = multiLightShoulder, zw = unused
};

/// Given a GI-FBO fragCoord (y-up, row 0 at bottom) and giH,
/// returns the corresponding Layer RT / G0 pixel coordinate (y-down, row 0 at top),
/// honoring G_GiWorldRect.xy when the GI grid is locked to world-16px tiles.
int2 GiCoordToRtPixel(float2 fragCoord, int giH)
{
    float prec = max(1.0, G_GiParams.x);
    float rtScale = 16.0 / prec; // pixels per GI texel
    float2 rtF = float2(
        fragCoord.x * rtScale + G_GiWorldRect.x * 16.0,
        ((float)giH - fragCoord.y) * rtScale - G_GiWorldRect.y * 16.0);
    return clamp((int2)floor(rtF), int2(0, 0), (int2)G_G0AndCorner.xy);
}

/// 12.4 fixed-point JFA seed encoding (R16G16_UInt): exact 1/16 GI-texel precision
/// across [0, 4095.875], eliminating RG16F mantissa truncation above coordinate 512.
static const uint JFA_INVALID_SEED = 0xFFFFu;
static const float JFA_FP_SCALE = 16.0;
static const float JFA_FP_INV = 1.0 / 16.0;

uint2 EncodeJfaSeed(float2 pos)
{
    float2 s = clamp(round(pos * JFA_FP_SCALE), float2(0.0, 0.0), float2(65534.0, 65534.0));
    return (uint2)s;
}

bool IsValidJfaSeed(uint2 seed)
{
    return seed.x < JFA_INVALID_SEED;
}

float2 DecodeJfaSeed(uint2 seed)
{
    return (float2)seed * JFA_FP_INV;
}

/// Maps a Layer RT / MergedG0 pixel coordinate to the world-4px aligned MergedAlbedo coordinate.
/// When RC_GI_WORLD_LOCK=0 (G_GiWorldRect.xy == 0), mod4 == (0,0) and this reduces to rtPx >> 2.
int2 RtPixelToAlbedoCoord(int2 rtPx)
{
    int2 mod4 = int2(
        (int)round(-G_GiWorldRect.x * 16.0) & 3,
        (int)round( G_GiWorldRect.y * 16.0) & 3);
    int2 maxAlb = int2((int)G_SizeAndWorld.z * 4, (int)G_SizeAndWorld.w * 4);
    return clamp((rtPx + mod4) >> 2, int2(0, 0), maxAlb);
}

/// Tile-local position inside the GI's world window, in tiles: (gx, gy) y-up.
/// Given a GI-FBO pixel coordinate and the precision scale, returns tc/subTile.
void GiPixelToTile(float2 fragCoord, out int2 tc, out float2 subTile)
{
    float prec = max(1.0, G_GiParams.x);
    float2 tileF = fragCoord / prec;
    tc = clamp((int2)floor(tileF), int2(0, 0), int2((int)G_SizeAndWorld.z - 1, (int)G_SizeAndWorld.w - 1));
    subTile = frac(tileF);
}

/// Unpack MergedG0 (R = coverage, G = matId/255, B = (shape | layer<<4 | hasWall<<7)/255, A = emit).
void DecodeG0(float4 g0, out int layer, out int shape, out int matId, out bool hasWall)
{
    DecodeG0Full(g0, layer, shape, matId, hasWall);
}

void DecodeG0(float4 g0, out int layer, out int shape, out int matId)
{
    bool dummyWall;
    DecodeG0Full(g0, layer, shape, matId, dummyWall);
}

/// True if this G-buffer sample blocks plane light in the SDF.
/// Background planes (Sky/Wall) never block; foreground materials follow MaterialLut CastsShadow + absorption.
bool IsPlaneOccluder(int layer, float absorption, float cov, bool castsShadow)
{
    if (cov <= 0.12 || IsBackgroundLayer(layer) || layer == GBLAYER_ACTUATED || !castsShadow) {
        return false;
    }
    return absorption > SIGMA_AIR_OCC_THRESHOLD;
}

float EvaluatePlayerSubpixelOcclusion(float2 worldPos)
{
    float4 uPlayerRect = G_PlayerRect;
    float4 uPlayerAnim = G_PlayerAnim;
    if (uPlayerRect.z <= 0.01) {
        return 0.0;
    }
    float2 dBox = worldPos - uPlayerRect.xy;
    if (dBox.x < -1.85 || dBox.x > 1.85 || dBox.y < -0.65 || dBox.y > 2.65) {
        return 0.0;
    }

    float facing = (uPlayerAnim.x >= 0.0) ? 1.0 : -1.0;
    float walkPhase = uPlayerAnim.y * 1.8;
    bool isFlying = (uPlayerAnim.z - 2.0 * floor(uPlayerAnim.z * 0.5)) > 0.5;
    float uPrecisionScale = G_GiParams.x;

    // Tier 1: Coarse 1px^2 precision -> smooth anti-aliased capsule envelope
    if (uPrecisionScale <= 1.5) {
        float2 bodyCenter = uPlayerRect.xy + float2(0.0, uPlayerRect.w * 0.52);
        float2 rel = (worldPos - bodyCenter) / float2(0.56, uPlayerRect.w * 0.58);
        float dist = length(rel);
        return 0.36 * 0.82 * smoothstep(1.18, 0.32, dist);
    }

    // Tier 2: Articulated anatomical sub-volumes (4px^2..9px^2+)
    const float CHAR_PIX_RES = 6.0;
    const float PLAYER_ABS = 0.82;
    float2 playerAnchorSnap = floor(uPlayerRect.xy * CHAR_PIX_RES + float2(0.5, 0.5)) / CHAR_PIX_RES;
    float2 pCont = worldPos - playerAnchorSnap;
    float fx = pCont.x * facing;
    float fy = pCont.y;
    float aa = clamp(0.45 / uPrecisionScale, 0.05, 0.24);

    float2 dHead = abs(float2(fx, fy - 1.98)) - float2(0.34, 0.36);
    float sHead = length(max(dHead, 0.0)) + min(max(dHead.x, dHead.y), 0.0);
    float occAnat = 0.43 * PLAYER_ABS * smoothstep(aa, -aa * 0.5, sHead);

    float2 dTorso = abs(float2(fx, fy - 1.21)) - float2(0.37, 0.41);
    float sTorso = length(max(dTorso, 0.0)) + min(max(dTorso.x, dTorso.y), 0.0);
    occAnat = max(occAnat, 0.45 * PLAYER_ABS * smoothstep(aa, -aa * 0.5, sTorso));

    float stride = isFlying ? 0.16 : sin(walkPhase) * 0.22;
    float2 dLegF = abs(float2(fx - (0.14 + stride), fy - 0.41)) - float2(0.16, 0.41);
    float sLegF = length(max(dLegF, 0.0)) + min(max(dLegF.x, dLegF.y), 0.0);
    float2 dLegB = abs(float2(fx - (-0.14 - stride), fy - 0.41)) - float2(0.16, 0.41);
    float sLegB = length(max(dLegB, 0.0)) + min(max(dLegB.x, dLegB.y), 0.0);
    occAnat = max(occAnat, 0.39 * PLAYER_ABS * smoothstep(aa, -aa * 0.5, min(sLegF, sLegB)));

    if (uPrecisionScale <= 3.5) {
        return occAnat;
    }

    // Tier 3: High precision -> exact 6x6 pixel-art sprite grid silhouette
    int2 pGrid = (int2)floor((worldPos - playerAnchorSnap) * CHAR_PIX_RES);
    int px = (int)round((float)pGrid.x * facing);
    int py = pGrid.y;
    float occPixel = 0.0;

    if (py >= 0 && py <= 14 && px >= -4 && px <= 4) {
        int legStride = isFlying ? 1 : (int)round(sin(walkPhase) * 1.4);
        int frontLegX = 1 + legStride;
        int backLegX = -1 - legStride;
        if (py <= 4) {
            bool inFrontLeg = (px >= frontLegX - 1 && px <= frontLegX);
            bool inBackLeg = (px >= backLegX - 1 && px <= backLegX);
            if (inFrontLeg || inBackLeg) {
                occPixel = max(occPixel, 0.40 * PLAYER_ABS);
            }
        } else if (py <= 9) {
            if (px >= -2 && px <= 2) {
                occPixel = max(occPixel, 0.46 * PLAYER_ABS);
            }
            if (px == 3 && py >= 6 && py <= 8) {
                occPixel = max(occPixel, 0.36 * PLAYER_ABS);
            }
        } else {
            bool inHead = (py <= 13 && px >= -2 && px <= 2) || (py == 14 && px >= -1 && px <= 1);
            if (inHead) {
                occPixel = max(occPixel, 0.44 * PLAYER_ABS);
            }
        }
    }

    float pixelBlend = clamp((uPrecisionScale - 3.0) / 2.0, 0.0, 1.0);
    return lerp(occAnat, occPixel, pixelBlend);
}
