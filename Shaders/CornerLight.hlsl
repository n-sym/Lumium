// ============================================================================
// Dual-grid corner light LUT  (t0 BlockLight -> u0 corners, (tilesX+2) x (tilesY+2))
//
// Relight.hlsl used to call evalDualCornerLight() four times per SCREEN PIXEL, and each
// call does 4 BlockLightTex.Load + 4 BeerLambertTransmittance (exp) - i.e. 16 loads and
// 16 exps per pixel. A 16x16 tile holds 256 pixels that all evaluate the SAME four
// corners, so the same ~1024 loads + 1024 exps were repeated for every tile on screen.
//
// The corner value is a pure function of the corner's integer coordinate (`cornerId`),
// which is exactly why the dual grid is C0 continuous across tile borders. So it can be
// evaluated once per corner (tilesX+2)*(tilesY+2) ~= 31k values and Read by Relight.
//
// This is a value-for-value move, not an approximation: Relight still interpolates the
// same four corner colours with the same weights, it just no longer recomputes them.
// ============================================================================
#include "Common.hlsli"

Texture2D<float4> BlockLightTex : register(t0); // tile-grid smoothed light (grid space, y-up)
Texture2D<float>  WaterTileTex  : register(t1); // 1.0 if tile contains caustic liquid (Water/Shimmer)
RWTexture2D<float4> OutCornerUAV : register(u0);

// Same corner-light math as evalDualCornerLight() in Relight.hlsl (four Beer-Lambert-weighted
// BlockLight taps + the same diagonal corner pinch), BUT this copy additionally ORs the four
// WaterTileTex taps into `outWaterNear` and writes it to the LUT alpha. Relight consumes that
// alpha as `tileNearWater` to gate its seabed-caustic scan; the RGB result is value-identical.
float3 evalDualCornerLight(int2 cornerId, int2 maxTile, out float outWaterNear)
{
    int2 t00 = clamp(cornerId + int2(-1, -1), int2(0, 0), maxTile);
    int2 t10 = clamp(cornerId + int2( 0, -1), int2(0, 0), maxTile);
    int2 t01 = clamp(cornerId + int2(-1,  0), int2(0, 0), maxTile);
    int2 t11 = clamp(cornerId + int2( 0,  0), int2(0, 0), maxTile);

    outWaterNear = max(
        max(WaterTileTex.Load(int3(t00, 0)), WaterTileTex.Load(int3(t10, 0))),
        max(WaterTileTex.Load(int3(t01, 0)), WaterTileTex.Load(int3(t11, 0))));

    float4 s00 = BlockLightTex.Load(int3(t00, 0));
    float4 s10 = BlockLightTex.Load(int3(t10, 0));
    float4 s01 = BlockLightTex.Load(int3(t01, 0));
    float4 s11 = BlockLightTex.Load(int3(t11, 0));

    float w00 = BeerLambertTransmittance(s00.a, 0.52);
    float w10 = BeerLambertTransmittance(s10.a, 0.52);
    float w01 = BeerLambertTransmittance(s01.a, 0.52);
    float w11 = BeerLambertTransmittance(s11.a, 0.52);
    float wSum = max(w00 + w10 + w01 + w11, 1e-4);
    float3 avgLight = (s00.rgb * w00 + s10.rgb * w10 + s01.rgb * w01 + s11.rgb * w11) / wSum;

    float occ00 = saturate((s00.a - SIGMA_SOLID_CORNER_MIN) * 2.0);
    float occ10 = saturate((s10.a - SIGMA_SOLID_CORNER_MIN) * 2.0);
    float occ01 = saturate((s01.a - SIGMA_SOLID_CORNER_MIN) * 2.0);
    float occ11 = saturate((s11.a - SIGMA_SOLID_CORNER_MIN) * 2.0);
    float pinchDiag1 = min(occ00, occ11) * (1.0 - 0.5 * (occ10 + occ01));
    float pinchDiag2 = min(occ10, occ01) * (1.0 - 0.5 * (occ00 + occ11));
    float cornerPinch = 1.0 - 0.22 * max(pinchDiag1, pinchDiag2);

    return avgLight * cornerPinch;
}

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    int2 maxTile = int2((int)G_SizeAndWorld.z, (int)G_SizeAndWorld.w);
    int2 c = (int2)id.xy;
    // BlockLightTex is (tilesX+1) x (tilesY+1); corners span (tilesX+2) x (tilesY+2).
    if (c.x > maxTile.x + 1 || c.y > maxTile.y + 1) return;
    float waterNear;
    float3 light = evalDualCornerLight(c, maxTile, waterNear);
    OutCornerUAV[c] = float4(light, waterNear);
}
