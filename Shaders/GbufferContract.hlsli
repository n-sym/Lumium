// ============================================================================
// GbufferContract.hlsli — Single Source of Truth for TileG0 & MaterialLut Layout
//
// Orthogonal separation of responsibilities:
//   1. Layer (`gbLayer`, 3-bit 0..7 in TileG0.b bits [6:4])
//      -> Geometric / structural plane only: Z-compositing, volumetric fog depth,
//         block-light mask partition, emitter-core threshold, and weather occlusion.
//   2. Material (`matId`, 0..255 in TileG0.g -> MaterialLut 256x3 RGBA32F)
//      -> Optical behavior only: albedo, roughness, absorption, emitScale,
//         skyOpenness, acrylicTint, CastsShadow (Row2.r), and RimStyle (Row2.g).
//   3. Overlay RTs (`EntityTex`, `BgWeatherTex`, `WeatherTex`)
//      -> Moving entities & translucent particles stay out of TileG0 so they never
//         pollute static GI caches or single-surface albedo compositing.
// ============================================================================

#ifndef RC_GBUFFER_CONTRACT_HLSLI
#define RC_GBUFFER_CONTRACT_HLSLI

// TileG0.b 8-bit bitfield: [7] hasWall | [6:4] gbLayer (0..7) | [3] fullbright | [2:0] shape (0..6)
#define GB_SHAPE_MASK      0x0F
#define GB_SHAPE_FULLBRIGHT 0x08
#define GB_LAYER_MASK      0x70
#define GB_LAYER_SHIFT     4
#define GB_WALL_BIT        0x80
#define GB_LOW7_MASK       0x7F
#define GB_LAYER_MAX       7

// 3-bit structural geometry layers (must match PbrMaterialRegistry.SurfaceLayer)
#define GBLAYER_SKY        0   // Uncovered air / parallax sky / cavern background
#define GBLAYER_WALL       1   // Background walls (SkyOpenness in MaterialLut Row 1 .g)
#define GBLAYER_NONSOLID   2   // All non-solid foreground (furniture, torches, trees, canopies, flora)
#define GBLAYER_SOLID      3   // Opaque solid blocks, slopes, half-blocks
#define GBLAYER_LIQUID     4   // Water, lava, honey, shimmer, and liquid waterfalls
#define GBLAYER_TRANSSOLID 5   // Light-passing solid blocks (glass, clouds, ice, slime, honey blocks)
#define GBLAYER_ACTUATED   6   // Actuated / inactive solid blocks (non-light-blocking solid plane)
#define GBLAYER_RESERVED7  7   // Free structural slot

// MaterialLut (256 x 3 RGBA32F) row layout
#define MATLUT_ROW_PBR      0  // rgb = albedo, a = roughness
#define MATLUT_ROW_OPTICS   1  // r = emitScale, g = skyOpenness (wall), b = acrylicTint, a = absorption
#define MATLUT_ROW_BEHAVIOR 2  // r = castsShadow (0/1), g = rimStyle (0..2), b = reserved, a = reserved

// Rim lighting styles stored in MaterialLut Row 2 .g
#define RIM_STYLE_NONE      0
#define RIM_STYLE_SOLID_PBR 1
#define RIM_STYLE_FOLIAGE   2

void DecodeG0Full(float4 g0, out int layer, out int shape, out int matId, out bool hasWall)
{
    int packed = (int)round(g0.b * 255.0);
    hasWall = (packed & GB_WALL_BIT) != 0;
    layer = clamp((packed & GB_LAYER_MASK) >> GB_LAYER_SHIFT, 0, GB_LAYER_MAX);
    shape = packed & GB_SHAPE_MASK;
    matId = clamp((int)round(g0.g * 255.0), 0, 255);
}

int DecodeG0Layer(float4 g0)
{
    int packed = (int)round(g0.b * 255.0);
    return clamp((packed & GB_LAYER_MASK) >> GB_LAYER_SHIFT, 0, GB_LAYER_MAX);
}

float PackG0WallBit(float bNorm, bool hasWall)
{
    int packed = (int)round(bNorm * 255.0);
    int res = hasWall ? ((packed & GB_LOW7_MASK) | GB_WALL_BIT) : (packed & GB_LOW7_MASK);
    return (float)res / 255.0;
}

float PackG0DynamicWallBit(float dynBNorm, float baseBNorm)
{
    int dynPacked = (int)round(dynBNorm * 255.0);
    int basePacked = (int)round(baseBNorm * 255.0);
    return (float)((dynPacked & GB_LOW7_MASK) | (basePacked & GB_WALL_BIT)) / 255.0;
}

// ---- Pure Layer Predicates -------------------------------------------------
bool CanDynOverlayBase(int baseLayer)
{
    return (baseLayer == GBLAYER_SKY)
        || (baseLayer == GBLAYER_WALL)
        || (baseLayer == GBLAYER_NONSOLID);
}

bool IsBackgroundLayer(int layer)
{
    return (layer == GBLAYER_SKY) || (layer == GBLAYER_WALL);
}

bool IsSolidPlaneLayer(int layer)
{
    return (layer == GBLAYER_SOLID) || (layer == GBLAYER_TRANSSOLID);
}

bool UsesSolidDeepLighting(int layer)
{
    return (layer == GBLAYER_SOLID);
}

// Continuous full-cell plane emitters (walls, opaque/translucent/actuated solid blocks, liquids).
// Excludes non-solid point/sprite emitters (torches, candles, lanterns, flames) in GBLAYER_NONSOLID.
bool IsPlaneEmitterLayer(int layer)
{
    return IsBackgroundLayer(layer) || UsesSolidDeepLighting(layer)
        || (layer == GBLAYER_LIQUID) || (layer == GBLAYER_TRANSSOLID)
        || (layer == GBLAYER_ACTUATED);
}

// Translucent solid emitters (e.g. Gemspark blocks), whether active (GBLAYER_TRANSSOLID) or
// actuated (GBLAYER_ACTUATED with a non-shadow-casting material in MaterialLut).
bool IsTransSolidEmitter(int layer, bool castsShadow)
{
    return (layer == GBLAYER_TRANSSOLID) || ((layer == GBLAYER_ACTUATED) && !castsShadow);
}

bool HasLowEmitterCoreThreshold(int layer)
{
    return (layer == GBLAYER_SOLID) || (layer == GBLAYER_LIQUID);
}

bool OccludesBgWeather(int layer)
{
    // Actuated blocks are solid geometry for weather occlusion, but intentionally not part of
    // IsSolidPlaneLayer / UsesSolidDeepLighting: they pass plane light and must not deep-darken.
    return IsSolidPlaneLayer(layer) || (layer == GBLAYER_ACTUATED);
}

float LayerFogDepth(int layer, float bgDepth)
{
    if (layer == GBLAYER_SKY)    return bgDepth;
    if (layer == GBLAYER_WALL)   return 1.05;
    if (layer == GBLAYER_LIQUID) return 0.60;
    return 0.25;
}

// ---- Material Behavior Queries (Row 2 of MaterialLut) ----------------------
bool LoadMatCastsShadow(Texture2D<float4> matLut, int matId)
{
    return matLut.Load(int3(matId, MATLUT_ROW_BEHAVIOR, 0)).r > 0.5;
}

int LoadMatRimStyle(Texture2D<float4> matLut, int matId)
{
    return (int)round(matLut.Load(int3(matId, MATLUT_ROW_BEHAVIOR, 0)).g);
}

#endif
