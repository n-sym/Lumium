// Rasterises one captured world layer into its companion deferred G-buffer.
// Vertex = (layer-RT pixel xy, atlas uv, [materialId, shape|layer<<4, emit, pad])
// The positions and uvs are vanilla's own batcher output (origin, scale, rotation and flip
// already applied) pulled back into the layer RT's pixels, so the vertex shader only maps
// pixels to clip space - nothing here may rotate or rescale the sprite.

Texture2D<float4> AtlasTex   : register(t0);
Texture2D<float>  EmitMaskTex : register(t1); // 1x1 white (1.0) or per-tile R8_UNorm sub-tile emission mask
SamplerState PointClamp      : register(s0);
SamplerState LinearClamp     : register(s1);

cbuffer TargetU : register(b0)
{
    float2 TargetSize;   // layer RT size in pixels
    float NoAlphaTest;   // diagnostic: >0.5 writes full coverage, showing pure geometry
    float IsDynamic;     // TargetU.w layer mode: 0 = normal layer G-buffer (coverage / material /
                         // emit), 2 = Entity layer (R = coverage, G = emit). Value 1 is not written
                         // by either LayerGbuffer.RenderLayer or RenderLayerBand.
};

struct VsIn
{
    float2 Pos   : POSITION;
    float2 Uv    : TEXCOORD0;
    float4 Props : TEXCOORD1;   // x = material id, y = (shape & 0x0F) | ((layer+1) << 4),
                                // z = emissive strength 0..1,
                                // w = mode (0 = tile quad, 1 = radial light, >1 = rounded-box plateau p = w - 1)
};

struct VsOut
{
    float4 Pos   : SV_Position;
    float2 Uv    : TEXCOORD0;
    float4 Props : TEXCOORD1;
};

VsOut VSMain(VsIn input)
{
    VsOut o;
    float2 ndc = input.Pos / max(TargetSize, float2(1.0, 1.0)) * 2.0 - 1.0;
    ndc.y = -ndc.y;                      // screen space y down -> clip space y up
    o.Pos = float4(ndc, 0.0, 1.0);
    o.Uv = input.Uv;
    o.Props = input.Props;
    return o;
}

// LayerG0 layout:  r = coverage, g = materialId/255, b = (shape|layer<<4)/255,
//                  a = emissive strength
// The alpha test is what makes the companion buffer pixel-identical to the vanilla RT:
// slopes (8 stacked 2px slices), half bricks, platform ledges and hollow sprite pixels
// all come from the texture's own alpha instead of a CPU-side shape guess.
float4 PSMain(VsOut input) : SV_Target
{
    // Tile-snapped dynamic light mode (Props.w > 3.5): strictly energy-conserving (L1, 2D flux = 1.0)
    // 4-tap hardware-bilinear Quadratic B-Spline (B2, C1 smooth, +/-1.5 tile support) reconstruction
    // of integer Lighting.AddLight(int, int, ...) calls from TileDynLightTex (bound on t0).
    // Eliminates the 1x1 egg-crate polka-dot grid without needing any extra vanilla hooks.
    if (input.Props.w > 3.5)
    {
        float2 invDim = input.Props.xy;
        float2 u = input.Uv - 0.5;
        float2 k0 = floor(u + 0.5);
        float2 f = u - k0;

        float2 wm = 0.5 * (0.5 - f) * (0.5 - f);
        float2 w0 = 0.75 - f * f;
        float2 wp = 0.5 * (0.5 + f) * (0.5 + f);

        float2 wL = wm + 0.5 * w0;
        float2 wR = 1.0 - wL;

        float2 pL = (k0 + 0.5 - wm / wL) * invDim;
        float2 pR = (k0 + 0.5 + wp / wR) * invDim;

        float4 s =
            AtlasTex.SampleLevel(LinearClamp, float2(pL.x, pL.y), 0.0) * (wL.x * wL.y) +
            AtlasTex.SampleLevel(LinearClamp, float2(pR.x, pL.y), 0.0) * (wR.x * wL.y) +
            AtlasTex.SampleLevel(LinearClamp, float2(pL.x, pR.y), 0.0) * (wL.x * wR.y) +
            AtlasTex.SampleLevel(LinearClamp, float2(pR.x, pR.y), 0.0) * (wR.x * wR.y);
        if (s.a <= 1e-4) discard;
        return s;
    }

    // DynamicLightRT mode (Props.w > 0.5): procedural C1 falloff for deferred AddLight quads.
    // Props.w == 1.0 -> pure radial point light (p = 0.0).
    // Props.w >  1.0 -> rounded-box plateau with flat inner region |uv| <= p (p = Props.w - 1.0),
    //                   so contiguous area emitters (lava, shimmer, glowing blocks/walls) merge
    //                   seamlessly at k = 1.0 under BlendOperation.Max while keeping C1 edge spill.
    if (input.Props.w > 0.5)
    {
        float p = clamp(input.Props.w - 1.0, 0.0, 0.90);
        float2 q = max(abs(input.Uv) - p, 0.0) / max(1.0 - p, 1e-4);
        float rSq = dot(q, q);
        if (rSq >= 1.0) discard;
        float k = 1.0 - rSq;
        k *= k;
        return float4(input.Props.xyz * k, k);
    }

    // World additive emission overlay (Props.w < -2.5):
    // Rendered with ColorWriteEnable.Alpha + BlendOperation.Add so translucent/additive light
    // overlays (flames, glowmasks, radial bloom halos) accumulate emission into existing surface
    // pixels without fabricating coverage or overwriting material/layer behind them.
    if (input.Props.w < -2.5)
    {
        float cov = AtlasTex.SampleLevel(PointClamp, input.Uv, 0.0).a;
        if (cov < (1.0 / 255.0)) discard;
        float emit = input.Props.z * cov;
        if (emit > 0.004)
        {
            emit *= EmitMaskTex.SampleLevel(PointClamp, input.Uv, 0.0);
        }
        return float4(0.0, 0.0, 0.0, emit);
    }

    // Additive entity glow (Props.w < -1.5): the sprite was drawn with destination-blend One,
    // so its RGB is already the emitted light. Return it directly (no alpha test) and let the
    // G-buffer pass use BlendOperation.Max so overlapping glows keep their peak, not their sum.
    // Must run BEFORE the coverage discard: additive glows commonly have A == 0.
    if (input.Props.w < -1.5)
    {
        float4 tex = AtlasTex.SampleLevel(PointClamp, input.Uv, 0.0);
        float lum = max(tex.r, max(tex.g, tex.b));
        float str = lum * input.Props.z;
        if (str < 0.08) discard;
        return float4(saturate(str * 2.2), saturate(str * 1.4), 0.0, 0.0);
    }

    float cov = AtlasTex.SampleLevel(PointClamp, input.Uv, 0.0).a;
    // Diagnostic (LayerGbuffer.NoAlphaTest): report pure geometry instead of the alpha-tested
    // surface. It is the only way to tell "the captured quads are wrong" from "the quads are
    // right and the atlas sampling is wrong" - both look identical in a coverage comparison.
    if (NoAlphaTest > 0.5) cov = 1.0;
    if (cov < (1.0 / 255.0)) discard;
    if (input.Props.w < -0.5) return float4(0.0, 0.0, 0.0, 1.0);
    if (IsDynamic > 1.5) return float4(cov, input.Props.z, 0.0, 0.0);
    float emit = input.Props.z * cov;
    if (emit > 0.004)
    {
        emit *= EmitMaskTex.SampleLevel(PointClamp, input.Uv, 0.0);
    }
    return float4(cov, input.Props.x / 255.0, input.Props.y / 255.0, emit);
}
