using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Format = Vortice.DXGI.Format;
using MapFlags = Vortice.Direct3D11.MapFlags;

namespace RadianceCascadesTML.Gpu;

/// <summary>
/// D3D11-only GPU host. This is no longer a renderer: it is the bridge to FNA's
/// own D3D11 device, and it owns every non-GI texture (screen pass, per-RT
/// relight, debug thumbnail).
///
/// Why D3D11 and nothing else: FNA renders through D3D11, so a pass that runs on
/// the SAME device + immediate context can
///   * read a vanilla render target with a plain CopyResource, and
///   * write one back with a plain CopyResource,
/// with no shared handles, no cross-API fences and no cross-API copies. The
/// previous D3D12 backend needed all three and the screen pass stalled the
/// driver on them (fence timeouts, then device removal).
///
/// FNA's immediate context is shared with our compute work. That is safe:
///   * compute state (CS shader/SRV/UAV/CB/sampler) is never touched by FNA,
///   * our textures are never bound as FNA render targets,
///   * D3D11 tracks hazards itself, so no explicit resource transitions and no
///     fences are needed anywhere. Map(Read) on a staging texture is the only
///     place that blocks, and only for diagnostics.
/// </summary>
public sealed unsafe class HostContext : IDisposable
{
    /// <summary>FNA's SurfaceFormat.Color render targets are R8G8B8A8_UNORM
    /// (FNA3D maps XNA Color to DXGI_FORMAT_R8G8B8A8_UNORM), which is also what
    /// Relight.hlsl reads/writes.</summary>
    public static readonly Format RelightFormat = Format.R8G8B8A8_UNorm;

    /// <summary>Single-buffered: the immediate context executes in submission
    /// order, so there are no slots to rotate (this used to be 3 for the D3D12
    /// command-list allocator ring).</summary>
    public const int BufferCount = 1;

    // D3D11 debug layer messages end up here (RC_DEBUG=1 style diagnostics)
    private readonly Func<string, byte[]> _loadCso;
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _ctx;
    private ID3D11DeviceContext1 _ctx1;

    // Borrowed native pointers get a wrapper that is NEVER disposed. SharpGen
    // only releases on finalize when Configuration.EnableReleaseOnFinalizer is
    // set (it is not, and must stay that way): Dispose() would Release FNA's own
    // texture and kill the device - that was the first hard hang.
    private readonly Dictionary<IntPtr, ID3D11Resource> _borrowed = new();
    private readonly Dictionary<IntPtr, ID3D11RenderTargetView> _borrowedRtvs = new();

    public ID3D11Device Device => _device;
    public ID3D11DeviceContext Ctx => _ctx;
    /// <summary>D3D11.1 immediate context (Win8+) for hardware partial-rect ClearView; null if unsupported.</summary>
    public ID3D11DeviceContext1 Ctx1 => _ctx1;
    public string AdapterName { get; private set; } = "unknown";

    // ---------------------------------------------------------- debug thumbnail
    public const int DbgW = 480, DbgH = 320;
    public GpuTex DebugTarget { get; private set; }

    // ------------------------------------------------------------ screen pass
    // in : zero-copy borrowed SRV on FNA's captured world RT (_ourCapture)
    // out: relight result (UAV), then copied into screenTarget1
    private IntPtr _screenSrcNative;
    private ID3D11ShaderResourceView _screenSrcSrv;
    private int _screenSrcW, _screenSrcH;
    private bool _screenSrcSrvFailed;
    public ID3D11ShaderResourceView ScreenInSrv => _screenSrcSrv;
    private IntPtr _weatherSrcNative;
    private ID3D11ShaderResourceView _weatherSrcSrv;
    private bool _weatherSrcSrvFailed;
    public ID3D11ShaderResourceView WeatherInSrv => _weatherSrcSrv;
    private IntPtr _bgWeatherSrcNative;
    private ID3D11ShaderResourceView _bgWeatherSrcSrv;
    private bool _bgWeatherSrcSrvFailed;
    public ID3D11ShaderResourceView BgWeatherInSrv => _bgWeatherSrcSrv;
    private IntPtr _screenDstNative;
    private ID3D11RenderTargetView _screenDstRtv;
    private int _screenDstW, _screenDstH;
    private bool _screenDstRtvFailed;
    private bool _lastCompositeWasDirectRtv;
    public ID3D11RenderTargetView ScreenDstRtv => _screenDstRtv;
    public bool LastCompositeWasDirectRtv
    {
        get => _lastCompositeWasDirectRtv;
        set => _lastCompositeWasDirectRtv = value;
    }
    public int ScreenDstW => _screenDstW;
    public int ScreenDstH => _screenDstH;
    public GpuTex ScreenRelit { get; private set; }
    public GpuTex ScreenOut { get; private set; }
    /// <summary>Format the pass runs in - MUST be the exact format of the FNA
    /// render targets, or CopyResource fails and the screen goes black.</summary>
    public Format ScreenFormat { get; private set; } = RelightFormat;
    public Format ScreenHdrFormat { get; private set; } = Format.R16G16B16A16_Float;
    private int _screenW, _screenH;

    public HostContext(IntPtr d3d11Device, IntPtr d3d11Context, Func<string, byte[]> loadCso)
    {
        _loadCso = loadCso;
        _device = new ID3D11Device(d3d11Device);
        _ctx = new ID3D11DeviceContext(d3d11Context);
        try { _ctx1 = _ctx.QueryInterfaceOrNull<ID3D11DeviceContext1>(); }
        catch { _ctx1 = null; }
        // We do not own either object: FNA created them. Dropping the wrappers
        // (they are fields, released in Dispose) is intentional - FNA keeps its
        // own references, and a Dispose here would only drop one of them.
        AdapterName = QueryAdapterName();
        Log.Info($"  device: {AdapterName} (FNA's D3D11, feature level {_device.FeatureLevel}, d3d11.1={_ctx1 != null})");
        LogFormatSupport();
        var r11 = _device.CheckFormatSupport(Format.R11G11B10_Float);
        const FormatSupport req = FormatSupport.Texture2D | FormatSupport.ShaderSample | FormatSupport.TypedUnorderedAccessView;
        ScreenHdrFormat = (r11 & req) == req ? Format.R11G11B10_Float : Format.R16G16B16A16_Float;
    }

    private string QueryAdapterName()
    {
        try
        {
            using IDXGIDevice dxgi = _device.QueryInterface<IDXGIDevice>();
            using IDXGIAdapter adapter = dxgi.GetAdapter();
            return adapter.Description.Description;
        }
        catch (Exception e) { return "query failed: " + e.Message; }
    }

    /// <summary>The GI chain needs typed UAV stores on float formats; if a format
    /// is unsupported the dispatch silently writes nothing, so say it up front.</summary>
    private void LogFormatSupport()
    {
        void Probe(Format f)
        {
            FormatSupport s = _device.CheckFormatSupport(f);
            Log.Info($"  fmt {f}: texture2D={s.HasFlag(FormatSupport.Texture2D)}" +
                $" shaderSample={s.HasFlag(FormatSupport.ShaderSample)}" +
                $" typedUav={s.HasFlag(FormatSupport.TypedUnorderedAccessView)}");
        }
        Probe(Format.R16G16B16A16_Float);
        Probe(Format.R32G32B32A32_Float);
        Probe(RelightFormat);
    }

    // ------------------------------------------------------------------ targets
    public void EnsureDebugTarget()
    {
        if (DebugTarget != null) return;
        DebugTarget = GpuTex.Create(_device, "DebugTarget", RelightFormat, DbgW, DbgH, true, true);
    }

    /// <summary>Ensure the HDR intermediate target matches size/format. ScreenOut is allocated
    /// lazily only if the CS+CopyResource fallback path is needed (normal gameplay renders
    /// directly into screenTarget1 via Pixel Shader RTV).</summary>
    public bool EnsureScreenTargets(int w, int h, Format fmt)
    {
        if (ScreenRelit != null && _screenW == w && _screenH == h
            && ScreenFormat == fmt && ScreenRelit.Format == ScreenHdrFormat) return false;
        var relit = GpuTex.Create(_device, "ScreenRelit", ScreenHdrFormat, w, h, true, true);
        ScreenRelit?.Dispose();
        ScreenOut?.Dispose();
        ScreenRelit = relit;
        ScreenOut = null;
        ScreenFormat = fmt;
        _screenW = w; _screenH = h;
        Log.Info($"screen pass target {w}x{h} fmt={fmt} hdrMid={ScreenHdrFormat} ready (zero-copy ScreenIn SRV + direct-RTV PS)");
        return true;
    }

    public GpuTex EnsureScreenOutFallback(int w, int h, Format fmt)
    {
        EnsureScreenTargets(w, h, fmt);
        if (ScreenOut == null || ScreenOut.W != w || ScreenOut.H != h || ScreenOut.Format != fmt)
        {
            ScreenOut?.Dispose();
            ScreenOut = GpuTex.Create(_device, "ScreenOut", fmt, w, h, true, true);
        }
        return ScreenOut;
    }

    /// <summary>Bind or refresh a cached borrowed RTV directly on FNA's screenTarget1 so the final
    /// fullscreen-triangle Pixel Shader writes straight into it with zero CopyResource blit.</summary>
    public ID3D11RenderTargetView SetScreenDst(IntPtr native, int w, int h)
    {
        if (native == IntPtr.Zero) return null;
        if (_screenDstRtv == null || _screenDstNative != native)
        {
            _screenDstRtv?.Dispose();
            _screenDstRtv = null;
            _screenDstNative = native;
            if (!_screenDstRtvFailed)
            {
                try { _screenDstRtv = _device.CreateRenderTargetView(Borrow(native), null); }
                catch (Exception e)
                {
                    _screenDstRtvFailed = true;
                    Log.Info($"[rc] screen dst RTV FAILED (falling back to CS+CopyResource): {e.Message}");
                }
            }
        }
        _screenDstW = w;
        _screenDstH = h;
        return _screenDstRtv;
    }

    /// <summary>Read back the latest final relit screen output (either direct-RTV screenTarget1 or CS ScreenOut).</summary>
    public byte[] ReadbackFinalScreen(out int w, out int h)
    {
        if (_lastCompositeWasDirectRtv && _screenDstNative != IntPtr.Zero && _screenDstW > 0 && _screenDstH > 0)
        {
            w = _screenDstW;
            h = _screenDstH;
            return ReadbackNative(_screenDstNative, w, h);
        }
        if (ScreenOut != null)
        {
            w = ScreenOut.W;
            h = ScreenOut.H;
            return ReadbackRgba8(ScreenOut, w, h);
        }
        w = 0; h = 0;
        return null;
    }

    /// <summary>Cached borrowed RTV for an FNA-owned RT (used by D3D11.1 ClearView partial-rect erase).</summary>
    public ID3D11RenderTargetView GetOrCreateBorrowedRtv(IntPtr native)
    {
        if (native == IntPtr.Zero) return null;
        if (_borrowedRtvs.TryGetValue(native, out var rtv)) return rtv;
        if (_borrowedRtvs.Count >= 16)
        {
            foreach (var kv in _borrowedRtvs) kv.Value?.Dispose();
            _borrowedRtvs.Clear();
        }
        try
        {
            rtv = _device.CreateRenderTargetView(Borrow(native), null);
            _borrowedRtvs[native] = rtv;
            return rtv;
        }
        catch
        {
            return null;
        }
    }

    private void SetBorrowedSrv(IntPtr native, ref IntPtr cachedNative, ref ID3D11ShaderResourceView cachedSrv,
        ref bool failed, string label)
    {
        if (native == IntPtr.Zero) return;
        if (cachedSrv == null || cachedNative != native)
        {
            cachedSrv?.Dispose();
            cachedSrv = null;
            cachedNative = native;
            if (!failed)
            {
                try { cachedSrv = _device.CreateShaderResourceView(Borrow(native), null); }
                catch (Exception e)
                {
                    failed = true;
                    Log.Info($"[rc] {label} SRV FAILED: {e.Message}");
                }
            }
        }
    }

    /// <summary>Bind a cached SRV directly on FNA's captured world RT without copying 15 MB/frame.</summary>
    public void SetScreenSource(IntPtr native, int w, int h)
    {
        if (native == IntPtr.Zero) return;
        SetBorrowedSrv(native, ref _screenSrcNative, ref _screenSrcSrv, ref _screenSrcSrvFailed, "screen capture");
        _screenSrcW = w;
        _screenSrcH = h;
    }

    /// <summary>Bind a cached SRV directly on the transparent weather particle RT (_weatherCapture).</summary>
    public void SetWeatherSource(IntPtr native)
        => SetBorrowedSrv(native, ref _weatherSrcNative, ref _weatherSrcSrv, ref _weatherSrcSrvFailed, "weather capture");

    /// <summary>Bind a cached SRV directly on the behind-solid cloud precipitation RT (_bgWeatherCapture).</summary>
    public void SetBgWeatherSource(IntPtr native)
        => SetBorrowedSrv(native, ref _bgWeatherSrcNative, ref _bgWeatherSrcSrv, ref _bgWeatherSrcSrvFailed, "bg weather capture");

    public byte[] ReadbackScreenSource()
    {
        if (_screenSrcNative == IntPtr.Zero || _screenSrcW <= 0 || _screenSrcH <= 0) return null;
        return ReadbackNative(_screenSrcNative, _screenSrcW, _screenSrcH);
    }

    public bool DumpScreenSource(string dir, string name)
    {
        byte[] rgba = ReadbackScreenSource();
        if (rgba == null) return false;
        try
        {
            unsafe
            {
                fixed (byte* p = rgba)
                    PngDump.WriteRgbFromRgba(Path.Combine(dir, name + ".png"), p, _screenSrcW, _screenSrcH, _screenSrcW * 4);
            }
            return true;
        }
        catch (Exception e) { Log.Info($"[rc] dump {name} failed: {e.Message}"); return false; }
    }

    private static readonly Dictionary<IntPtr, Format> _formatCache = new();

    /// <summary>The REAL DXGI format of a borrowed FNA texture. FNA's
    /// SurfaceFormat.Color reaches D3D11 as R8G8B8A8_UNORM, but the backbuffer
    /// sized targets follow PresentationParameters.BackBufferFormat, and a
    /// CopyResource between different formats fails silently - which showed up as
    /// a completely black world. Never assume the format here.</summary>
    public static Format QueryFormat(IntPtr native)
    {
        if (native == IntPtr.Zero) return RelightFormat;
        if (_formatCache.TryGetValue(native, out Format cached)) return cached;
        // wrapper is never disposed (SharpGen does not release on finalize), so it
        // cannot drop FNA's own reference
        var tex = new ID3D11Texture2D(native);
        Format fmt = tex.Description.Format;
        if (_formatCache.Count > 128) _formatCache.Clear();
        _formatCache[native] = fmt;
        return fmt;
    }

    // ------------------------------------------- per-layer albedo SOURCES (no copy)
    // The merge used to read a COPY of each vanilla world RT (four CopyResource calls of
    // 2816x2048 every frame = ~92 MB/frame of pure VRAM bandwidth). An SRV is a view, not a
    // copy: binding one on vanilla's own render target gives the shader the exact same
    // bytes - CopyResource is a bit-exact, same-format transfer - so the merged G-buffer and
    // albedo are unchanged. The copy path is gone; a layer is read straight off its RT.
    // 2-slot ping-pong SRV cache per world layer so swapping tileTarget <-> tileTargetAlt
    // (or wallTarget <-> wallTargetAlt) during PatchScope scroll never disposes/recreates SRVs.
    private readonly IntPtr[] _layerSrcNative = new IntPtr[4];
    private readonly ID3D11ShaderResourceView[] _layerSrcSrv = new ID3D11ShaderResourceView[4];
    private readonly IntPtr[] _layerAltNative = new IntPtr[4];
    private readonly ID3D11ShaderResourceView[] _layerAltSrv = new ID3D11ShaderResourceView[4];
    private readonly int[] _layerSrcW = new int[4];
    private readonly int[] _layerSrcH = new int[4];
    private readonly bool[] _layerSrvFailed = new bool[4];

    /// <summary>Albedo source for one layer (0 wall, 1 tile2, 2 tile, 3 water): the SRV on
    /// vanilla's own render target.</summary>
    public ID3D11ShaderResourceView LayerAlbedoSrv(int idx) => _layerSrcSrv[idx & 3];

    /// <summary>
    /// Point a layer slot at vanilla's RT.
    ///
    /// Keeps a 2-entry cache per slot so ping-pong RT swaps are zero-allocation and zero-churn,
    /// while a 3rd generation (target resize/rebuild) evicts and releases the stale view first
    /// so old FNA render targets are never pinned.
    /// </summary>
    public void SetLayerSource(int idx, IntPtr native, int w, int h)
    {
        idx &= 3;
        if (native == IntPtr.Zero) return;

        if (_layerSrcSrv[idx] != null && _layerSrcNative[idx] == native)
        {
            _layerSrcW[idx] = w;
            _layerSrcH[idx] = h;
            return;
        }

        if (_layerAltSrv[idx] != null && _layerAltNative[idx] == native)
        {
            (_layerSrcNative[idx], _layerAltNative[idx]) = (_layerAltNative[idx], _layerSrcNative[idx]);
            (_layerSrcSrv[idx], _layerAltSrv[idx]) = (_layerAltSrv[idx], _layerSrcSrv[idx]);
            _layerSrcW[idx] = w;
            _layerSrcH[idx] = h;
            return;
        }

        // Evict the oldest slot (alt) and demote current primary into alt so a ping-pong pair stays cached.
        _layerAltSrv[idx]?.Dispose();
        _layerAltSrv[idx] = _layerSrcSrv[idx];
        _layerAltNative[idx] = _layerSrcNative[idx];
        _layerSrcSrv[idx] = null;
        _layerSrcNative[idx] = native;
        if (!_layerSrvFailed[idx])
        {
            try { _layerSrcSrv[idx] = _device.CreateShaderResourceView(Borrow(native), null); }
            catch (Exception e)
            {
                _layerSrvFailed[idx] = true;
                Log.Info($"[rc] layer albedo srv {idx} FAILED (layer will sample zero): {e.Message}");
            }
        }
        _layerSrcW[idx] = w;
        _layerSrcH[idx] = h;
    }

    /// <summary>Diagnostics: write one layer's albedo source (vanilla's own RT) as PNG.
    /// Reads the RT back directly, so no copy texture is needed anywhere in the build.</summary>
    public bool DumpLayerSource(string dir, string name, int idx)
    {
        idx &= 3;
        IntPtr native = _layerSrcNative[idx];
        int w = _layerSrcW[idx], h = _layerSrcH[idx];
        if (native == IntPtr.Zero || w <= 0 || h <= 0) return false;
        try
        {
            byte[] rgba = ReadbackNative(native, w, h);
            if (rgba == null) return false;
            unsafe
            {
                fixed (byte* p = rgba)
                    PngDump.WriteRgbFromRgba(Path.Combine(dir, name + ".png"), p, w, h, w * 4);
            }
            return true;
        }
        catch (Exception e) { Log.Info($"[rc] dump {name} failed: {e.Message}"); return false; }
    }

    // ------------------------------------------------------------------- copies
    private ID3D11Resource Borrow(IntPtr native)
    {
        if (_borrowed.TryGetValue(native, out ID3D11Resource r)) return r;
        r = new ID3D11Resource(native);
        _borrowed[native] = r;
        return r;
    }

    /// <summary>Full GPU copy from a borrowed FNA texture into one of ours.</summary>
    public void CopyFromNative(IntPtr srcNative, GpuTex dst)
        => _ctx.CopyResource(dst.Tex, Borrow(srcNative));

    /// <summary>Full GPU copy from one of ours into a borrowed FNA texture.</summary>
    public void CopyToNative(GpuTex src, IntPtr dstNative)
        => _ctx.CopyResource(Borrow(dstNative), src.Tex);

    /// <summary>Full GPU copy from one borrowed FNA texture into another.</summary>
    public void CopyNative(IntPtr srcNative, IntPtr dstNative)
        => _ctx.CopyResource(Borrow(dstNative), Borrow(srcNative));

    /// <summary>Copy one of our textures into another (same format + size).</summary>
    public void CopyLocal(GpuTex src, GpuTex dst) => _ctx.CopyResource(dst.Tex, src.Tex);

    // ---------------------------------------------------------------- readbacks
    private ID3D11Texture2D Staging(Format fmt, int w, int h)
        => _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)w,
            Height = (uint)h,
            MipLevels = 1,
            ArraySize = 1,
            Format = fmt,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
        });

    /// <summary>Read an RGBA8 texture back as packed RGBA rows (blocks until the
    /// GPU is done - diagnostics only).</summary>
    public byte[] ReadbackRgba8(GpuTex tex, int w, int h) => ReadbackRgba8(tex.Tex, tex.Format, w, h);

    /// <summary>Read a borrowed FNA texture back (diagnostics only).</summary>
    public byte[] ReadbackNative(IntPtr srcNative, int w, int h)
    {
        Format fmt = QueryFormat(srcNative);
        using ID3D11Texture2D staging = Staging(fmt, w, h);
        _ctx.CopyResource(staging, Borrow(srcNative));
        return MapRows(staging, w, h);
    }

    private byte[] ReadbackRgba8(ID3D11Texture2D tex, Format fmt, int w, int h)
    {
        using ID3D11Texture2D staging = Staging(fmt, w, h);
        _ctx.CopyResource(staging, tex);
        if (fmt == Format.R16G16B16A16_Float)
            return MapRows16FToRgba8(staging, w, h);
        if (fmt == Format.R11G11B10_Float)
            return MapRows11G11B10FToRgba8(staging, w, h);
        if (fmt == Format.R32G32B32A32_Float)
            return MapRows32FToRgba8(staging, w, h);
        // 1/2-channel sources are narrower than the RGBA8 destination: MapRows would read
        // w*4 bytes out of a w*2 or w*1-byte row and access-violate past the mapped buffer.
        if (fmt == Format.R16G16_Float)
            return MapRows16F2ToRgba8(staging, w, h);
        if (fmt == Format.R16G16_UInt)
            return MapRows16U2ToRgba8(staging, w, h);
        if (fmt == Format.R8G8_UNorm)
            return MapRows8G2ToRgba8(staging, w, h);
        if (fmt == Format.R8_UNorm || fmt == Format.R8_UInt)
            return MapRows8R1ToRgba8(staging, w, h);
        return MapRows(staging, w, h);
    }

    private byte[] MapRows8G2ToRgba8(ID3D11Texture2D staging, int w, int h)
    {
        var m = _ctx.Map(staging, 0, MapMode.Read, MapFlags.None);
        byte[] data = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            byte* row = (byte*)m.DataPointer + (long)y * m.RowPitch;
            int dstRow = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int si = x * 2, di = dstRow + x * 4;
                data[di + 0] = row[si + 0];
                data[di + 1] = row[si + 1];
                data[di + 2] = 0;
                data[di + 3] = 255;
            }
        }
        _ctx.Unmap(staging, 0);
        return data;
    }

    private byte[] MapRows8R1ToRgba8(ID3D11Texture2D staging, int w, int h)
    {
        var m = _ctx.Map(staging, 0, MapMode.Read, MapFlags.None);
        byte[] data = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            byte* row = (byte*)m.DataPointer + (long)y * m.RowPitch;
            int dstRow = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                byte v = row[x];
                int di = dstRow + x * 4;
                data[di + 0] = v;
                data[di + 1] = v;
                data[di + 2] = v;
                data[di + 3] = 255;
            }
        }
        _ctx.Unmap(staging, 0);
        return data;
    }

    private byte[] MapRows11G11B10FToRgba8(ID3D11Texture2D staging, int w, int h)
    {
        var m = _ctx.Map(staging, 0, MapMode.Read, MapFlags.None);
        byte[] data = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            uint* row = (uint*)((byte*)m.DataPointer + (long)y * m.RowPitch);
            int dstRow = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                uint packed = row[x];
                // R11/G11 (5e6m) << 4 and B10 (5e5m) << 5 map bit-for-bit to non-negative IEEE 754 Half (1s5e10m).
                float r = (float)BitConverter.UInt16BitsToHalf((ushort)((packed & 0x7FFu) << 4));
                float g = (float)BitConverter.UInt16BitsToHalf((ushort)(((packed >> 11) & 0x7FFu) << 4));
                float b = (float)BitConverter.UInt16BitsToHalf((ushort)(((packed >> 22) & 0x3FFu) << 5));
                int di = dstRow + x * 4;
                data[di + 0] = !float.IsFinite(r) || r <= 0f ? (byte)0 : r >= 1f ? (byte)255 : (byte)(r * 255f + 0.5f);
                data[di + 1] = !float.IsFinite(g) || g <= 0f ? (byte)0 : g >= 1f ? (byte)255 : (byte)(g * 255f + 0.5f);
                data[di + 2] = !float.IsFinite(b) || b <= 0f ? (byte)0 : b >= 1f ? (byte)255 : (byte)(b * 255f + 0.5f);
                data[di + 3] = 255;
            }
        }
        _ctx.Unmap(staging, 0);
        return data;
    }

    private byte[] MapRows32FToRgba8(ID3D11Texture2D staging, int w, int h)
    {
        var m = _ctx.Map(staging, 0, MapMode.Read, MapFlags.None);
        byte[] data = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            float* row = (float*)((byte*)m.DataPointer + (long)y * m.RowPitch);
            int dstRow = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int si = x * 4, di = dstRow + x * 4;
                for (int c = 0; c < 4; c++)
                {
                    float v = row[si + c];
                    data[di + c] = !float.IsFinite(v) || v <= 0f ? (byte)0
                        : v >= 1f ? (byte)255 : (byte)(v * 255f + 0.5f);
                }
            }
        }
        _ctx.Unmap(staging, 0);
        return data;
    }

    private byte[] MapRows16U2ToRgba8(ID3D11Texture2D staging, int w, int h)
    {
        var m = _ctx.Map(staging, 0, MapMode.Read, MapFlags.None);
        byte[] data = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            ushort* row = (ushort*)((byte*)m.DataPointer + (long)y * m.RowPitch);
            int dstRow = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int si = x * 2, di = dstRow + x * 4;
                ushort sx = row[si], sy = row[si + 1];
                bool valid = sx < 0xFFFF;
                data[di + 0] = valid ? (byte)Math.Clamp((sx * 255) / Math.Max(1, w * 16), 0, 255) : (byte)0;
                data[di + 1] = valid ? (byte)Math.Clamp((sy * 255) / Math.Max(1, h * 16), 0, 255) : (byte)0;
                data[di + 2] = 0;
                data[di + 3] = valid ? (byte)255 : (byte)0;
            }
        }
        _ctx.Unmap(staging, 0);
        return data;
    }

    private byte[] MapRows16F2ToRgba8(ID3D11Texture2D staging, int w, int h)
    {
        var m = _ctx.Map(staging, 0, MapMode.Read, MapFlags.None);
        byte[] data = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            ushort* row = (ushort*)((byte*)m.DataPointer + (long)y * m.RowPitch);
            int dstRow = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int si = x * 2, di = dstRow + x * 4;
                for (int c = 0; c < 2; c++)
                {
                    float v = (float)BitConverter.UInt16BitsToHalf(row[si + c]);
                    data[di + c] = !float.IsFinite(v) || v <= 0f ? (byte)0
                        : v >= 1f ? (byte)255 : (byte)(v * 255f + 0.5f);
                }
                data[di + 2] = 0;
                data[di + 3] = 255;
            }
        }
        _ctx.Unmap(staging, 0);
        return data;
    }

    private byte[] MapRows16FToRgba8(ID3D11Texture2D staging, int w, int h)
    {
        var m = _ctx.Map(staging, 0, MapMode.Read, MapFlags.None);
        byte[] data = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            ushort* row = (ushort*)((byte*)m.DataPointer + (long)y * m.RowPitch);
            int dstRow = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int si = x * 4, di = dstRow + x * 4;
                for (int c = 0; c < 4; c++)
                {
                    float v = (float)BitConverter.UInt16BitsToHalf(row[si + c]);
                    if (!float.IsFinite(v) || v <= 0f) data[di + c] = 0;
                    else if (v >= 1f) data[di + c] = 255;
                    else data[di + c] = (byte)(v * 255f + 0.5f);
                }
            }
        }
        _ctx.Unmap(staging, 0);
        return data;
    }

    private byte[] MapRows(ID3D11Texture2D staging, int w, int h)
    {
        var m = _ctx.Map(staging, 0, MapMode.Read, MapFlags.None);
        byte[] data = new byte[w * h * 4];
        int copyBytes = Math.Min(w * 4, (int)m.RowPitch);
        fixed (byte* dst = data)
        {
            for (int y = 0; y < h; y++)
                Buffer.MemoryCopy((byte*)m.DataPointer + (long)y * m.RowPitch,
                    dst + (long)y * w * 4, w * 4, copyBytes);
        }
        _ctx.Unmap(staging, 0);
        return data;
    }

    /// <summary>Read an RGBA16F texture back as raw ushorts.</summary>
    public ushort[] ReadbackRgba16F(GpuTex tex, int w, int h)
    {
        using ID3D11Texture2D staging = Staging(Format.R16G16B16A16_Float, w, h);
        _ctx.CopyResource(staging, tex.Tex);
        var m = _ctx.Map(staging, 0, MapMode.Read, MapFlags.None);
        ushort[] data = new ushort[w * h * 4];
        fixed (ushort* dst = data)
        {
            for (int y = 0; y < h; y++)
                Buffer.MemoryCopy((ushort*)((byte*)m.DataPointer + (long)y * m.RowPitch),
                    dst + (long)y * w * 4, w * 8, w * 8);
        }
        _ctx.Unmap(staging, 0);
        return data;
    }

    public double[] MeanRgba(byte[] rgba)
    {
        double r = 0, g = 0, b = 0; int n = rgba.Length / 4;
        if (n == 0) return new[] { 0.0, 0.0, 0.0 };
        for (int i = 0; i < n; i++) { r += rgba[i * 4]; g += rgba[i * 4 + 1]; b += rgba[i * 4 + 2]; }
        return new[] { r / n, g / n, b / n };
    }

    // ------------------------------------------------------------------ shaders
    public byte[] LoadCso(string name) => _loadCso(name);

    /// <summary>DeviceReset: drop borrowed native pointers and views on FNA-owned RTs so
    /// recreated targets get fresh SRVs and DXGI format queries.</summary>
    public void InvalidateBorrowedCaches()
    {
        _screenSrcSrv?.Dispose(); _screenSrcSrv = null; _screenSrcNative = IntPtr.Zero; _screenSrcSrvFailed = false;
        _screenDstRtv?.Dispose(); _screenDstRtv = null; _screenDstNative = IntPtr.Zero; _screenDstRtvFailed = false;
        _lastCompositeWasDirectRtv = false;
        _weatherSrcSrv?.Dispose(); _weatherSrcSrv = null; _weatherSrcNative = IntPtr.Zero; _weatherSrcSrvFailed = false;
        _bgWeatherSrcSrv?.Dispose(); _bgWeatherSrcSrv = null; _bgWeatherSrcNative = IntPtr.Zero; _bgWeatherSrcSrvFailed = false;
        foreach (var kv in _borrowedRtvs) kv.Value?.Dispose();
        _borrowedRtvs.Clear();
        for (int i = 0; i < 4; i++)
        {
            _layerSrcSrv[i]?.Dispose();
            _layerSrcSrv[i] = null;
            _layerSrcNative[i] = IntPtr.Zero;
            _layerAltSrv[i]?.Dispose();
            _layerAltSrv[i] = null;
            _layerAltNative[i] = IntPtr.Zero;
            _layerSrvFailed[i] = false;
        }
        _borrowed.Clear();
        _formatCache.Clear();
    }

    public void Dispose()
    {
        DebugTarget?.Dispose();
        _screenSrcSrv?.Dispose(); _screenSrcSrv = null;
        _screenDstRtv?.Dispose(); _screenDstRtv = null;
        _weatherSrcSrv?.Dispose(); _weatherSrcSrv = null;
        _bgWeatherSrcSrv?.Dispose(); _bgWeatherSrcSrv = null;
        foreach (var kv in _borrowedRtvs) kv.Value?.Dispose();
        _borrowedRtvs.Clear();
        ScreenRelit?.Dispose();
        ScreenOut?.Dispose();
        for (int i = 0; i < 4; i++)
        {
            _layerSrcSrv[i]?.Dispose(); _layerSrcSrv[i] = null;
            _layerAltSrv[i]?.Dispose(); _layerAltSrv[i] = null;
        }
        _ctx1?.Dispose(); _ctx1 = null;
        _formatCache.Clear();
        // borrowed wrappers: never disposed on purpose (see _borrowed)
    }
}
