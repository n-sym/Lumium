// Coarse JFA Step Compute Shader (12.4 fixed-point R16G16_UInt)
#include "Common.hlsli"

cbuffer StepU : register(b1)
{
    float4 S_Ints;    // [0]: cascadeId, effShift, nextEffShift, isFinalPass
    // This pass reads ONLY .z (the step size). RcCascade.hlsl uses the same register for
    // tMin/segLen and ScatterMip.hlsl for texture sizes, so every dispatch must rewrite b1.
    float4 S_Floats;
};

Texture2D<uint2> PrevJFA    : register(t0); // R16G16_UInt 12.4 fixed-point seed field
RWTexture2D<uint2> OutJfaUAV : register(u0);

[numthreads(8, 8, 1)]
void main(uint3 gid : SV_DispatchThreadID)
{
    int giW = (int)G_SizeAndWorld.x;
    int giH = (int)G_SizeAndWorld.y;
    int2 ip = (int2)gid.xy;
    if (ip.x >= giW || ip.y >= giH) {
        return;
    }

    float2 p = (float2)ip + float2(0.5, 0.5);
    int2 maxCoord = int2(giW - 1, giH - 1);
    int stepSize = (int)S_Floats.z;

    float bestBlockDistSq = 1e20;
    uint2 bestBlockSeed = uint2(JFA_INVALID_SEED, JFA_INVALID_SEED);

    [unroll]
    for (int dy = -1; dy <= 1; dy++) {
        [unroll]
        for (int dx = -1; dx <= 1; dx++) {
            int2 sampleCoord = clamp(ip + int2(dx, dy) * stepSize, int2(0, 0), maxCoord);
            uint2 seed = PrevJFA.Load(int3(sampleCoord, 0));
            if (IsValidJfaSeed(seed)) {
                float2 diffB = p - DecodeJfaSeed(seed);
                float dSqB = dot(diffB, diffB);
                if (dSqB < bestBlockDistSq) {
                    bestBlockDistSq = dSqB;
                    bestBlockSeed = seed;
                }
            }
        }
    }

    OutJfaUAV[ip] = bestBlockSeed;
}
