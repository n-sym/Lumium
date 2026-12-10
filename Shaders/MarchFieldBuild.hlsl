// Option B2: Fused full-GI-res 4-byte MarchFieldTex (R16G16_Float):
//   .x = occDist (> 0.01 in air AND pure-air emitters; <= 0 on occluders, <= -50 on deep-core)
//   .y = tight conservative Euclidean distance to nearest EmitMip0 emitter (GI px)
// Uses a 14x14 LDS 7x7 full-res neighborhood search around every pixel to shrink the near-emitter
// padding from 2.90 px down to 0.85 px (5x smaller crawl halo), falling back to the half-res
// EmitDist JFA (point-sampled, 2.15 px padding) beyond 3 GI px.
// Lets RcCascade ConeEmit=1 air steps execute in ONE single 4-byte Load (half the bandwidth of SdfTex).
#include "Common.hlsli"

cbuffer StepU : register(b1)
{
    float4 S_Ints;
    float4 S_Floats; // x = giW, y = giH, z = occW, w = occH
};

Texture2D<float4> SdfTex          : register(t0);
Texture2D<float2> SkyWinTex       : register(t1);
Texture2D<float4> EmitMip0        : register(t2);
Texture2D<float>  EmitDistHalfTex : register(t3);
RWTexture2D<float2> OutMarchField : register(u0);

groupshared uint sEmit[14][14];

[numthreads(8, 8, 1)]
void main(uint3 gid : SV_DispatchThreadID, uint3 gtid : SV_GroupThreadID, uint3 grp : SV_GroupID)
{
    int giW = max(1, (int)S_Floats.x);
    int giH = max(1, (int)S_Floats.y);
    int occW = max(1, (int)S_Floats.z);
    int occH = max(1, (int)S_Floats.w);
    int2 maxGi = int2(giW - 1, giH - 1);
    int2 base = (int2)(grp.xy * 8u);
    uint tid = gtid.y * 8u + gtid.x;

    // Load 14x14 binarized EmitMip0 presence halo covering [base - 3, base + 10]
    [loop]
    for (uint k = tid; k < 196u; k += 64u) {
        int lx = (int)(k % 14u);
        int ly = (int)(k / 14u);
        int2 c = clamp(base + int2(lx - 3, ly - 3), int2(0, 0), maxGi);
        float3 e = EmitMip0.Load(int3(c, 0)).rgb;
        sEmit[ly][lx] = (max(e.r, max(e.g, e.b)) > 0.0005) ? 1u : 0u;
    }
    GroupMemoryBarrierWithGroupSync();

    int2 ip = (int2)gid.xy;
    if (ip.x >= giW || ip.y >= giH) {
        return;
    }

    float sdfX = SdfTex.Load(int3(ip, 0)).x;
    float occVal = sdfX;
    if (sdfX <= 0.0 && sdfX > SDF_DEEPCORE_CUTOFF) {
        float skyOcc = SkyWinTex.Load(int3(ip, 0)).g;
        if (skyOcc > 0.01) {
            occVal = skyOcc;
        }
    }

    int2 hp = clamp(ip >> 1, int2(0, 0), int2(occW - 1, occH - 1));
    float halfDist = EmitDistHalfTex.Load(int3(hp, 0));

    float emitDist;
    if (halfDist > 4.3) {
        // Entire 7x7 full-res neighborhood (max corner dist sqrt(18) = 4.24 px) is guaranteed clear.
        emitDist = halfDist;
    } else {
        int cx = (int)gtid.x + 3;
        int cy = (int)gtid.y + 3;
        if (sEmit[cy][cx] != 0u) {
            emitDist = 0.0;
        } else {
            int minD2 = 100;
            [unroll]
            for (int dy = -3; dy <= 3; dy++) {
                [unroll]
                for (int dx = -3; dx <= 3; dx++) {
                    if (sEmit[cy + dy][cx + dx] != 0u) {
                        minD2 = min(minD2, dx * dx + dy * dy);
                    }
                }
            }
            if (minD2 < 100) {
                // Exact full-res Euclidean distance minus conservative sub-texel corner bound (0.85 > sqrt(2)/2).
                emitDist = max(0.0, sqrt((float)minD2) - 0.85);
            } else {
                // Since the entire 7x7 window is clear, true distance to any emitter is >= 3.0 px (> 2.15 px).
                emitDist = max(2.15, halfDist);
            }
        }
    }

    OutMarchField[ip] = float2(occVal, emitDist);
}
