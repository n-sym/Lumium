// Zero-loop runtime pixel-art cloud reshade compute pass.
// Reads the vanilla cloud sprite (t0) and its pre-baked 3-direction transmittance + coreDepth LUT (t1),
// shades it with live Sun/Moon angle, forward scattering silver lining, SkyTakeover 5-band palette,
// lightning/eclipse/storm modulation, and scale-based aerial perspective into a packed atlas slice.

#include "Units.hlsli"

cbuffer CloudFrameCb : register(b0)
{
    float4 CF_ZenithAndSunVis;    // rgb = Zenith, w = SunVisibility
    float4 CF_HorizonAndMoonVis;  // rgb = Horizon, w = MoonVisibility
    float4 CF_SunColAndEclipse;   // rgb = SunColor, w = Eclipse
    float4 CF_MoonColAndCloudA;   // rgb = MoonColor, w = CloudAlpha (storm overcast 0..1)
    float4 CF_CloudTintAndFlash;  // rgb = CloudTint, w = LightningFlash
    float4 CF_AmbientAndAtmo;     // rgb = Ambient, w = SpaceAtmo
    float4 CF_SunAndMoonPx;       // xy = SunScreenPx, zw = MoonScreenPx
    float4 CF_ScreenAndMisc;      // xy = ScreenSizePx, z = HorizonY (0..1), w = Strength
};

cbuffer CloudInstCb : register(b1)
{
    float4 CI_RectAndSize;        // xy = atlas dst origin px, zw = src tex size px
    float4 CI_CenterScaleAerial;  // xy = cloud center screen px, z = scale, w = aerialWeight
    float4 CI_RotFlipMisc;        // x = rotation rad, y = flipX (+1 normal, -1 FlipHorizontally), z = isOvercast, w = depthTier (0=near..1=far)
};

Texture2D<float4> SrcCloudTex : register(t0);
Texture2D<float4> BakeLutTex  : register(t1);
RWTexture2D<float4> OutAtlasUav : register(u0);

static const float3 LUM_C = float3(0.2126, 0.7152, 0.0722);

int WrapCoordX(int x, int w)
{
    uint uw = (uint)w;
    if (x < 0)
    {
        uint rem = (uint)(-x) % uw;
        return rem == 0 ? 0 : (int)(uw - rem);
    }
    return (int)((uint)x % uw);
}

float SampleCloudHeight(int2 p, int2 size, bool wrapX)
{
    if (p.y < 0 || p.y >= size.y)
        return 0.0;
    if (wrapX)
        p.x = WrapCoordX(p.x, size.x);
    else if (p.x < 0 || p.x >= size.x)
        return 0.0;

    float4 c = SrcCloudTex.Load(int3(p, 0));
    if (c.a <= 0.002)
        return 0.0;
    float lum = dot(saturate(c.rgb / c.a), LUM_C);
    return c.a * (0.20 + 0.80 * lum);
}

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    uint2 srcSize = (uint2)max(float2(1.0, 1.0), CI_RectAndSize.zw);
    bool wrapX = (CI_RotFlipMisc.z > 0.5);
    uint apron = wrapX ? 1u : 0u;
    if (id.x >= srcSize.x + apron * 2u || id.y >= srcSize.y)
        return;

    int srcX = wrapX ? WrapCoordX((int)id.x - 1, (int)srcSize.x) : (int)id.x;
    int2 ip = int2(srcX, (int)id.y);
    int2 sizeI = (int2)srcSize;
    uint2 dstXY = uint2((uint)((int)CI_RectAndSize.x - (int)apron + (int)id.x), (uint)CI_RectAndSize.y + id.y);
    float4 raw = SrcCloudTex.Load(int3(ip, 0));
    if (raw.a <= 0.002)
    {
        OutAtlasUav[dstXY] = float4(0.0, 0.0, 0.0, 0.0);
        return;
    }

    float3 straight = saturate(raw.rgb / raw.a);
    float origLum = dot(straight, LUM_C);
    float origPeak = max(straight.r, max(straight.g, straight.b));
    float origMin  = min(straight.r, min(straight.g, straight.b));
    float origSat  = (origPeak > 0.01) ? (origPeak - origMin) / origPeak : 0.0;

    float4 lut = BakeLutTex.Load(int3(ip, 0));

    // Pixel-art puff heightfield gradient -> unflipped Y-up surface normal for micro-billow relighting
    float hL1 = SampleCloudHeight(ip + int2(-1,  0), sizeI, wrapX);
    float hR1 = SampleCloudHeight(ip + int2( 1,  0), sizeI, wrapX);
    float hU1 = SampleCloudHeight(ip + int2( 0, -1), sizeI, wrapX);
    float hD1 = SampleCloudHeight(ip + int2( 0,  1), sizeI, wrapX);
    float hL2 = SampleCloudHeight(ip + int2(-2,  0), sizeI, wrapX);
    float hR2 = SampleCloudHeight(ip + int2( 2,  0), sizeI, wrapX);
    float hU2 = SampleCloudHeight(ip + int2( 0, -2), sizeI, wrapX);
    float hD2 = SampleCloudHeight(ip + int2( 0,  2), sizeI, wrapX);
    float gx = (hL1 - hR1) * 0.65 + (hL2 - hR2) * 0.35;
    float gy = (hD1 - hU1) * 0.65 + (hD2 - hU2) * 0.35;
    float3 puffNormal = normalize(float3(gx * 2.2, gy * 2.2, 0.65));

    // Reconstruct screen position of this texel (preserving spriteDir FlipX & rotation)
    float2 relTex = ((float2)ip + float2(0.5, 0.5)) - CI_RectAndSize.zw * 0.5;
    relTex.x *= CI_RotFlipMisc.y;
    relTex *= CI_CenterScaleAerial.z;
    float cR = cos(CI_RotFlipMisc.x);
    float sR = sin(CI_RotFlipMisc.x);
    float2 screenOff = float2(relTex.x * cR - relTex.y * sR, relTex.x * sR + relTex.y * cR);
    float2 pixScreen = CI_CenterScaleAerial.xy + screenOff;

    float sw = max(1.0, CF_ScreenAndMisc.x);
    float sh = max(1.0, CF_ScreenAndMisc.y);

    // Light direction in screen space (+Y is down), weighted across day sun / night moon / twilight zenith
    float sunW = saturate(CF_ZenithAndSunVis.w);
    float moonW = saturate(CF_HorizonAndMoonVis.w);
    float twiW = max(0.08, 1.0 - max(sunW, moonW));

    float localMix = wrapX ? 0.0 : 0.55;
    float2 refCenter = float2(sw * 0.5, sh * 0.65);
    float2 sunGlobal = CF_SunAndMoonPx.xy - refCenter;
    float2 sunLocal  = CF_SunAndMoonPx.xy - pixScreen;
    float2 sunDirS   = lerp(
        sunGlobal / max(1.0, length(sunGlobal)),
        sunLocal  / max(1.0, length(sunLocal)),
        localMix);

    float2 moonGlobal = CF_SunAndMoonPx.zw - refCenter;
    float2 moonLocal  = CF_SunAndMoonPx.zw - pixScreen;
    float2 moonDirS   = lerp(
        moonGlobal / max(1.0, length(moonGlobal)),
        moonLocal  / max(1.0, length(moonLocal)),
        localMix);

    float2 lightDirS = sunDirS * sunW + moonDirS * moonW + float2(0.0, -1.0) * twiW;

    // Transform screen light vector into unflipped texture Y-up space (-rotation then FlipX)
    float lx =  lightDirS.x * cR + lightDirS.y * sR;
    float ly = -lightDirS.x * sR + lightDirS.y * cR;
    float2 localDirYUp = normalize(float2(lx * CI_RotFlipMisc.y, max(0.10, -ly)));
    float3 sunDir3D = normalize(float3(localDirYUp.x, localDirYUp.y, 0.55));
    float nDotL = saturate(dot(puffNormal, sunDir3D));

    // Blend the 3 pre-baked transmittance lobes (-58 deg, 0 deg, +58 deg)
    float wL = pow(saturate(dot(localDirYUp, float2(-0.848, 0.530))), 2.6);
    float wT = pow(saturate(dot(localDirYUp, float2( 0.000, 1.000))), 2.6);
    float wR = pow(saturate(dot(localDirYUp, float2( 0.848, 0.530))), 2.6);
    float wSum = max(1e-4, wL + wT + wR);
    float sunTrans = (lut.r * wL + lut.g * wT + lut.b * wR) / wSum;

    // Anti-solar sky transmittance (free from the same 3 baked lobes by mirroring X) and
    // full upper-hemisphere sky openness for directional shadow-side ambient illumination.
    float2 antiDirYUp = normalize(float2(-localDirYUp.x, max(0.20, localDirYUp.y * 0.65 + 0.35)));
    float awL = pow(saturate(dot(antiDirYUp, float2(-0.848, 0.530))), 2.2);
    float awT = pow(saturate(dot(antiDirYUp, float2( 0.000, 1.000))), 2.2);
    float awR = pow(saturate(dot(antiDirYUp, float2( 0.848, 0.530))), 2.2);
    float antiSunTrans = (lut.r * awL + lut.g * awT + lut.b * awR) / max(1e-4, awL + awT + awR);
    float hemiOpen = lut.r * 0.26 + lut.g * 0.48 + lut.b * 0.26;

    // Forward scattering phase around solar / lunar disk (periodic horizontal tiles use center phase)
    float2 phasePos = wrapX ? float2(sw * 0.5, pixScreen.y) : pixScreen;
    float distScale = max(1.0, sh * 0.55);
    float dSun  = length(phasePos - CF_SunAndMoonPx.xy) / distScale;
    float dMoon = length(phasePos - CF_SunAndMoonPx.zw) / distScale;
    float overcast = saturate(CF_MoonColAndCloudA.w);
    float phaseClear = (1.0 - overcast * 0.65) * (wrapX ? 0.35 : 1.0);
    float forwardPhase = (exp(-dSun * 2.2) * sunW + exp(-dMoon * 2.0) * moonW) * phaseClear;

    // Preserve vanilla pixel-art billow relief, crease cavities, and hand-painted tint.
    // Depth tier (0 = nearest foreground clouds in front of mid mountains -> 1 = farthest high-sky
    // clouds) modulates contrast, micro-bump crispness, shadow AO, rim strength, and warm/cool
    // atmospheric separation so all 5 DrawSurfaceBG cloud planes read as distinct spatial layers.
    float depthTier = saturate(CI_RotFlipMisc.w);
    float hNorm = saturate(1.0 - ((float)id.y + 0.5) / max(1.0, CI_RectAndSize.w));
    float relLum = saturate((origLum - 0.35) / 0.65);
    float texAlbedo = lerp(0.82, 1.03, relLum);
    float creaseMin = lerp(0.42, 0.72, depthTier);
    float directCrease = lerp(creaseMin, 1.08, pow(relLum, 0.85));
    float rimThinness = saturate(1.0 - lut.a * 0.82);

    // Combine macro optical self-shadow with micro pixel-art puff bump shading
    // (foreground tiers retain sharper puff sculpting; distant tiers soften through intervening air)
    float macroLit = smoothstep(0.05, 0.92, sunTrans);
    float microLit = smoothstep(0.16, 0.92, nDotL);
    float microMix = lerp(0.60, 0.28, depthTier);
    float directLit = macroLit * ((1.0 - microMix) + microMix * microLit) * directCrease;
    float directGain = lerp(1.16, 0.68, depthTier);
    // Multiple-scattering subsurface penetration: carries warm sunlight smoothly across the
    // terminator (pow(sunTrans, 0.55)) but decays inside deep shadow bellies so the unlit side
    // receives clean cool sky ambient instead of muddy warm-on-cool tinting.
    float scatterPen = pow(saturate(sunTrans), 0.55) * 0.72 + lut.g * 0.28;
    float multiScatter = lerp(0.28, 0.08, overcast) * (0.40 + 0.60 * hNorm)
                       * lerp(0.26, 1.0, scatterPen)
                       * lerp(1.06, 0.78, depthTier);
    float rimGain = lerp(1.28, 0.45, depthTier);
    float silverLining = pow(saturate(sunTrans), 0.70)
                       * (0.22 + 0.78 * rimThinness)
                       * (0.30 + 1.15 * forwardPhase)
                       * lerp(0.55, 1.15, nDotL);
    // Sunlit upper crest highlight on rolling cloud decks: strong on the near deck (cloudBG[1],
    // depth ~0.48) and subdued on the far deck (cloudBG[0], depth ~0.74) so the front bank pops cleanly.
    float deckFarT = smoothstep(0.45, 0.78, depthTier);
    float deckCrest = wrapX
        ? (pow(saturate(sunTrans), 0.75) * pow(hNorm, 1.45) * (0.35 + 0.65 * rimThinness) * lerp(0.52, 0.14, deckFarT))
        : 0.0;

    float3 zenith  = CF_ZenithAndSunVis.xyz;
    float3 horizon = CF_HorizonAndMoonVis.xyz;
    float3 ambient = CF_AmbientAndAtmo.xyz;

    float3 rawSun = CF_SunColAndEclipse.xyz;
    float3 directRaw = rawSun / (1.0 + rawSun * 0.85);
    float  directLum = dot(directRaw, LUM_C);
    // Warm-near / cool-far separation: foreground clouds keep richer sunlit chroma while distant
    // clouds soften and desaturate slightly through longer Rayleigh scattering paths.
    float3 directLight = lerp(directRaw, float3(directLum, directLum, directLum), lerp(0.14, 0.42, depthTier));

    // Directional 3-zone ambient on the unlit / shadow side:
    //   1) skyDomeAmb : cool upper-hemisphere zenith sky lighting upward-facing shadow billows
    //   2) antiSkyAmb : open opposite-hemisphere sky fill grazing the away-from-sun flank
    //   3) groundAmb  : dimmer horizon + earth bounce grounding downward-facing cloud bellies
    float3 skyDomeRaw = lerp(horizon, zenith, 0.68) * 0.80;
    float3 antiSkyRaw = lerp(horizon, zenith, 0.78) * 0.74;
    float3 groundRaw  = horizon * 0.46 + ambient * 1.18;
    float  skyDomeLum = dot(skyDomeRaw, LUM_C);
    float  antiSkyLum = dot(antiSkyRaw, LUM_C);
    float  groundLum  = dot(groundRaw,  LUM_C);
    float3 skyDomeAmb = lerp(skyDomeRaw, float3(skyDomeLum, skyDomeLum, skyDomeLum), 0.12);
    float3 antiSkyAmb = lerp(antiSkyRaw, float3(antiSkyLum, antiSkyLum, antiSkyLum), 0.10);
    float3 groundAmb  = lerp(groundRaw,  float3(groundLum,  groundLum,  groundLum),  0.22);

    // Normal-driven sculpting inside shadows (stronger on near hero clouds, softer in the distance)
    float ambRelief = lerp(1.0, 0.38, depthTier);
    float nUp   = saturate(puffNormal.y * 0.5 + 0.5);
    float3 antiDir3D = normalize(float3(-localDirYUp.x, 0.35, 0.45));
    float nAnti = saturate(dot(puffNormal, antiDir3D));
    float upWeight = saturate(lerp(0.24, 0.50, depthTier)
                            + lerp(0.54, 0.36, depthTier) * hNorm
                            + (nUp - 0.5) * 0.42 * ambRelief);
    float3 baseEnv = lerp(groundAmb, skyDomeAmb, upWeight);

    // Cool sky fill on away-from-sun shadow flanks where the opposite hemisphere is open
    float shadowMask = saturate(1.0 - directLit * 0.85);
    float antiFillW = shadowMask * antiSunTrans * (0.25 + 0.75 * nAnti)
                    * (0.35 + 0.65 * rimThinness)
                    * lerp(0.46, 0.18, depthTier)
                    * (1.0 - overcast * 0.55);
    float3 antiFill = antiSkyAmb * antiFillW;

    // 3-lobe hemisphere AO: deep crevices stay grounded while open shadow billows stay airy
    float baseAoFloor = lerp(0.80, 0.58, overcast);
    float depthAoFloor = saturate(baseAoFloor + lerp(-0.14, 0.12, depthTier));
    float skyAO = lerp(depthAoFloor, 1.0, hemiOpen * 0.62 + relLum * 0.26 + nUp * 0.12 * ambRelief);

    float3 tintVec = max(CF_CloudTintAndFlash.xyz, float3(0.05, 0.05, 0.05));
    float tintPeak = max(tintVec.r, max(tintVec.g, tintVec.b));
    float3 origTint = straight / max(origLum, 0.22);
    float3 baseAlb = lerp(float3(0.97, 0.98, 1.00), saturate(tintVec / tintPeak), 0.06)
                   * texAlbedo
                   * lerp(float3(1.0, 1.0, 1.0), clamp(origTint, 0.82, 1.18), 0.45);

    float3 envLight = (baseEnv * skyAO + antiFill) * lerp(0.98, 0.70, overcast);
    float3 directTerm = directLight * (multiScatter + 0.72 * directGain * directLit + (0.32 * rimGain) * silverLining + deckCrest);
    float3 flashRim = float3(0.72, 0.80, 0.98) * (CF_CloudTintAndFlash.w * (0.35 + 0.65 * rimThinness) * lerp(1.15, 0.60, depthTier));

    float3 shaded = baseAlb * envLight
                  + lerp(float3(1.0, 1.0, 1.0), baseAlb, 0.42) * directTerm
                  + flashRim;

    // Extra chroma preservation on vibrant colored rare/mod clouds
    float chromaPreserve = smoothstep(0.22, 0.58, origSat);
    if (chromaPreserve > 0.001)
    {
        float3 tintedOrig = shaded * origTint;
        shaded = lerp(shaded, tintedOrig, chromaPreserve * 0.70);
    }

    // Distance-based aerial perspective matched to SkyDome's exponential horizon gradient
    float horizonY = clamp(CF_ScreenAndMisc.z, 0.25, 1.0);
    float uvY = saturate(pixScreen.y / sh);
    float elev = saturate((horizonY - uvY) / horizonY);
    float horizonFactor = exp(-elev / 0.45);
    float3 skyAtHeight = lerp(zenith, horizon, horizonFactor) + ambient * 0.10;
    float aerial = saturate(CI_CenterScaleAerial.w);
    if (wrapX)
    {
        // Rolling cloud decks dissolve gently into horizon mist toward their base, with the far
        // deck (cloudBG[0]) veiling more strongly so cloudBG[1]'s crests separate cleanly in front.
        float baseT = pow(1.0 - hNorm, 1.35);
        float baseMist = lerp(0.16, 0.24, deckFarT);
        aerial = saturate(aerial + baseMist * baseT);
        skyAtHeight = lerp(skyAtHeight, horizon + ambient * 0.10, baseT * 0.55);
    }
    shaded = lerp(shaded, skyAtHeight, aerial);

    float3 finalSdr = SoftHighlightRoll(max(shaded, float3(0.0, 0.0, 0.0)), 0.90, 1.15, 0.25);
    float3 outRgb = lerp(straight, finalSdr, saturate(CF_ScreenAndMisc.w));

    OutAtlasUav[dstXY] = float4(saturate(outRgb) * raw.a, raw.a);
}
