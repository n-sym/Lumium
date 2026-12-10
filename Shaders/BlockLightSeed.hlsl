// Block-Light Seed & Decay Precompute (1 thread per tile, zero halo overlap)
#include "Common.hlsli"

Texture2D<float4> PrevLightTex     : register(t0);
Texture2D<float4> Cascade0Tex      : register(t1);
Texture2D<float4> ScatterMip1Tex   : register(t2);
Texture2D<float4> TileG0           : register(t3);
Texture2D<float4> MaterialLut      : register(t4);
Texture2D<float4> AlbedoTex        : register(t5);
Texture2D<float4> DynamicLightTex  : register(t6);
Texture2D<float4> StaticEmitTex    : register(t7);
SamplerState LinearSampler         : register(s0);
RWTexture2D<float4> OutSeedUAV     : register(u0); // rgb = initLight, a = tileAbsorption
RWTexture2D<float4> OutDecayUAV    : register(u1); // rgb = acrylicTint * beerStep, a = linDrain
RWTexture2D<float>  OutWaterUAV    : register(u2); // 1.0 if tile contains Water(32) or Shimmer(35), else 0.0

float4 EvaluateInitialTileLight(int2 clampedTc, bool isColdStart, int tilesX, int tilesY, int blW, int blH,
    out float outTileTint, out int2 outBaseRtPx, out bool outHasCausticWater)
{
    float2 blOff = G_BlockAlign.xy;
    float2 tileOriginGi = (float2)clampedTc - blOff;
    float2 tileCenter = tileOriginGi + float2(0.5, 0.5);

    // Bilinear 4-quadrant sampling over the tile's GI footprint avoids 8 px (at p=2)
    // integer-texel snapping from Load() as the GI grid shifts across world tiles.
    float2 invRect = 1.0 / max(G_GiWorldRect.zw, float2(1.0, 1.0));
    float2 uvMin = float2(0.002, 0.002);
    float2 uvMax = float2(0.998, 0.998);
    float2 uv00 = clamp((tileOriginGi + float2(0.25, 0.25) - G_GiWorldRect.xy) * invRect, uvMin, uvMax);
    float2 uv10 = clamp((tileOriginGi + float2(0.75, 0.25) - G_GiWorldRect.xy) * invRect, uvMin, uvMax);
    float2 uv01 = clamp((tileOriginGi + float2(0.25, 0.75) - G_GiWorldRect.xy) * invRect, uvMin, uvMax);
    float2 uv11 = clamp((tileOriginGi + float2(0.75, 0.75) - G_GiWorldRect.xy) * invRect, uvMin, uvMax);
    float uBlEmitScale = max(0.0, G_BlockLightCtrl.x);
    float3 dynEmit = max(
        max(DynamicLightTex.SampleLevel(LinearSampler, uv00, 0.0).rgb,
            DynamicLightTex.SampleLevel(LinearSampler, uv10, 0.0).rgb),
        max(DynamicLightTex.SampleLevel(LinearSampler, uv01, 0.0).rgb,
            DynamicLightTex.SampleLevel(LinearSampler, uv11, 0.0).rgb)) * (BLOCK_PER_UNIT_EMIT * uBlEmitScale);
    float dynPeak = max(dynEmit.r, max(dynEmit.g, dynEmit.b));
    float dynBlend = (dynPeak > 1e-4) ? smoothstep(0.002, 0.04, dynPeak) : 0.0;
    float4 staticCell = StaticEmitTex.Load(int3(clampedTc, 0));
    // Negative alpha marks a full-cell occluded wall emitter (glowing wall behind a tile).
    bool isOccludedWallEmit = (staticCell.a < -0.001);
    float staticInvStr = abs(staticCell.a);
    bool hasStaticEmit = (staticInvStr > 0.001) && (uBlEmitScale > 0.001);
    bool needOldBlockRgb = (!hasStaticEmit) && (uBlEmitScale > 0.001) && (dynBlend < 0.999);

    int offPxX = (int)round(blOff.x * 16.0);
    int offPxY = (int)round(blOff.y * 16.0);
    int2 baseRtPx = int2(clampedTc.x * 16 - offPxX, (tilesY - 1 - clampedTc.y) * 16 + offPxY);
    outBaseRtPx = baseRtPx;
    int rtW = tilesX * 16;
    int rtH = tilesY * 16;
    float fgSigmaSum = 0.0;
    float fgTintSum = 0.0;
    float fgCovSum = 0.0;
    float staticMaskSum = 0.0;
    float3 emitSum = float3(0.0, 0.0, 0.0);
    float emitWeight = 0.0;
    float3 maxEmit = float3(0.0, 0.0, 0.0);
    bool hasCausticWater = false;

    [unroll]
    for (int sy = 0; sy < 4; sy++) {
        [unroll]
        for (int sx = 0; sx < 4; sx++) {
            int2 rtPx = baseRtPx + int2(sx * 4 + 2, sy * 4 + 2);
            if ((uint)rtPx.x >= (uint)rtW || (uint)rtPx.y >= (uint)rtH) {
                continue;
            }
            float4 g0 = TileG0.Load(int3(rtPx, 0));
            float4 alb4 = (hasStaticEmit || needOldBlockRgb) ? AlbedoTex.Load(int3(RtPixelToAlbedoCoord(rtPx), 0)) : float4(0.0, 0.0, 0.0, 0.0);
            float subE = max(g0.a, alb4.a);
            if (g0.r <= 0.005 && subE <= 0.01) {
                continue;
            }
            int layer, shape, matId;
            DecodeG0(g0, layer, shape, matId);
            if (layer == GBLAYER_LIQUID && (matId == 32 || matId == 35)) {
                hasCausticWater = true;
            }

            bool needLut = (g0.r > 0.02 && !IsBackgroundLayer(layer)) || (needOldBlockRgb && subE > 0.02);
            float4 mat1 = needLut ? MaterialLut.Load(int3(matId, MATLUT_ROW_OPTICS, 0)) : float4(0.0, 0.0, 0.0, 0.0);

            // Background walls (GBLAYER_WALL) never absorb or acrylic-tint foreground block light.
            // Actuated blocks are solid but non-light-blocking, so they are treated as air here.
            if (g0.r > 0.02 && !IsBackgroundLayer(layer) && layer != GBLAYER_ACTUATED) {
                float cov = saturate(g0.r);
                fgSigmaSum += max(0.0, mat1.a) * cov;
                fgTintSum  += saturate(mat1.b) * cov;
                fgCovSum   += cov;
            }

            if (hasStaticEmit) {
                if (subE > 0.01) {
                    staticMaskSum += saturate(subE * staticInvStr);
                }
            } else if (needOldBlockRgb) {
                float emitStr = DecodeG0Emission(subE) * max(0.0, mat1.r);
                if (emitStr > 0.02) {
                    float3 alb = alb4.rgb;
                    float coreMask = IsBackgroundLayer(layer) ? 1.0 : SpriteCoreMask(alb);
                    float effEmit = emitStr * coreMask;
                    if (effEmit > 0.01) {
                        float w = effEmit * effEmit * EmitterChromaWeight(alb);
                        float3 sampleEmit = (alb * alb) * (effEmit * BLOCK_PER_UNIT_EMIT);
                        emitSum += sampleEmit * w;
                        emitWeight += w;
                        maxEmit = max(maxEmit, sampleEmit);
                    }
                }
            }
        }
    }

    // Catch thin 1-2px bottom puddles or tile-edge waterfalls between the 4x4 sample grid.
    if (!hasCausticWater) {
        static const int2 kWaterEdge[4] = { int2(4, 15), int2(12, 15), int2(0, 8), int2(15, 8) };
        [unroll]
        for (int e = 0; e < 4; e++) {
            int2 ep = baseRtPx + kWaterEdge[e];
            if ((uint)ep.x < (uint)rtW && (uint)ep.y < (uint)rtH) {
                float4 eg = TileG0.Load(int3(ep, 0));
                if (eg.r > 0.005) {
                    int el, es, em;
                    DecodeG0(eg, el, es, em);
                    if (el == GBLAYER_LIQUID && (em == 32 || em == 35)) {
                        hasCausticWater = true;
                    }
                }
            }
        }
    }
    outHasCausticWater = hasCausticWater;

    float tileAbsorption = fgSigmaSum * (1.0 / 16.0);
    outTileTint = (fgCovSum > 0.02) ? saturate(fgTintSum / fgCovSum) : 0.0;
    bool isAir = (tileAbsorption <= 0.015);
    float3 staticBlockEmit = float3(0.0, 0.0, 0.0);
    // Authoritative non-solid static emitters (sconces, bottles, candles on tables) often occupy
    // < 3% of the 16x16 cell, which the stricter mask test below would discard entirely.
    bool isNonSolidStaticEmit = hasStaticEmit && !isOccludedWallEmit
        && (tileAbsorption <= 0.5) && (fgCovSum >= 0.05);
    if (hasStaticEmit && (staticMaskSum > 0.02 || isOccludedWallEmit || isNonSolidStaticEmit)) {
        // Occluded wall emitters carry no visible emitter texels in the foreground tile, so
        // they always light the full 16x16 cell (areaWeight 1.0) regardless of tile coverage.
        float emitFrac = isOccludedWallEmit ? 1.0 : (staticMaskSum * (1.0 / 16.0));
        // Solid partial-glowing tiles (e.g. MushroomGrass LLLL/DDDD) scale down by sqrt(emitFrac)
        // so BlockLight does not flood the opaque mud underside; thin non-solid torches stay full reach.
        float areaWeight = isOccludedWallEmit
            ? 1.0
            : ((tileAbsorption > 0.5)
                ? sqrt(emitFrac)
                : max(isNonSolidStaticEmit ? 0.85 : 0.0, saturate(sqrt(emitFrac) * 2.0)));
        // Exposed glowing background walls (no foreground cover) use 0.52 linear scale to match
        // vanilla sRGB 0.60 wall light without overexposing large Gemspark "fake sky" rooms.
        float wallAreaScale = (!isOccludedWallEmit && fgCovSum < 0.05) ? 0.52 : 1.0;
        staticBlockEmit = staticCell.rgb * (BLOCK_PER_UNIT_EMIT * uBlEmitScale * areaWeight * wallAreaScale);
    }
    float3 oldBlockEmit = float3(0.0, 0.0, 0.0);
    if (needOldBlockRgb && emitWeight > 1e-5) {
        float3 avgChromaEmit = emitSum / emitWeight;
        float avgPeak = max(avgChromaEmit.r, max(avgChromaEmit.g, avgChromaEmit.b));
        float maxPeak = max(maxEmit.r, max(maxEmit.g, maxEmit.b));
        float3 chromaBoosted = (avgPeak > 1e-4) ? (avgChromaEmit * (maxPeak / avgPeak)) : maxEmit;
        oldBlockEmit = lerp(avgChromaEmit, chromaBoosted, 0.65);
    }

    float3 blockEmit = max(staticBlockEmit, lerp(oldBlockEmit * uBlEmitScale, dynEmit, dynBlend));
    if (dot(blockEmit, blockEmit) > 0.25) {
        int worldTileX = ((int)round(G_BlockTileOrigin.x) + clampedTc.x) & 255;
        int worldTileY = ((int)round(G_BlockTileOrigin.y) + tilesY - clampedTc.y) & 255;
        float tileSeed = (float)(worldTileY * 256 + worldTileX);
        blockEmit *= 0.96 + 0.04 * sin(G_AmbientAndTime.w * 3.2 + tileSeed * 0.37);
    }

    float3 lanternEmit = float3(0.0, 0.0, 0.0);
    if (G_LanternLight.w > 0.5 && uBlEmitScale > 0.001) {
        float dLantern = length(tileCenter - G_LanternLight.xy);
        if (dLantern < 2.15) {
            float lk = smoothstep(2.15, 0.0, dLantern);
            lanternEmit = LANTERN_UNIT_COLOR * (BLOCK_PER_UNIT_EMIT * uBlEmitScale) * (lk * lk);
        }
    }

    float2 giUV = (tileCenter - G_GiWorldRect.xy) * invRect;
    bool inGi = giUV.x >= 0.0 && giUV.x <= 1.0 && giUV.y >= 0.0 && giUV.y <= 1.0;
    float3 c0Sample = (
        Cascade0Tex.SampleLevel(LinearSampler, uv00, 0.0).rgb +
        Cascade0Tex.SampleLevel(LinearSampler, uv10, 0.0).rgb +
        Cascade0Tex.SampleLevel(LinearSampler, uv01, 0.0).rgb +
        Cascade0Tex.SampleLevel(LinearSampler, uv11, 0.0).rgb) * 0.25;
    // At p <= 2, ScatterMip1 is <= 1 texel/tile and point-loads SdfTex, which aliases
    // strongly across tile borders as the GI grid shifts. The 4-tap Cascade0 average
    // already integrates a full 1x1 tile footprint at p=2; fade ScatterMip1 in for p >= 3.
    float uBlMipMix = clamp(G_BlockLightCtrl.y, 0.0, 1.0);
    float mipWeight = uBlMipMix * saturate((G_GiParams.x - 2.0) * 0.5);
    float3 mip1Sample = (mipWeight > 0.001)
        ? (ScatterMip1Tex.SampleLevel(LinearSampler, uv00, 0.0).rgb +
           ScatterMip1Tex.SampleLevel(LinearSampler, uv10, 0.0).rgb +
           ScatterMip1Tex.SampleLevel(LinearSampler, uv01, 0.0).rgb +
           ScatterMip1Tex.SampleLevel(LinearSampler, uv11, 0.0).rgb) * 0.25
        : c0Sample;
    float3 rcLight = inGi ? lerp(c0Sample, mip1Sample, mipWeight) : G_AmbientAndTime.xyz;

    int2 prevTc = clampedTc + int2((int)round(G_BlockAlign.z), (int)round(G_BlockAlign.w));
    bool inPrev = prevTc.x >= 0 && prevTc.x < blW && prevTc.y >= 0 && prevTc.y < blH;
    float3 prevLight = inPrev ? PrevLightTex.Load(int3(prevTc, 0)).rgb : float3(0.0, 0.0, 0.0);
    float effSigma = clamp(tileAbsorption * G_GiParams.y, 0.0, SIGMA_MAX_CLAMP);
    float3 directRcBlock = rcLight * BeerLambertTransmittance(effSigma, 0.22);
    float3 seedEmit = max(max(blockEmit, max(lanternEmit, dynEmit)), isAir ? rcLight : directRcBlock);

    float uBlPersist = clamp(G_BlockLightCtrl.w, 0.0, 1.0);
    if (isColdStart || !inPrev || uBlPersist <= 0.001) {
        return float4(seedEmit, tileAbsorption);
    }
    float temporalPersistence = (isAir ? 0.86 : 0.90) * uBlPersist;
    return float4(max(seedEmit, prevLight * temporalPersistence), tileAbsorption);
}

[numthreads(8, 8, 1)]
void main(uint3 gid : SV_DispatchThreadID)
{
    int tilesX = (int)G_SizeAndWorld.z;
    int tilesY = (int)G_SizeAndWorld.w;
    int blW = tilesX + 1;
    int blH = tilesY + 1;
    int2 tc = (int2)gid.xy;
    if (tc.x >= blW || tc.y >= blH) {
        return;
    }

    bool isColdStart = G_RcFlags.z > 0.5;
    float tileTint = 0.0;
    int2 baseRtPx = int2(0, 0);
    bool hasCausticWater = false;
    float4 initData = EvaluateInitialTileLight(tc, isColdStart, tilesX, tilesY, blW, blH, tileTint, baseRtPx, hasCausticWater);
    float selfAlpha = initData.a;
    bool isAir = selfAlpha <= 0.015;

    float3 acrylicTint = float3(1.0, 1.0, 1.0);
    if (tileTint > 0.005) {
        int2 a00 = RtPixelToAlbedoCoord(baseRtPx + int2(4, 4));
        int2 a10 = RtPixelToAlbedoCoord(baseRtPx + int2(12, 4));
        int2 a01 = RtPixelToAlbedoCoord(baseRtPx + int2(4, 12));
        int2 a11 = RtPixelToAlbedoCoord(baseRtPx + int2(12, 12));
        float3 albedo = (
            AlbedoTex.Load(int3(a00, 0)).rgb +
            AlbedoTex.Load(int3(a10, 0)).rgb +
            AlbedoTex.Load(int3(a01, 0)).rgb +
            AlbedoTex.Load(int3(a11, 0)).rgb) * 0.25;
        acrylicTint = lerp(float3(1.0, 1.0, 1.0), pow(max(albedo, float3(0.05, 0.05, 0.05)), float3(0.58, 0.58, 0.58)), tileTint);
    }

    float uBlockExtinction = G_GiParams.z;
    float uBlAirSpread = clamp(G_BlockLightCtrl.z, 0.0, 1.5);
    float uBlSolidSpread = clamp(G_SubpixelCtrl.z, 0.0, 1.5);
    float sigmaTile = isAir
        ? (SIGMA_AIR_TILE * 2.60)
        : (clamp(selfAlpha * G_GiParams.y, 0.0, SIGMA_MAX_CLAMP) * (1.0 + 0.80 * uBlockExtinction));
    float beerStep = BeerLambertTransmittance(sigmaTile, BLOCK_DIFFUSION_HOP);
    float spread = isAir ? uBlAirSpread : uBlSolidSpread;
    if (spread <= 1.0) {
        beerStep *= spread;
    } else {
        beerStep = lerp(beerStep, 0.985, (spread - 1.0) * 2.0);
    }
    float linDrain = sigmaTile * BLOCK_DIFFUSION_HOP * uBlockExtinction * 0.035;

    OutSeedUAV[tc] = initData;
    OutDecayUAV[tc] = float4(acrylicTint * beerStep, linDrain);
    OutWaterUAV[tc] = hasCausticWater ? 1.0 : 0.0;
}
