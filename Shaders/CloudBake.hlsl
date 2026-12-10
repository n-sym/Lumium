// One-time compute pre-bake per cloud sprite texture (`TextureAssets.Cloud[i]`).
// Outputs RGBA8 LUT matching the sprite dimensions:
//   R = upper-left (-58 deg) directional optical transmittance
//   G = top (0 deg) directional optical transmittance
//   B = upper-right (+58 deg) directional optical transmittance
//   A = blurred interior core depth (0 = wispy rim for silver lining, 1 = deep core)

cbuffer BakeCb : register(b0)
{
    float4 BakeParams; // x = texW, y = texH, z = isOvercastTile, w = marchSpanPx
};

Texture2D<float4> SrcCloudTex : register(t0);
RWTexture2D<float4> OutBakeUav : register(u0);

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

float SampleDensity(int2 p, int2 size, bool wrapX)
{
    if (p.y < 0 || p.y >= size.y)
        return 0.0;
    if (wrapX)
    {
        p.x = WrapCoordX(p.x, size.x);
    }
    else if (p.x < 0 || p.x >= size.x)
    {
        return 0.0;
    }

    float4 c = SrcCloudTex.Load(int3(p, 0));
    if (c.a <= 0.002)
        return 0.0;
    float3 straight = saturate(c.rgb / c.a);
    float luma = dot(straight, float3(0.2126, 0.7152, 0.0722));
    return c.a * (0.45 + 0.55 * (1.0 - 0.35 * luma));
}

float MarchTransmittance(float2 origin, float2 dir, int2 size, float spanPx, bool wrapX)
{
    const int STEPS = 12;
    float opticalDepth = 0.0;
    [unroll]
    for (int s = 1; s <= STEPS; s++)
    {
        float u = (float)s / (float)STEPS;
        float dist = pow(u, 1.25) * spanPx;
        int2 sp = (int2)round(origin + dir * dist);
        float w = (1.15 - 0.55 * u) * (1.0 / (float)STEPS);
        opticalDepth += SampleDensity(sp, size, wrapX) * w;
    }
    return exp(-opticalDepth * 2.85);
}

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    int2 size = max(int2(1, 1), (int2)BakeParams.xy);
    int2 ip = (int2)id.xy;
    if (ip.x >= size.x || ip.y >= size.y)
        return;

    float4 c = SrcCloudTex.Load(int3(ip, 0));
    if (c.a <= 0.002)
    {
        OutBakeUav[ip] = float4(1.0, 1.0, 1.0, 0.0);
        return;
    }

    bool wrapX = (BakeParams.z > 0.5);
    float spanPx = max(12.0, BakeParams.w);
    float2 origin = (float2)ip;

    // 3 upper-hemisphere illumination directions in texture space (-Y is up)
    float tLeft  = MarchTransmittance(origin, float2(-0.848, -0.530), size, spanPx, wrapX);
    float tTop   = MarchTransmittance(origin, float2( 0.000, -1.000), size, spanPx, wrapX);
    float tRight = MarchTransmittance(origin, float2( 0.848, -0.530), size, spanPx, wrapX);

    // Interior core depth estimate from 8 neighborhood taps (low at edges -> bright silver lining)
    float ringSum = c.a;
    static const int2 kOff[8] = {
        int2(-2,  0), int2( 2,  0), int2( 0, -2), int2( 0,  2),
        int2(-5, -4), int2( 5, -4), int2(-5,  4), int2( 5,  4)
    };
    [unroll]
    for (int i = 0; i < 8; i++)
    {
        int2 np = ip + kOff[i];
        if (wrapX)
            np.x = WrapCoordX(np.x, size.x);
        float aN = (np.x >= 0 && np.x < size.x && np.y >= 0 && np.y < size.y)
            ? SrcCloudTex.Load(int3(np, 0)).a
            : 0.0;
        ringSum += aN;
    }
    float coreDepth = saturate((ringSum / 9.0 - 0.12) / 0.88);

    OutBakeUav[ip] = float4(tLeft, tTop, tRight, coreDepth);
}
