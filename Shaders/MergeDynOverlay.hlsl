// Fast 16x16-tile sparse overlay pass for static-clean frames: composites the Dynamic capture
// pass (trees, foliage, liquid waterfalls) on top of BaseStaticG0/BaseStaticAlbedo strictly inside
// active 16x16 tiles in Union(prevDynTiles, currDynTiles).

#include "GbufferContract.hlsli"

Texture2D<float4> BaseG0     : register(t0);
Texture2D<float4> BaseAlbedo : register(t1);
Texture2D<float4> GDyn       : register(t2);
Texture2D<float4> Screen     : register(t3);
Texture2D<uint>   DynMaskTex : register(t4);

RWTexture2D<float4> MergedG0     : register(u0);
RWTexture2D<float4> MergedAlbedo : register(u1);

cbuffer StepU : register(b1)
{
    float4 S_Ints;   // x = uMinTx, y = uMinTy, z = 0, w = 0
    float4 S_Floats;
};

cbuffer GiLayersU : register(b3)
{
    float4 L_OffA;
    float4 L_OffB;
    float4 L_OffGA;
    float4 L_OffGB;
    float4 L_Misc;   // rtW, rtH, dynamic layer enabled (1/0), flags
    float4 L_Dyn;    // dynamic: dynCenterInRt.xy, zoom, 0
    float4 L_Dyn2;   // screenW, screenH, dynamic buffer offset xy (gi - dynAnchor)
};

#define COVER_MIN 0.0039

groupshared uint sTileActive;
groupshared float sEmit[256];

[numthreads(16, 16, 1)]
void main(uint3 groupId : SV_GroupID, uint3 gtid : SV_GroupThreadID, uint gtIdx : SV_GroupIndex)
{
    int2 tileCoord = int2((int)S_Ints.x + (int)groupId.x, (int)S_Ints.y + (int)groupId.y);
    if (gtIdx == 0) {
        sTileActive = DynMaskTex.Load(int3(tileCoord, 0));
    }
    GroupMemoryBarrierWithGroupSync();
    if (sTileActive == 0u) {
        return;
    }

    int rtW = (int)L_Misc.x;
    int rtH = (int)L_Misc.y;
    int packedMod4 = (int)round(L_Dyn.w);
    int2 mod4 = int2(packedMod4 & 3, (packedMod4 >> 4) & 3);
    int2 gCoord = tileCoord * 16 + (int2)gtid.xy;
    int2 p = gCoord - mod4;
    bool inBounds = (p.x >= 0 && p.y >= 0 && p.x < rtW && p.y < rtH);

    float4 g = float4(0.0, 0.0, 0.0, 0.0);
    bool needAlb = ((gCoord.x & 3) == 2 && (gCoord.y & 3) == 2);
    int2 ap = gCoord >> 2;
    int albW = (rtW >> 2) + 1;
    int albH = (rtH >> 2) + 1;
    bool albInBounds = (ap.x < albW && ap.y < albH);
    float4 alb = float4(0.0, 0.0, 0.0, 0.0);

    if (inBounds) {
        int2 maxPx = int2(rtW - 1, rtH - 1);
        g = BaseG0.Load(int3(p, 0));
        bool useBaseAlb = needAlb;

        if (L_Misc.z > 0.5) {
            int baseLayer = DecodeG0Layer(g);
            // Foreground Solid / TransSolid / static Liquid sit in front of the Dynamic pass.
            if (CanDynOverlayBase(baseLayer)) {
                int2 dynPx = clamp(p + int2((int)L_Dyn2.z, (int)L_Dyn2.w), int2(0, 0), maxPx);
                float4 gg = GDyn.Load(int3(dynPx, 0));
                if (gg.r > COVER_MIN && (IsBackgroundLayer(baseLayer) || gg.g > 0.002 || gg.a > 0.002)) {
                    gg.b = PackG0DynamicWallBit(gg.b, g.b);
                    g = gg;
                    if (needAlb) {
                        float2 screenCenter = float2(L_Dyn2.x, L_Dyn2.y) * 0.5;
                        float2 spCont = ((float2)dynPx + 0.5 - L_Dyn.xy) * L_Dyn.z + screenCenter;
                        int2 sp = (int2)floor(spCont);
                        int2 maxSp = int2((int)L_Dyn2.x - 1, (int)L_Dyn2.y - 1);
                        alb = Screen.Load(int3(clamp(sp, int2(0, 0), maxSp), 0));
                        useBaseAlb = false;
                    }
                }
            }
        }
        if (useBaseAlb) {
            alb = BaseAlbedo.Load(int3(ap, 0));
        }

        MergedG0[p] = g;
    } else if (needAlb && albInBounds) {
        alb = BaseAlbedo.Load(int3(ap, 0));
    }

    sEmit[gtIdx] = g.a;
    GroupMemoryBarrierWithGroupSync();

    if (needAlb && albInBounds) {
        uint bx = gtid.x & ~3u;
        uint by = gtid.y & ~3u;
        float maxE = 0.0;
        float sumE = 0.0;
        [unroll]
        for (uint dy = 0; dy < 4; dy++) {
            uint row = (by + dy) * 16u + bx;
            [unroll]
            for (uint dx = 0; dx < 4; dx++) {
                float e = sEmit[row + dx];
                maxE = max(maxE, e);
                sumE += e;
            }
        }
        MergedAlbedo[ap] = float4(alb.rgb, min(maxE, sumE * (2.5 / 16.0)));
    }
}
