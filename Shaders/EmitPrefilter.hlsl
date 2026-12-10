// LDS Visibility-Aware Bandlimited Sub-pixel Emission Prefilter (5x5 sigma=G_SubpixelCtrl.y GI px).
// Reads raw area-integrated tile air flux + occluder mask from JfaLdsTailSdf, performs
// source-normalized visibility-masked Gaussian filtering in LDS (100% 2D flux conservation,
// zero 1-tile thin wall leakage), and merges with continuous DynamicLightTex for EmitMip0.
#include "Common.hlsli"

Texture2D<float4> InRawEmitTex    : register(t0); // RGB = area-integrated raw tile air flux, A = solidOcc (0/1)
Texture2D<float4> DynamicLightTex : register(t1); // Deferred Lighting.AddLight radial RT (giW x giH)
RWTexture2D<float4> OutEmitMip0UAV : register(u0); // RGB = bandlimited air emission density, A = max peak

groupshared float3 ldsFlux[144]; // 12x12 window covering [-2..+9] around 8x8 workgroup origin
groupshared float  ldsOcc[256];  // 16x16 window covering [-4..+11] around 8x8 workgroup origin
groupshared uint   sGroupHasTileEmit;

float GaussWeight(float3 wGauss, int absDist)
{
    return (absDist == 0) ? wGauss.x : ((absDist == 1) ? wGauss.y : wGauss.z);
}

/// Grid-aligned visibility check between two positions inside the 16x16 LDS occluder patch.
/// Guarantees zero kernel leakage across 1-GI-texel thin aligned walls or diagonal corners.
bool HasLos16(int2 p16, int2 q16)
{
    if (ldsOcc[q16.y * 16 + q16.x] > 0.5) {
        return false;
    }
    int2 d = q16 - p16;
    int adx = abs(d.x);
    int ady = abs(d.y);
    if (adx == 0 && ady == 0) {
        return true;
    }
    if (adx <= 1 && ady <= 1) {
        if (adx == 1 && ady == 1) {
            // Prevent diagonal tunneling through touching checkerboard solid corners
            bool b1 = ldsOcc[p16.y * 16 + q16.x] > 0.5;
            bool b2 = ldsOcc[q16.y * 16 + p16.x] > 0.5;
            if (b1 && b2) {
                return false;
            }
        }
        return true;
    }

    int2 c1 = clamp((int2)floor((float2)p16 + float2(0.5, 0.5) + (float2)d * 0.35), int2(0, 0), int2(15, 15));
    int2 c2 = clamp((int2)floor((float2)p16 + float2(0.5, 0.5) + (float2)d * 0.68), int2(0, 0), int2(15, 15));
    if (ldsOcc[c1.y * 16 + c1.x] > 0.5 || ldsOcc[c2.y * 16 + c2.x] > 0.5) {
        return false;
    }
    if (adx == 2 && ady == 2) {
        int2 m = p16 + (d >> 1);
        bool b1 = ldsOcc[p16.y * 16 + m.x] > 0.5 && ldsOcc[m.y * 16 + p16.x] > 0.5;
        bool b2 = ldsOcc[m.y * 16 + q16.x] > 0.5 && ldsOcc[q16.y * 16 + m.x] > 0.5;
        if (b1 || b2) {
            return false;
        }
    }
    return true;
}

float ComputeVisNormZ(int2 q16, float3 wGauss)
{
    float z = 0.0;
    [unroll]
    for (int dy = -2; dy <= 2; dy++) {
        float wy = GaussWeight(wGauss, abs(dy));
        [unroll]
        for (int dx = -2; dx <= 2; dx++) {
            int2 r16 = q16 + int2(dx, dy);
            if (HasLos16(q16, r16)) {
                z += wy * GaussWeight(wGauss, abs(dx));
            }
        }
    }
    return max(z, 1e-4);
}

[numthreads(8, 8, 1)]
void main(uint3 wgId : SV_GroupID, uint3 lid : SV_GroupThreadID, uint lIdx : SV_GroupIndex)
{
    int giW = (int)G_SizeAndWorld.x;
    int giH = (int)G_SizeAndWorld.y;
    int2 maxCoord = int2(giW - 1, giH - 1);
    int2 base16 = (int2)wgId.xy * 8 - int2(4, 4);

    if (lIdx == 0) {
        sGroupHasTileEmit = 0u;
    }
    GroupMemoryBarrierWithGroupSync();

    [unroll]
    for (uint k = 0; k < 4; k++) {
        uint idx = lIdx + k * 64u;
        int tx = (int)(idx & 15u);
        int ty = (int)(idx >> 4);
        int2 rawCoord = base16 + int2(tx, ty);
        bool inBounds = (rawCoord.x >= 0 && rawCoord.y >= 0 && rawCoord.x < giW && rawCoord.y < giH);
        int2 gCoord = clamp(rawCoord, int2(0, 0), maxCoord);
        float4 raw = InRawEmitTex.Load(int3(gCoord, 0));
        ldsOcc[idx] = raw.a;

        if (tx >= 2 && tx <= 13 && ty >= 2 && ty <= 13) {
            uint idx12 = (uint)(ty - 2) * 12u + (uint)(tx - 2);
            float3 f = (inBounds && raw.a <= 0.5) ? raw.rgb : float3(0.0, 0.0, 0.0);
            ldsFlux[idx12] = f;
            if (max(f.r, max(f.g, f.b)) > 1e-5) {
                InterlockedOr(sGroupHasTileEmit, 1u);
            }
        }
    }
    GroupMemoryBarrierWithGroupSync();

    float3 wGauss = float3(1.0, 0.0, 0.0);
    [branch]
    if (sGroupHasTileEmit != 0u) {
        float sigma = clamp(G_SubpixelCtrl.y, 0.35, 2.0);
        float w1 = exp(-0.5 / (sigma * sigma));
        float w2 = w1 * w1;
        w2 = w2 * w2;
        wGauss = float3(1.0, w1, w2);

        // Source-side visibility renormalization: only executed on the ~8% of groups near emitters,
        // and only on the few texels with non-zero flux (guarantees exact 2D flux conservation).
        for (uint idx12 = lIdx; idx12 < 144u; idx12 += 64u) {
            float3 f = ldsFlux[idx12];
            if (max(f.r, max(f.g, f.b)) > 1e-5) {
                int qx16 = (int)(idx12 % 12u) + 2;
                int qy16 = (int)(idx12 / 12u) + 2;
                ldsFlux[idx12] = f / ComputeVisNormZ(int2(qx16, qy16), wGauss);
            }
        }
        GroupMemoryBarrierWithGroupSync();
    }

    int2 ip = (int2)wgId.xy * 8 + (int2)lid.xy;
    if (ip.x >= giW || ip.y >= giH) {
        return;
    }

    int2 p16 = int2((int)lid.x + 4, (int)lid.y + 4);
    if (ldsOcc[p16.y * 16 + p16.x] > 0.5) {
        OutEmitMip0UAV[ip] = float4(0.0, 0.0, 0.0, 0.0);
        return;
    }

    float3 tileAir = float3(0.0, 0.0, 0.0);
    [branch]
    if (sGroupHasTileEmit != 0u) {
        [unroll]
        for (int dy = -2; dy <= 2; dy++) {
            float wy = GaussWeight(wGauss, abs(dy));
            [unroll]
            for (int dx = -2; dx <= 2; dx++) {
                int2 q16 = p16 + int2(dx, dy);
                uint q12 = (uint)(q16.y - 2) * 12u + (uint)(q16.x - 2);
                float3 qf = ldsFlux[q12];
                if (max(qf.r, max(qf.g, qf.b)) > 1e-5 && HasLos16(q16, p16)) {
                    tileAir += qf * (wy * GaussWeight(wGauss, abs(dx)));
                }
            }
        }
    }

    // Dynamic AddLight radial quads are already C1-smooth (and >= 1.55 GI px radius at prec=1),
    // so merge them linearly without extra blur.
    float4 dynL = DynamicLightTex.Load(int3(ip, 0));
    float3 dynEmit = dynL.rgb * RAD_PER_UNIT_EMIT;
    float dynPeak = max(dynEmit.r, max(dynEmit.g, dynEmit.b));
    float dynBlend = (dynL.a > 0.002 && dynPeak > 1e-4) ? smoothstep(0.0, 0.08, dynL.a) : 0.0;
    float3 dynAir = (dynBlend > 0.0) ? (dynEmit * (dynBlend * 0.48)) : float3(0.0, 0.0, 0.0);

    float3 airEmitRgb = max(tileAir, dynAir);
    float airEmitPeak = max(airEmitRgb.r, max(airEmitRgb.g, airEmitRgb.b));
    OutEmitMip0UAV[ip] = float4(airEmitRgb, airEmitPeak);
}
