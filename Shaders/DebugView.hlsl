// ============================================================================
// Debug view blit: resamples one D3D11 intermediate texture (a DXBC cs_5_0 SRV) into the
// screen-sized shared RT (which FNA then draws fullscreen). Used by the F9 debug cycle so the
// individual GI products (cascade0 / scatter mips / SDF / BlockLight / world data
// / material albedo / emitters) can be inspected in game without recompiling.
// ============================================================================

Texture2D<float4> Src : register(t0);
SamplerState LinearSampler : register(s0);
RWTexture2D<float4> Dst : register(u0);

cbuffer DebugViewU : register(b0)
{
    float2 R_DstSize;
    float R_Fmt;   // 0 = HDR float (tonemap+gamma), 1 = LDR byte as-is, 2 = alpha
    float R_Gain;
};

float3 acesToneMap(float3 x)
{
    return clamp((x * (2.51 * x + 0.03)) / (x * (2.43 * x + 0.59) + 0.14),
        float3(0.0, 0.0, 0.0), float3(1.0, 1.0, 1.0));
}

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)R_DstSize.x || id.y >= (uint)R_DstSize.y) return;

    float2 uv = (float2(id.xy) + float2(0.5, 0.5)) / R_DstSize;
    // Grid-space textures are y-up (row 0 = world BOTTOM, see TileFeed/TileBatch),
    // while the destination row 0 is the TOP of the thumbnail -> flip V or the
    // picture is upside down.
    uv.y = 1.0 - uv.y;
    float4 c = Src.SampleLevel(LinearSampler, uv, 0.0) * R_Gain;

    float3 o;
    if (R_Fmt < 0.5) {
        o = pow(acesToneMap(max(c.rgb, float3(0.0, 0.0, 0.0))), float3(1.0 / 2.2, 1.0 / 2.2, 1.0 / 2.2));
    } else if (R_Fmt < 1.5) {
        o = pow(saturate(c.rgb), float3(1.0 / 2.2, 1.0 / 2.2, 1.0 / 2.2));
    } else {
        o = c.a.xxx;
    }
    Dst[id.xy] = float4(saturate(o), 1.0);
}
