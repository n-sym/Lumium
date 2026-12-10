// Sky dome: analytic Rayleigh/Mie sky + forward-scattering solar aureole.
//
// Runs at half resolution into an RGBA8 premultiplied-alpha target, which the mod then
// draws over vanilla's sky image with an (One, InvSrcAlpha) blend. Alpha is the sky's own
// visibility, so the vanilla sky texture still shows through at the zenith and the vanilla
// stars are never covered (stars are drawn after the dome in vanilla's order).
//
// Everything the shader needs is already resolved by SkyEvaluator on the CPU: the four
// biome/weather/event stages are applied there, so this pass is pure per-pixel maths and
// costs no memory traffic beyond the UAV store.

#include "Units.hlsli"

cbuffer SkyCb : register(b0)
{
    float4 SkyZenithAndRayleigh;   // rgb = zenith colour, w = beta_R
    float4 SkyHorizonAndAerosol;   // rgb = horizon colour, w = beta_M
    float4 SunColorAndAniso;       // rgb = sun irradiance (RC exposure scale), w = g
    float4 SunPosAndParams;        // xy = sun UV, z = disk radius (UV), w = corona intensity
    float4 AtmoAndMisc;            // x = atmo, y = aspect (W/H), z = eclipse, w = master strength
    float4 AmbientAndDisk;         // rgb = ambient floor, w = physical disk strength
    float4 ScreenMisc;             // x = dome width px, y = dome height px (z/w reserved)
    float4 TintMisc;               // x = aureole gain, z = sky authority (y/w reserved)
};

RWTexture2D<float4> OutSkyUAV : register(u0);

#define PI 3.14159265f

// Henyey-Greenstein, normalised so that the phase integrates to 1 over the sphere.
float HgPhase(float cosTheta, float g)
{
    float g2 = g * g;
    float denom = max(0.02f, 1.0f + g2 - 2.0f * g * cosTheta);
    return (1.0f - g2) / (4.0f * PI * pow(denom, 1.5f));
}

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    uint w, h;
    OutSkyUAV.GetDimensions(w, h);
    if (id.x >= w || id.y >= h) return;

    float2 uv = (float2(id.xy) + 0.5f) / float2(w, h);
    float aspect = max(0.1f, AtmoAndMisc.y);
    float atmo = saturate(AtmoAndMisc.x);
    float strength = saturate(AtmoAndMisc.w);
    float horizonY = clamp(ScreenMisc.w, 0.25f, 1.0f);

    // ---------------------------------------------------------------- gradient
    // uv.y = 0 is the top of the screen. "elevation" is the normalised height above the
    // horizon line; the exponential is the air-mass falloff, so beta_R steepens the
    // zenith->horizon transition exactly like a thicker atmosphere would.
    float elev = saturate((horizonY - uv.y) / horizonY);
    float betaR = max(0.08f, SkyZenithAndRayleigh.w);
    float horizonFactor = exp(-elev / max(0.05f, 0.45f * betaR));

    float3 molecular = lerp(SkyZenithAndRayleigh.rgb, SkyHorizonAndAerosol.rgb, horizonFactor);
    molecular += AmbientAndDisk.rgb * 0.10f;   // hemisphere floor keeps the darkest sky blue

    // ------------------------------------------------------------- solar aureole
    float2 delta = uv - SunPosAndParams.xy;
    delta.x *= aspect;
    float dist = length(delta);                       // in screen-heights
    float cosTheta = cos(saturate(dist * 2.4f) * PI); // 0 = facing the sun
    float g = clamp(SunColorAndAniso.w, 0.0f, 0.95f);
    float phase = HgPhase(cosTheta, g);

    float betaM = max(0.0f, SkyHorizonAndAerosol.w);
    float aureoleGain = max(0.0f, TintMisc.x);
    float eclipse = saturate(AtmoAndMisc.z);
    float diskR = max(0.004f, SunPosAndParams.z);
    float rNorm = dist / diskR;

    float glow = betaM * phase * SunPosAndParams.w * aureoleGain;
    // Inner circumsolar core shaped by diskR (driven by the SunDiskSize spline track)
    float innerCore = exp(-rNorm * 0.85f) * 0.32f * SunPosAndParams.w * aureoleGain;
    glow += innerCore;

    // Solar eclipse: vanilla Sun3 draws the black moon disc (~0.97*diskR) and fiery inner
    // rim (~1.10*diskR) on top. Keep the dome dark behind the black disc, peak right under
    // Sun3's rim, and decay monotonically outward so no detached second ring can form.
    float moonOccult = smoothstep(0.84f, 1.02f, rNorm);
    float rOut = max(0.0f, rNorm - 1.0f);
    float eclipseCorona = exp(-rOut * 1.65f) * 1.35f * SunPosAndParams.w * aureoleGain;
    glow = lerp(glow, (glow * 1.65f + eclipseCorona) * moonOccult, eclipse);

    // The sun itself is drawn by vanilla (it owns the sprite, the menu drag and the
    // eclipse texture), so the default path only adds the atmospheric halo around it.
    float diskStrength = saturate(AmbientAndDisk.w);
    float limb = sqrt(saturate(1.0f - rNorm * rNorm));
    float disk = smoothstep(1.05f, 0.86f, rNorm) * (0.45f + 0.55f * limb) * diskStrength;

    float3 sunContrib = SunColorAndAniso.rgb * (glow + disk * 1.8f);

    // ------------------------------------------------------------------- output
    // Two DIFFERENT weights, because they are two different physical things:
    //   * aSky  = how much of vanilla's painted sky our analytic gradient replaces. The
    //             plan's lerp(horizonFactor*0.65, 1, atmo) reaches 1.0 at sea level, which
    //             would hide the sky texture's painted clouds completely, so `authority`
    //             (TintMisc.z, default 0.55) scales that replacement down.
    //   * the solar aureole is ADDITIVE light that the air column adds on top of whatever
    //             is behind it, so it must not be premultiplied by aSky.
    // The consumer blends (One, InvSrcAlpha):
    //     pixel = (molecular*aSky + aureole) + behind * (1 - aSky)
    float atmoF = saturate(lerp(horizonFactor * 0.62f, 1.0f, atmo));
    float authority = clamp(TintMisc.z, 0.0f, 1.0f);
    float aSky = saturate(atmoF * strength * authority);

    float3 hdrRgb = max(molecular * aSky + sunContrib * strength, float3(0.0, 0.0, 0.0));
    float3 outRgb = SoftHighlightRoll(hdrRgb, 0.78f, 1.15f, 0.28f);
    OutSkyUAV[id.xy] = float4(outRgb, aSky);
}
