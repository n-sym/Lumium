// Workgroup LDS 4-Iteration Terraria Corner-Pinched Block Light (reads precomputed Seed + Decay)
// Uses exact shrinking-halo relaxation inside 16x16 LDS (14x14 -> 12x12 -> 10x10 -> 8x8)
// so workgroup boundaries never freeze at iter 0 and remain 100% translation-invariant.
#include "Common.hlsli"

Texture2D<float4> SeedTex            : register(t0); // rgb = initLight, a = tileAbsorption
Texture2D<float4> DecayTex           : register(t1); // rgb = acrylicTint * beerStep, a = linDrain
RWTexture2D<float4> OutBlockLightUAV : register(u0);

// 1D 16-byte aligned float4 LDS array emits dcl_tgsm_structured g0, 16, 512 -> 1 vector ld_structured.xyz per cell.
groupshared float4 ldsLight[512];

float3 RelaxCell(int src, int lx, int ly, float4 decay)
{
    uint base  = (uint)src << 8;
    uint cIdx  = base | (uint)(ly * 16 + lx);
    uint idxN  = base | (uint)((ly + 1) * 16 + lx);
    uint idxS  = base | (uint)((ly - 1) * 16 + lx);
    uint idxE  = base | (uint)(ly * 16 + (lx + 1));
    uint idxW  = base | (uint)(ly * 16 + (lx - 1));
    uint idxNE = base | (uint)((ly + 1) * 16 + (lx + 1));
    uint idxNW = base | (uint)((ly + 1) * 16 + (lx - 1));
    uint idxSE = base | (uint)((ly - 1) * 16 + (lx + 1));
    uint idxSW = base | (uint)((ly - 1) * 16 + (lx - 1));

    float3 nL  = ldsLight[idxN].xyz;
    float3 sL  = ldsLight[idxS].xyz;
    float3 eL  = ldsLight[idxE].xyz;
    float3 wL  = ldsLight[idxW].xyz;
    float3 neL = ldsLight[idxNE].xyz;
    float3 nwL = ldsLight[idxNW].xyz;
    float3 seL = ldsLight[idxSE].xyz;
    float3 swL = ldsLight[idxSW].xyz;

    float3 cardMax = max(max(nL, sL), max(eL, wL));
    float3 diagMax = max(max(neL, nwL), max(seL, swL));
    float3 cardAvg = (nL + sL + eL + wL) * 0.25;
    float3 diagAvg = (neL + nwL + seL + swL) * 0.25;

    float3 relaxedInflow = lerp(cardMax * 0.72 + diagMax * 0.28, cardAvg * 0.72 + diagAvg * 0.28, 0.35);
    float3 propLight = max(float3(0.0, 0.0, 0.0), relaxedInflow - decay.a) * decay.rgb;
    return max(ldsLight[cIdx].xyz, propLight);
}

[numthreads(8, 8, 1)]
void main(uint3 wgId : SV_GroupID, uint3 lid : SV_GroupThreadID)
{
    int worldW = (int)G_SizeAndWorld.z + 1;
    int worldH = (int)G_SizeAndWorld.w + 1;
    int2 maxTile = int2(worldW - 1, worldH - 1);
    int2 baseTile = (int2)wgId.xy * 8 - int2(4, 4);

    // Precompute output quadrant so we avoid dynamic array indexing (eliminates dcl_indexableTemp).
    int ox = (lid.x < 4) ? 1 : 0;
    int oy = (lid.y < 4) ? 1 : 0;
    int outK = oy * 2 + ox;

    // 1. Collaboratively load 16x16 halo (strided by 8 so each thread owns 4 cells,
    //    and exactly 1 of those 4 cells lies in the final [4..11]x[4..11] output block).
    int lx0 = (int)lid.x,     ly0 = (int)lid.y;
    int lx1 = (int)lid.x + 8, ly1 = (int)lid.y + 8;

    int2 tc0 = clamp(baseTile + int2(lx0, ly0), int2(0, 0), maxTile);
    int2 tc1 = clamp(baseTile + int2(lx1, ly0), int2(0, 0), maxTile);
    int2 tc2 = clamp(baseTile + int2(lx0, ly1), int2(0, 0), maxTile);
    int2 tc3 = clamp(baseTile + int2(lx1, ly1), int2(0, 0), maxTile);

    float4 s0 = SeedTex.Load(int3(tc0, 0));
    float4 s1 = SeedTex.Load(int3(tc1, 0));
    float4 s2 = SeedTex.Load(int3(tc2, 0));
    float4 s3 = SeedTex.Load(int3(tc3, 0));
    ldsLight[ly0 * 16 + lx0] = float4(s0.rgb, 0.0);
    ldsLight[ly0 * 16 + lx1] = float4(s1.rgb, 0.0);
    ldsLight[ly1 * 16 + lx0] = float4(s2.rgb, 0.0);
    ldsLight[ly1 * 16 + lx1] = float4(s3.rgb, 0.0);

    float outAlpha = (outK == 0) ? s0.a : ((outK == 1) ? s1.a : ((outK == 2) ? s2.a : s3.a));

    float4 d0 = DecayTex.Load(int3(tc0, 0));
    float4 d1 = DecayTex.Load(int3(tc1, 0));
    float4 d2 = DecayTex.Load(int3(tc2, 0));
    float4 d3 = DecayTex.Load(int3(tc3, 0));
    GroupMemoryBarrierWithGroupSync();

    // 2. Iterations 0..2: exact shrinking-halo relaxation (14x14 -> 12x12 -> 10x10)
    //    into ping-pong LDS so every [4..11] interior cell sees exact 3-hop neighbors.
    [unroll]
    for (int iter = 0; iter < 3; iter++) {
        int src = iter & 1;
        uint dstBase = (uint)(1 - src) << 8;
        int m = iter + 1;
        int hi = 15 - m;
        if (lx0 >= m && ly0 >= m) ldsLight[dstBase | (uint)(ly0 * 16 + lx0)] = float4(RelaxCell(src, lx0, ly0, d0), 0.0);
        if (lx1 <= hi && ly0 >= m) ldsLight[dstBase | (uint)(ly0 * 16 + lx1)] = float4(RelaxCell(src, lx1, ly0, d1), 0.0);
        if (lx0 >= m && ly1 <= hi) ldsLight[dstBase | (uint)(ly1 * 16 + lx0)] = float4(RelaxCell(src, lx0, ly1, d2), 0.0);
        if (lx1 <= hi && ly1 <= hi) ldsLight[dstBase | (uint)(ly1 * 16 + lx1)] = float4(RelaxCell(src, lx1, ly1, d3), 0.0);
        GroupMemoryBarrierWithGroupSync();
    }

    // 3. Iteration 3: each thread updates its unique [4..11]x[4..11] output cell (100% lane utilization).
    int outLx = (int)lid.x + ox * 8;
    int outLy = (int)lid.y + oy * 8;
    int2 outTc = baseTile + int2(outLx, outLy);
    if (outTc.x >= 0 && outTc.y >= 0 && outTc.x < worldW && outTc.y < worldH) {
        float4 outDecay = (outK == 0) ? d0 : ((outK == 1) ? d1 : ((outK == 2) ? d2 : d3));
        float3 finalL = RelaxCell(1, outLx, outLy, outDecay);
        OutBlockLightUAV[outTc] = float4(finalL, outAlpha);
    }
}
