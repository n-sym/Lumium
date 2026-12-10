// JFA Seed Compute Shader (12.4 fixed-point R16G16_UInt with sub-pixel centroid seeding)
#include "Common.hlsli"

Texture2D<float4> TileG0          : register(t0); // Deferred G-buffer (R: coverage, G: matLow, B: shape|layer<<4, A: emit)
Texture2D<float4> TileLayerRt     : register(t1); // Merged albedo (RGB) + 4x4 sub-tile reduced emit (A)
Texture2D<float4> MaterialLut     : register(t2); // 256x2: row 0 albedo, row 1 emit + absorption
Texture2D<float4> DynamicLightTex : register(t3); // Deferred Lighting.AddLight radial RT (giW x giH)
Texture2D<float4> StaticEmitTex   : register(t4); // World-aligned (tilesX+1 x tilesY+1) static emit RGB + invStrength

RWTexture2D<uint2> OutJfaUAV : register(u0); // R16G16_UInt: 12.4 fixed-point sub-pixel seed (0xFFFF = invalid)

[numthreads(8, 8, 1)]
void main(uint3 gid : SV_DispatchThreadID)
{
    int giW = (int)G_SizeAndWorld.x;
    int giH = (int)G_SizeAndWorld.y;
    int2 px = (int2)gid.xy;
    if (px.x >= giW || px.y >= giH) {
        return;
    }

    float2 fragCoord = (float2)px + float2(0.5, 0.5);
    float prec = max(1.0, G_GiParams.x);
    float invPrec = 1.0 / prec;
    bool useSubTileReduce = (prec <= 4.5);
    bool coneEmitMode = (G_BlockTileOrigin.z > 0.5);
    int2 maxBlTile = int2((int)G_SizeAndWorld.z, (int)G_SizeAndWorld.w);

    // 2x2 stratified sub-sampling across the GI texel's TileG0 footprint so 6px platforms,
    // slope edges, and off-center torch flames are never missed between sample points.
    static const float2 kSubOff[4] = {
        float2(-0.25, -0.25), float2( 0.25, -0.25),
        float2(-0.25,  0.25), float2( 0.25,  0.25)
    };

    float occCount = 0.0;
    float2 occOffSum = float2(0.0, 0.0);
    float emitCount = 0.0;
    float2 emitOffSum = float2(0.0, 0.0);

    [branch]
    if (coneEmitMode) {
        // ConeEmit mode: JFA builds a pure occluder SDF (emitters live in EmitMip0 + MarchField).
        // Skips TileLayerRt, StaticEmitTex, DynamicLightTex, and skips MaterialLut on sky/wall/actuated.
        [unroll]
        for (int s = 0; s < 4; s++) {
            float2 subFrag = fragCoord + kSubOff[s];
            int2 rtPx = GiCoordToRtPixel(subFrag, giH);
            float4 g0 = TileG0.Load(int3(rtPx, 0));
            if (g0.r <= 0.12) {
                continue;
            }
            int layer, shape, matId;
            DecodeG0(g0, layer, shape, matId);
            if (IsBackgroundLayer(layer) || layer == GBLAYER_ACTUATED) {
                continue;
            }
            float sigma = MaterialLut.Load(int3(matId, MATLUT_ROW_OPTICS, 0)).a;
            if (sigma > SIGMA_AIR_OCC_THRESHOLD && LoadMatCastsShadow(MaterialLut, matId)) {
                occCount += 1.0;
                occOffSum += kSubOff[s];
            }
        }
    } else {
        [loop]
        for (int s = 0; s < 4; s++) {
            float2 subFrag = fragCoord + kSubOff[s];
            int2 rtPx = GiCoordToRtPixel(subFrag, giH);
            float4 g0 = TileG0.Load(int3(rtPx, 0));
            int layer, shape, matId;
            DecodeG0(g0, layer, shape, matId);
            float4 subAlb = TileLayerRt.Load(int3(RtPixelToAlbedoCoord(rtPx), 0));
            // TileLayerRt.a is a 4x4 block reduce: it may only promote a FOREGROUND cell into Band-0a
            // when that cell itself owns a real (strictly positive) static emitter. Negative alpha is
            // an occluded-wall marker (glowing wall behind a non-emitting foreground tile) and must
            // keep seeding through the occluded-wall branch below, not as a 2.90x primary emitter.
            float ownEmit = g0.a;
            float blockEmit = useSubTileReduce ? subAlb.a : 0.0;
            bool isWallPlane = IsBackgroundLayer(layer);
            int2 blTc = clamp((int2)floor(G_GiWorldRect.xy + subFrag * invPrec + G_BlockAlign.xy), int2(0, 0), maxBlTile);
            float4 stExact = float4(0.0, 0.0, 0.0, 0.0);
            if (!isWallPlane && blockEmit > 0.01) stExact = StaticEmitTex.Load(int3(blTc, 0));
            float g0Emit = ownEmit;
            if (isWallPlane) {
                g0Emit = max(ownEmit, blockEmit);
            } else if (blockEmit > 0.01 && (ownEmit > 0.01 || stExact.a > 0.001)) {
                g0Emit = max(g0Emit, blockEmit);
            }
            if (g0.r <= 0.005 && g0Emit <= 0.01) {
                continue;
            }
            float2 mat1 = MaterialLut.Load(int3(matId, MATLUT_ROW_OPTICS, 0)).ra; // r = EmitScale, a = Absorption
            bool castsShadow = LoadMatCastsShadow(MaterialLut, matId);
            float sigma = IsBackgroundLayer(layer) ? 0.0 : mat1.y;
            bool subOcc = IsPlaneOccluder(layer, sigma, g0.r, castsShadow);

            if (subOcc) {
                occCount += 1.0;
                occOffSum += kSubOff[s];
            }

            if (g0Emit > 0.01 && mat1.x > 0.001) {
                bool subEmit = false;
                float4 st = LoadStaticEmitWithFallback(StaticEmitTex, blTc, maxBlTile);
                float stInvStr = abs(st.a);
                // Foreground cells may only seed a Band-0a emitter from a POSITIVE static alpha;
                // a negative occluded-wall marker falls through to the seeding branch below.
                if (stInvStr > 0.001 && (isWallPlane || st.a > 0.001)) {
                    float subMask = saturate(g0Emit * stInvStr);
                    float stPeak = max(st.r, max(st.g, st.b));
                    subEmit = (stPeak * subMask) > 0.03;
                } else {
                    float emitStr = saturate(g0Emit * mat1.x);
                    if (emitStr > 0.04) {
                        float coreMask = IsBackgroundLayer(layer) ? 1.0 : SpriteCoreMask(subAlb.rgb);
                        subEmit = (emitStr * coreMask) > 0.03;
                    }
                }
                if (subEmit) {
                    emitCount += 1.0;
                    emitOffSum += kSubOff[s];
                }
            } else if (!subOcc && g0.r > 0.10) {
                float4 st = StaticEmitTex.Load(int3(blTc, 0));
                if (st.a < -0.001 && max(st.r, max(st.g, st.b)) > 0.03) {
                    emitCount += 1.0;
                    emitOffSum += kSubOff[s];
                }
            }
        }
    }

    // Dynamic player subpixel occlusion
    float2 normUV = fragCoord / float2((float)giW, (float)giH);
    float2 worldPos = G_GiWorldRect.xy + normUV * G_GiWorldRect.zw;
    float playerOcc = EvaluatePlayerSubpixelOcclusion(worldPos);
    bool hasOcc = (occCount > 0.0) || (playerOcc > 0.02);

    bool hasEmit = false;
    if (!coneEmitMode) {
        hasEmit = (emitCount > 0.0) || (DynamicLightTex.Load(int3(px, 0)).a > 0.08);
    }

    if (hasOcc) {
        float2 seedPos = (occCount > 0.0) ? (fragCoord + occOffSum / occCount) : fragCoord;
        OutJfaUAV[px] = EncodeJfaSeed(seedPos);
    } else if (hasEmit) {
        float2 seedPos = (emitCount > 0.0) ? (fragCoord + emitOffSum / emitCount) : fragCoord;
        OutJfaUAV[px] = EncodeJfaSeed(seedPos);
    } else {
        OutJfaUAV[px] = uint2(JFA_INVALID_SEED, JFA_INVALID_SEED);
    }
}
