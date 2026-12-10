// Stage 0 of the deferred pipeline: re-align the world layers plus the per-frame dynamic
// layer onto the current frame's origin, and emit the merged G-buffer the GI consumes.
//
// Paint order matches vanilla: Wall -> Tile2 -> Dynamic -> Tile -> Water.
//
// COVERAGE comes from the companion G-buffers ONLY. It used to fall back to vanilla's
// layer RT alpha whenever a companion buffer had nothing, which was the right call while
// the CPU capture was losing half the solid tiles. It is not any more: measured against
// the same frame, the companion buffers match the vanilla RTs at IoU 1.000 (walls), 0.97
// (solid tiles) and equal area (non-solid, liquids). Keeping the fallback meant that
// whenever the vanilla RT copies came back empty - which happened on exactly one frame in
// four, the world-re-render frame - the merged G-buffer lost ~40% of its coverage and the
// composite went dark. A whole class of visible flicker, produced by a redundant input.
//
// The vanilla RTs are still sampled, for ALBEDO only. A neutral grey stands in when a
// covered surface has no albedo; that only feeds the SDF's bounce colour.

#include "GbufferContract.hlsli"

Texture2D<float4> GWall   : register(t0);
Texture2D<float4> GTile2  : register(t1);
Texture2D<float4> GTile   : register(t2);
Texture2D<float4> GWater  : register(t3);
Texture2D<float4> GDyn    : register(t4);
Texture2D<float4> AWall   : register(t5);
Texture2D<float4> ATile2  : register(t6);
Texture2D<float4> ATile   : register(t7);
Texture2D<float4> AWater  : register(t8);
Texture2D<float4> Screen  : register(t9);   // captured unlit world image (dynamic albedo)
Texture2D<float4> MaterialLut : register(t10); // 256x2: row 1 .g = wall SkyOpenness

RWTexture2D<float4> MergedG0           : register(u0);
RWTexture2D<float4> MergedAlbedo       : register(u1);
RWTexture2D<float4> MergedStaticG0     : register(u2);
RWTexture2D<float4> MergedStaticAlbedo : register(u3);

cbuffer GiLayersU : register(b3)
{
    // Integral values are declared as float and truncated here: the constant buffer is
    // written from a float[] whose bytes are copied verbatim, so an "int4" field would
    // read the float bit pattern (3 -> 0x40400000 = 1078525952) and clamp every lookup
    // to the last texel of the layer. That is not a harmless type quibble; it produced
    // full-height constant-colour bands in both MergedG0 and MergedAlbedo.
    float4 L_OffA;   // vanilla RT offsets:        wall.xy, tile2.xy
    float4 L_OffB;   // vanilla RT offsets:        tile.xy, water.xy
    float4 L_OffGA;  // companion buffer offsets:  wall.xy, tile2.xy
    float4 L_OffGB;  // companion buffer offsets:  tile.xy, water.xy
    float4 L_Misc;   // rtW, rtH, dynamic layer enabled (1/0), flags
    float4 L_Dyn;    // dynamic: dynCenterInRt.xy (L_Dyn.xy), zoom (L_Dyn.z), packed world-4px anchor phase (L_Dyn.w)
    float4 L_Dyn2;   // screenW, screenH, dynamic buffer offset xy (gi - dynAnchor)
};

// Four placement offsets, and they are genuinely different:
//  * a companion buffer is placed by the anchor that was live when IT was rasterised
//    (recorded at capture time). It must not be moved by the anchor live at merge time:
//    the buffer is static between world re-renders while the camera keeps moving, so a
//    per-frame anchor would slide a static image every frame (fine vertical comb);
//  * a vanilla layer RT is placed by its own sceneXxxPos, which the game assigns right
//    after each Render* call inside the renderNow block - four separate assignments with a
//    full Draw() between them, so they differ by the camera motion in between.

// 1/255: our capture discards texels below this, so it is the smallest honest coverage.
#define COVER_MIN 0.0039
#define NEUTRAL_ALBEDO float4(0.5, 0.5, 0.5, 1.0)

// Semantic material ids (must match PbrMaterialRegistry.MatId).
// Grouped by family: 00 air | 01-09 terrain | 10-16 vegetation | 17-20 minerals |
// 21-26 construction | 27-28 light | 29-31 soft | 32-35 liquids | 36-41 walls | 42 fallback.
#define MAT_STONE      8.0
#define MAT_PLANT     14.0
#define MAT_WATER     32.0
#define MAT_WALL      36.0

// Walls with SkyOpenness <= 0.005 set the opaque hasWall sky-occlusion bit (0x80).
// Transparent walls (WallGlass default 0.88, stained glass, or user-configured walls)
// stay open so JfaLdsTailSdf can apply their exact per-material SkyOpenness factor.
bool IsOpaqueBackgroundWall(float4 gw)
{
    if (gw.r <= COVER_MIN) {
        return false;
    }
    int wallMatId = clamp((int)round(gw.g * 255.0), 0, 255);
    float skyOpen = MaterialLut.Load(int3(wallMatId, 1, 0)).g;
    return (skyOpen <= 0.005);
}

groupshared float sEmit[64];
groupshared float sStaticEmit[64];

[numthreads(8, 8, 1)]
void main(uint3 gid : SV_DispatchThreadID, uint3 gtid : SV_GroupThreadID, uint gtIdx : SV_GroupIndex)
{
    int rtW = (int)L_Misc.x;
    int rtH = (int)L_Misc.y;
    int packedMod4 = (int)round(L_Dyn.w);
    int2 mod4 = int2(packedMod4 & 3, (packedMod4 >> 4) & 3);
    int2 p = (int2)gid.xy - mod4;
    bool inBounds = (p.x >= 0 && p.y >= 0 && p.x < rtW && p.y < rtH);
    bool writeStatic = (L_Misc.w > 0.5);
    bool needAlb = ((gid.x & 3) == 2 && (gid.y & 3) == 2);
    int2 ap = (int2)gid.xy >> 2;
    int albW = (rtW >> 2) + 1;
    int albH = (rtH >> 2) + 1;

    float4 g = float4(0.0, 0.0, 0.0, 0.0);
    float4 staticG = float4(0.0, 0.0, 0.0, 0.0);
    float4 alb = float4(0.0, 0.0, 0.0, 0.0);
    float4 staticAlb = float4(0.0, 0.0, 0.0, 0.0);

    if (inBounds) {
        int2 maxPx = int2(rtW - 1, rtH - 1);
        bool done = false;

        // Paint order for physical occlusion: solid foreground tiles (GTile) take priority over
        // translucent water/waterfall overlays (GWater) so a waterfall running over a wood roof or
        // stone wall never replaces solid absorption (1.10+) with water absorption (0.13).
        // Empty halves of slopes/half-blocks have GTile.r == 0, so water still fills them cleanly.
        // --- 1. solid tiles (Solid / TransSolid)
        {
            float4 gg = GTile.Load(int3(clamp(p + (int2)L_OffGB.xy, int2(0, 0), maxPx), 0));
            if (gg.r > COVER_MIN) {
                float4 gw = GWall.Load(int3(clamp(p + (int2)L_OffGA.xy, int2(0, 0), maxPx), 0));
                if (IsOpaqueBackgroundWall(gw)) {
                    gg.b = PackG0WallBit(gg.b, true);
                }
                g = gg;
                staticG = gg;
                if (needAlb) {
                    alb = ATile.Load(int3(clamp(p + (int2)L_OffB.xy, int2(0, 0), maxPx), 0));
                    if (alb.a <= 0.004 && max(alb.r, max(alb.g, alb.b)) <= 0.004) alb = NEUTRAL_ALBEDO;
                    staticAlb = alb;
                }
                done = true;
            }
        }

        // --- 2. liquids (Liquid)
        if (!done) {
            float4 gg = GWater.Load(int3(clamp(p + (int2)L_OffGB.zw, int2(0, 0), maxPx), 0));
            if (gg.r > COVER_MIN) {
                float4 gw = GWall.Load(int3(clamp(p + (int2)L_OffGA.xy, int2(0, 0), maxPx), 0));
                if (IsOpaqueBackgroundWall(gw)) {
                    gg.b = PackG0WallBit(gg.b, true);
                }
                g = gg;
                staticG = gg;
                if (needAlb) {
                    alb = AWater.Load(int3(clamp(p + (int2)L_OffB.zw, int2(0, 0), maxPx), 0));
                    if (alb.a <= 0.004) alb = NEUTRAL_ALBEDO;
                    staticAlb = alb;
                }
                done = true;
            }
        }

        // --- 3. moving-camera fast path when Dynamic covers (!writeStatic): skips Tile2 + AWall
        // Non-absorbing, non-emitting Dynamic air sprites (if any unresolved draw leaks in) fall
        // through so underlying Tile2 emitters/foliage are never overwritten by Air.
        bool dynWasAir = false;
        if (!done && !writeStatic && L_Misc.z > 0.5) {
            int2 dynPx = clamp(p + int2((int)L_Dyn2.z, (int)L_Dyn2.w), int2(0, 0), maxPx);
            float4 gd = GDyn.Load(int3(dynPx, 0));
            if (gd.r > COVER_MIN) {
                if (gd.g > 0.002 || gd.a > 0.002) {
                    float4 gw = GWall.Load(int3(clamp(p + (int2)L_OffGA.xy, int2(0, 0), maxPx), 0));
                    if (IsOpaqueBackgroundWall(gw)) {
                        gd.b = PackG0WallBit(gd.b, true);
                    }
                    g = gd;
                    if (needAlb) {
                        float2 screenCenter = float2(L_Dyn2.x, L_Dyn2.y) * 0.5;
                        float2 spCont = ((float2)dynPx + 0.5 - L_Dyn.xy) * L_Dyn.z + screenCenter;
                        int2 sp = (int2)floor(spCont);
                        int2 maxSp = int2((int)L_Dyn2.x - 1, (int)L_Dyn2.y - 1);
                        alb = Screen.Load(int3(clamp(sp, int2(0, 0), maxSp), 0));
                    }
                    done = true;
                } else {
                    dynWasAir = true;
                }
            }
        }

        if (!done) {
            // --- 4. background wall coverage (needed for hasWall bit on Tile2/Dynamic even when occluded)
            float4 gWall = GWall.Load(int3(clamp(p + (int2)L_OffGA.xy, int2(0, 0), maxPx), 0));
            bool hasAnyWall = (gWall.r > COVER_MIN);
            bool hasWall = IsOpaqueBackgroundWall(gWall);

            // --- 5. non solid tiles (NonSolid)
            float4 gTile2 = GTile2.Load(int3(clamp(p + (int2)L_OffGA.zw, int2(0, 0), maxPx), 0));
            if (gTile2.r > COVER_MIN) {
                g = gTile2;
                if (needAlb) {
                    alb = ATile2.Load(int3(clamp(p + (int2)L_OffA.zw, int2(0, 0), maxPx), 0));
                    if (alb.a <= 0.004 && max(alb.r, max(alb.g, alb.b)) <= 0.004) alb = NEUTRAL_ALBEDO;
                }
            } else if (hasAnyWall) {
                g = gWall;
                if (needAlb) {
                    alb = AWall.Load(int3(clamp(p + (int2)L_OffA.xy, int2(0, 0), maxPx), 0));
                    if (alb.a <= 0.004 && max(alb.r, max(alb.g, alb.b)) <= 0.004) alb = NEUTRAL_ALBEDO;
                }
            }

            if (hasWall) {
                g.b = PackG0WallBit(g.b, true);
            }

            staticG = g;
            staticAlb = alb;

            // --- per-frame dynamic capture pass (trees/foliage/waterfalls). Only visible where neither Tile nor Water covers.
            if ((writeStatic || dynWasAir) && L_Misc.z > 0.5) {
                int2 dynPx = clamp(p + int2((int)L_Dyn2.z, (int)L_Dyn2.w), int2(0, 0), maxPx);
                float4 gg = GDyn.Load(int3(dynPx, 0));
                if (gg.r > COVER_MIN && (gTile2.r <= COVER_MIN || gg.g > 0.002 || gg.a > 0.002)) {
                    if (hasWall) {
                        gg.b = PackG0WallBit(gg.b, true);
                    }
                    g = gg;
                    if (needAlb) {
                        float2 screenCenter = float2(L_Dyn2.x, L_Dyn2.y) * 0.5;
                        float2 spCont = ((float2)dynPx + 0.5 - L_Dyn.xy) * L_Dyn.z + screenCenter;
                        int2 sp = (int2)floor(spCont);
                        int2 maxSp = int2((int)L_Dyn2.x - 1, (int)L_Dyn2.y - 1);
                        alb = Screen.Load(int3(clamp(sp, int2(0, 0), maxSp), 0));
                    }
                }
            }
        }

        MergedG0[p] = g;
        if (writeStatic) {
            MergedStaticG0[p] = staticG;
        }
    }

    // 4x4 sub-tile emission reduction packed into MergedAlbedo.a (zero extra textures/UAVs).
    // Captures even 1-2px glowing rims/veins that point sampling misses at Precision <= 4.
    sEmit[gtIdx] = g.a;
    if (writeStatic) {
        sStaticEmit[gtIdx] = staticG.a;
    }
    GroupMemoryBarrierWithGroupSync();

    if (needAlb && ap.x < albW && ap.y < albH) {
        uint bx = gtid.x & ~3u;
        uint by = gtid.y & ~3u;

        float maxE = 0.0;
        float sumE = 0.0;
        [unroll]
        for (uint dy = 0; dy < 4; dy++) {
            uint row = (by + dy) * 8u + bx;
            [unroll]
            for (uint dx = 0; dx < 4; dx++) {
                float e = sEmit[row + dx];
                maxE = max(maxE, e);
                sumE += e;
            }
        }
        // Continuous 16-pixel sub-tile reduction: preserves 2px grass strips (~8/16 px -> 1.0*maxE)
        // and thin veins while suppressing isolated 1px dim root specks.
        float subEmit = min(maxE, sumE * (2.5 / 16.0));
        MergedAlbedo[ap] = float4(alb.rgb, subEmit);

        if (writeStatic) {
            float sMaxE = 0.0;
            float sSumE = 0.0;
            [unroll]
            for (uint dy = 0; dy < 4; dy++) {
                uint row = (by + dy) * 8u + bx;
                [unroll]
                for (uint dx = 0; dx < 4; dx++) {
                    float e = sStaticEmit[row + dx];
                    sMaxE = max(sMaxE, e);
                    sSumE += e;
                }
            }
            float sSubEmit = min(sMaxE, sSumE * (2.5 / 16.0));
            MergedStaticAlbedo[ap] = float4(staticAlb.rgb, sSubEmit);
        }
    }
}
