using System;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace RadianceCascadesTML.Gpu;

/// <summary>
/// The analytic sky-dome pass. It is deliberately tiny and completely separate from the GI
/// chain: one dispatch into an RGBA8 target that the main assembly then hands to
/// SpriteBatch (via a FNA3D sys-texture wrapper), so the dome is drawn by vanilla's own
/// sky batch in vanilla's own order - behind the parallax layers, in front of the stars.
///
/// Owner of the device/context is FNA, so this pass never creates or destroys a device and
/// never touches a graphics-pipeline state that SpriteBatch caches.
/// </summary>
public sealed unsafe partial class RadianceRenderer
{
    private const int SkyCbFloats = 32;      // 8 float4, matches SkyDome.hlsl b0
    private const int SkyCbBytes = SkyCbFloats * 4;

    private ID3D11ComputeShader _skyCs;
    private ID3D11Buffer _skyCb;
    private GpuTex _skyTex;
    private readonly float[] _skyF = new float[SkyCbFloats];

    // --- participating-media fog & Tyndall inputs (FogVolume.hlsl + FogComposite.hlsl) ---
    public float RelightFogSigma = 0.18f;
    public float RelightFogKnee = 0.20f;
    public float RelightFogAlbR = 0.78f;
    public float RelightFogAlbG = 0.86f;
    public float RelightFogAlbB = 1.00f;
    public float RelightFogStrength = 0f;
    public float RelightFogDepth = 1f;      // multiplier over the per-layer virtual Z thickness
    public float RelightFogTyndall = 1f;    // directional God Rays + GI volumetric cone multiplier

    public bool FogCompositeActive => RelightFogStrength > 0.0001f && RelightDebug < 0.5f && _fogVolValidThisFrame;

    public IntPtr SkyDomeRes => _skyTex?.Tex.NativePointer ?? IntPtr.Zero;
    public IntPtr SkyDomeSrv => _skyTex?.Srv?.NativePointer ?? IntPtr.Zero;
    public int SkyDomeW => _skyTex?.W ?? 0;
    public int SkyDomeH => _skyTex?.H ?? 0;
    public bool SkyDomeReady => _skyTex != null && _skyCs != null;

    private void EnsureSkyShader()
    {
        if (_skyCs == null)
        {
            _skyCs = CreateCompute("SkyDome.hlsl");
            _skyCb = NewCb(SkyCbBytes, "SkyDomeCb");
        }
    }

    private void EnsureSkyDome(int w, int h)
    {
        EnsureSkyShader();
        if (_skyTex != null && _skyTex.W == w && _skyTex.H == h) return;
        _skyTex?.Dispose();
        _skyTex = GpuTex.Create(_device, "SkyDome", Format.R8G8B8A8_UNorm, w, h, srv: true, uav: true);
    }

    /// <summary>Write the last rendered dome to a PNG (diagnostics / visual regression).</summary>
    public bool DumpSkyDome(string path)
    {
        if (_skyTex == null) return false;
        try
        {
            byte[] rgba = _host.ReadbackRgba8(_skyTex, _skyTex.W, _skyTex.H);
            if (rgba == null || rgba.Length == 0) return false;
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            fixed (byte* p = rgba)
                PngDump.WriteRgbFromRgba(path, p, _skyTex.W, _skyTex.H, _skyTex.W * 4);
            return true;
        }
        catch (Exception e)
        {
            Log.Warn("sky dome dump failed: " + e.Message);
            return false;
        }
    }

    /// <summary>
    /// Render the dome. <paramref name="f"/> is 32 floats (8 float4) laid out exactly like
    /// SkyDome.hlsl's cbuffer. Premultiplied RGBA8 out; the caller blends (One, InvSrcAlpha).
    /// </summary>
    public bool RenderSkyDome(float[] f, int w, int h)
    {
        if (_device == null || _ctx == null) return false;
        if (f == null || f.Length < SkyCbFloats || w <= 0 || h <= 0) return false;
        try
        {
            EnsureSkyDome(w, h);
            if (_skyTex == null) return false;
            Array.Copy(f, _skyF, SkyCbFloats);

            try
            {
                SetShader(_skyCs);
                SetCb(0, _skyCb, _skyF, SkyCbBytes);
                BindPass(null, _skyTex);
                _ctx.Dispatch((uint)((w + 7) / 8), (uint)((h + 7) / 8), 1);
            }
            finally { UnbindAfterPass(); }
            return true;
        }
        catch (Exception e)
        {
            Log.Warn("sky dome pass failed: " + e.Message);
            return false;
        }
    }
}
