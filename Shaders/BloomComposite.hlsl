// Pre-computes the 3-level Dual-Kawase bloom mip composite at GiW/2 x GiH/2 so
// Relight.hlsl samples it once per pixel instead of running 15 SampleLevel taps full-screen.
#include "Units.hlsli"

cbuffer StepU : register(b1)
{
    float4 S_Ints;    // x = openSkyLuma (outdoor diffuse baseline)
    float4 S_Floats;  // [1]: giW, giH, dstW, dstH
};

Texture2D<float4> ScatterMip1   : register(t0);
Texture2D<float4> ScatterMip2   : register(t1);
Texture2D<float4> ScatterMip3   : register(t2);
SamplerState LinearSampler      : register(s0);
RWTexture2D<float4> OutBloomUAV : register(u0);

float3 extractSoftKneeHdrBloom(float3 hdrCol, float threshold, float knee)
{
    float peak = max(hdrCol.r, max(hdrCol.g, hdrCol.b));
    float soft = clamp(peak - threshold + knee, 0.0, 2.0 * knee);
    soft = (soft * soft) / (4.0 * knee + 0.0001);
    float contrib = max(soft, peak - threshold) / max(0.0001, peak);
    return max(float3(0.0, 0.0, 0.0), hdrCol * contrib);
}

float3 sampleTentMip(Texture2D<float4> mip, float2 uv, float2 texel)
{
    return (
        mip.SampleLevel(LinearSampler, uv, 0.0).rgb * 2.0 +
        mip.SampleLevel(LinearSampler, clamp(uv + float2( texel.x,  texel.y), 0.002, 0.998), 0.0).rgb +
        mip.SampleLevel(LinearSampler, clamp(uv + float2(-texel.x,  texel.y), 0.002, 0.998), 0.0).rgb +
        mip.SampleLevel(LinearSampler, clamp(uv + float2( texel.x, -texel.y), 0.002, 0.998), 0.0).rgb +
        mip.SampleLevel(LinearSampler, clamp(uv + float2(-texel.x, -texel.y), 0.002, 0.998), 0.0).rgb
    ) / 6.0;
}

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    int dstW = (int)S_Floats.z;
    int dstH = (int)S_Floats.w;
    if ((int)id.x >= dstW || (int)id.y >= dstH) {
        return;
    }

    float2 dstSize = max(float2(1.0, 1.0), S_Floats.zw);
    float2 giUV = clamp((float2(id.xy) + 0.5) / dstSize, float2(0.002, 0.002), float2(0.998, 0.998));

    float2 fbo = max(float2(64.0, 64.0), S_Floats.xy);
    float2 texel1 = 2.0 / fbo;
    float2 texel2 = 4.0 / fbo;
    float2 texel3 = 8.0 / fbo;

    float adaptFloor = max(0.0, S_Ints.x * 0.90);
    float th1 = max(0.45, adaptFloor + 0.18);
    float th2 = max(0.38, adaptFloor + 0.14);
    float th3 = max(0.30, adaptFloor + 0.10);

    float3 mipComposite =
        extractSoftKneeHdrBloom(sampleTentMip(ScatterMip1, giUV, texel1), th1, 0.30) * 0.48 +
        extractSoftKneeHdrBloom(sampleTentMip(ScatterMip2, giUV, texel2), th2, 0.28) * 0.34 +
        extractSoftKneeHdrBloom(sampleTentMip(ScatterMip3, giUV, texel3), th3, 0.25) * 0.24;

    OutBloomUAV[id.xy] = float4(mipComposite * 0.46, 1.0);
}
