// Post-Relight Screen-Space Volumetric Fog & Tyndall Composite + Unified Scene HDR Tone-Map Pass.
// Two-phase: dispatch 1 (F_PreSample = 1) runs at GI resolution and bakes the 9-tap tent/
// sun-direction fog filter into FogPreTex; dispatch 2 runs at full render-target resolution
// (rtW x rtH) after Relight.hlsl:
//   - Reads unclamped linear HDR radiance from ScreenRelit/RelightMid (RGBA16F),
//   - Applies Beer-Lambert volumetric attenuation + Tyndall in-scattering in linear HDR space,
//   - Runs the unified scene tone-map + sRGB OETF once at the end before UNorm8 output.
//
// Note on `relit.a`: with an R11G11B10_FLOAT ScreenRelit (no alpha channel) the hardware
// sample returns alpha = 1.0, so the transparent-passthrough branch below is only reachable
// on the RGBA16F fallback path - by design of the format selection in HostContext.

// Compile-time specialization:
//   FOG_MODE 0 = generic fallback (both PreSample and HDR/LDR paths)
//   FOG_MODE 1 = GI-resolution 9-tap tent/sun-direction pre-sample pass
//   FOG_MODE 2 = full-screen linear HDR composite + tonemap + dither (main gameplay path)
#ifndef FOG_MODE
#define FOG_MODE 0
#endif
#ifndef FOG_PS
#define FOG_PS 0
#endif

#include "Units.hlsli"

cbuffer FogU : register(b0)
{
    float F_RtMinGX;
    float F_RtTopGY;
    float F_TileScale;
    float F_RtW;
    float F_RtH;
    float F_GridW;
    float F_GridH;
    float F_GiW;
    float F_GiH;
    float F_SkyLine;
    float F_SwapRB;
    float F_LightScale;
    float F_FogSigma;
    float F_FogKnee;
    float F_FogAlbR;
    float F_FogAlbG;
    float F_FogAlbB;
    float F_FogStrength;
    float F_FogDepth;
    float F_TyndallScale;
    float F_OpenSunR;
    float F_OpenSunG;
    float F_OpenSunB;
    float F_SunAngle;
    float F_Exposure;
    float F_ToneMap;
    float F_LinearHdrIn;
    float F_Bloom;
    float F_PreSample;
    float F_GiRectX;
    float F_GiRectY;
    float F_HellLine;
};

Texture2D<float4> RelitTex      : register(t0);
Texture2D<float4> TileG0        : register(t1);
Texture2D<float4> EntityTex     : register(t2);
Texture2D<float4> FogVolTex     : register(t3);
Texture2D<float4> FogPreTex     : register(t4);
SamplerState      LinearSampler : register(s0);
#if !FOG_PS
RWTexture2D<float4> OutLit      : register(u0);
#endif

float4 LoadRelit(uint2 px)
{
    float4 c = RelitTex.Load(int3(px, 0));
    // RGBA16F linear HDR intermediates are always RGBA; only swap RB on UNorm8 fallback input.
    return (F_SwapRB > 0.5 && F_LinearHdrIn < 0.5) ? c.bgra : c;
}

float4 FormatPx(uint2 px, float3 rgb, float a)
{
    float3 dithered = DitherUnorm8(px, rgb);
    float3 out3 = (F_SwapRB > 0.5) ? dithered.bgr : dithered;
    return float4(out3, a);
}

#if FOG_PS
#define EMIT_PX(px, rgb, a) return FormatPx(px, rgb, a)
#else
#define EMIT_PX(px, rgb, a) { OutLit[px] = FormatPx(px, rgb, a); return; }
#endif

float3 ExtractHdrHalo(float3 hdrCol)
{
    float peak = max(hdrCol.r, max(hdrCol.g, hdrCol.b));
    const float thresh = 0.96;
    const float knee = 0.36;
    float soft = clamp(peak - thresh + knee, 0.0, 2.0 * knee);
    soft = (soft * soft) / (4.0 * knee + 0.0001);
    float contrib = max(soft, peak - thresh) / max(0.0001, peak);
    return max(float3(0.0, 0.0, 0.0), hdrCol * contrib);
}

float3 SampleLocalHdrHalo(uint2 px)
{
    if (F_Bloom <= 0.001 || F_LinearHdrIn < 0.5) return float3(0.0, 0.0, 0.0);
    float2 invRt = 1.0 / max(float2(1.0, 1.0), float2(F_RtW, F_RtH));
    float2 uv = (float2(px) + 0.5) * invRt;
    float2 o = 1.35 * invRt;
    float3 h0 = ExtractHdrHalo(RelitTex.SampleLevel(LinearSampler, clamp(uv + float2( o.x,  o.y), 0.001, 0.999), 0.0).rgb);
    float3 h1 = ExtractHdrHalo(RelitTex.SampleLevel(LinearSampler, clamp(uv + float2(-o.x,  o.y), 0.001, 0.999), 0.0).rgb);
    float3 h2 = ExtractHdrHalo(RelitTex.SampleLevel(LinearSampler, clamp(uv + float2( o.x, -o.y), 0.001, 0.999), 0.0).rgb);
    float3 h3 = ExtractHdrHalo(RelitTex.SampleLevel(LinearSampler, clamp(uv + float2(-o.x, -o.y), 0.001, 0.999), 0.0).rgb);
    return (h0 + h1 + h2 + h3) * (0.25 * 0.22 * F_Bloom);
}

float4 sampleTentFog(float2 uv)
{
    float2 invGi = 1.0 / max(float2(64.0, 64.0), float2(F_GiW, F_GiH));
    float2 tent = 1.85 * invGi;
    float2 sunDir = float2(cos(F_SunAngle), sin(F_SunAngle)) * invGi;

    float4 c0 = FogVolTex.SampleLevel(LinearSampler, uv, 0.0) * 2.5;

    // 4-corner spatial tent taps (+/-1.85 GI texels)
    float4 t0 = FogVolTex.SampleLevel(LinearSampler, clamp(uv + float2( tent.x,  tent.y), 0.002, 0.998), 0.0);
    float4 t1 = FogVolTex.SampleLevel(LinearSampler, clamp(uv + float2(-tent.x,  tent.y), 0.002, 0.998), 0.0);
    float4 t2 = FogVolTex.SampleLevel(LinearSampler, clamp(uv + float2( tent.x, -tent.y), 0.002, 0.998), 0.0);
    float4 t3 = FogVolTex.SampleLevel(LinearSampler, clamp(uv + float2(-tent.x, -tent.y), 0.002, 0.998), 0.0);

    // 4 directional shaft taps along sunDir (+/-1.2 and +/-2.6 GI texels) to erase ray-march step intervals
    float4 r0 = FogVolTex.SampleLevel(LinearSampler, clamp(uv + sunDir * 1.2, 0.002, 0.998), 0.0) * 1.25;
    float4 r1 = FogVolTex.SampleLevel(LinearSampler, clamp(uv - sunDir * 1.2, 0.002, 0.998), 0.0) * 1.25;
    float4 r2 = FogVolTex.SampleLevel(LinearSampler, clamp(uv + sunDir * 2.6, 0.002, 0.998), 0.0) * 0.75;
    float4 r3 = FogVolTex.SampleLevel(LinearSampler, clamp(uv - sunDir * 2.6, 0.002, 0.998), 0.0) * 0.75;

    return (c0 + t0 + t1 + t2 + t3 + r0 + r1 + r2 + r3) / 10.5;
}

#if FOG_PS
float4 PSMain(float4 svPos : SV_Position) : SV_Target0
{
    uint2 id = (uint2)svPos.xy;
#else
[numthreads(8, 8, 1)]
void main(uint3 tid : SV_DispatchThreadID)
{
    uint2 id = tid.xy;
    if (id.x >= (uint)F_RtW || id.y >= (uint)F_RtH) return;
#endif

    // --- GI-resolution fog pre-sample pass (F_PreSample = 1) -----------------------
    // The 9-tap tent/sun-direction filter below only varies with the GI-space uv, so it is
    // computed once per GI texel (F_GiW x F_GiH dispatch, FogPreTex bound as UAV) and the
    // full-screen composite reads it back with a single bilinear sample - the fog filter's
    // sample count drops from 9 per SCREEN pixel to 9 per GI texel (~8.6x fewer on the
    // fog-filter portion). Sub-texel phase shifts inside a +/-1.85 texel tent of a smooth
    // fog field are invisible.
#if !FOG_PS
#if FOG_MODE == 1
    {
        float2 uv = clamp(((float2)id.xy + 0.5) / max(float2(1.0, 1.0), float2(F_GiW, F_GiH)),
            float2(0.002, 0.002), float2(0.998, 0.998));
        OutLit[id.xy] = sampleTentFog(uv);
        return;
    }
#else
#if FOG_MODE == 0
    if (F_PreSample > 0.5)
    {
        float2 uv = clamp(((float2)id.xy + 0.5) / max(float2(1.0, 1.0), float2(F_GiW, F_GiH)),
            float2(0.002, 0.002), float2(0.998, 0.998));
        OutLit[id.xy] = sampleTentFog(uv);
        return;
    }
#endif
#endif
#endif

#if FOG_MODE != 1
#if FOG_MODE == 2
    float4 relit = RelitTex.Load(int3(id.xy, 0));
    if (relit.a < 0.004)
    {
        EMIT_PX(id.xy, float3(0.0, 0.0, 0.0), relit.a);
    }
#else
    float4 relit = LoadRelit(id.xy);
    if (relit.a < 0.004 || (F_LinearHdrIn < 0.5 && F_FogStrength <= 0.0001))
    {
        EMIT_PX(id.xy, float3(0.0, 0.0, 0.0) + (relit.a < 0.004 ? float3(0.0, 0.0, 0.0) : relit.rgb), relit.a);
    }
#endif

    float2 world = float2(F_RtMinGX, F_RtTopGY) + float2((float)id.x, -(float)id.y) * F_TileScale;
    int2 maxG0Coord = int2((int)F_GridW * 16 - 1, (int)F_GridH * 16 - 1);
    int2 g0Coord = clamp((int2)floor(float2(world.x * 16.0, (F_GridH - world.y) * 16.0)),
        int2(0, 0), maxG0Coord);

    float4 gb = TileG0.Load(int3(g0Coord, 0));
    int gbLayer = DecodeG0Layer(gb);
    float4 entGb = EntityTex.Load(int3(g0Coord, 0));
    bool isEntity = entGb.r > 0.004;

#if FOG_MODE == 2
    {
        float3 surfLin = max(relit.rgb, float3(0.0, 0.0, 0.0));
        [branch]
        if (F_Bloom > 0.001) {
            surfLin += SampleLocalHdrHalo(id.xy);
        }
        float3 hdrBlended = surfLin;
        [branch]
        if (F_FogStrength > 0.0001) {
            float2 guv = clamp((world - float2(F_GiRectX, F_GiRectY)) / float2(max(1.0, F_GridW), max(1.0, F_GridH)),
                float2(0.002, 0.002), float2(0.998, 0.998));

            // Fog field pre-sampled at GI resolution (see the F_PreSample pass above); the
            // in-scatter colour and sigma come back with one bilinear fetch.
            float4 fogSample = FogPreTex.SampleLevel(LinearSampler, guv, 0.0);
            float3 inScatter = fogSample.rgb;
            float sigma = fogSample.a;

            // Virtual Z thickness of the air column in front of each layer:
            // High zenith sky (world.y >> F_SkyLine) tapers extinction so stars & upper dome stay crisp,
            // while horizon/treeline/walls/foreground tiles receive full volumetric depth.
            float skyBand = smoothstep(F_SkyLine + 32.0, F_SkyLine - 2.0, world.y);
            float bgDepth = lerp(0.40, 1.85, skyBand);
            float depthZ = isEntity ? 0.22 : LayerFogDepth(gbLayer, bgDepth);

            float colDepth = max(0.0, depthZ * F_FogDepth);
            float tauExt = sigma * colDepth;
            float T = exp(-tauExt);

            // Air-column scattering weight: allows crisp Tyndall shafts to remain visible even at modest ambient fog sigma.
            // Reuse 1 - T directly whenever tauExt >= 0.38 * colDepth to avoid a redundant exp().
            float minTau = 0.38 * colDepth;
            float scatterWeight;
            [branch]
            if (tauExt >= minTau) {
                scatterWeight = 1.0 - T;
            } else {
                scatterWeight = 1.0 - exp(-minTau);
            }

            float3 airLin = inScatter * scatterWeight * max(0.05, F_Exposure);
            float3 foggedLin = surfLin * T + airLin;
            hdrBlended = lerp(surfLin, foggedLin, saturate(F_FogStrength));
        }

        bool isSkyLayer = (gbLayer == GBLAYER_SKY) && !isEntity;
        float3 mapped;
        [branch]
        if (isSkyLayer)
        {
            float surfaceFactor = smoothstep(F_SkyLine - 1.0, F_SkyLine, world.y);
            float hellFactor = 1.0 - smoothstep(F_HellLine, F_HellLine + 8.0, world.y);
            float openBgFactor = max(surfaceFactor, hellFactor);
            if (openBgFactor >= 0.999)
            {
                mapped = SoftHighlightRoll(hdrBlended, 0.98, 1.15, 0.25);
            }
            else if (openBgFactor <= 0.001)
            {
                mapped = tonemap(hdrBlended, F_ToneMap);
            }
            else
            {
                mapped = lerp(
                    tonemap(hdrBlended, F_ToneMap),
                    SoftHighlightRoll(hdrBlended, 0.98, 1.15, 0.25),
                    openBgFactor);
            }
        }
        else
        {
            mapped = tonemap(hdrBlended, F_ToneMap);
        }
        float3 outRgb = pow(saturate(mapped), float3(1.0 / 2.2, 1.0 / 2.2, 1.0 / 2.2));
        EMIT_PX(id.xy, outRgb, relit.a);
    }
#else
    float2 guv = clamp((world - float2(F_GiRectX, F_GiRectY)) / float2(max(1.0, F_GridW), max(1.0, F_GridH)),
        float2(0.002, 0.002), float2(0.998, 0.998));

    // Fog field pre-sampled at GI resolution (see the F_PreSample pass above); the
    // in-scatter colour and sigma come back with one bilinear fetch.
    float4 fogSample = FogPreTex.SampleLevel(LinearSampler, guv, 0.0);
    float3 inScatter = fogSample.rgb;
    float sigma = fogSample.a;

    // Virtual Z thickness of the air column in front of each layer:
    // High zenith sky (world.y >> F_SkyLine) tapers extinction so stars & upper dome stay crisp,
    // while horizon/treeline/walls/foreground tiles receive full volumetric depth.
    float skyBand = smoothstep(F_SkyLine + 32.0, F_SkyLine - 2.0, world.y);
    float bgDepth = lerp(0.40, 1.85, skyBand);
    float depthZ = isEntity ? 0.22 : LayerFogDepth(gbLayer, bgDepth);

    float colDepth = max(0.0, depthZ * F_FogDepth);
    float tauExt = sigma * colDepth;
    float T = exp(-tauExt);

    // Air-column scattering weight: allows crisp Tyndall shafts to remain visible even at modest ambient fog sigma
    float tauScatter = max(tauExt, 0.38 * colDepth);
    float scatterWeight = 1.0 - exp(-tauScatter);

    if (F_LinearHdrIn > 0.5)
    {
        float3 surfLin = max(relit.rgb, float3(0.0, 0.0, 0.0));
        [branch]
        if (F_Bloom > 0.001) {
            surfLin += SampleLocalHdrHalo(id.xy);
        }
        float3 airLin = inScatter * scatterWeight * max(0.05, F_Exposure);
        float3 foggedLin = surfLin * T + airLin;
        float3 hdrBlended = lerp(surfLin, foggedLin, saturate(F_FogStrength));

        bool isSkyLayer = (gbLayer == GBLAYER_SKY) && !isEntity;
        float3 mapped;
        [branch]
        if (isSkyLayer)
        {
            float surfaceFactor = smoothstep(F_SkyLine - 1.0, F_SkyLine, world.y);
            float hellFactor = 1.0 - smoothstep(F_HellLine, F_HellLine + 8.0, world.y);
            float openBgFactor = max(surfaceFactor, hellFactor);
            if (openBgFactor >= 0.999)
            {
                mapped = SoftHighlightRoll(hdrBlended, 0.98, 1.15, 0.25);
            }
            else if (openBgFactor <= 0.001)
            {
                mapped = tonemap(hdrBlended, F_ToneMap);
            }
            else
            {
                mapped = lerp(
                    tonemap(hdrBlended, F_ToneMap),
                    SoftHighlightRoll(hdrBlended, 0.98, 1.15, 0.25),
                    openBgFactor);
            }
        }
        else
        {
            mapped = tonemap(hdrBlended, F_ToneMap);
        }
        float3 outRgb = pow(saturate(mapped), float3(1.0 / 2.2, 1.0 / 2.2, 1.0 / 2.2));
        EMIT_PX(id.xy, outRgb, relit.a);
    }

    float3 surfLin = pow(max(relit.rgb, float3(0.0, 0.0, 0.0)), float3(2.2, 2.2, 2.2));
    float3 rawAir = inScatter * scatterWeight;
    float3 airLin = rawAir / (1.0 + 0.45 * rawAir);

    float3 foggedLin = surfLin * T + airLin;
    float3 foggedSrgb = pow(saturate(foggedLin), float3(1.0 / 2.2, 1.0 / 2.2, 1.0 / 2.2));
    float3 outRgb = saturate(lerp(relit.rgb, foggedSrgb, saturate(F_FogStrength)));

    EMIT_PX(id.xy, outRgb, relit.a);
#endif
#endif
}
