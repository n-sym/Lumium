// GI-resolution Volumetric Fog & Tyndall Shafts Pass (giW x giH, R16G16B16A16_Float).
// Combines:
//   1. Natural GI volumetric cones (Cascade0 + DynamicLight + CornerLight + ScatterMip1/2)
//      with shadow-cone gating and Mie soft-knee response.
//   2. 16-step IGN-jittered directional solar/lunar Tyndall ray-march through SdfTex + SkyWinTex
//      for smooth God Rays / crepuscular shafts through tree canopies, roofs, and cave mouths.
//   3. Horizon depth adaptation: suppresses ambient sky mist underground while preserving
//      cave-opening shafts and strong local emitter volumetric cones.
#include "Common.hlsli"

cbuffer FogU : register(b1)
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
};

Texture2D<float4> Cascade0Tex     : register(t0);
Texture2D<float4> SdfTex          : register(t1);
Texture2D<float2> SkyWinTex       : register(t2);
Texture2D<float4> ScatterMip1     : register(t3);
Texture2D<float4> ScatterMip2     : register(t4);
Texture2D<float4> DynamicLightTex : register(t5);
Texture2D<float4> CornerLightTex  : register(t6);
SamplerState      LinearSampler   : register(s0);
RWTexture2D<float4> OutFogVolUAV  : register(u0);

static const float3 LUM = float3(0.2126, 0.7152, 0.0722);

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    int giW = (int)G_SizeAndWorld.x;
    int giH = (int)G_SizeAndWorld.y;
    if ((int)id.x >= giW || (int)id.y >= giH) return;

    float2 uSize = max(float2(1.0, 1.0), G_SizeAndWorld.xy);
    float2 invSize = 1.0 / uSize;
    float2 giPos = float2(id.xy) + 0.5;
    float2 uv = clamp(giPos * invSize, float2(0.002, 0.002), float2(0.998, 0.998));

    float2 worldPos = G_GiWorldRect.xy + uv * G_GiWorldRect.zw;
    float skyLine = G_SkyAndMisc.x;
    float skyFade = max(1.0, G_SkyAndMisc.y);

    // 1.0 above surface horizon or inside Underworld, smoothly fades to 0.0 in dark underground caverns
    float surfaceFactor = smoothstep(skyLine - skyFade, skyLine + 2.0, worldPos.y);
    float hellFactor = 1.0 - smoothstep(G_HellDome.w, G_HellDome.w + 10.0, worldPos.y);
    float openBgFactor = max(surfaceFactor, hellFactor);

    float3 cas0   = Cascade0Tex.SampleLevel(LinearSampler, uv, 0.0).rgb;
    float3 dyn    = DynamicLightTex.SampleLevel(LinearSampler, uv, 0.0).rgb;
    float3 mip1   = ScatterMip1.SampleLevel(LinearSampler, uv, 0.0).rgb;
    float3 mip2   = ScatterMip2.SampleLevel(LinearSampler, uv, 0.0).rgb;
    float2 cornerDim = max(float2(3.0, 3.0), G_SizeAndWorld.zw + float2(2.0, 2.0));
    float2 cornerUv = clamp((worldPos + G_BlockAlign.xy + float2(0.5, 0.5)) / cornerDim,
        float2(0.0, 0.0), float2(1.0, 1.0));
    float3 corner = CornerLightTex.SampleLevel(LinearSampler, cornerUv, 0.0).rgb;

    float uBlGain = max(0.0, G_BlockLightMask.x);
    float uBlAirWallMask = saturate(G_BlockLightMask.y);
    float3 airSharp = max(cas0, max(dyn, corner * (0.85 * uBlGain * uBlAirWallMask)));
    float3 airWide  = mip1 * 0.62 + mip2 * 0.38;

    float3 openSurf = max(float3(F_OpenSunR, F_OpenSunG, F_OpenSunB) * SKY_HEMISPHERE_FACTOR, float3(0.003, 0.003, 0.004));
    float3 openHell = max(G_HellDome.xyz, float3(0.015, 0.006, 0.003));
    float3 openSky = lerp(openSurf, openHell, hellFactor);
    float lumaOpen = max(dot(openSky, LUM), 0.006);
    float skyVisSharp = saturate(dot(airSharp, LUM) / lumaOpen);
    float skyVisWide  = saturate(dot(mip2, LUM) / lumaOpen);

    // ---- 1. Natural GI + Local Light Volumetric Tyndall Cones ----
    float3 localSharp = max(float3(0.0, 0.0, 0.0), airSharp - openSky * (skyVisSharp * 1.02 * openBgFactor));
    float3 localWide  = max(float3(0.0, 0.0, 0.0), airWide  - openSky * (skyVisWide  * 1.02 * openBgFactor));
    float lumaLocalSharp = dot(localSharp, LUM);
    float lumaLocalWide  = max(dot(localWide, LUM), 0.001);
    float coneShadowGate = saturate(lumaLocalSharp / lumaLocalWide);

    float3 localVol = lerp(localSharp, localWide * lerp(0.22, 1.0, coneShadowGate), 0.48) * max(0.1, F_LightScale);
    float k2 = max(1e-4, F_FogKnee * F_FogKnee);
    float lumaL = max(0.0, dot(localVol, LUM));
    float mieLocal = (lumaL * lumaL) / (lumaL * lumaL + k2);
    float ugLocalWeight = lerp(0.75, 1.0, openBgFactor);
    float3 fogAlb = float3(F_FogAlbR, F_FogAlbG, F_FogAlbB);
    // Tint local volumetric light slightly by air albedo while preserving coloured emitter hue
    float3 localTint = lerp(float3(1.0, 1.0, 1.0), fogAlb, 0.25 * openBgFactor);
    float3 localTyndall = localVol * localTint * lerp(0.10, 1.35 * max(0.20, F_TyndallScale), saturate(mieLocal)) * ugLocalWeight;

    // ---- 2. Directional Solar / Lunar Tyndall Shafts (God Rays + GI Crepuscular) ----
    float sunAngle = G_SunColorAndDir.w;
    float2 sunDir = float2(cos(sunAngle), sin(sunAngle));
    float sunSkyOn = saturate(G_SkyAndMisc.z);
    float3 sunCol = G_SunColorAndDir.rgb * sunSkyOn;
    float lumaSun = dot(sunCol, LUM);
    float prec = max(1.0, G_GiParams.x);

    float3 sunTyndall = float3(0.0, 0.0, 0.0);
    float shaftIntensity = 0.0;

    if (lumaSun > 0.001 && F_TyndallScale > 0.001)
    {
        const int STEPS = 16;
        float maxDistGi = 12.8 * prec;
        float stepGi = maxDistGi / (float)STEPS;

        // World-locked Interleaved Gradient Noise (IGN) jitter on sub-tile GI grid
        float2 ignCoord = floor((worldPos - G_GiWorldRect.xy + float2(G_BlockTileOrigin.x, -G_BlockTileOrigin.y)) * prec + 0.5);
        float jitter = frac(52.9829189 * frac(dot(ignCoord, float2(0.06711056, 0.00583715))));

        float beamTrans = 1.0;
        float shaftAccum = 0.0;

        [unroll]
        for (int s = 1; s <= STEPS; s++)
        {
            float marchT = ((float)s - 0.5 + (jitter - 0.5) * 0.85) * stepGi;
            float2 p = giPos + sunDir * marchT;
            float2 pUv = clamp(p * invSize, float2(0.002, 0.002), float2(0.998, 0.998));
            float pWorldY = G_GiWorldRect.y + (p.y * invSize.y) * G_GiWorldRect.w;

            int2 pSdfCoord = clamp((int2)floor(p), int2(0, 0), int2(giW - 1, giH - 1));
            float sdf = SdfTex.Load(int3(pSdfCoord, 0)).x;
            float win = SkyWinTex.SampleLevel(LinearSampler, pUv, 0.0).r;
            float aboveSurf = smoothstep(skyLine - skyFade, skyLine, pWorldY);
            float stepOpen = win * aboveSurf;

            // Decode true solid/canopy occluders (sdf <= -9.5) vs open air (sdf >= 0),
            // ignoring pure-air dynamic emitters (-9.5 < sdf < -0.5) so torches/dust don't cast beads.
            float solidHit = 1.0 - smoothstep(-10.5, -7.5, sdf);
            float stepTau = solidHit * 0.36 + (1.0 - stepOpen) * 0.28;
            beamTrans *= exp(-stepTau);
            shaftAccum += beamTrans * stepOpen * (1.0 / (float)STEPS);
        }

        // Positive crepuscular contrast only where sunlit beams exceed surrounding wide GI shade
        float canopyZone = smoothstep(skyLine + 38.0, skyLine + 4.0, worldPos.y) * surfaceFactor;
        float beamExcess = saturate(shaftAccum - skyVisWide * 0.72);
        float giCrepuscular = skyVisSharp * saturate(skyVisSharp - skyVisWide * 0.78) * canopyZone;
        float crepuscularBoost = (0.52 + 0.68 * beamExcess) * lerp(0.32, 1.0, canopyZone);
        float marchedShaft = shaftAccum * lerp(0.28, 1.0, skyVisSharp) * crepuscularBoost;

        shaftIntensity = (marchedShaft * 0.82 + giCrepuscular * 0.35) * F_TyndallScale;
        float3 shaftChroma = lerp(fogAlb, sunCol / max(lumaSun, 0.01), 0.68);
        sunTyndall = shaftChroma * (lumaSun * 0.55) * shaftIntensity;
    }

    // ---- 3. Surface & Underworld Atmospheric Mist (Gated by openBgFactor so dark caverns stay clean) ----
    float3 skyAmb = openSky * lerp(skyVisWide, skyVisSharp, 0.45);
    float lumaAmb = max(0.0, dot(skyAmb, LUM));
    float mieAmb = (lumaAmb * lumaAmb) / (lumaAmb * lumaAmb + k2);
    float3 surfaceMist = fogAlb * skyAmb * lerp(0.14, 0.52, saturate(mieAmb)) * openBgFactor;

    float3 totalInScatter = surfaceMist + sunTyndall + localTyndall;
    float ugActiveMedia = saturate(shaftIntensity * 0.90 + mieLocal * 0.85);
    float sigmaEff = F_FogSigma * max(openBgFactor, lerp(0.06, 0.85, ugActiveMedia));

    OutFogVolUAV[id.xy] = float4(max(float3(0.0, 0.0, 0.0), totalInScatter), max(0.0, sigmaEff));
}
