// Non-RC Brute-Force Stratified Ray-Marching Ground Truth (offline reference for PSNR evaluation).
// This PSO is ALWAYS compiled and created; it is dispatched only when the runtime feature
// Features.RefRaymarchSpp > 0 AND the MarchField/emit resources exist (see GiRenderer.Frame.cs).
// The RC_REF_RAYMARCH environment variable is read on the CPU — it is NOT a compile-time define any
// more. Zero cascades, zero bilinear reprojection, zero cone-width blur,
// zero adaptive step scaling — traces N_total stratified rays across [0, 2*pi) split over K ping-pong passes
// so every dispatch stays well below Windows WDDM TDR.
#include "Common.hlsli"

cbuffer StepU : register(b1)
{
    float4 S_Ints;    // [0]: passIdx, numPasses, raysPerPass, finalPass (1/0)
    float4 S_Floats;  // [1]: maxReachGi, stepPx (e.g. 0.35), unused, unused
};

static const float TWO_PI     = 6.2831853071795865;
static const float INV_TWO_PI = 0.15915494309189535;

Texture2D<float4> SdfTex          : register(t0);
Texture2D<float4> PrevAccumTex    : register(t1);
Texture2D<float2> SkyWinTex       : register(t2);
Texture2D<float4> SkyPhaseLut     : register(t3);
Texture2D<float4> EmitMipTex      : register(t4);
Texture2D<float2> MarchFieldTex   : register(t5);
Texture2D<float4> WallEmitTex     : register(t8);
SamplerState LinearSampler        : register(s0);
SamplerState SkyLutSampler        : register(s1);
RWTexture2D<float4> OutCascadeUAV : register(u0);

float3 SampleEmitterFast(float2 x, float2 invSize)
{
    return SdfTex.SampleLevel(LinearSampler, x * invSize, 0.0).yzw;
}

float2 SampleOpenSkyWindow(float2 giPos, float2 uSize, float2 invSize)
{
    float worldY = G_GiWorldRect.y + (giPos.y * invSize.y) * G_GiWorldRect.w;
    float skyLine = G_SkyAndMisc.x;
    float skyFade = max(1.0, G_SkyAndMisc.y);
    float aboveSurface = smoothstep(skyLine - skyFade, skyLine, worldY);
    float hellLine = G_HellDome.w;
    float inHell = 1.0 - smoothstep(hellLine, hellLine + 8.0, worldY);
    if (aboveSurface <= 0.001 && inHell <= 0.001) {
        return float2(0.0, 0.0);
    }
    float openWin = 1.0;
    if (giPos.x >= 0.0 && giPos.y >= 0.0 && giPos.x < uSize.x && giPos.y < uSize.y) {
        openWin = SkyWinTex.SampleLevel(LinearSampler, giPos * invSize, 0.0).r;
    }
    return saturate(float2(aboveSurface * openWin, inHell * openWin) * G_SkyEscape.z);
}

float3 EvaluateSkyPhaseRadianceLut(float uAngle, float dirY, float wSky, float wSun, float wHell)
{
    float3 res = float3(0.0, 0.0, 0.0);
    if (wSky > 1e-5) res += wSky * SkyPhaseLut.SampleLevel(SkyLutSampler, float2(uAngle, 0.25), 0.0).rgb;
    if (wSun > 1e-5) res += wSun * SkyPhaseLut.SampleLevel(SkyLutSampler, float2(uAngle, 0.75), 0.0).rgb;
    if (wHell > 1e-5) res += (wHell * (1.0 - 0.20 * dirY)) * G_HellDome.xyz;
    return res;
}

[numthreads(8, 8, 1)]
void main(uint3 dtid : SV_DispatchThreadID)
{
    float2 uSize = G_SizeAndWorld.xy;
    int2 ip = (int2)dtid.xy;
    if (ip.x >= (int)uSize.x || ip.y >= (int)uSize.y) {
        return;
    }

    int passIdx     = (int)S_Ints.x;
    int numPasses   = max(1, (int)S_Ints.y);
    int raysPerPass = max(1, (int)S_Ints.z);
    bool isFinal    = (S_Ints.w > 0.5);
    int totalRays   = numPasses * raysPerPass;
    float maxReach  = max(8.0, S_Floats.x);
    float fineStep  = clamp(S_Floats.y, 0.20, 0.50);

    float2 invSize = 1.0 / uSize;
    int2 maxCoord = (int2)uSize - int2(1, 1);
    float2 o = (float2)ip + float2(0.5, 0.5);

    float uPrecisionScale  = G_GiParams.x;
    float uAbsorptionScale = G_GiParams.y;
    float invPrec          = 1.0 / max(1.0, uPrecisionScale);
    bool solidHardCutoff   = (G_RcSolid.x > 0.5);
    bool skyEnabled        = (saturate(G_SkyAndMisc.z) > 0.001);
    float invDSky          = 1.0 / max(0.5, G_SkyEscape.x);
    float invDSun          = 1.0 / max(1.0, G_SkyEscape.y);
    bool wallEmitEnabled   = (G_SkyEscape.w > 0.01);
    float invDWall         = 1.0 / max(0.5, G_SkyEscape.w);

    float3 prevSum = (passIdx > 0) ? PrevAccumTex.Load(int3(ip, 0)).rgb : float3(0.0, 0.0, 0.0);

    // Check origin cell once: deep-core origin matches RcCascade exact behavior
    float2 mfOrigin = MarchFieldTex.Load(int3(ip, 0));
    if (mfOrigin.x <= SDF_DEEPCORE_CUTOFF) {
        float3 dcEmit = SdfTex.Load(int3(ip, 0)).yzw;
        if (isFinal) {
            if (G_AnchorDelta.w > 0.5) dcEmit = SoftCompressField(dcEmit, G_SoftCapCtrl.x, G_SoftCapCtrl.y);
            OutCascadeUAV[ip] = float4(dcEmit, 1.0);
        } else {
            OutCascadeUAV[ip] = float4(prevSum + dcEmit * ((float)raysPerPass / (float)totalRays), 1.0);
        }
        return;
    }

    // Interleaved Gradient Noise per-pixel sub-stratum phase jitter (breaks radial spoke aliasing, zero bias)
    float ign = frac(52.9829189 * frac(dot((float2)ip, float2(0.06711056, 0.00583715))));
    float dOmega = TWO_PI / (float)totalRays;
    float3 passAcc = float3(0.0, 0.0, 0.0);

    [loop]
    for (int r = 0; r < 64; r++) {
        if (r >= raysPerPass) break;
        int rayIdx = passIdx * raysPerPass + r;
        float omega = ((float)rayIdx + ign) * dOmega;
        float uAngle = omega * INV_TWO_PI;
        float2 d;
        sincos(omega, d.y, d.x);

        float3 rad = float3(0.0, 0.0, 0.0);
        float trans = 1.0;
        float emitTrans = 1.0;
        float t = 0.0;
        float wSkyAcc = 0.0;
        float wSunAcc = 0.0;
        float wHellAcc = 0.0;
        bool hitSolid = false;

        [loop]
        for (int s = 0; s < 512; s++) {
            if (t >= maxReach || trans <= 0.005) break;
            float2 x = o + t * d;
            if (x.x < 0.0 || x.y < 0.0 || x.x >= uSize.x || x.y >= uSize.y) {
                break;
            }
            int2 ix = clamp((int2)floor(x), int2(0, 0), maxCoord);
            float2 mf = (s == 0) ? mfOrigin : MarchFieldTex.Load(int3(ix, 0));
            if (mf.x <= SDF_DEEPCORE_CUTOFF) {
                hitSolid = true;
                trans = 0.0;
                break;
            }
            float occDist = mf.x;
            if (occDist > 0.01) {
                float rem = maxReach - t;
                float emitClear = mf.y - 0.5;
                float ds;
                if (emitClear >= fineStep) {
                    // Exact empty-air SDF jump (guaranteed 0 occluders & 0 emitters inside min(occDist, emitClear))
                    ds = min(rem, max(min(occDist, emitClear) * 0.92, fineStep));
                } else {
                    // Fine Riemann step inside emitter region (0.35 GI px, exact EmitMipTex integration)
                    ds = min(rem, max(min(occDist * 0.85, fineStep), 0.18));
                    float2 xMid = o + (t + ds * 0.5) * d;
                    float3 c0 = EmitMipTex.SampleLevel(LinearSampler, xMid * invSize, 0.0).rgb;
                    rad += trans * c0 * (ds * invPrec);
                }
                if (ds > 0.001) {
                    float t0Tiles = t * invPrec;
                    float t1Tiles = (t + ds) * invPrec;
                    float2 midUv = (o + (t + ds * 0.5) * d) * invSize;
                    if (skyEnabled) {
                        float dWSky = max(0.0, exp(-t0Tiles * invDSky) - exp(-t1Tiles * invDSky));
                        float dWSun = max(0.0, exp(-t0Tiles * invDSun) - exp(-t1Tiles * invDSun));
                        float2 wv = SampleOpenSkyWindow(o + (t + ds * 0.5) * d, uSize, invSize);
                        wSkyAcc  += trans * dWSky * wv.x;
                        wSunAcc  += trans * dWSun * wv.x;
                        wHellAcc += trans * dWSky * wv.y;
                    }
                    if (wallEmitEnabled) {
                        float dWWall = max(0.0, exp(-t0Tiles * invDWall) - exp(-t1Tiles * invDWall));
                        float3 wallC = WallEmitTex.SampleLevel(LinearSampler, midUv, 0.0).rgb;
                        rad += trans * dWWall * wallC;
                    }
                }
                t += ds;
                continue;
            }

            // Inside solid / semi-transparent tile medium: exact match to RcCascade transport
            float4 p = SdfTex.Load(int3(ix, 0));
            float rawAbs;
            bool isBounceOnly, isDeepCore, isTileEmitter;
            UnpackSdfBlock(p.x, rawAbs, isBounceOnly, isDeepCore, isTileEmitter);
            bool hasPhysicalOcclusion = (rawAbs >= SIGMA_MIN_TILE);
            bool isSelfSurfaceStart = (s == 0 && isBounceOnly);

            if (hasPhysicalOcclusion) {
                float effAbs = rawAbs * max(0.0, uAbsorptionScale);
                if (solidHardCutoff && effAbs >= 0.60 && !isSelfSurfaceStart) {
                    hitSolid = true;
                    float3 emitA = max(p.yzw, SampleEmitterFast(x, invSize));
                    if (dot(emitA, emitA) > 0.0001) {
                        rad += trans * emitA * emitTrans;
                    }
                    trans = 0.0;
                    break;
                }
                hitSolid = true;
            }

            float absorption = hasPhysicalOcclusion ? (rawAbs * max(0.35, uAbsorptionScale)) : 0.0;
            float selfBounceGuard = isSelfSurfaceStart ? 0.0 : 1.0;
            float stepPx = min(hasPhysicalOcclusion ? clamp(0.45 * uPrecisionScale, 0.50, 1.50) : fineStep, maxReach - t);
            if (stepPx <= 0.001) break;
            float stepBlocks = stepPx * invPrec;
            float startOccScale = isSelfSurfaceStart ? 0.25 : 1.0;
            float stepTrans = hasPhysicalOcclusion ? BeerLambertTransmittance(absorption, stepBlocks * startOccScale) : 1.0;

            if (selfBounceGuard > 0.001) {
                float3 emitSample = max(p.yzw, SampleEmitterFast(x, invSize));
                if (dot(emitSample, emitSample) > 0.0001) {
                    if (isBounceOnly) {
                        float emitGain = clamp(1.10 - stepTrans * 0.28, 0.72, 1.05);
                        rad += trans * emitSample * (emitGain * emitTrans);
                    } else if (!isTileEmitter) {
                        float uEmitterSelfSat = G_AnchorDelta.z;
                        if (uEmitterSelfSat > 0.5) {
                            float alpha = 1.0 - exp(-0.70 * stepBlocks);
                            rad += trans * emitTrans * emitSample * alpha;
                            emitTrans *= max(0.0, 1.0 - alpha);
                        } else {
                            rad += trans * emitSample * clamp(stepBlocks * 0.72, 0.15, 0.65);
                        }
                    } else {
                        float emitGain = max(1.0 - stepTrans, clamp(stepBlocks * 2.25, 0.55, 1.0));
                        rad += trans * emitSample * (emitGain * emitTrans);
                        float uEmitterSelfSat = G_AnchorDelta.z;
                        if (uEmitterSelfSat > 0.5) {
                            float emitNorm = saturate(max(emitSample.r, max(emitSample.g, emitSample.b)) / RAD_PER_UNIT_EMIT);
                            emitTrans *= max(0.0, 1.0 - emitGain * emitNorm * 0.65 * uEmitterSelfSat);
                        }
                    }
                }
            }
            trans *= stepTrans;
            if (trans < 0.035) {
                trans = 0.0;
                break;
            }
            t += stepPx;
        }

        // Remaining infinite sky & wall tail if ray exited unoccluded
        if (!hitSolid && trans > 0.005) {
            float tEndTiles = t * invPrec;
            if (skyEnabled) {
                float remSky = exp(-tEndTiles * invDSky);
                float remSun = exp(-tEndTiles * invDSun);
                float2 wv = SampleOpenSkyWindow(o + t * d, uSize, invSize);
                wSkyAcc  += trans * remSky * wv.x;
                wSunAcc  += trans * remSun * wv.x;
                wHellAcc += trans * remSky * wv.y;
            }
            if (wallEmitEnabled) {
                float remWall = exp(-tEndTiles * invDWall);
                float3 wallC = WallEmitTex.SampleLevel(LinearSampler, (o + t * d) * invSize, 0.0).rgb;
                rad += trans * remWall * wallC;
            }
        }
        if (skyEnabled) {
            rad += EvaluateSkyPhaseRadianceLut(uAngle, d.y, wSkyAcc, wSunAcc, wHellAcc);
        }
        passAcc += rad;
    }

    float3 totalMean = prevSum + passAcc / (float)totalRays;
    if (isFinal) {
        float3 outRad = totalMean;
        if (G_AnchorDelta.w > 0.5) {
            outRad = SoftCompressField(outRad, G_SoftCapCtrl.x, G_SoftCapCtrl.y);
        }
        OutCascadeUAV[ip] = float4(outRad, 1.0);
    } else {
        OutCascadeUAV[ip] = float4(totalMean, 1.0);
    }
}
