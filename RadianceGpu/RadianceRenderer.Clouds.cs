using System;
using System.Collections.Generic;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace RadianceCascadesTML.Gpu;

/// <summary>
/// Pre-baked directional self-shadowing + zero-loop runtime Reshade pass for vanilla & modded
/// Terraria cloud sprites (<c>TextureAssets.Cloud</c>).
///
/// Each distinct cloud texture is baked once via <c>CloudBake.hlsl</c> into a matching RGBA8 LUT
/// holding 3 upper-hemisphere optical transmittance lobes (-58 deg, 0 deg, +58 deg) and interior
/// core depth. On frames where <c>DrawSurfaceBG</c> actually redraws, active visible clouds are
/// shaded into one packed <c>CloudAtlas</c> UAV and drawn back by vanilla in exact 3-layer mountain
/// depth order without touching SpriteBatch state.
/// </summary>
public sealed unsafe partial class RadianceRenderer
{
    private const int CloudFrameCbFloats = 32; // 8 float4, CloudReshade.hlsl b0
    private const int CloudFrameCbBytes = CloudFrameCbFloats * 4;
    private const int CloudInstCbFloats = 12;  // 3 float4, CloudReshade.hlsl b1
    private const int CloudInstCbBytes = CloudInstCbFloats * 4;
    private const int CloudBakeCbFloats = 4;   // 1 float4, CloudBake.hlsl b0
    private const int CloudBakeCbBytes = CloudBakeCbFloats * 4;
    private const int MaxBakedCloudEntries = 256;

    private sealed class BakedCloudEntry : IDisposable
    {
        public IntPtr NativePtr;
        public int W, H;
        public ID3D11ShaderResourceView SrcSrv;
        public GpuTex BakedLut;

        public void Dispose()
        {
            BakedLut?.Dispose();
            BakedLut = null;
            SrcSrv?.Dispose();
            SrcSrv = null;
        }
    }

    private ID3D11ComputeShader _cloudBakeCs;
    private ID3D11ComputeShader _cloudReshadeCs;
    private ID3D11Buffer _cloudBakeCb;
    private ID3D11Buffer _cloudFrameCb;
    private ID3D11Buffer _cloudInstCb;
    private GpuTex _cloudAtlasTex;

    private readonly Dictionary<IntPtr, BakedCloudEntry> _bakedClouds = new();
    private readonly float[] _cloudBakeF = new float[CloudBakeCbFloats];
    private readonly float[] _cloudFrameF = new float[CloudFrameCbFloats];
    private readonly float[] _cloudInstF = new float[CloudInstCbFloats];
    private readonly ID3D11ShaderResourceView[] _cloudSrvsOne = new ID3D11ShaderResourceView[1];
    private readonly ID3D11ShaderResourceView[] _cloudSrvsTwo = new ID3D11ShaderResourceView[2];
    private bool _cloudShadersFailed;

    public IntPtr CloudAtlasRes => _cloudAtlasTex?.Tex.NativePointer ?? IntPtr.Zero;
    public IntPtr CloudAtlasSrv => _cloudAtlasTex?.Srv?.NativePointer ?? IntPtr.Zero;
    public int CloudAtlasW => _cloudAtlasTex?.W ?? 0;
    public int CloudAtlasH => _cloudAtlasTex?.H ?? 0;

    private bool EnsureCloudShaders()
    {
        if (_cloudShadersFailed) return false;
        if (_cloudBakeCs != null && _cloudReshadeCs != null) return true;
        try
        {
            _cloudBakeCs = CreateCompute("CloudBake.hlsl");
            _cloudReshadeCs = CreateCompute("CloudReshade.hlsl");
            _cloudBakeCb = NewCb(CloudBakeCbBytes, "CloudBakeCb");
            _cloudFrameCb = NewCb(CloudFrameCbBytes, "CloudFrameCb");
            _cloudInstCb = NewCb(CloudInstCbBytes, "CloudInstCb");
            return true;
        }
        catch (Exception e)
        {
            _cloudShadersFailed = true;
            Log.Warn("[clouds] shader init failed: " + e.Message);
            return false;
        }
    }

    private BakedCloudEntry GetOrBakeCloud(IntPtr srcNative, int w, int h, bool isOvercast, out bool baked)
    {
        baked = false;
        if (srcNative == IntPtr.Zero || w <= 0 || h <= 0) return null;

        if (_bakedClouds.TryGetValue(srcNative, out var cached))
        {
            if (cached.W == w && cached.H == h && cached.SrcSrv != null && cached.BakedLut != null)
                return cached;
            _bakedClouds.Remove(srcNative);
            cached.Dispose();
        }

        if (_bakedClouds.Count >= MaxBakedCloudEntries)
        {
            foreach (var kv in _bakedClouds) kv.Value.Dispose();
            _bakedClouds.Clear();
        }

        // Borrow native pointer without taking ownership (SharpGen wrapper must NOT be disposed).
        var borrowed = new ID3D11Texture2D(srcNative);
        ID3D11ShaderResourceView srcSrv = null;
        GpuTex bakedLut = null;
        try
        {
            srcSrv = _device.CreateShaderResourceView(borrowed, null);
            bakedLut = GpuTex.Create(_device, $"CloudLut_{w}x{h}", Format.R8G8B8A8_UNorm, w, h,
                srv: true, uav: true);

            _cloudBakeF[0] = w;
            _cloudBakeF[1] = h;
            _cloudBakeF[2] = isOvercast ? 1f : 0f;
            _cloudBakeF[3] = Math.Clamp(Math.Min(w, h) * 0.42f, 16f, 44f);

            ClearBoundUavs();
            SetShader(_cloudBakeCs);
            SetCb(0, _cloudBakeCb, _cloudBakeF, CloudBakeCbBytes);
            _cloudSrvsOne[0] = srcSrv;
            BindSrvsExact(_cloudSrvsOne);
            BindUav(0, bakedLut.Uav);
            _ctx.Dispatch((uint)((w + 7) / 8), (uint)((h + 7) / 8), 1);
            ClearBoundUavs();
            baked = true;

            var entry = new BakedCloudEntry
            {
                NativePtr = srcNative,
                W = w,
                H = h,
                SrcSrv = srcSrv,
                BakedLut = bakedLut,
            };
            _bakedClouds[srcNative] = entry;
            return entry;
        }
        catch (Exception e)
        {
            bakedLut?.Dispose();
            srcSrv?.Dispose();
            Log.Warn($"[clouds] bake failed for {w}x{h}: {e.Message}");
            return null;
        }
    }

    public bool BeginCloudAtlas(float[] frameFloats, int atlasW, int atlasH)
    {
        if (_device == null || _ctx == null || frameFloats == null || frameFloats.Length < CloudFrameCbFloats)
            return false;
        if (!EnsureCloudShaders()) return false;

        atlasW = Math.Clamp(atlasW, 512, 4096);
        atlasH = Math.Clamp(atlasH, 512, 8192);
        if (_cloudAtlasTex == null || _cloudAtlasTex.W < atlasW || _cloudAtlasTex.H < atlasH)
        {
            int newW = _cloudAtlasTex != null ? Math.Max(_cloudAtlasTex.W, atlasW) : atlasW;
            int newH = _cloudAtlasTex != null ? Math.Max(_cloudAtlasTex.H, atlasH) : atlasH;
            _cloudAtlasTex?.Dispose();
            _cloudAtlasTex = GpuTex.Create(_device, "CloudAtlas", Format.R8G8B8A8_UNorm, newW, newH,
                srv: true, uav: true);
        }

        Array.Copy(frameFloats, _cloudFrameF, CloudFrameCbFloats);
        _ctx.ClearUnorderedAccessView(_cloudAtlasTex.Uav, new Color4(0f, 0f, 0f, 0f));

        SetShader(_cloudReshadeCs);
        SetCb(0, _cloudFrameCb, _cloudFrameF, CloudFrameCbBytes);
        BindUav(0, _cloudAtlasTex.Uav);
        return true;
    }

    public bool DispatchCloudSlice(
        IntPtr srcNative, int w, int h,
        int dstX, int dstY,
        float centerX, float centerY, float scale, float aerialWeight,
        float rotationRad, float flipX, bool isOvercast, float depthTier = 0f)
    {
        if (_cloudAtlasTex == null || _cloudReshadeCs == null) return false;
        int apron = isOvercast ? 1 : 0;
        if (dstX - apron < 0 || dstY < 0 || dstX + w + apron > _cloudAtlasTex.W || dstY + h > _cloudAtlasTex.H)
            return false;

        var entry = GetOrBakeCloud(srcNative, w, h, isOvercast, out bool baked);
        if (entry == null) return false;

        if (baked)
        {
            // GetOrBakeCloud swapped CS shader/CB0/UAV for the one-time lazy bake; restore reshade state.
            SetShader(_cloudReshadeCs);
            BindCb(0, _cloudFrameCb);
            BindUav(0, _cloudAtlasTex.Uav);
        }

        _cloudInstF[0] = dstX;
        _cloudInstF[1] = dstY;
        _cloudInstF[2] = w;
        _cloudInstF[3] = h;
        _cloudInstF[4] = centerX;
        _cloudInstF[5] = centerY;
        _cloudInstF[6] = scale;
        _cloudInstF[7] = aerialWeight;
        _cloudInstF[8] = rotationRad;
        _cloudInstF[9] = flipX;
        _cloudInstF[10] = isOvercast ? 1f : 0f;
        _cloudInstF[11] = Math.Clamp(depthTier, 0f, 1f);

        SetCb(1, _cloudInstCb, _cloudInstF, CloudInstCbBytes);
        _cloudSrvsTwo[0] = entry.SrcSrv;
        _cloudSrvsTwo[1] = entry.BakedLut.Srv;
        BindSrvsExact(_cloudSrvsTwo);
        _ctx.Dispatch((uint)((w + apron * 2 + 7) / 8), (uint)((h + 7) / 8), 1);
        return true;
    }

    public void EndCloudAtlas()
    {
        _cloudSrvsOne[0] = null;
        _cloudSrvsTwo[0] = null;
        _cloudSrvsTwo[1] = null;
        if (_ctx == null) return;
        UnbindAll();
    }

    private void DisposeClouds()
    {
        foreach (var kv in _bakedClouds) kv.Value.Dispose();
        _bakedClouds.Clear();
        _cloudAtlasTex?.Dispose();
        _cloudAtlasTex = null;
        _cloudBakeCs?.Dispose();
        _cloudBakeCs = null;
        _cloudReshadeCs?.Dispose();
        _cloudReshadeCs = null;
        _cloudBakeCb?.Dispose();
        _cloudBakeCb = null;
        _cloudFrameCb?.Dispose();
        _cloudFrameCb = null;
        _cloudInstCb?.Dispose();
        _cloudInstCb = null;
    }
}
