// Half-resolution air-emitter JFA seed pass (Option B: EmitDist JFA).
// Conservatively seeds any half-res cell whose 2x2 (up to 3x3 on odd dims) EmitMip0.a footprint
// contains an active air emitter (> 0.0005), using the exact same 12.4 fixed-point seed format
// as the main occluder JFA.
#include "Common.hlsli"

cbuffer StepU : register(b1)
{
    float4 S_Ints;
    float4 S_Floats; // x = srcW (giW), y = srcH (giH), z = dstW (occW), w = dstH (occH)
};

Texture2D<float4> EmitMip0   : register(t0);
RWTexture2D<uint2> OutJfaUAV : register(u0);

[numthreads(8, 8, 1)]
void main(uint3 gid : SV_DispatchThreadID)
{
    int srcW = max(1, (int)S_Floats.x);
    int srcH = max(1, (int)S_Floats.y);
    int dstW = max(1, (int)S_Floats.z);
    int dstH = max(1, (int)S_Floats.w);
    int2 dp = (int2)gid.xy;
    if (dp.x >= dstW || dp.y >= dstH) {
        return;
    }

    int2 maxSrc = int2(srcW - 1, srcH - 1);
    float2 scale = float2((float)srcW / (float)dstW, (float)srcH / (float)dstH);
    int2 sp0 = clamp((int2)floor((float2)dp * scale), int2(0, 0), maxSrc);
    int2 sp1 = clamp((int2)ceil(((float2)dp + float2(1.0, 1.0)) * scale) - int2(1, 1), sp0, maxSrc);
    int xEnd = min(sp1.x, sp0.x + 2);
    int yEnd = min(sp1.y, sp0.y + 2);

    float maxPeak = 0.0;
    for (int sy = sp0.y; sy <= yEnd; sy++) {
        for (int sx = sp0.x; sx <= xEnd; sx++) {
            float3 e = EmitMip0.Load(int3(sx, sy, 0)).rgb;
            maxPeak = max(maxPeak, max(e.r, max(e.g, e.b)));
        }
    }

    if (maxPeak > 0.0005) {
        OutJfaUAV[dp] = EncodeJfaSeed((float2)dp + float2(0.5, 0.5));
    } else {
        OutJfaUAV[dp] = uint2(JFA_INVALID_SEED, JFA_INVALID_SEED);
    }
}
