// Workgroup LDS Temporal GI & YCoCg Variance-Clipped Anti-Spoke Resolve
#include "Common.hlsli"

Texture2D<float4> CurrCascade0Tex  : register(t0);
Texture2D<float4> PrevGiTex        : register(t1);
Texture2D<float4> SdfTex           : register(t2);
SamplerState LinearSampler         : register(s0);
RWTexture2D<float4> OutResolvedUAV : register(u0);

groupshared float3 ldsCascade0[100];

float3 RgbToYCoCg(float3 c)
{
    return float3(
        0.25 * c.r + 0.5 * c.g + 0.25 * c.b,
        0.5  * c.r             - 0.5  * c.b,
       -0.25 * c.r + 0.5 * c.g - 0.25 * c.b
    );
}

float3 YCoCgToRgb(float3 ycc)
{
    float tmp = ycc.x - ycc.z;
    return max(float3(0.0, 0.0, 0.0), float3(tmp + ycc.y, ycc.x + ycc.z, tmp - ycc.y));
}

[numthreads(8, 8, 1)]
void main(uint3 wgId : SV_GroupID, uint3 lid : SV_GroupThreadID, uint lIdx : SV_GroupIndex)
{
    int giW = (int)G_SizeAndWorld.x;
    int giH = (int)G_SizeAndWorld.y;
    int2 maxCoord = int2(giW - 1, giH - 1);
    // 10x10 preload: the statistics below only ever read the +-1 neighborhood of each
    // thread, so of the old 16x16 (256-cell) preload only a 10x10 window was ever read -
    // the other 156 global loads per group were discarded. Base tile and LDS stride
    // shrink to match; the loaded coordinates for every used cell are unchanged.
    int2 baseTile = (int2)wgId.xy * 8 - int2(1, 1);

    [unroll]
    for (uint k = 0; k < 2; k++) {
        uint idx = lIdx + k * 64;
        if (idx < 100) {
            int tx = (int)(idx % 10);
            int ty = (int)(idx / 10);
            int2 gCoord = clamp(baseTile + int2(tx, ty), int2(0, 0), maxCoord);
            ldsCascade0[idx] = CurrCascade0Tex.Load(int3(gCoord, 0)).rgb;
        }
    }
    GroupMemoryBarrierWithGroupSync();

    int2 ip = (int2)wgId.xy * 8 + (int2)lid.xy;
    int2 clampedIp = clamp(ip, int2(0, 0), maxCoord);
    int lx = (int)lid.x + 1;
    int ly = (int)lid.y + 1;

    float3 cCenter = ldsCascade0[ly * 10 + lx];
    float3 cN  = ldsCascade0[(ly + 1) * 10 + lx];
    float3 cS  = ldsCascade0[(ly - 1) * 10 + lx];
    float3 cE  = ldsCascade0[ly * 10 + (lx + 1)];
    float3 cW  = ldsCascade0[ly * 10 + (lx - 1)];
    float3 cNE = ldsCascade0[(ly + 1) * 10 + (lx + 1)];
    float3 cNW = ldsCascade0[(ly + 1) * 10 + (lx - 1)];
    float3 cSE = ldsCascade0[(ly - 1) * 10 + (lx + 1)];
    float3 cSW = ldsCascade0[(ly - 1) * 10 + (lx - 1)];

    float sdfCenter = SdfTex.Load(int3(clampedIp, 0)).x;
    float3 spatialFiltered = cCenter;
    if (sdfCenter > 0.0) {
        float3 ringAvg = (cN + cS + cE + cW) * 0.16 + (cNE + cNW + cSE + cSW) * 0.09;
        float airBlend = clamp(sdfCenter * 0.18, 0.14, 0.38);
        spatialFiltered = lerp(cCenter, ringAvg, airBlend);
    }

    float2 vUv = ((float2)clampedIp + float2(0.5, 0.5)) / G_SizeAndWorld.xy;
    float2 worldPos = G_GiWorldRect.xy + vUv * G_GiWorldRect.zw;
    // The grid is anchored to Main.sceneTilePos, which vanilla only moves when the tile
    // layer re-renders (1 frame in 4). Re-sample the history by that shift, otherwise the
    // whole accumulated field jumps by the camera delta on every layer refresh (~15 Hz).
    // With world-16px GI locking enabled, prevPxF lands on an exact integer GI texel,
    // allowing a zero-blur integer Load() instead of bilinear resampling drift.
    float2 anchorShiftUV = G_AnchorDelta.xy / max(G_SizeAndWorld.zw, float2(1.0, 1.0));
    float2 prevUV = (worldPos - G_PrevGiWorldRect.xy) / G_PrevGiWorldRect.zw + anchorShiftUV;
    float2 prevPxF = prevUV * G_SizeAndWorld.xy - float2(0.5, 0.5);
    float2 prevPxRound = round(prevPxF);
    float2 fracErr = abs(prevPxF - prevPxRound);
    float3 prevGi = (max(fracErr.x, fracErr.y) < 0.01)
        ? PrevGiTex.Load(int3(clamp((int2)prevPxRound, int2(0, 0), maxCoord), 0)).rgb
        : PrevGiTex.SampleLevel(LinearSampler, clamp(prevUV, float2(0.002, 0.002), float2(0.998, 0.998)), 0.0).rgb;

    float uTemporalWeight = G_GiParams.w;
    float3 resolved = spatialFiltered;
    if (uTemporalWeight > 0.001 &&
        prevUV.x >= 0.004 && prevUV.x <= 0.996 &&
        prevUV.y >= 0.004 && prevUV.y <= 0.996) {
        // YCoCg 3x3 一阶与二阶矩统计（Variance Clipping），比轴对齐 RGB Box 更稳且不产生色偏闪烁
        float3 y0 = RgbToYCoCg(spatialFiltered);
        float3 y1 = RgbToYCoCg(cN);
        float3 y2 = RgbToYCoCg(cS);
        float3 y3 = RgbToYCoCg(cE);
        float3 y4 = RgbToYCoCg(cW);
        float3 y5 = RgbToYCoCg(cNE);
        float3 y6 = RgbToYCoCg(cNW);
        float3 y7 = RgbToYCoCg(cSE);
        float3 y8 = RgbToYCoCg(cSW);

        min16float3 m1 = (min16float3)(y0 + y1 + y2 + y3 + y4 + y5 + y6 + y7 + y8) * (min16float)(1.0 / 9.0);
        min16float3 m2 = (min16float3)(y0*y0 + y1*y1 + y2*y2 + y3*y3 + y4*y4 + y5*y5 + y6*y6 + y7*y7 + y8*y8) * (min16float)(1.0 / 9.0);
        float3 sigma = sqrt(max(float3(0.0, 0.0, 0.0), m2 - m1 * m1));
        float3 extent = max(float3(0.035, 0.02, 0.02), sigma * 1.85 + abs(m1) * 0.12);

        float3 prevYcc = RgbToYCoCg(prevGi);
        float3 clampedYcc = clamp(prevYcc, m1 - extent, m1 + extent);
        float3 clampedHistory = YCoCgToRgb(clampedYcc);

        // 局部亮度突变自适应权重：未突变区域维持高稳态权重 (~0.80)，突变处平滑加速响应
        float lumDiff = abs(prevYcc.x - y0.x) / max(0.08, max(prevYcc.x, y0.x) + sigma.x * 2.0);
        float adaptiveWeight = clamp(uTemporalWeight * lerp(1.12, 0.65, smoothstep(0.15, 0.85, lumDiff)), 0.0, 0.86);
        resolved = lerp(spatialFiltered, clampedHistory, adaptiveWeight);
    }

    if (ip.x < giW && ip.y < giH) {
        OutResolvedUAV[ip] = float4(resolved, 1.0);
    }
}
