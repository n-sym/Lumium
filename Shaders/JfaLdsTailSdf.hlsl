// Workgroup LDS Fused JFA Tail (steps 2,1) + SDF Builder (WGSL JFA_LDS_TAIL_SDF_WGSL 1:1)
#include "Common.hlsli"

Texture2D<uint2>  InJfaTex        : register(t0); // R16G16_UInt: 12.4 fixed-point sub-pixel seed
Texture2D<float4> TileG0          : register(t1); // Deferred G-buffer (R: coverage, G: matLow, B: shape, A: emit)
Texture2D<float4> MaterialLut     : register(t2); // 256x3: row 0 albedo, row 1 emit + absorption, row 2 behavior
Texture2D<float4> AlbedoTex       : register(t3); // Layer RT albedo (RGB) + 4x4 sub-tile reduced emit (A)
Texture2D<float4> PrevGiTex       : register(t4); // Previous frame GI history for diffuse bounce
Texture2D<float4> DynamicLightTex : register(t5); // Deferred Lighting.AddLight radial RT (giW x giH)
Texture2D<float4> StaticEmitTex   : register(t6); // World-aligned (tilesX+1 x tilesY+1) static emit RGB + invStrength
Texture2D<float>  StaticEmitDhTex : register(t7); // World-aligned (tilesX+1 x tilesY+1) Crofton hydraulic diameter D_h = 4A/P
SamplerState LinearSampler        : register(s0);
RWTexture2D<float4> OutSdfUAV      : register(u0);
RWTexture2D<float2> OutSkyWinUAV   : register(u1); // R: skyOpenSum, G: pure-occluder distance (>= 0)
RWTexture2D<float4> OutEmitMip0UAV : register(u2); // RGB: air emitter radiance, A: max peak (Mip 0)
RWTexture2D<float4> OutWallEmitUAV : register(u3); // RGB: Z-slab glowing background wall radiance

groupshared uint2 ldsSeeds[256];

// Eight neighbour tiles, in the same layout/weights as the Web reference's SDF_BUILD_FRAG:
// axis neighbours are sampled 1.25 tiles out (0.25 into the open tile), diagonals 1.15 on
// both axes with 0.75 weight. Tile centres are y-up, matching fragCoord.
static const float2 kNbOffset[8] = {
    float2( 1.25,  0.00), float2(-1.25,  0.00),
    float2( 0.00,  1.25), float2( 0.00, -1.25),
    float2( 1.15,  1.15), float2(-1.15,  1.15),
    float2( 1.15, -1.15), float2(-1.15, -1.15)
};
static const float kNbWeight[8] = { 1.0, 1.0, 1.0, 1.0, 0.75, 0.75, 0.75, 0.75 };

/// True when the JFA seed proves this GI texel is open air.
/// An air texel's seed points at the nearest BLOCK (>= 0.5 texel away); a solid texel's
/// seed is its own centre, i.e. distance 0. This is the pre-tail seed map, so it still
/// describes the geometry of this frame and not the tail's own relaxation.
bool IsAirTexel(int2 pix, int2 maxCoord)
{
    int2 c = clamp(pix, int2(0, 0), maxCoord);
    uint2 seed = InJfaTex.Load(int3(c, 0));
    if (!IsValidJfaSeed(seed)) {
        return true;
    }
    float2 d = DecodeJfaSeed(seed) - ((float2)c + float2(0.5, 0.5));
    return dot(d, d) > 0.24;
}

/// Crofton hydraulic-diameter (D_h = 4*Area / Perimeter >= 1.0) radiometric scaling for
/// non-occluding foreground plane emitters (active/actuated Gemspark blocks, etc.).
/// At D_h = 1.0 (1x1 block), 0.16 * 6.50 = 1.04 Td/tile matches a single Torch's 2D flux;
/// as D_h grows, 1/D_h cancels linear 2D chord-length accumulation so 1x1 blocks, 1x20 strips,
/// and 20x20 walls all converge to the same balanced interior/exterior illuminance.
float TransSolidEmitScale(float dh)
{
    return 0.16 / max(1.0, dh);
}

/// Band-0a / non-subpixel equivalent of TransSolidEmitScale (matched to UltraSpeed tileAirScale).
float TransSolidBand0Scale(float dh)
{
    return 0.58 / max(1.0, dh);
}

/// Exact Z-Slab partition-of-unity complement for finite glowing background wall patches.
/// An infinite glowing wall captures 100% of the 2.5D Z-Slab kernel (D_wall = G_SkyEscape.w),
/// while a finite patch of diameter D_h only captures (1 - exp(-0.5 * D_h / D_wall)).
/// Injecting the missing exp(-0.5 * D_h / D_wall) fraction into local 2D EmitMip0 with 1/D_h
/// chord normalization makes 1x2 chandelier bulbs shine smoothly like real local lamps while
/// smoothly tapering to exact 0 for large (>= ~16-tile) fake-sky rooms (zero MarchField overhead).
float LocalWallEmitDensity(float dh, float wallDepth)
{
    float safeDh = max(1.0, dh);
    if (wallDepth <= 0.01) {
        return 1.15 / safeDh;
    }
    float zComp = exp(-0.5 * safeDh / max(0.5, wallDepth));
    float taper = smoothstep(0.08, 0.22, zComp);
    return (1.15 / safeDh) * zComp * taper;
}

[numthreads(8, 8, 1)]
void main(uint3 wgId : SV_GroupID, uint3 lid : SV_GroupThreadID, uint lIdx : SV_GroupIndex)
{
    int giW = (int)G_SizeAndWorld.x;
    int giH = (int)G_SizeAndWorld.y;
    int2 maxCoord = int2(giW - 1, giH - 1);
    int2 baseTile = (int2)wgId.xy * 8 - int2(4, 4);

    // Collaboratively load 16x16 halo tile into workgroup shared memory
    [unroll]
    for (uint k = 0; k < 4; k++) {
        uint idx = lIdx + k * 64;
        int tx = (int)(idx % 16);
        int ty = (int)(idx / 16);
        int2 gCoord = clamp(baseTile + int2(tx, ty), int2(0, 0), maxCoord);
        ldsSeeds[idx] = InJfaTex.Load(int3(gCoord, 0));
    }
    GroupMemoryBarrierWithGroupSync();

    int lx = (int)lid.x + 4;
    int ly = (int)lid.y + 4;
    uint centerIdx = (uint)(ly * 16 + lx);
    int2 ip = (int2)wgId.xy * 8 + (int2)lid.xy;
    float2 fragCoord = (float2)ip + float2(0.5, 0.5);

    uint2 bestSeed = ldsSeeds[centerIdx];
    float bestDistSq = 1e20;
    if (IsValidJfaSeed(bestSeed)) {
        float2 d0 = fragCoord - DecodeJfaSeed(bestSeed);
        bestDistSq = dot(d0, d0);
    }

    // A seeded block texel q has initial sub-pixel centroid within 0.354 px of q + 0.5 (dist^2 <= 0.125).
    // Any air texel in the 5x5 neighborhood has an invalid seed or a neighbor seed (dist^2 >= 0.56).
    // Checking the 5x5 neighborhood here (while ldsSeeds holds the pre-tail seeds) gives the true
    // "within ~2 GI texels of air" flag for surface diffuse bounce and O(1) deep-core skip.
    bool isNearAir2 = (bestDistSq > 0.24);
    if (!isNearAir2) {
        [unroll]
        for (int ay = -2; ay <= 2; ay++) {
            [unroll]
            for (int ax = -2; ax <= 2; ax++) {
                if (ax * ax + ay * ay <= 5) {
                    int2 nCoord = clamp(baseTile + int2(lx + ax, ly + ay), int2(0, 0), maxCoord);
                    float2 nSelf = (float2)nCoord + float2(0.5, 0.5);
                    uint2 nSeed = ldsSeeds[(uint)((ly + ay) * 16 + (lx + ax))];
                    if (!IsValidJfaSeed(nSeed)) {
                        isNearAir2 = true;
                    } else {
                        float2 nDiff = DecodeJfaSeed(nSeed) - nSelf;
                        if (dot(nDiff, nDiff) > 0.24) {
                            isNearAir2 = true;
                        }
                    }
                }
            }
        }
    }

    // Step = 2 in workgroup LDS
    [unroll]
    for (int dy2 = -1; dy2 <= 1; dy2++) {
        [unroll]
        for (int dx2 = -1; dx2 <= 1; dx2++) {
            uint2 cand = ldsSeeds[(uint)((ly + dy2 * 2) * 16 + (lx + dx2 * 2))];
            if (IsValidJfaSeed(cand)) {
                float2 diff = fragCoord - DecodeJfaSeed(cand);
                float dSq = dot(diff, diff);
                if (dSq < bestDistSq) {
                    bestDistSq = dSq;
                    bestSeed = cand;
                }
            }
        }
    }
    GroupMemoryBarrierWithGroupSync();
    ldsSeeds[centerIdx] = bestSeed;
    GroupMemoryBarrierWithGroupSync();

    // Step = 1 in workgroup LDS
    [unroll]
    for (int dy1 = -1; dy1 <= 1; dy1++) {
        [unroll]
        for (int dx1 = -1; dx1 <= 1; dx1++) {
            uint2 cand = ldsSeeds[(uint)((ly + dy1) * 16 + (lx + dx1))];
            if (IsValidJfaSeed(cand)) {
                float2 diff = fragCoord - DecodeJfaSeed(cand);
                float dSq = dot(diff, diff);
                if (dSq < bestDistSq) {
                    bestDistSq = dSq;
                    bestSeed = cand;
                }
            }
        }
    }

    if (ip.x < giW && ip.y < giH) {
        static const float2 kSubOff[4] = {
            float2(-0.25, -0.25), float2( 0.25, -0.25),
            float2(-0.25,  0.25), float2( 0.25,  0.25)
        };

        float occCount = 0.0;
        float skyOpenSum = 0.0;
        float occSigmaSum = 0.0;
        float bestEmitScore = 0.0;
        float3 bestEmitRgb = float3(0.0, 0.0, 0.0);
        bool bestUsedStaticRgb = false;
        float3 emitChromaSum = float3(0.0, 0.0, 0.0);
        float emitChromaWeight = 0.0;
        float3 occAlbedoSum = float3(0.0, 0.0, 0.0);
        float3 occludedWallRgb = float3(0.0, 0.0, 0.0);
        float3 occludedWallLocalAir = float3(0.0, 0.0, 0.0);
        bool hasOccludedWallEmit = false;
        float wallDepth = G_SkyEscape.w;
        bool wallZSlabActive = (wallDepth > 0.01);
        float3 wallBg4Sum = float3(0.0, 0.0, 0.0);
        float3 wallLocal4Sum = float3(0.0, 0.0, 0.0);

        float prec = max(1.0, G_GiParams.x);
        float invPrec = 1.0 / prec;
        bool useSubTileReduce = (prec <= 4.5);
        int2 maxBlTile = int2((int)G_SizeAndWorld.z, (int)G_SizeAndWorld.w);
        float nonSolidBoost = (prec >= 3.5) ? 1.45 : ((prec >= 2.0) ? 1.20 : 1.0);

        float4 dynL = DynamicLightTex.Load(int3(ip, 0));
        float dynScore = saturate(dynL.a);
        float3 dynEmit = dynL.rgb * RAD_PER_UNIT_EMIT;
        float dynPeak = max(dynEmit.r, max(dynEmit.g, dynEmit.b));
        float dynBlend = (dynL.a > 0.002 && dynPeak > 1e-4) ? smoothstep(0.0, 0.04, dynL.a) : 0.0;

        [loop]
        for (int s = 0; s < 4; s++) {
            float2 subFrag = fragCoord + kSubOff[s];
            int2 subRtPx = GiCoordToRtPixel(subFrag, giH);
            float4 g0 = TileG0.Load(int3(subRtPx, 0));

            int layer, shape, matId;
            bool hasWall;
            DecodeG0(g0, layer, shape, matId, hasWall);

            float4 alb = AlbedoTex.Load(int3(RtPixelToAlbedoCoord(subRtPx), 0));
            // AlbedoTex.a is a 4x4 block reduce of the per-pixel G-buffer emit: it only proves that
            // SOME pixel of the block emits, never that THIS cell does. A foreground cell may borrow
            // it only when the cell itself owns a real (strictly positive) static emitter, otherwise
            // a non-emitting foreground tile sharing a 4x4 block with an exposed glowing wall would
            // inherit the wall's radiance (e.g. AlphabetStatue over DiamondGemsparkWall).
            float ownEmit = g0.a;
            float blockEmit = useSubTileReduce ? alb.a : 0.0;
            bool isWallPlane = IsBackgroundLayer(layer);
            int2 blTc = clamp((int2)floor(G_GiWorldRect.xy + subFrag * invPrec + G_BlockAlign.xy), int2(0, 0), maxBlTile);
            // Exact-cell lookup only when a foreground block reduce could promote emission. Negative
            // alpha is an occluded-wall marker (`wallLit && !tileLit && !liqLit && tile.HasTile`),
            // never a foreground emitter, so it must not authorize the promotion.
            float4 stExact = float4(0.0, 0.0, 0.0, 0.0);
            if (!isWallPlane && blockEmit > 0.01) stExact = StaticEmitTex.Load(int3(blTc, 0));
            float g0Emit = ownEmit;
            if (isWallPlane) {
                g0Emit = max(ownEmit, blockEmit);
            } else if (blockEmit > 0.01 && (ownEmit > 0.01 || stExact.a > 0.001)) {
                g0Emit = max(g0Emit, blockEmit);
            }

            bool needMatLut = (g0.r > 0.10) || (ownEmit > 0.01) || (blockEmit > 0.01) || (!hasWall && layer == GBLAYER_WALL);
            float4 mat1 = needMatLut ? MaterialLut.Load(int3(matId, MATLUT_ROW_OPTICS, 0)) : float4(0.0, 0.0, 0.0, 0.0);
            bool castsShadow = (g0.r > 0.10 && !IsBackgroundLayer(layer)) && LoadMatCastsShadow(MaterialLut, matId);

            float sigma = 0.0;
            bool subOcc = false;
            if (!IsBackgroundLayer(layer) && g0.r > 0.10) {
                // Actuated blocks move but never absorb plane light: zero sigma takes the
                // `sigma < 0.10` open-sky branch below just like a non-occluding deco tile.
                sigma = (layer == GBLAYER_ACTUATED) ? 0.0 : max(SIGMA_MIN_TILE, mat1.a);
                if (g0.r > 0.12) {
                    subOcc = IsPlaneOccluder(layer, sigma, g0.r, castsShadow);
                }
            }

            if (!hasWall) {
                if (layer == GBLAYER_WALL) {
                    // Per-material wall skylight transmission (0 = opaque sealed wall, 0.88 = glass window)
                    skyOpenSum += 0.25 * saturate(mat1.g);
                } else if (layer == GBLAYER_SKY || g0.r <= 0.10 || !castsShadow || (sigma < 0.10 && layer != GBLAYER_LIQUID)) {
                    // Water at 0.055 sigma must keep exponential depth attenuation instead of
                    // injecting full open-sky light into the deep-water column.
                    skyOpenSum += 0.25;
                } else if (sigma < 0.80) {
                    skyOpenSum += 0.25 * exp(-sigma * 2.0);
                }
            }

            if (subOcc) {
                occCount += 1.0;
                occSigmaSum += sigma;
                occAlbedoSum += (max(alb.r, max(alb.g, alb.b)) > 0.005) ? alb.rgb : float3(0.5, 0.5, 0.5);
            }

            if (g0Emit > 0.01 && mat1.r > 0.001) {
                float4 st = LoadStaticEmitWithFallback(StaticEmitTex, blTc, maxBlTile);
                // Negative alpha marks a full-cell OCCLUDED WALL emitter (glowing wall behind a
                // foreground tile), not a foreground emitter. A foreground cell may therefore only
                // consume a POSITIVE static alpha; a negative marker must fall through to the
                // occluded-wall backlighting branch below instead of a 2.90x Band-0a blast.
                float stInvStr = abs(st.a);
                bool fgStaticEmit = isWallPlane || st.a > 0.001;
                if (isWallPlane && wallZSlabActive) {
                    float subDh = max(1.0, StaticEmitDhTex.Load(int3(blTc, 0)));
                    float localDens = LocalWallEmitDensity(subDh, wallDepth);
                    if (stInvStr > 0.001) {
                        float subMask = saturate(g0Emit * stInvStr);
                        wallBg4Sum += st.rgb * (subMask * 0.72);
                        if (localDens > 1e-5) {
                            wallLocal4Sum += st.rgb * (subMask * localDens);
                        }
                    } else {
                        float emitStr = DecodeG0Emission(g0Emit) * max(0.0, mat1.r);
                        if (emitStr > 0.04) {
                            float3 linSrc = (alb.rgb * alb.rgb) * emitStr;
                            wallBg4Sum += linSrc * 0.72;
                            if (localDens > 1e-5) {
                                wallLocal4Sum += linSrc * localDens;
                            }
                        }
                    }
                } else if (stInvStr > 0.001 && fgStaticEmit) {
                    float subMask = saturate(g0Emit * stInvStr);
                    float stPeak = max(st.r, max(st.g, st.b));
                    float effEmit = stPeak * subMask;
                    if (effEmit > bestEmitScore) {
                        bestEmitScore = effEmit;
                        float radBoost = (!subOcc && !isWallPlane) ? nonSolidBoost : 1.10;
                        bool planeEmitter = IsPlaneEmitterLayer(layer);
                        bool isNonOccPlane = planeEmitter && !subOcc;
                        float subDh = isNonOccPlane ? max(1.0, StaticEmitDhTex.Load(int3(blTc, 0))) : 1.0;
                        float radScale = isNonOccPlane
                            ? TransSolidBand0Scale(subDh)
                            : (planeEmitter ? 0.55 : (RAD_PER_UNIT_EMIT * radBoost));
                        bestEmitRgb = st.rgb * (subMask * radScale);
                        bestUsedStaticRgb = true;
                    }
                } else {
                    float emitStr = DecodeG0Emission(g0Emit) * max(0.0, mat1.r);
                    if (emitStr > 0.04) {
                        float coreMask = isWallPlane ? 1.0 : SpriteCoreMask(alb.rgb);
                        float effEmit = emitStr * coreMask;
                        bool isNewBest = (effEmit > bestEmitScore);
                        if (isNewBest) {
                            bestEmitScore = effEmit;
                            bestUsedStaticRgb = false;
                        }
                        float3 emitAlbLin = alb.rgb * alb.rgb;
                        if (effEmit > 0.01) {
                            float cw = effEmit * EmitterChromaWeight(alb.rgb);
                            emitChromaSum += emitAlbLin * cw;
                            emitChromaWeight += cw;
                        }
                        if (isNewBest) {
                            bestEmitRgb = emitAlbLin * (effEmit * RAD_PER_UNIT_EMIT);
                        }
                    }
                }
            } else if (g0.r > 0.10) {
                // Exact-cell lookup (no neighbor fallback!) so only cells that actually contain a
                // glowing wall behind a foreground tile (e.g. LivingMahoganyLeaves, Platforms,
                // Beams, StoneSlab over DiamondGemspark) emit Band-0a backlighting.
                float4 st = StaticEmitTex.Load(int3(blTc, 0));
                if (st.a < -0.001) {
                    bool softFg = (!subOcc || sigma < 0.60);
                    if (!subOcc) {
                        occludedWallRgb = max(occludedWallRgb, st.rgb);
                        float occDh = max(1.0, StaticEmitDhTex.Load(int3(blTc, 0)));
                        occludedWallLocalAir = max(occludedWallLocalAir, st.rgb * LocalWallEmitDensity(occDh, wallDepth));
                        hasOccludedWallEmit = true;
                    }
                    if (!wallZSlabActive || subOcc) {
                        float stPeak = max(st.r, max(st.g, st.b));
                        if (stPeak > bestEmitScore) {
                            bestEmitScore = stPeak;
                            bestEmitRgb = st.rgb * (softFg ? 0.45 : 0.32);
                            bestUsedStaticRgb = true;
                        }
                    }
                }
            }
        }
        if (!bestUsedStaticRgb && emitChromaWeight > 1e-4 && bestEmitScore > 0.04) {
            float3 avgChroma = emitChromaSum / emitChromaWeight;
            float chromaPeak = max(avgChroma.r, max(avgChroma.g, avgChroma.b));
            if (chromaPeak > 0.05) {
                float3 normChroma = avgChroma / chromaPeak;
                float bestPeak = max(bestEmitRgb.r, max(bestEmitRgb.g, bestEmitRgb.b));
                bestEmitRgb = lerp(bestEmitRgb, normChroma * bestPeak, 0.72);
            }
        }

        // Distinguish static/tile emitters from pure dynamic lights (projectiles, dust, windows):
        // Projectiles and dust emit via DynamicLightTex in mid-air and MUST NEVER self-absorb!
        bool isTileEmitter = (bestEmitScore > 0.04);
        float3 tileOnlyEmitRgb = bestEmitRgb;

        if (dynBlend > 0.0) {
            bestEmitScore = max(bestEmitScore, dynScore);
            bestEmitRgb = max(bestEmitRgb, dynEmit * dynBlend);
        }

        float2 normUV = fragCoord / float2((float)giW, (float)giH);
        float2 worldPos = G_GiWorldRect.xy + normUV * G_GiWorldRect.zw;
        float playerOcc = EvaluatePlayerSubpixelOcclusion(worldPos);

        bool isOccluder = (occCount > 0.0) || (playerOcc > 0.02);
        bool isPrimaryEmitter = (bestEmitScore > 0.04);
        bool isBlock = isOccluder || isPrimaryEmitter;

        float signedDist = 1024.0;
        float3 emitRgb = float3(0.0, 0.0, 0.0);

        float distToBlock = IsValidJfaSeed(bestSeed) ? sqrt(bestDistSq) : 1024.0;
        float occDist = isOccluder ? 0.0 : max(0.05, distToBlock - 0.5);

        if (!isBlock) {
            signedDist = max(0.05, distToBlock - 0.5);
        } else {
            emitRgb = bestEmitRgb;

            // Partial sub-texel coverage (slopes, half-bricks, platforms) scales effective optical depth.
            // Pure-air emitters (!isOccluder: projectiles, dust, torches in air) have effSigma = 0.0!
            float covFrac = (occCount > 0.0) ? (occCount * 0.25) : 0.0;
            float avgSigma = (occCount > 0.0) ? (occSigmaSum / occCount) : 0.0;
            float effSigma = isOccluder ? max(playerOcc, avgSigma * (0.40 + 0.60 * covFrac)) : 0.0;

            // Submerged seabed / underwater reef solids directly bordering translucent liquid
            // (Water=32, Shimmer=35) are exposed light-receiving surfaces, NOT buried deep-core rock.
            if (isOccluder && !isNearAir2 && effSigma >= 0.60) {
                int2 maxG0 = (int2)G_G0AndCorner.xy;
                int2 cPx = GiCoordToRtPixel(fragCoord, giH);
                static const int2 kLiqNb[6] = {
                    int2(0, -14), int2(-14, 0), int2(14, 0), int2(0, 14),
                    int2(-12, -12), int2(12, -12)
                };
                [loop]
                for (int ln = 0; ln < 6; ln++) {
                    int ll, ls, lm;
                    bool lw;
                    DecodeG0(TileG0.Load(int3(clamp(cPx + kLiqNb[ln], int2(0, 0), maxG0), 0)), ll, ls, lm, lw);
                    if (ll == GBLAYER_LIQUID && (lm == 32 || lm == 35)) {
                        isNearAir2 = true;
                        break;
                    }
                }
            }

            // ---- Zero-pass Temporal Multi-Bounce Diffuse Radiosity -------------------
            // Ported from the Web reference's SDF_BUILD_FRAG (Temporal Albedo Bounce).
            //
            // The incident irradiance of a surface MUST be gathered from the open-air tiles
            // around it, never from the surface's own texel: that probe sits INSIDE the
            // solid, attenuated by its own optical depth (and cascade 0 deliberately
            // suppresses its self-bounce), so it reports the light *inside* the wall.
            // Measured on one dumped frame: over all solid texels the resolved GI averages
            // 0.023 vs 0.489 in air (21.5x); on the surface texels this pass actually
            // bounces from, the own probe is a median 1.2x darker than the air beside it
            // and up to ~100x darker in shaded pockets.
            //
            // On top of the wrong probe, the old operator was also missing the reference's
            // calibration: the 2.65x gain, the 1/(1+0.25*peak) soft knee, the 56% peak mix
            // and the albedo chroma boost. Together that made the feedback ~0.002 at the
            // default scale - below one 8-bit step, i.e. "the temporal bounce does not
            // work" at any slider value in [0, 0.30]. Ported term for term, the per-texel
            // gain on that same frame rises 2.6x (median) and the resolved field at block
            // texels goes 0.0227 -> 0.0288 with 4x more surface texels emitting at all.
            float uDiffuseBounceScale = min(0.35, G_RcFlags.w);
            if (isOccluder && isNearAir2 && uDiffuseBounceScale > 0.001) {
                float2 anchorShiftUV = G_AnchorDelta.xy / max(G_SizeAndWorld.zw, float2(1.0, 1.0));
                float2 prevSpan = max(G_PrevGiWorldRect.zw, float2(1.0, 1.0));
                float2 tileCenterWorld = G_GiWorldRect.xy
                    + (floor(fragCoord / max(1.0, G_GiParams.x)) + float2(0.5, 0.5))
                      / G_SizeAndWorld.zw * G_GiWorldRect.zw;

                float3 incLight = float3(0.0, 0.0, 0.0);
                float3 incPeak = float3(0.0, 0.0, 0.0);
                float wSum = 0.0;

                if (occCount <= 0.0) {
                    // Player silhouette: a sub-block occluder that is not part of the tile
                    // grid, standing in open air. Its own texel IS the air irradiance, so
                    // there is nothing to gather around it.
                    float2 uvSelf = (worldPos - G_PrevGiWorldRect.xy) / prevSpan + anchorShiftUV;
                    float3 s0 = max(float3(0.0, 0.0, 0.0),
                        PrevGiTex.SampleLevel(LinearSampler, clamp(uvSelf, float2(0.002, 0.002), float2(0.998, 0.998)), 0.0).rgb);
                    incLight += s0;
                    incPeak = max(incPeak, s0);
                    wSum = 1.0;
                } else {
                    [loop]
                    for (int n = 0; n < 8; n++) {
                        float2 off = kNbOffset[n];
                        // Reject the directions whose adjacent tile is solid: a probe buried
                        // in the neighbour block carries no incident light.
                        float2 nTileCenterWorld = tileCenterWorld + sign(off);
                        float2 nPixF = (nTileCenterWorld - G_GiWorldRect.xy) / G_GiWorldRect.zw * G_SizeAndWorld.xy;
                        if (IsAirTexel((int2)floor(nPixF), maxCoord)) {
                            float2 nWorld = tileCenterWorld + off;
                            float2 uvN = (nWorld - G_PrevGiWorldRect.xy) / prevSpan + anchorShiftUV;
                            float3 sN = max(float3(0.0, 0.0, 0.0),
                                PrevGiTex.SampleLevel(LinearSampler, clamp(uvN, float2(0.002, 0.002), float2(0.998, 0.998)), 0.0).rgb);
                            incLight += sN * kNbWeight[n];
                            incPeak = max(incPeak, sN);
                            wSum += kNbWeight[n];
                        }
                    }
                }

                if (wSum > 0.001) {
                    // Average + peak-mix keeps a single bright opening visible instead of
                    // diluting it across the eight neighbours.
                    incLight = lerp(incLight / wSum, incPeak, 0.56);

                    // Energy-conserving soft knee: a close-range HDR emitter must not clip.
                    float incPeakMax = max(incLight.r, max(incLight.g, incLight.b));
                    float3 safeIrradiance = incLight / (1.0 + incPeakMax * 0.25);

                    float3 rawAlbedo = (occCount > 0.0) ? (occAlbedoSum / occCount) : float3(0.5, 0.5, 0.5);
                    // Chromaticity boost so grass/wood/brick cast distinctly coloured bounce.
                    float albLum = max(0.08, dot(rawAlbedo, LUMA_REC709));
                    float3 bounceAlbedo = min(float3(0.92, 0.92, 0.92),
                        lerp(rawAlbedo, rawAlbedo * (0.68 / albLum), 0.42));
                    // Emitters re-emit their own light directly; they must not also amplify
                    // it through the feedback loop (Neumann series must stay contractive:
                    // 0.92 * 0.30 * 2.65 = 0.73 < 1).
                    float nonEmissiveMask = clamp(1.0 - dot(bestEmitRgb, float3(0.3333, 0.3333, 0.3333)) * 0.65, 0.0, 1.0);

                    emitRgb += bounceAlbedo * safeIrradiance * (uDiffuseBounceScale * 2.65 * nonEmissiveMask);
                }
            }

            signedDist = PackSdfBlock(effSigma, isPrimaryEmitter, isTileEmitter, isNearAir2);
        }

        OutSdfUAV[ip] = float4(signedDist, emitRgb);
        OutSkyWinUAV[ip] = float2(skyOpenSum, occDist);
        if (G_SubpixelCtrl.x > 0.5 && G_BlockTileOrigin.z > 0.5) {
            // Sub-pixel bandlimited emission Stage 1: exact 2D area-conserving air flux integral
            // over the GI texel's TileG0 RT footprint, accelerated by 4x4 AlbedoTex.a early-out.
            float solidOcc = (occCount >= 1.5) ? 1.0 : 0.0;
            float3 rawTileAir = float3(0.0, 0.0, 0.0);
            float3 wallEmitOut = float3(0.0, 0.0, 0.0);
            if (solidOcc < 0.5) {
                float rtScale = 16.0 * invPrec;
                float rectX16 = G_GiWorldRect.x * 16.0;
                float rectY16 = G_GiWorldRect.y * 16.0;
                int2 maxG0 = (int2)G_G0AndCorner.xy;
                int rx0 = clamp((int)floor((float)ip.x * rtScale + rectX16), 0, maxG0.x);
                int rx1 = clamp((int)floor((float)(ip.x + 1) * rtScale + rectX16) - 1, rx0, maxG0.x);
                int ry0 = clamp((int)floor(((float)giH - (float)(ip.y + 1)) * rtScale - rectY16), 0, maxG0.y);
                int ry1 = clamp((int)floor(((float)giH - (float)ip.y) * rtScale - rectY16) - 1, ry0, maxG0.y);

                int2 mod4 = int2(
                    (int)round(-rectX16) & 3,
                    (int)round(rectY16) & 3);
                int2 maxAlb = int2((int)G_SizeAndWorld.z * 4, (int)G_SizeAndWorld.w * 4);
                int bx0 = clamp((rx0 + mod4.x) >> 2, 0, maxAlb.x);
                int bx1 = clamp((rx1 + mod4.x) >> 2, bx0, maxAlb.x);
                int by0 = clamp((ry0 + mod4.y) >> 2, 0, maxAlb.y);
                int by1 = clamp((ry1 + mod4.y) >> 2, by0, maxAlb.y);

                float3 planeEmitSum = float3(0.0, 0.0, 0.0);
                float3 pointEmitSum = float3(0.0, 0.0, 0.0);
                float3 wallExactSum = float3(0.0, 0.0, 0.0);
                float pointWeightSum = 0.0;
                // Flattened 2-level (block -> pixel) loop with inner-scoped cache eliminates fxc's
                // 4-level loop-phi register duplication (cuts JfaLdsTailSdf temps dramatically).
                uint bSpanX = (uint)(bx1 - bx0 + 1);
                uint bTotal = bSpanX * (uint)(by1 - by0 + 1);
                float invRtScale = 1.0 / rtScale;
                [loop]
                for (uint bi = 0u; bi < bTotal; bi++) {
                    int bx = bx0 + (int)(bi % bSpanX);
                    int by = by0 + (int)(bi / bSpanX);
                    float4 albBlk = AlbedoTex.Load(int3(bx, by, 0));
                    if (albBlk.a <= 0.0005) {
                        continue;
                    }
                    bool hasAlbBlk = (max(albBlk.r, max(albBlk.g, albBlk.b)) > 0.05);
                    int bRx0 = max(rx0, (bx << 2) - mod4.x);
                    int bRx1 = min(rx1, ((bx << 2) + 3) - mod4.x);
                    int bRy0 = max(ry0, (by << 2) - mod4.y);
                    int bRy1 = min(ry1, ((by << 2) + 3) - mod4.y);
                    uint pSpanX = (uint)(bRx1 - bRx0 + 1);
                    uint pTotal = pSpanX * (uint)(bRy1 - bRy0 + 1);
                    int2 lastBlTc = int2(-1, -1);
                    float4 lastSt = float4(0.0, 0.0, 0.0, 0.0);
                    float lastDh = 1.0;
                    int lastMatId = -1;
                    float4 lastMat1 = float4(0.0, 0.0, 0.0, 0.0);
                    bool lastCastsShadow = false;
                    [loop]
                    for (uint pi = 0u; pi < pTotal; pi++) {
                        int rx = bRx0 + (int)(pi % pSpanX);
                        int ry = bRy0 + (int)(pi / pSpanX);
                        float4 pxG0 = TileG0.Load(int3(rx, ry, 0));
                        if (pxG0.a <= 0.004 || pxG0.r <= 0.005) {
                            continue;
                        }
                        int pxLayer, pxShape, pxMatId;
                        DecodeG0(pxG0, pxLayer, pxShape, pxMatId);
                        if (pxMatId != lastMatId) {
                            lastMatId = pxMatId;
                            lastMat1 = MaterialLut.Load(int3(pxMatId, MATLUT_ROW_OPTICS, 0));
                            lastCastsShadow = LoadMatCastsShadow(MaterialLut, pxMatId);
                        }
                        float4 pxMat1 = lastMat1;
                        bool pxCastsShadow = (!IsBackgroundLayer(pxLayer)) && lastCastsShadow;
                        float pxSigma = (!IsBackgroundLayer(pxLayer)) ? max(SIGMA_MIN_TILE, pxMat1.a) : 0.0;
                        bool pxOcc = (pxG0.r > 0.12) && IsPlaneOccluder(pxLayer, pxSigma, pxG0.r, pxCastsShadow);
                        if (pxOcc || pxMat1.r <= 0.001) {
                            continue;
                        }

                        float2 pxFrag = float2(
                            ((float)rx + 0.5 - rectX16) * invRtScale,
                            (float)giH - ((float)ry + 0.5 + rectY16) * invRtScale);
                        int2 pxBlTc = clamp((int2)floor(G_GiWorldRect.xy + pxFrag * invPrec + G_BlockAlign.xy), int2(0, 0), maxBlTile);
                        if (pxBlTc.x != lastBlTc.x || pxBlTc.y != lastBlTc.y) {
                            lastBlTc = pxBlTc;
                            lastSt = LoadStaticEmitWithFallback(StaticEmitTex, pxBlTc, maxBlTile);
                            lastDh = max(1.0, StaticEmitDhTex.Load(int3(pxBlTc, 0)));
                        }
                        float4 st = lastSt;
                        float stInvStr = abs(st.a);
                        float pxDh = lastDh;
                        // Scale-invariant Crofton radiometry in EmitMip0:
                        // - Point/sprite emitters (GBLAYER_NONSOLID: torches/lanterns) occupy ~15%
                        //   of a tile and keep full 1.0 * 6.50 flux-conserving boost.
                        // - Non-occluding foreground plane emitters (active/actuated Gemspark blocks)
                        //   scale by TransSolidEmitScale(D_h) = 0.16 / D_h (1.04 Td/tile for 1x1,
                        //   0.052 Td/tile for 20x20), matching torches at 1x1 with zero large-wall blowout.
                        // - Glowing background walls split smoothly between Z-Slab (WallEmitTex) and its
                        //   exact finite-patch complement LocalWallEmitDensity(D_h, D_wall) in EmitMip0.
                        bool isWallPx = IsBackgroundLayer(pxLayer);
                        bool isPlanePx = IsPlaneEmitterLayer(pxLayer);
                        float pxPlaneScale = isWallPx
                            ? (LocalWallEmitDensity(pxDh, 0.0) * (1.0 / (RAD_PER_UNIT_EMIT * 3.25)))
                            : (isPlanePx ? TransSolidEmitScale(pxDh) : 1.0);
                        [branch]
                        if (isWallPx && wallZSlabActive) {
                            float localWallScale = LocalWallEmitDensity(pxDh, wallDepth) * (1.0 / (RAD_PER_UNIT_EMIT * 3.25));
                            if (stInvStr > 0.001) {
                                float subMask = saturate(pxG0.a * stInvStr);
                                wallExactSum += st.rgb * (subMask * 0.72);
                                if (localWallScale > 1e-5) {
                                    planeEmitSum += st.rgb * (subMask * localWallScale);
                                }
                            } else {
                                float emitStr = DecodeG0Emission(pxG0.a) * max(0.0, pxMat1.r);
                                if (emitStr > 0.02) {
                                    float3 emitRgbSrc = hasAlbBlk
                                        ? albBlk.rgb
                                        : MaterialLut.Load(int3(pxMatId, MATLUT_ROW_PBR, 0)).rgb;
                                    float3 linSrc = (emitRgbSrc * emitRgbSrc) * emitStr;
                                    wallExactSum += linSrc * 0.72;
                                    if (localWallScale > 1e-5) {
                                        planeEmitSum += linSrc * localWallScale;
                                    }
                                }
                            }
                        } else if (stInvStr > 0.001) {
                            float subMask = saturate(pxG0.a * stInvStr);
                            float3 pxAdd = st.rgb * (subMask * pxPlaneScale);
                            if (isPlanePx) {
                                planeEmitSum += pxAdd;
                            } else {
                                pointEmitSum += pxAdd;
                                pointWeightSum += subMask;
                            }
                        } else {
                            float emitStr = DecodeG0Emission(pxG0.a) * max(0.0, pxMat1.r);
                            if (emitStr > 0.02) {
                                float3 emitRgbSrc;
                                float coreMask;
                                if (hasAlbBlk) {
                                    emitRgbSrc = albBlk.rgb;
                                    coreMask = isWallPx ? 1.0 : SpriteCoreMask(albBlk.rgb);
                                } else {
                                    emitRgbSrc = MaterialLut.Load(int3(pxMatId, MATLUT_ROW_PBR, 0)).rgb;
                                    coreMask = 1.0;
                                }
                                float w = emitStr * coreMask;
                                float3 pxAdd = (emitRgbSrc * emitRgbSrc) * (w * pxPlaneScale);
                                if (isPlanePx) {
                                    planeEmitSum += pxAdd;
                                } else {
                                    pointEmitSum += pxAdd;
                                    pointWeightSum += w;
                                }
                            }
                        }
                    }
                }
                float boxArea = max(1.0, (float)((rx1 - rx0 + 1) * (ry1 - ry0 + 1)));
                // Tiny flames / candle cores occupy a few texels of a box; dividing their sum by the
                // full box area erased them. Conserve their point flux with a bounded boost that is
                // applied only to point emitters (planes already cover the full cell).
                float pointFrac = pointWeightSum / boxArea;
                float pointBoost = (pointWeightSum > 0.5)
                    ? clamp(0.16 / max(pointFrac, 0.03), 1.0, 2.8)
                    : 1.0;
                rawTileAir = ((planeEmitSum + pointEmitSum * pointBoost) / boxArea) * (RAD_PER_UNIT_EMIT * 3.25);
                if (wallZSlabActive) {
                    wallEmitOut = wallExactSum / boxArea;
                    if (hasOccludedWallEmit) {
                        wallEmitOut = max(wallEmitOut, occludedWallRgb * 0.62);
                        rawTileAir = max(rawTileAir, occludedWallLocalAir);
                    }
                } else if (hasOccludedWallEmit) {
                    rawTileAir = max(rawTileAir, occludedWallLocalAir);
                }
            }
            OutEmitMip0UAV[ip] = float4(rawTileAir, solidOcc);
            OutWallEmitUAV[ip] = float4(wallEmitOut, 1.0);
        } else {
            // Canonical volumetric air-emission density (Td / tile) for associative linear RC integration:
            // - Sub-tile static air emitters (~0.5 tile thick at prec=4, ~1.0 tile at prec=1) scale by
            //   tileAirScale so their line integral matches legacy radiance across all precision presets.
            // - Wide radial DynamicLightTex emitters (radius ~1.5 tiles, effective thickness ~1.6 tiles)
            //   scale by 0.48 so their line integral (0.48 * 1.60 = 0.77) matches legacy Band 0b without
            //   per-cascade emitTrans saturation resets that caused 2x cascade-boundary rings.
            float tileAirScale = lerp(1.40, 2.20, saturate((prec - 1.0) * 0.3333333));
            float3 tileAirDensity = (!isOccluder && isTileEmitter) ? (tileOnlyEmitRgb * tileAirScale) : float3(0.0, 0.0, 0.0);
            float3 dynAirDensity  = (!isOccluder && dynBlend > 0.0) ? (dynEmit * (dynBlend * 0.48)) : float3(0.0, 0.0, 0.0);
            float3 wallLocalAir = (occCount < 1.5) ? (wallLocal4Sum * 0.25) : float3(0.0, 0.0, 0.0);
            if (hasOccludedWallEmit && occCount < 1.5) {
                wallLocalAir = max(wallLocalAir, occludedWallLocalAir);
            }
            float3 airEmitRgb = max(max(tileAirDensity, dynAirDensity), wallLocalAir);
            float airEmitPeak = max(airEmitRgb.r, max(airEmitRgb.g, airEmitRgb.b));
            OutEmitMip0UAV[ip] = float4(airEmitRgb, airEmitPeak);
            float3 wallEmitOut = float3(0.0, 0.0, 0.0);
            if (wallZSlabActive && occCount < 1.5) {
                wallEmitOut = wallBg4Sum * 0.25;
                if (hasOccludedWallEmit) {
                    wallEmitOut = max(wallEmitOut, occludedWallRgb * 0.62);
                }
            }
            OutWallEmitUAV[ip] = float4(wallEmitOut, 1.0);
        }
    }
}
