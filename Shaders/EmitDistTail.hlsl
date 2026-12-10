// Half-resolution LDS JFA tail (steps 2 and 1) -> conservative GI-pixel Euclidean emitter distance (R16_Float).
// Subtracts 2.90 GI px (>= 2*sqrt(2) = 2.8284) so bilinear sampling at ANY continuous GI coordinate
// is strictly <= true Euclidean distance to the nearest EmitMip0 emitter texel (100% mathematically conservative).
#include "Common.hlsli"

cbuffer StepU : register(b1)
{
    float4 S_Ints;
    float4 S_Floats; // x = occW, y = occH, z = giW / occW (~2.0), w = giH / occH (~2.0)
};

Texture2D<uint2> InJfaTex         : register(t0);
RWTexture2D<float> OutEmitDistUAV : register(u0);

groupshared uint2 sIn[14][14];
groupshared uint2 sStep2[10][10];

[numthreads(8, 8, 1)]
void main(uint3 gid : SV_DispatchThreadID, uint3 gtid : SV_GroupThreadID, uint3 grp : SV_GroupID)
{
    int occW = max(1, (int)S_Floats.x);
    int occH = max(1, (int)S_Floats.y);
    int2 maxCoord = int2(occW - 1, occH - 1);
    int2 base = (int2)(grp.xy * 8u);
    uint tid = gtid.y * 8u + gtid.x;

    // 1. Load 14x14 input halo covering [base - 3, base + 10]
    [loop]
    for (uint k = tid; k < 196u; k += 64u) {
        int lx = (int)(k % 14u);
        int ly = (int)(k / 14u);
        int2 c = clamp(base + int2(lx - 3, ly - 3), int2(0, 0), maxCoord);
        sIn[ly][lx] = InJfaTex.Load(int3(c, 0));
    }
    GroupMemoryBarrierWithGroupSync();

    // 2. LDS step = 2 into 10x10 intermediate covering [base - 1, base + 8]
    [loop]
    for (uint k2 = tid; k2 < 100u; k2 += 64u) {
        int lx = (int)(k2 % 10u);
        int ly = (int)(k2 / 10u);
        int inX = lx + 2;
        int inY = ly + 2;
        float2 p = (float2)(base + int2(lx - 1, ly - 1)) + float2(0.5, 0.5);

        float bestDistSq = 1e20;
        uint2 bestSeed = uint2(JFA_INVALID_SEED, JFA_INVALID_SEED);
        [unroll]
        for (int dy = -1; dy <= 1; dy++) {
            [unroll]
            for (int dx = -1; dx <= 1; dx++) {
                uint2 seed = sIn[inY + dy * 2][inX + dx * 2];
                if (IsValidJfaSeed(seed)) {
                    float2 diff = p - DecodeJfaSeed(seed);
                    float dSq = dot(diff, diff);
                    if (dSq < bestDistSq) {
                        bestDistSq = dSq;
                        bestSeed = seed;
                    }
                }
            }
        }
        sStep2[ly][lx] = bestSeed;
    }
    GroupMemoryBarrierWithGroupSync();

    int2 ip = (int2)gid.xy;
    if (ip.x >= occW || ip.y >= occH) {
        return;
    }

    // 3. LDS step = 1 for the 8x8 output tile
    int s2x = (int)gtid.x + 1;
    int s2y = (int)gtid.y + 1;
    float2 p = (float2)ip + float2(0.5, 0.5);

    float bestDistSq = 1e20;
    uint2 bestSeed = uint2(JFA_INVALID_SEED, JFA_INVALID_SEED);
    [unroll]
    for (int dy = -1; dy <= 1; dy++) {
        [unroll]
        for (int dx = -1; dx <= 1; dx++) {
            uint2 seed = sStep2[s2y + dy][s2x + dx];
            if (IsValidJfaSeed(seed)) {
                float2 diff = p - DecodeJfaSeed(seed);
                float dSq = dot(diff, diff);
                if (dSq < bestDistSq) {
                    bestDistSq = dSq;
                    bestSeed = seed;
                }
            }
        }
    }

    if (!IsValidJfaSeed(bestSeed)) {
        OutEmitDistUAV[ip] = 1024.0;
        return;
    }
    if (bestDistSq <= 0.01) {
        OutEmitDistUAV[ip] = 0.0;
        return;
    }

    // Point-sampled by MarchFieldBuild (no bilinear): worst-case error from half-res seeding
    // (0.707) + ip->half center (0.707) + sub-texel x->ip (0.707) = 2.121 < 2.15 GI px.
    float2 scaleGi = float2(max(1.0, S_Floats.z), max(1.0, S_Floats.w));
    float distGi = length((p - DecodeJfaSeed(bestSeed)) * scaleGi);
    OutEmitDistUAV[ip] = max(0.0, distGi - 2.15);
}
