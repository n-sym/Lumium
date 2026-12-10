// Multi-Downsample Gaussian Subsurface Scattering Mip (WGSL ACRYLIC_SCATTER_MIP_WGSL 1:1)
#include "Common.hlsli"

cbuffer StepU : register(b1)
{
    float4 S_Ints;    // [0]: unused here
    float4 S_Floats;  // [1]: srcW, srcH, dstW, dstH
};

Texture2D<float4> SourceTex    : register(t0);
Texture2D<float4> AlbedoTex    : register(t1);
Texture2D<float4> SdfTex       : register(t2);
SamplerState LinearSampler     : register(s0);
RWTexture2D<float4> OutMipUAV  : register(u0);

[numthreads(8, 8, 1)]
void main(uint3 gid : SV_DispatchThreadID)
{
    int targetW = (int)S_Floats.z;
    int targetH = (int)S_Floats.w;
    int2 ip = (int2)gid.xy;
    if (ip.x >= targetW || ip.y >= targetH) {
        return;
    }

    float2 vUv = ((float2)ip + float2(0.5, 0.5)) / float2((float)targetW, (float)targetH);
    float2 srcSize = float2(S_Floats.x, S_Floats.y);
    float2 o = (float2(1.0, 1.0) / max(float2(1.0, 1.0), srcSize)) * 1.35;

    float3 c00 = SourceTex.SampleLevel(LinearSampler, clamp(vUv + float2(-o.x, -o.y), float2(0.001, 0.001), float2(0.999, 0.999)), 0.0).rgb;
    float3 c10 = SourceTex.SampleLevel(LinearSampler, clamp(vUv + float2( 0.0, -o.y), float2(0.001, 0.001), float2(0.999, 0.999)), 0.0).rgb;
    float3 c20 = SourceTex.SampleLevel(LinearSampler, clamp(vUv + float2( o.x, -o.y), float2(0.001, 0.001), float2(0.999, 0.999)), 0.0).rgb;

    float3 c01 = SourceTex.SampleLevel(LinearSampler, clamp(vUv + float2(-o.x,  0.0), float2(0.001, 0.001), float2(0.999, 0.999)), 0.0).rgb;
    float3 c11 = SourceTex.SampleLevel(LinearSampler, clamp(vUv,                      float2(0.001, 0.001), float2(0.999, 0.999)), 0.0).rgb;
    float3 c21 = SourceTex.SampleLevel(LinearSampler, clamp(vUv + float2( o.x,  0.0), float2(0.001, 0.001), float2(0.999, 0.999)), 0.0).rgb;

    float3 c02 = SourceTex.SampleLevel(LinearSampler, clamp(vUv + float2(-o.x,  o.y), float2(0.001, 0.001), float2(0.999, 0.999)), 0.0).rgb;
    float3 c12 = SourceTex.SampleLevel(LinearSampler, clamp(vUv + float2( 0.0,  o.y), float2(0.001, 0.001), float2(0.999, 0.999)), 0.0).rgb;
    float3 c22 = SourceTex.SampleLevel(LinearSampler, clamp(vUv + float2( o.x,  o.y), float2(0.001, 0.001), float2(0.999, 0.999)), 0.0).rgb;

    float3 blurred = (
        (c00 + c20 + c02 + c22) * 1.0 +
        (c10 + c01 + c21 + c12) * 2.0 +
        c11 * 4.0
    ) / 16.0;

    // SdfTex.x is a tagged-band union (>0 air distance, -0.005 air tile emit, -5 dyn emit,
    // -(10+sigma) surface block, -(100+sigma) deep core): bilinear filtering mixes bands
    // across air/emitter borders into spurious [-4.75, 0) tile-occluder rings.
    int2 sdfSize = max(int2(1, 1), (int2)G_SizeAndWorld.xy);
    int2 sdfCoord = clamp((int2)floor(vUv * (float2)sdfSize), int2(0, 0), sdfSize - int2(1, 1));
    float sdfVal = SdfTex.Load(int3(sdfCoord, 0)).x;
    // Emitter energy enters this mip ONLY through SourceTex (_resolvedGi), which is temporally
    // filtered and already integrates EmitMip0 + ConeEmit + WallEmitTex + RcCascade smoothly.
    // The old raw SdfTex.yzw point-injection here bypassed TemporalResolve entirely: it applied
    // `blurred = max(blurred, directEmit * 0.65)` whenever dot(directEmit, directEmit) > 0.85, i.e.
    // it point-sampled ONE unfiltered, untemporal texel per mip and cut it in through a hard binary
    // cliff. That is what produced dot-matrix aliasing on Mode 4 and single-frame emitter pops; the
    // emitter energy already enters smoothly through SourceTex. The physical occluder attenuation
    // below is the only thing SdfTex is still needed for here.
    [branch]
    if (sdfVal < 0.0) {
        float sigmaTile;
        bool isBounceOnly, isDeepCore, isTileEmitter;
        UnpackSdfBlock(sdfVal, sigmaTile, isBounceOnly, isDeepCore, isTileEmitter);
        // Only physical occluders (sigmaTile >= SIGMA_MIN_TILE) attenuate ScatterMip;
        // pure-air projectile/dust/torch emitters have sigmaTile == 0.0 and must not darken!
        [branch]
        if (sigmaTile >= SIGMA_MIN_TILE) {
            float2 worldPos = G_GiWorldRect.xy + vUv * G_GiWorldRect.zw;
            int rtW = (int)G_SizeAndWorld.z * 16;
            int rtH = (int)G_SizeAndWorld.w * 16;
            int2 rtPx = clamp(int2(floor(worldPos.x * 16.0), floor(((float)(int)G_SizeAndWorld.w - worldPos.y) * 16.0)),
                int2(0, 0), int2(rtW - 1, rtH - 1));
            float3 albedo = AlbedoTex.Load(int3(RtPixelToAlbedoCoord(rtPx), 0)).rgb;

            float absorption = sigmaTile * G_GiParams.y;
            float3 acrylicFilter = lerp(float3(1.0, 1.0, 1.0), pow(max(albedo, float3(0.05, 0.05, 0.05)), float3(0.55, 0.55, 0.55)), 0.35);
            float scatterAtten = BeerLambertTransmittance(absorption, 0.20);
            blurred *= acrylicFilter * scatterAtten;
        }
    }

    OutMipUAV[ip] = float4(blurred, 1.0);
}
