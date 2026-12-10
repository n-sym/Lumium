// Half-resolution coarse JFA step for air-emitter Euclidean distance field (Option B).
#include "Common.hlsli"

cbuffer StepU : register(b1)
{
    float4 S_Ints;
    float4 S_Floats; // x = occW, y = occH, z = stepSize
};

Texture2D<uint2> PrevJFA     : register(t0);
RWTexture2D<uint2> OutJfaUAV : register(u0);

[numthreads(8, 8, 1)]
void main(uint3 gid : SV_DispatchThreadID)
{
    int occW = max(1, (int)S_Floats.x);
    int occH = max(1, (int)S_Floats.y);
    int2 ip = (int2)gid.xy;
    if (ip.x >= occW || ip.y >= occH) {
        return;
    }

    float2 p = (float2)ip + float2(0.5, 0.5);
    int2 maxCoord = int2(occW - 1, occH - 1);
    int stepSize = max(1, (int)S_Floats.z);

    float bestDistSq = 1e20;
    uint2 bestSeed = uint2(JFA_INVALID_SEED, JFA_INVALID_SEED);

    [unroll]
    for (int dy = -1; dy <= 1; dy++) {
        [unroll]
        for (int dx = -1; dx <= 1; dx++) {
            int2 sc = clamp(ip + int2(dx, dy) * stepSize, int2(0, 0), maxCoord);
            uint2 seed = PrevJFA.Load(int3(sc, 0));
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

    OutJfaUAV[ip] = bestSeed;
}
