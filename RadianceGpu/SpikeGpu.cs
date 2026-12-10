using System;
using System.Collections.Generic;
using System.IO;
using RadianceCascadesTML.Sky;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using static RadianceCascadesTML.ConfigIdx;

namespace RadianceCascadesTML.Gpu;

/// <summary>
/// Reflection-facing facade (main assembly drives via MethodInfo.Invoke).
/// Owns the D3D11 <see cref="HostContext"/> + the ported RadianceRenderer + GameState.
///
/// Everything here runs on FNA's own D3D11 device and immediate context, so the
/// three entry points below are plain "copy in -> compute -> copy out" sequences
/// with no cross-API handshake of any kind.
/// </summary>
public sealed class SpikeGpu : IDisposable
{
    private HostContext _ctx;
    private RadianceRenderer _renderer;
    private LayerGbuffer _layers;
    private GameState _state = new();
    private bool _haveAnchor;
    private bool _pendingTeleport;
    private float _lastAnchorX, _lastAnchorY;
    private bool _haveBlOrigin;
    private int _lastBlTileX, _lastBlTileY;
    private bool _haveCamState;
    private float _lastCamX, _lastCamY, _lastCamZoom;
    private float _emaCamVelXTiles, _emaCamVelYTiles;
    private float _fogFinalScale = 1f;

    /// <summary>Marks a spatial discontinuity (e.g. teleport / warp) so the next GPU
    /// frame cold-starts temporal history, block-light persistence, JFA, and static G-buffers.</summary>
    public void NotifyTeleport()
    {
        _pendingTeleport = true;
        _haveBlOrigin = false;
        _haveCamState = false;
        _emaCamVelXTiles = 0f;
        _emaCamVelYTiles = 0f;
        _renderer?.InvalidateStaticCache();
    }

    public string AdapterName => _ctx?.AdapterName ?? "";

    /// <summary>Lazy graphics-state batch scope: collapses consecutive PushLayer/PrepareDynamicLights
    /// state snapshots into a single save/restore round-trip.</summary>
    internal D3DGraphicsStateScope.BatchGuard BeginGraphicsBatch()
        => _layers != null ? _layers.BeginGraphicsBatch() : default;

    /// <summary>Detach OM RTV between the pre-compute graphics passes (Dynamic/Entity/DynLight)
    /// and the compute GI chain while keeping the outer BeginGraphicsBatch state snapshot live.
    /// No-ops if no pre-compute graphics pass actually captured state yet, so FNA's live backbuffer
    /// RTV is never wiped before D3DGraphicsStateScope.Begin() snapshots it.</summary>
    public void UnbindGraphicsRtv()
        => _layers?.UnbindGraphicsRtvIfActive();

    /// <summary>Compute-state batch scope: keeps samplers/CBs live across back-to-back compute passes
    /// (MergeGbuffers -> Frame -> Relight -> FogComposite) and guarantees full CS unbind on exit.</summary>
    public RadianceRenderer.ComputeBatchScope BeginComputeBatch()
        => _renderer != null ? _renderer.BeginComputeBatch() : default;
    /// <summary>Rasterise one captured world layer into its companion deferred G-buffer.
    /// Called at the end of the vanilla pass that drew that layer, so the companion
    /// buffer and vanilla's own layer RT are always the same vintage.</summary>
    public void PushLayer(int layer, IntPtr[] textures, int[] counts, int texCount,
        IntPtr verts, int vertexCount, ulong geoSig, ulong emitSig, ulong rasterSig, bool hasCaustic,
        int w, int h)
    {
        if (_layers == null || _ctx == null) return;
        _layers.RenderLayer(layer, textures, counts, texCount, verts, vertexCount,
            geoSig, emitSig, rasterSig, hasCaustic, w, h);
    }

    /// <summary>Scissor-clipped band update of one companion G-buffer layer in lockstep with
    /// PatchScope's scrolled vanilla RT update.</summary>
    public void PushLayerBand(int layer, int bx, int by, int bw, int bh,
        IntPtr[] textures, int[] counts, int texCount,
        IntPtr verts, int vertexCount, int w, int h, bool bumpTile2Passes)
    {
        if (_layers == null || _ctx == null) return;
        _layers.RenderLayerBand(layer, bx, by, bw, bh, textures, counts, texCount,
            verts, vertexCount, w, h, bumpTile2Passes);
    }

    /// <summary>Single-copy ping-pong scroll of one companion G-buffer layer via CopySubresourceRegion,
    /// keeping GTile/GWall 1:1 anchored with vanilla's shifted tileTarget/wallTarget.</summary>
    public bool ShiftLayerGbuffer(int layer, int w, int h, int dx, int dy)
    {
        if (_layers == null || _ctx == null || !_layers.Ready) return false;
        return _layers.ShiftLayerPingPong(layer, w, h, dx, dy);
    }

    /// <summary>Monotonic content versions of the captured layers, surfaced so the GI frame-reuse
    /// guard can tell "the merge/GI chain would produce the same result" from "something moved".</summary>
    public int GeoContentVersion => _layers?.GeoContentVersion ?? 0;
    public int EmitContentVersion => _layers?.EmitContentVersion ?? 0;
    public int EntityContentVersion => _layers?.EntityContentVersion ?? 0;
    public int DynContentVersion => _layers?.DynContentVersion ?? 0;
    /// <summary>Bumped by any layer that actually re-rasterised (including a UV-only change that
    /// the content versions above deliberately ignore).</summary>
    public int RasterStamp => _layers?.RasterStamp ?? 0;

    /// <summary>Locks the GI grid to world-16px tiles (same quantum as BlockLight) and
    /// MergedAlbedo's 4x4 sub-tile emit reduction to world-4px blocks, eliminating camera-motion
    /// sub-texel phase drift and TemporalResolve resampling blur.</summary>
    public static bool WorldLockGi = true;

    /// <summary>Merge the per-layer G-buffers onto the current frame's origin
    /// (BuildGiGbuffer.hlsl) before the GI chain reads them.</summary>
    public void MergeGbuffers(int rtW, int rtH,
        ReadOnlySpan<LayerMergeOffsets> layerOffsets,
        int dynOffX, int dynOffY,
        float dynBaseX, float dynBaseY, float dynScale, bool dynEnabled,
        int screenW, int screenH,
        int anchorMod4X = 0, int anchorMod4Y = 0)
    {
        if (_layers == null || _renderer == null || _ctx == null) return;
        using var _ = RcProfiler.Measure(ProfileMetric.Cpu_GbufferMerge);
        _layers.EnsureSize(rtW, rtH);
        _renderer.G0 = _layers.Merged;
        _renderer.G0Albedo = _layers.MergedAlbedo;
        int mod4X = WorldLockGi ? (anchorMod4X & 3) : 0;
        int mod4Y = WorldLockGi ? (anchorMod4Y & 3) : 0;
        _renderer.RecordMergeGbuffers(_layers, _ctx, layerOffsets,
            dynOffX, dynOffY, dynBaseX, dynBaseY, dynScale, dynEnabled, screenW, screenH,
            mod4X, mod4Y);
        RcProfiler.GpuTimestamp(GpuTimestampPoint.GbufferMergeEnd);
    }

    /// <summary>Dump the merged + per-layer G-buffers (diagnostics).</summary>
    public void DumpLayerGbuffers(string dir, string prefix) => _renderer?.DumpLayerGbuffers(dir, prefix);

    private bool _dynLightsPreparedThisFrame;
    private bool _weatherActiveThisFrame;
    private bool _bgWeatherActiveThisFrame;

    /// <summary>Bind FNA's captured world RT as a zero-copy SRV and ensure ScreenOut matches its size/format.</summary>
    public void PrepareScreenIn(IntPtr srcNative, int w, int h)
    {
        if (_ctx == null || srcNative == IntPtr.Zero) return;
        Format fmt = HostContext.QueryFormat(srcNative);
        _ctx.EnsureScreenTargets(w, h, fmt);
        _ctx.SetScreenSource(srcNative, w, h);
    }

    /// <summary>Bind FNA's transparent rain/dust capture RTs (or IntPtr.Zero when empty this frame).</summary>
    public void PrepareWeatherIn(IntPtr weatherNative, IntPtr bgWeatherNative = default)
    {
        if (_ctx == null)
        {
            _weatherActiveThisFrame = false;
            _bgWeatherActiveThisFrame = false;
            return;
        }
        if (weatherNative == IntPtr.Zero)
        {
            _weatherActiveThisFrame = false;
        }
        else
        {
            _ctx.SetWeatherSource(weatherNative);
            _weatherActiveThisFrame = _ctx.WeatherInSrv != null;
        }
        if (bgWeatherNative == IntPtr.Zero)
        {
            _bgWeatherActiveThisFrame = false;
        }
        else
        {
            _ctx.SetBgWeatherSource(bgWeatherNative);
            _bgWeatherActiveThisFrame = _ctx.BgWeatherInSrv != null;
        }
    }

    /// <summary>Rasterize dynamic lights in the Graphics pipeline BEFORE Compute passes begin.</summary>
    public void PrepareDynamicLights(float sceneAnchorX, float sceneAnchorY)
    {
        if (_layers == null || _renderer == null) return;
        float dynOriginX = sceneAnchorX;
        float dynOriginY = sceneAnchorY;
        if (WorldLockGi)
        {
            dynOriginX = MathF.Floor(MathF.Floor(sceneAnchorX) / 16f) * 16f;
            dynOriginY = MathF.Floor(MathF.Floor(sceneAnchorY) / 16f) * 16f;
        }
        int dynVerts = DynamicLightCapture.BuildVertices(
            dynOriginX, dynOriginY,
            _state.TilesX, _state.TilesY, _state.GiW, _state.GiH,
            out float[] dVerts);
        _renderer.UploadStaticEmitIfDirty(
            DynamicLightCapture.StaticEmitData,
            DynamicLightCapture.StaticEmitDhData,
            DynamicLightCapture.StaticEmitW,
            DynamicLightCapture.StaticEmitH,
            DynamicLightCapture.StaticEmitVersion);
        _state.HasStaticLitWalls = DynamicLightCapture.HasStaticLitWalls;
        _layers.UploadTileDynLights(
            DynamicLightCapture.TileDynData,
            DynamicLightCapture.TileDynW,
            DynamicLightCapture.TileDynH,
            DynamicLightCapture.TileDynHasUpload,
            DynamicLightCapture.TileDynUploadMinX,
            DynamicLightCapture.TileDynUploadMinY,
            DynamicLightCapture.TileDynUploadMaxX,
            DynamicLightCapture.TileDynUploadMaxY);
        _layers.RenderDynamicLights(dVerts, dynVerts, _state.GiW, _state.GiH,
            DynamicLightCapture.TileDynHash, DynamicLightCapture.TileDynActive);
        RcProfiler.GpuTimestamp(GpuTimestampPoint.DynLightRasterEnd);
        _renderer.DynamicLight = _layers.DynamicLight;
        _renderer.DynamicLightDirty = _layers.DynamicLightDirty;
        _renderer.EntityDirty = _layers.EntityDirty;
        _renderer.DynLayerDirty = _layers.DynLayerDirty;
        _dynLightsPreparedThisFrame = true;
    }

    public void SetEmitMaskProvider(Func<IntPtr, (bool Cacheable, byte[] Data, int W, int H)> provider)
        => _layers?.SetEmitMaskProvider(provider);

    public IntPtr TileG0Srv => _layers?.Merged?.Srv?.NativePointer ?? IntPtr.Zero;

    public IntPtr DebugRes => _ctx?.DebugTarget?.Tex.NativePointer ?? IntPtr.Zero;

    /// <summary>Size of the debug target last rendered (the texture DebugRes points at).</summary>
    public int DebugW => (int)(_ctx?.DebugTarget?.Tex.Description.Width ?? 0);
    public int DebugH => (int)(_ctx?.DebugTarget?.Tex.Description.Height ?? 0);
    public IntPtr DebugSrv => _ctx?.DebugTarget?.Srv.NativePointer ?? IntPtr.Zero;

    // ---- analytic sky dome (drawn by the main assembly's sky hook) ----
    public IntPtr SkyDomeRes => _renderer?.SkyDomeRes ?? IntPtr.Zero;
    public IntPtr SkyDomeSrv => _renderer?.SkyDomeSrv ?? IntPtr.Zero;
    public int SkyDomeW => _renderer?.SkyDomeW ?? 0;
    public int SkyDomeH => _renderer?.SkyDomeH ?? 0;
    public bool RenderSkyDome(float[] f, int w, int h) => _renderer?.RenderSkyDome(f, w, h) ?? false;
    public bool DumpSkyDome(string path) => _renderer?.DumpSkyDome(path) ?? false;

    // ---- pre-baked directional cloud reshading ----
    public IntPtr CloudAtlasRes => _renderer?.CloudAtlasRes ?? IntPtr.Zero;
    public IntPtr CloudAtlasSrv => _renderer?.CloudAtlasSrv ?? IntPtr.Zero;
    public int CloudAtlasW => _renderer?.CloudAtlasW ?? 0;
    public int CloudAtlasH => _renderer?.CloudAtlasH ?? 0;
    public bool BeginCloudAtlas(float[] frameFloats, int atlasW, int atlasH)
        => _renderer?.BeginCloudAtlas(frameFloats, atlasW, atlasH) ?? false;
    public bool DispatchCloudSlice(IntPtr srcNative, int w, int h, int dstX, int dstY,
        float centerX, float centerY, float scale, float aerialWeight,
        float rotationRad, float flipX, bool isOvercast, float depthTier = 0f)
        => _renderer?.DispatchCloudSlice(srcNative, w, h, dstX, dstY,
            centerX, centerY, scale, aerialWeight, rotationRad, flipX, isOvercast, depthTier) ?? false;
    public void EndCloudAtlas() => _renderer?.EndCloudAtlas();

    /// <summary>Create the host wrapper + renderer + debug target. Main thread only.</summary>
    public void Init(IntPtr fna3dDevice, IntPtr d3d11Device, IntPtr d3d11Context,
        int screenW, int screenH, Func<string, byte[]> loadCso)
    {
        try
        {
            _ctx = new HostContext(d3d11Device, d3d11Context, loadCso);
            _ctx.EnsureDebugTarget();
            RcProfiler.InitGpu(_ctx.Device, _ctx.Ctx);
            _layers = new LayerGbuffer(_ctx);
            _renderer = new RadianceRenderer(_ctx);
            _renderer.SetSharedGraphicsStateScope(_layers.StateScope);
            _renderer.G0 = _layers.Merged;
            ApplyEnvTuning();
            Log.Info("RadianceRenderer created (D3D11 backend, relight pipeline ready)");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void InvalidateNativeCaches()
    {
        ReleaseShiftResources();
        _layers?.ClearSrvCache();
        _ctx?.InvalidateBorrowedCaches();
    }


    /// <summary>Dump every stage of our own GI pipeline as PNG (diagnostics only).</summary>
    public void DumpPasses(string dir) => _renderer?.DumpPasses(dir);

    /// <summary>Capture each cascade level during the next frame (ping-pong hides them).</summary>
    public void CaptureCascadeLevels(string dir) => _renderer?.CaptureNextFrameLevels(dir);

    /// <summary>Point one layer albedo slot at a vanilla layer RT.
    /// Index order is fixed: 0 = wallTarget, 1 = tile2Target, 2 = tileTarget,
    /// 3 = waterTarget.
    ///
    /// This is a VIEW, not a copy: the merge samples vanilla's render target through an SRV.
    /// Four CopyResource calls of 2816x2048 per frame - ~92 MB/frame, 5.5 GB/s at 60 fps -
    /// produced a bit-identical image (the merge reads albedo with `.Load`, a plain texel
    /// fetch, so an SRV on the same resource in the same format cannot change a pixel).
    /// Verified on screen; the copied-texture path was removed rather than kept as a switch.</summary>
    public void PushLayerRt(int idx, IntPtr native, int w, int h)
    {
        if (_ctx == null || _renderer == null || native == IntPtr.Zero) return;
        if (!_renderer.GiInitialized) return;
        _ctx.SetLayerSource(idx, native, w, h);
    }

    /// <summary>Diagnostic knobs that can be flipped without a rebuild:
    /// RC_RELIGHT_DEBUG=1 light field only, =2 albedo only; RC_LIGHT_SCALE=f multiplier.</summary>
    private void ApplyEnvTuning()
    {
        string dbg = Environment.GetEnvironmentVariable("RC_RELIGHT_DEBUG");
        if (int.TryParse(dbg, out int d)) _renderer.RelightDebug = d;
        string ls = Environment.GetEnvironmentVariable("RC_LIGHT_SCALE");
        if (float.TryParse(ls, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float s))
            _renderer.RelightLightScale = s;
        Log.Info($"relight tuning: debug={_renderer.RelightDebug} lightScale={_renderer.RelightLightScale} worldLockGi={WorldLockGi}");
    }

    /// <summary>Screen resize: the pass targets follow the captured RT's size and
    /// format, so they are rebuilt on the next ApplyScreen.</summary>
    public void Resize(int w, int h) { }

    // ------------------------------------------------- native render-target scroll
    // The dirty-rectangle band executor used to shift a layer's persistent content by binding a
    // scratch target and drawing two full-target SpriteBatch quads (~6.3 Mpx each). The content
    // translation is a pure texel copy, so copy ONLY the overlapping box on FNA's own immediate
    // context: no render-target rebinding, no fill, no SpriteBatch flush.
    //
    // Sign convention is RtScroll's (verified against the existing SpriteBatch path):
    // dx/dy is the displacement of the CONTENT, i.e. (old anchor - new anchor). Camera moves
    // right => dx < 0 => the old pixels at srcX = -dx move to dstX = 0.
    private ID3D11Texture2D _shiftScratch;
    private int _shiftW, _shiftH;
    private Format _shiftFormat = Format.Unknown;
    // Wrappers on FNA-owned textures are never disposed (their destructor must not release the
    // game's own resource); one cache entry per layer target keeps the shift path allocation-free.
    private readonly Dictionary<IntPtr, ID3D11Texture2D> _shiftSources = new();

    private ID3D11Texture2D ShiftSource(IntPtr native)
    {
        if (_shiftSources.TryGetValue(native, out ID3D11Texture2D tex)) return tex;
        if (_shiftSources.Count > 8) _shiftSources.Clear();   // targets rebuilt repeatedly
        tex = new ID3D11Texture2D(native);
        _shiftSources[native] = tex;
        return tex;
    }

    private readonly Vortice.RawRect[] _clearRectBuf = new Vortice.RawRect[1];

    /// <summary>
    /// Single-copy ping-pong shift between two FNA-owned textures (1 CopySubresourceRegion instead
    /// of 2 via _shiftScratch). Caller swaps the active RenderTarget2D field on success.
    /// </summary>
    public bool TryShiftNativeRtTo(IntPtr srcNative, IntPtr dstNative, int w, int h, int dx, int dy)
    {
        if (_ctx == null || srcNative == IntPtr.Zero || dstNative == IntPtr.Zero || w <= 0 || h <= 0) return false;
        if (dx == 0 && dy == 0) return true;
        int copyW = w - Math.Abs(dx), copyH = h - Math.Abs(dy);
        if (copyW <= 0 || copyH <= 0) return false;
        int srcX = dx < 0 ? -dx : 0;
        int dstX = dx > 0 ? dx : 0;
        int srcY = dy < 0 ? -dy : 0;
        int dstY = dy > 0 ? dy : 0;
        try
        {
            var src = ShiftSource(srcNative);
            var dst = ShiftSource(dstNative);
            if (src.Description.SampleDescription.Count > 1) return false;
            _ctx.Ctx.CopySubresourceRegion(dst, 0u, (uint)dstX, (uint)dstY, 0u, src, 0u,
                new Box(srcX, srcY, 0, srcX + copyW, srcY + copyH, 1));
            return true;
        }
        catch (Exception e)
        {
            Log.Info("[scroll] ping-pong native shift failed: " + e.Message);
            return false;
        }
    }

    /// <summary>Hardware partial-rect clear on an FNA-owned RT via D3D11.1 ClearView (zero SpriteBatch/RT switch).</summary>
    public bool TryClearNativeRtRect(IntPtr rtNative, int x, int y, int w, int h)
    {
        var ctx1 = _ctx?.Ctx1;
        if (ctx1 == null || rtNative == IntPtr.Zero || w <= 0 || h <= 0) return false;
        var rtv = _ctx.GetOrCreateBorrowedRtv(rtNative);
        if (rtv == null) return false;
        _clearRectBuf[0] = new Vortice.RawRect(x, y, x + w, y + h);
        ctx1.ClearView(rtv, new Color4(0f, 0f, 0f, 0f), _clearRectBuf);
        return true;
    }

    /// <summary>
    /// Copy the overlap of an FNA-owned texture onto itself, offset by (dx, dy) texels.
    /// The caller erases and repaints exactly the newly exposed bands, so texels outside the
    /// overlap are intentionally left untouched. Returns false for unsupported input, which makes
    /// <see cref="RadianceCascadesTML.RtScroll"/> use its SpriteBatch fallback.
    /// </summary>
    public bool TryShiftNativeRt(IntPtr nativeTexPtr, int w, int h, int dx, int dy)
    {
        if (_ctx == null || nativeTexPtr == IntPtr.Zero || w <= 0 || h <= 0) return false;
        if (dx == 0 && dy == 0) return true;
        return TryShiftTexture2D(ShiftSource(nativeTexPtr), w, h, dx, dy);
    }

    private bool TryShiftTexture2D(ID3D11Texture2D src, int w, int h, int dx, int dy)
    {
        if (_ctx == null || src == null || w <= 0 || h <= 0) return false;
        if (dx == 0 && dy == 0) return true;
        int copyW = w - Math.Abs(dx), copyH = h - Math.Abs(dy);
        if (copyW <= 0 || copyH <= 0) return false;
        int srcX = dx < 0 ? -dx : 0;
        int dstX = dx > 0 ? dx : 0;
        int srcY = dy < 0 ? -dy : 0;
        int dstY = dy > 0 ? dy : 0;

        try
        {
            Texture2DDescription desc = src.Description;
            if (desc.SampleDescription.Count > 1) return false;   // MSAA: box copies are illegal
            Format fmt = desc.Format;
            if (_shiftScratch == null || _shiftW != w || _shiftH != h || _shiftFormat != fmt)
            {
                _shiftScratch?.Dispose();
                _shiftScratch = _ctx.Device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)w,
                    Height = (uint)h,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = fmt,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.None,
                    CPUAccessFlags = CpuAccessFlags.None,
                    MiscFlags = ResourceOptionFlags.None,
                });
                _shiftW = w; _shiftH = h; _shiftFormat = fmt;
            }

            // 1. overlap only: src(srcX,srcY,copyW,copyH) -> scratch(0,0)
            // 2. overlap only: scratch(0,0,copyW,copyH) -> src(dstX,dstY)
            // Both are ordered on the immediate context, so scratch is never read while written.
            var ctx = _ctx.Ctx;
            ctx.CopySubresourceRegion(_shiftScratch, 0, 0, 0, 0, src, 0,
                new Box(srcX, srcY, 0, srcX + copyW, srcY + copyH, 1));
            ctx.CopySubresourceRegion(src, 0, (uint)dstX, (uint)dstY, 0, _shiftScratch, 0,
                new Box(0, 0, 0, copyW, copyH, 1));
            return true;
        }
        catch (Exception e)
        {
            Log.Info("[scroll] native shift failed: " + e.Message);
            return false;
        }
    }

    private void ReleaseShiftResources()
    {
        try { _shiftScratch?.Dispose(); } catch { }
        _shiftScratch = null;
        _shiftW = _shiftH = 0;
        _shiftFormat = Format.Unknown;
        _shiftSources.Clear();   // never dispose these: they wrap FNA-owned textures
    }

    /// <summary>Resize the GI domain and cascade depth matching the optimal solve.</summary>
    public void ResizeGiDomain(int tilesX, int tilesY, int giW, int giH, int cascadeCount, int maxAtlasShift)
    {
        _state.TilesX = tilesX;
        _state.TilesY = tilesY;
        _state.GiW = giW;
        _state.GiH = giH;
        _state.CascadeCount = cascadeCount;
        _state.MaxAtlasShift = maxAtlasShift;
        _state.GridVersion++;
        _state.TeleportVersion++;
        Log.Info($"[rc] domain resized: {tilesX}x{tilesY} tiles, GI {giW}x{giH}, casc={cascadeCount}, maxShift={maxAtlasShift}");
    }

    /// <summary>Record one GI frame. Main thread.</summary>
    public void Frame(float playerX, float playerY, float playerW, float playerH,
        int facing, bool lantern, float camX, float camY, float camZoom,
        float dayHours, float timeSec, int screenW, int screenH,
        float skyLineGridY, float skyFadeTiles,
        float sceneAnchorX, float sceneAnchorY,
        float hellLineGridY = -100f, float hellPulse = 0.55f,
        float frameDtSec = 1f / 60f,
        float marginLeftTiles = 0f, float marginRightTiles = 0f,
        float marginTopTiles = 0f, float marginBotTiles = 0f,
        uint simTick = 0)
    {
        bool timingGap = frameDtSec <= 0f || frameDtSec > 0.25f || float.IsNaN(frameDtSec);
        float dt = timingGap ? (1f / 60f) : Math.Clamp(frameDtSec, 1f / 300f, 0.25f);
        bool zoomChanged = _haveCamState && MathF.Abs(camZoom - _lastCamZoom) > 0.002f;
        float instVxTiles = 0f, instVyTiles = 0f;
        if (_haveCamState && !timingGap && !_pendingTeleport)
        {
            float camDx = camX - _lastCamX;
            float camDy = camY - _lastCamY;
            instVxTiles = camDx / (16f * dt);
            instVyTiles = camDy / (16f * dt);
            _emaCamVelXTiles = _emaCamVelXTiles * 0.75f + instVxTiles * 0.25f;
            _emaCamVelYTiles = _emaCamVelYTiles * 0.75f + instVyTiles * 0.25f;
        }
        else
        {
            _emaCamVelXTiles = 0f;
            _emaCamVelYTiles = 0f;
        }
        _lastCamX = camX;
        _lastCamY = camY;
        _lastCamZoom = camZoom;
        _haveCamState = true;
        _state.CamInstVelXTilesPerSec = instVxTiles;
        _state.CamInstVelYTilesPerSec = instVyTiles;
        _state.CamEmaVelXTilesPerSec = _emaCamVelXTiles;
        _state.CamEmaVelYTilesPerSec = _emaCamVelYTiles;
        _state.MarginLeftTiles = marginLeftTiles;
        _state.MarginRightTiles = marginRightTiles;
        _state.MarginTopTiles = marginTopTiles;
        _state.MarginBotTiles = marginBotTiles;
        _state.FrameDtSec = dt;
        _state.ViewportDiscontinuity = timingGap || _pendingTeleport;
        _state.ZoomChanged = zoomChanged;

        _state.SkyLineGridY = skyLineGridY;
        _state.SkyFadeTiles = skyFadeTiles > 0.5f ? skyFadeTiles : 1f;
        // Vanilla ApplyHellLight: L = 0.55 + 0.08 * sin(2t), sRGB = (L, 0.6L, 0.2L).
        // Linearize to canonical GI radiance units so open-background Underworld blocks
        // match vanilla's magma illumination after Relight gamma 1/2.2.
        float hl = Math.Clamp(hellPulse, 0.20f, 1.0f);
        float hellR = MathF.Pow(hl, 2.2f);
        float hellG = MathF.Pow(hl * 0.60f, 2.2f);
        float hellB = MathF.Pow(hl * 0.20f, 2.2f);
        _state.HellLineGridY = hellLineGridY;
        _state.HellR = hellR;
        _state.HellG = hellG;
        _state.HellB = hellB;
        var p = _state.Player;
        p.X = playerX; p.Y = playerY;
        p.Width = playerW; p.Height = playerH;
        p.Facing = facing;
        p.LanternOn = lantern;
        _state.Solar = SkyTakeover.SampleSolar(dayHours);
        var amb = _state.Solar.AmbientFloor;
        _renderer.RelightSkyLine = skyLineGridY;
        _renderer.RelightHellLine = hellLineGridY;
        float hellGain = _renderer.Features.SunSkyLight ? 1f : 0f;
        _renderer.RelightHellR = hellR * hellGain;
        _renderer.RelightHellG = hellG * hellGain;
        _renderer.RelightHellB = hellB * hellGain;
        _renderer.RelightAmbientR = Math.Max(amb[0], 0.0020f);
        _renderer.RelightAmbientG = Math.Max(amb[1], 0.0025f);
        _renderer.RelightAmbientB = Math.Max(amb[2], 0.0040f);
        // SharpPort composite inputs: sun direction/colour drive the pseudo-PBR
        // light direction and the specular response of the deferred pass
        var sol = _state.Solar;
        _renderer.RelightSunAngle = sol.SunDirection;
        float openSunR = sol.SunColor[0];
        float openSunG = sol.SunColor[1];
        float openSunB = sol.SunColor[2];
        if (sol.SkyTakeoverActive)
        {
            // Match RcCascade.hlsl's chromatic sky dome + direct sun open-sky hemisphere average
            float avgR = sol.SkyHorizon[0] * 0.54f + sol.SkyZenith[0] * 0.46f + amb[0] * 0.20f;
            float avgG = sol.SkyHorizon[1] * 0.54f + sol.SkyZenith[1] * 0.46f + amb[1] * 0.20f;
            float avgB = sol.SkyHorizon[2] * 0.54f + sol.SkyZenith[2] * 0.46f + amb[2] * 0.20f;
            float lumaSun = 0.2126f * openSunR + 0.7152f * openSunG + 0.0722f * openSunB;
            float lumaSky = Math.Max(1e-4f, 0.2126f * avgR + 0.7152f * avgG + 0.0722f * avgB);
            float norm = Math.Clamp(lumaSun / lumaSky, 0f, 8f);
            openSunR = avgR * norm * 0.55f + openSunR * 0.45f;
            openSunG = avgG * norm * 0.55f + openSunG * 0.45f;
            openSunB = avgB * norm * 0.55f + openSunB * 0.45f;
        }
        _renderer.RelightSunR = openSunR;
        _renderer.RelightSunG = openSunG;
        _renderer.RelightSunB = openSunB;
        var feat = _renderer.Features;
        // 2.5D participating media + Tyndall shafts (unified across SkyTakeover ON and OFF):
        // Couples diurnal moisture, weather humidity/rain lag, aerosol load, and BiomeStyleRegistry.
        if (SkySettings.FogEnabled && (SkySettings.FogAuto || SkySettings.FogStrength > 0.001f))
        {
            var env = SkyTakeover.Instance != null ? SkyTakeover.Env : SkyEnvironment.SampleStandalone();
            BiomeStyleRegistry.EvaluateBlended(env, out var bStyle);
            float baseAerosol = sol.SkyTakeoverActive && SkyTakeover.Preset != null
                ? SkyTakeover.Preset.AerosolDensity.Evaluate(env.TimeHours24)
                : FogDynamics.DiurnalAerosolBaseline(env.TimeHours24);
            var horLin = (SkyTakeover.Active && SkyTakeover.HasState)
                ? SkyTakeover.Resolved.Horizon
                : new Microsoft.Xna.Framework.Vector3(sol.SkyHorizon[0], sol.SkyHorizon[1], sol.SkyHorizon[2]);
            var fog = FogDynamics.Evaluate(env, bStyle, baseAerosol, horLin);

            float fogMaster = Math.Clamp(_fogFinalScale, 0f, 2f);
            if (fogMaster <= 0.001f)
            {
                _renderer.RelightFogStrength = 0f;
            }
            else if (SkySettings.FogAuto)
            {
                _renderer.RelightFogStrength = Math.Clamp(fog.FogStrength * fogMaster, 0f, 1f);
                _renderer.RelightFogSigma = Math.Clamp(fog.FogSigma, 0f, 6f);
                _renderer.RelightFogKnee = Math.Clamp(fog.FogKnee, 0.005f, 1f);
                _renderer.RelightFogDepth = Math.Clamp(fog.FogDepth, 0.05f, 4f);
                _renderer.RelightFogTyndall = Math.Clamp(fog.FogTyndall, 0f, 2f);
            }
            else
            {
                _renderer.RelightFogStrength = Math.Clamp(SkySettings.FogStrength * fogMaster, 0f, 1f);
                _renderer.RelightFogSigma = Math.Clamp(fog.FogSigma * SkySettings.FogDensityScale, 0f, 6f);
                _renderer.RelightFogKnee = Math.Clamp(SkySettings.FogKnee, 0.005f, 1f);
                _renderer.RelightFogDepth = Math.Clamp(SkySettings.FogDepthScale, 0.05f, 4f);
                _renderer.RelightFogTyndall = Math.Clamp(SkySettings.FogTyndallScale, 0f, 2f);
            }
            _renderer.RelightFogAlbR = Math.Clamp(fog.FogAlbedo.X, 0f, 1f);
            _renderer.RelightFogAlbG = Math.Clamp(fog.FogAlbedo.Y, 0f, 1f);
            _renderer.RelightFogAlbB = Math.Clamp(fog.FogAlbedo.Z, 0f, 1f);
        }
        else
        {
            _renderer.RelightFogStrength = 0f;
        }
        _renderer.RelightAbsorptionScale = feat.AcrylicAbsorption ? _state.Absorption : 0f;
        _renderer.RelightBlockExtinction = feat.BlockExtinction ? _state.BlockExtinction : 0f;
        _renderer.RelightSpecularScale = 0f;
        _renderer.RelightScatterWeight = feat.SssScatter ? _state.Scatter : 0.22f;
        _renderer.RelightBloom = feat.Bloom ? _state.Bloom : 0f;
        _renderer.RelightExposure = _state.Exposure;
        _renderer.RelightToneMap = _state.ToneMap;
        _renderer.RelightConservativeFusion = feat.ConservativeFusion ? 1f : 0f;
        _renderer.RelightSelfGlowLerp = feat.CoreSelfGlowLerp ? 1f : 0f;
        _state.Time = timeSec;
        _state.DebugMode = 4; // vanilla-replacement ratio (ourLight / vanillaLight)

        // TileDrawing/WallDrawing rasterise world layers with (int)screenPosition, so TileG0 and
        // tileTarget start at floor(sceneAnchor) even when vanilla's Main.sceneTilePos carries
        // frac(screenPosition). Use that exact floored origin for both AnchorDelta and BlockAlign.
        float alignedAnchorX = MathF.Floor(sceneAnchorX);
        float alignedAnchorY = MathF.Floor(sceneAnchorY);

        // Grid-space shift of the GI origin since the last frame, so the temporal history
        // and the block-light feedback can be re-sampled instead of re-interpreted.
        // gx = (worldX - anchorX)/16 and gy = tilesY - (worldY - anchorY)/16, so a world
        // point moves by (-dX/16, +dY/16) in grid tiles when the anchor moves by dA.
        bool isTeleport = _pendingTeleport;
        if (_haveAnchor)
        {
            float dx = (alignedAnchorX - _lastAnchorX) / 16f;
            float dy = -(alignedAnchorY - _lastAnchorY) / 16f;
            // a teleport / resize is a discontinuity, not a reprojection
            if (isTeleport || MathF.Abs(dx) > 16f || MathF.Abs(dy) > 16f)
            {
                isTeleport = true;
                _state.AnchorDeltaX = _state.AnchorDeltaY = 0f;
                _state.TeleportVersion++;
                _renderer?.InvalidateStaticCache();
            }
            else
            {
                _state.AnchorDeltaX = Math.Clamp(dx, -16f, 16f);
                _state.AnchorDeltaY = Math.Clamp(dy, -16f, 16f);
            }
        }
        else
        {
            _state.AnchorDeltaX = _state.AnchorDeltaY = 0f;
            if (isTeleport)
            {
                _state.TeleportVersion++;
                _renderer?.InvalidateStaticCache();
            }
            _haveAnchor = true;
        }

        // BlockLight lives on its own world-16px-aligned tile grid so its texels stay locked to
        // physical Terraria tiles across sub-tile camera moves and PrevLightTex uses integer Load.
        int blTileX = (int)MathF.Floor(alignedAnchorX / 16f);
        int blTileY = (int)MathF.Floor(alignedAnchorY / 16f);
        _state.BlockAlignOffX = alignedAnchorX / 16f - blTileX;
        _state.BlockAlignOffY = blTileY + 1f - alignedAnchorY / 16f;
        _state.BlockTileX = blTileX;
        _state.BlockTileY = blTileY;
        if (WorldLockGi)
        {
            // Lock the GI FBO onto exact world-16px tiles (blTileX, blTileY), matching BlockLight:
            //   GiRectX = -(alignedAnchorX/16 - blTileX) in (-1, 0]
            //   GiRectY = +(alignedAnchorY/16 - blTileY) in [0, 1)
            _state.GiRectX = -_state.BlockAlignOffX;
            _state.GiRectY = 1f - _state.BlockAlignOffY;
        }
        else
        {
            _state.GiRectX = 0f;
            _state.GiRectY = 0f;
        }
        if (!_haveBlOrigin || isTeleport)
        {
            _state.BlockDeltaX = 0;
            _state.BlockDeltaY = 0;
            _haveBlOrigin = true;
        }
        else
        {
            _state.BlockDeltaX = blTileX - _lastBlTileX;
            _state.BlockDeltaY = -(blTileY - _lastBlTileY);
        }
        _lastBlTileX = blTileX;
        _lastBlTileY = blTileY;

        _pendingTeleport = false;
        _lastAnchorX = alignedAnchorX;
        _lastAnchorY = alignedAnchorY;

        if (!_dynLightsPreparedThisFrame)
            PrepareDynamicLights(sceneAnchorX, sceneAnchorY);
        _dynLightsPreparedThisFrame = false;

        // Layer captures and PrepareDynamicLights can run before Frame; refresh the dirty
        // signals here so RecordFrame always sees the current frame's captures.
        _renderer.EntityDirty = _layers.EntityDirty;
        _renderer.DynLayerDirty = _layers.DynLayerDirty;
        _renderer.DynamicLightDirty = _layers.DynamicLightDirty;
        _renderer.GeoContentVer = _layers.GeoContentVersion;
        _renderer.EmitContentVer = _layers.EmitContentVersion;
        _renderer.EntityContentVer = _layers.EntityContentVersion;
        _renderer.DynContentVer = _layers.DynContentVersion;
        _state.SimTick = simTick;

        _renderer.RecordFrame(_state, screenW, screenH);

        // The immediate context executes in order: the light field, the block light
        // and the temporal history are already correct for the relight passes that
        // follow later in the same frame. No flush, no fence.
        if (_giFrames++ < 3)
            Log.Info($"[rc] gi frame {_giFrames}: {_state.TilesX}x{_state.TilesY} grid, " +
                $"fbo {_renderer.GiInitialized} prec={_state.PrecisionScale} casc={_state.CascadeCount}");
    }

    /// <summary>
    /// Push the quality panel values into GameState / GiFeatures. Layout must
    /// match QualityPanel.Rows in the main assembly.
    /// </summary>
    public void ApplySettings(float[] v, bool deferGiResize = false)
    {
        if (v == null) return;
        var f = _renderer.Features;
        _state.CascadeCount = Math.Clamp((int)MathF.Round(v[CascadeCountRow]), 3, 12);
        _state.IntervalLength = Math.Clamp(v[CascadeIntervalRow], 0.5f, 4f);
        int newPrec = Math.Clamp((int)MathF.Round(v[PrecisionRow]), 1, 8);
        if (!deferGiResize)
        {
            _state.PrecisionScale = newPrec;
            if (_state.TilesX > 0 && _state.TilesY > 0)
            {
                _state.GiW = _state.TilesX * _state.PrecisionScale;
                _state.GiH = _state.TilesY * _state.PrecisionScale;
            }
        }
        _state.Exposure = Math.Clamp(v[ExposureRow], 0.05f, 4f);
        _state.ToneMap = Math.Clamp((int)MathF.Round(v[ToneMappingRow]), 0, 3);
        _state.Bloom = Math.Clamp(v[BloomRow], 0f, 2f);
        _renderer.RelightLightScale = Math.Clamp(v[LightScaleRow], 0.05f, 8f);
        _state.Absorption = Math.Clamp(v[BlockAbsorptionRow], 0f, 4f);
        _state.BlockExtinction = Math.Clamp(v[BlockExtinctionRow], 0f, 2f);
        _state.Scatter = Math.Clamp(v[ScatterSSSRow], 0f, 4f);
        f.TemporalResolve = v[TemporalResolveRow] > 0.5f;
        f.BlockLight = v[BlockLightRow] > 0.5f;
        f.SunSkyLight = v[SunSkyLightRow] > 0.5f;
        // v[DiffuseBounceRow] is a CONTINUOUS secondary-bounce strength (0.00 .. 0.30), not a bool:
        // the UI exposes it as a slider and 0 disables the feature.
        float bounceVal = Math.Clamp(v[DiffuseBounceRow], 0f, 0.30f);
        f.DiffuseBounce = bounceVal > 0.001f;
        _state.DiffuseBounceScale = bounceVal;
        f.MergeFixMode = Math.Clamp((int)MathF.Round(v[BilinearFixRow]), 0, 4);
        f.PbrSpecular = false;
        f.DirtySkipJfa = v[DirtySkipJfaRow] > 0.5f;
        _renderer.RelightDebug = Math.Clamp((int)MathF.Round(v[RelightViewRow]), 0f, 16f);
        _renderer.DebugView = Math.Clamp((int)MathF.Round(v[DebugThumbnailRow]), 0, 9);
        f.EmitterSelfSat = v[EmitterSelfSatRow] > 0.5f;
        f.MultiLightSoftCap = v[MultiLightSoftCapRow] > 0.5f;
        f.ConservativeFusion = v[ConservativeFusionRow] > 0.5f;
        f.CoreSelfGlowLerp = v[CoreSelfGlowLerpRow] > 0.5f;
        // The AdditiveLight row was retired outright (see Relight.hlsl). Background walls now
        // always shade exactly like the additive scale = 0 case, with no separate add term.
        f.SolidAnalytic = v[SolidAnalyticRow] > 0.5f;
        f.SkyTaps = Math.Clamp((int)MathF.Round(v[SkyTapsRow]), 1, 3);
        f.MarchCapScale = Math.Clamp(v[MarchCapScaleRow], 0.1f, 1f);
        f.SkyEscapeDepth = Math.Clamp(v[SkyEscapeDepthRow], 0.5f, 24f);
        f.SunEscapeDepth = Math.Clamp(v[SunEscapeDepthRow], 2f, 48f);
        f.SkyWindowGain = Math.Clamp(v[SkyWindowGainRow], 0f, 1f);
        f.MultiLightKnee = Math.Clamp(v[MultiLightKneeRow], 0.10f, 2.50f);
        f.MultiLightShoulder = Math.Clamp(v[MultiLightShoulderRow], 0.10f, 3.00f);
        f.Bloom = v[BloomEnabledRow] > 0.5f;
        _renderer.RelightRimLightScale = Math.Clamp(v[RimLightRow], 0f, 2f);
        _renderer.RelightFilterBgLocalGi = Math.Clamp(MathF.Round(v[FilterBgLocalGiRow]), 0f, 2f);
        _fogFinalScale = Math.Clamp(v[FogFinalScaleRow], 0f, 2f);
        f.WindowLightGain = Math.Clamp(v[WindowLightRow], 0f, 2f);
        _renderer.BlockLightEmitScale = Math.Clamp(v[BlEmitScaleRow], 0f, 1.5f);
        _renderer.BlockLightMipMix = Math.Clamp(v[BlMipMixRow], 0f, 1f);
        _renderer.BlockLightAirSpread = Math.Clamp(v[BlAirSpreadRow], 0f, 1.5f);
        _renderer.BlockLightPersistence = Math.Clamp(v[BlPersistenceRow], 0f, 1f);
        _renderer.RelightBlGain = Math.Clamp(v[BlGainRow], 0f, 1.5f);
        _renderer.RelightBlAirWallMask = Math.Clamp(v[BlAirWallMaskRow], 0f, 1f);
        _renderer.RelightBlDecoEntMask = Math.Clamp(v[BlDecoEntMaskRow], 0f, 1f);
        _renderer.RelightBlSolidSurfMask = Math.Clamp(v[BlSolidSurfMaskRow], 0f, 1f);
        bool subTileOn = v[SubTileEmittersRow] > 0.5f;
        if (DynamicLightCapture.UseSubTileStaticEmit != subTileOn)
        {
            DynamicLightCapture.UseSubTileStaticEmit = subTileOn;
            DynamicLightCapture.MarkStaticDirty();
            _layers?.ClearEmitMaskCache();
            _layers?.MarkStaticDirty();
            _renderer?.InvalidateStaticCache();
            _state.GridVersion++;
        }
        bool coneOn = v[ConeEmitRow] > 0.5f;
        if (f.ConeEmit != coneOn)
        {
            f.ConeEmit = coneOn;
            _renderer?.InvalidateJfa();
            _state.GridVersion++;
        }
        f.Classic4xCascades = v[Classic4xRow] > 0.5f;
        bool subFilterOn = v[SubpixelEmitFilterRow] > 0.5f;
        if (f.SubpixelEmitFilter != subFilterOn)
        {
            f.SubpixelEmitFilter = subFilterOn;
            _renderer?.InvalidateJfa();
            _state.GridVersion++;
        }
        _renderer.BlockLightSolidSpread = Math.Clamp(v[BlSolidSpreadRow], 0f, 1.5f);
        _renderer.RelightWaterCaustics = v[WaterCausticsRow] > 0.5f ? 1f : 0f;
        f.AdaptiveBilinear4x = v[AdaptiveBilinear4xRow] > 0.5f;
        f.AdaptiveConeStep = v[AdaptiveConeStepRow] > 0.5f;
        f.Barycentric3x = v[Barycentric3xRow] > 0.5f;
        f.SdfTubeClearance = v[SdfTubeClearanceRow] > 0.5f;
        f.RefRaymarchSpp = ((int)MathF.Round(v[RefRaymarchRow])) switch
        {
            1 => 64,
            2 => 256,
            3 => 512,
            4 => 1024,
            _ => 0,
        };
        int newAmortMode = Math.Clamp((int)MathF.Round(v[CascadeAmortModeRow]), 0, 2);
        if (f.CascadeAmortMode != newAmortMode)
        {
            f.CascadeAmortMode = newAmortMode;
            _renderer?.InvalidateCascadeAmortization();
            if (newAmortMode > 0) RcProfiler.RequestCalibration(12);
        }
        f.CascadeAmortMarginBudget = Math.Clamp(v[CascadeAmortMarginRow], 0.10f, 1.00f);
        int newPeriod = Math.Clamp((int)MathF.Round(v[CascadeAmortPeriodRow]), 0, 3) switch
        {
            1 => 2,
            2 => 3,
            3 => 4,
            _ => 0,
        };
        int newAux = Math.Clamp((int)MathF.Round(v[AmortAuxPassesRow]), 0, 2);
        if (f.CascadeAmortPeriod != newPeriod || f.AmortAuxPasses != newAux)
        {
            f.CascadeAmortPeriod = newPeriod;
            f.AmortAuxPasses = newAux;
            _renderer?.InvalidateCascadeAmortization();
            if (f.CascadeAmortMode > 0) RcProfiler.RequestCalibration(12);
        }
        DynamicLightCapture.MinGiRadius = f.SubpixelEmitFilter ? 1.55f : 0f;
        DynamicLightCapture.WindowLightGain = f.SunSkyLight ? f.WindowLightGain : 0f;
    }

    /// <summary>True when the solid-interior integrator runs the analytic (B) path.
    /// Read by the [stat] log line so an A/B run says which side it measured.</summary>
    public bool SolidAnalytic => _renderer?.Features.SolidAnalytic ?? false;

    /// <summary>Sky-window taps per ray segment currently in effect (1..3), for the [stat] line.</summary>
    public int SkyTaps => _renderer?.Features.SkyTaps ?? 0;

    /// <summary>Multiplier on the per-cascade march cap currently in effect (1 = shipped).</summary>
    public float MarchCapScale => _renderer?.Features.MarchCapScale ?? 1f;

    /// <summary>True when the tile-local (paper) cascade merge runs instead of the hardware
    /// bilinear tap, for the [stat] line.</summary>
    public bool BilinearFix => _renderer?.Features.BilinearFix ?? false;

    /// <summary>Diffuse sky escape depth in tiles currently in effect (2.8 = shipped).</summary>
    public float SkyEscapeDepth => _renderer?.Features.SkyEscapeDepth ?? 0f;

    /// <summary>Directional sun escape depth in tiles currently in effect (12 = shipped).</summary>
    public float SunEscapeDepth => _renderer?.Features.SunEscapeDepth ?? 0f;

    /// <summary>Skylight window transmission currently in effect (1 = shipped).</summary>
    public float SkyWindowGain => _renderer?.Features.SkyWindowGain ?? 0f;

    /// <summary>CPU-detected indoor glass window ambient light gain (0 = off, 1 = default).</summary>
    public float WindowLightGain => _renderer?.Features.WindowLightGain ?? 0f;

    /// <summary>Active cascade dual-frame amortization diagnostic summary.</summary>
    public string AmortStatusSummary => _renderer?.GetAmortStatusSummary() ?? string.Empty;

    /// <summary>Compact snapshot of active GI domain and RC knobs for diagnostic headers.</summary>
    public string DiagConfigSummary()
    {
        var f = _renderer?.Features;
        if (f == null) return string.Empty;
        return $"gi={_state.GiW}x{_state.GiH} ({_state.TilesX}x{_state.TilesY}t) prec={_state.PrecisionScale} " +
               $"casc={_state.CascadeCount} int={_state.IntervalLength:F2} fix={f.MergeFixMode} " +
               $"cone={(f.ConeEmit ? 1 : 0)} adaptBilin={(f.AdaptiveBilinear4x ? 1 : 0)} coneStep={(f.AdaptiveConeStep ? 1 : 0)} bary3={(f.Barycentric3x ? 1 : 0)} sdfTube={(f.SdfTubeClearance ? 1 : 0)} refSpp={f.RefRaymarchSpp} " +
               $"cap={f.MarchCapScale:F2} skyTaps={f.SkyTaps} {_renderer.GetAmortStatusSummary()}";
    }

    /// <summary>Runtime update of the PBR material LUT texture on the GPU and static G-buffer cache.</summary>
    public void ReloadMaterialLut()
    {
        _renderer?.ReloadMaterialLut();
        _layers?.MarkStaticDirty();
    }

    // ---------------------------------------------------------------- diag I/O
    private int _screenCalls;
    private int _giFrames;

    /// <summary>Write an RGBA byte buffer as PNG into the diagnostic directory.</summary>
    public unsafe void DumpPng(byte[] rgba, int w, int h, string name)
    {
        if (rgba == null || w <= 0 || h <= 0) return;
        string dir = DiagDir();
        Directory.CreateDirectory(dir);
        fixed (byte* p = rgba) PngDump.WriteRgbFromRgba(Path.Combine(dir, name), p, w, h, w * 4);
    }

    /// <summary>Write one frame's relight input (the captured world) and output. Called for
    /// a short run of *consecutive* frames: flicker is by definition a frame-to-frame
    /// difference, and single-frame dumps can never show it.</summary>
    public unsafe bool DumpFinalPng(string fullPath)
    {
        if (_ctx == null || _renderer == null || string.IsNullOrEmpty(fullPath)) return false;
        byte[] rgba = _ctx.ReadbackFinalScreen(out int w, out int h);
        if (rgba == null || w <= 0 || h <= 0) return false;
        string dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        fixed (byte* p = rgba)
            PngDump.WriteRgbFromRgba(fullPath, p, w, h, w * 4);
        return true;
    }

    public unsafe void DumpScreenPair(string dir, int index)
    {
        if (_ctx == null || _renderer == null) return;
        byte[] outRgba = _ctx.ReadbackFinalScreen(out int w, out int h);
        if (outRgba == null || w <= 0 || h <= 0) return;
        Directory.CreateDirectory(dir);
        byte[] inRgba = _ctx.ReadbackScreenSource();
        if (inRgba != null)
            fixed (byte* p = inRgba)
                PngDump.WriteRgbFromRgba(Path.Combine(dir, $"seq{index:00}_in.png"), p, w, h, w * 4);
        fixed (byte* p = outRgba)
            PngDump.WriteRgbFromRgba(Path.Combine(dir, $"seq{index:00}_out.png"), p, w, h, w * 4);
        if (index == 0)
            _renderer.DumpLayerGbuffers(dir, $"seq{index:00}");
    }

    private static string DiagDir() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Documents", "My Games", "Terraria", "tModLoader-logs", "radiance_spike");

    public void SetProbe(float gx, float gy)
    {
        if (_renderer == null) return;
        _renderer.RelightProbeX = gx;
        _renderer.RelightProbeY = gy;
    }

    public void SetDebugView(int mode)
    {
        if (_renderer != null) _renderer.DebugView = mode < 0 ? 0 : (mode > 9 ? 0 : mode);
    }

    /// <summary>
    /// Which view the composite pass is currently writing. Non-zero means it is writing one
    /// of the intermediate buffers instead of the relit frame, so anything captured while it
    /// is non-zero is not the picture - a dump taken in that state is unreadable as a
    /// diagnostic and reads like a catastrophic render bug (a coverage view looks like a
    /// black-and-white mask). The frame-sequence sampler pins this to 0 for that reason.
    /// </summary>
    public int RelightDebugView
    {
        get => (int)(_renderer?.RelightDebug ?? 0f);
        set { if (_renderer != null) _renderer.RelightDebug = value; }
    }

    /// <summary>Diagnostics after any GPU failure.</summary>
    public void DumpGpuDiag()
    {
        try { Log.Info($"[diag] device removed reason: {_ctx.Device.DeviceRemovedReason}"); } catch { }
    }

    /// <summary>
    /// Detour 2: screen-space GI composite. The whole finished world image is
    /// copied into one of our textures, relit by <c>Relight.hlsl</c> and copied
    /// back into the caller's render target - all on FNA's device, so both copies
    /// are plain D3D11 CopyResource calls (no shared handles, no fences).
    ///
    /// stage: 1 = identity round trip (copy in + copy back, no relight)
    ///        2 = + relight computed but the untouched input is copied back
    ///        3 = full pass (relit image copied back)
    /// Every stage leaves a valid world image on screen, so a bad stage can be
    /// identified by eye as well as from the log.
    /// </summary>
    public unsafe void ApplyScreen(IntPtr srcNative, IntPtr dstNative, int w, int h,
        float minGX, float topGY, float tileScale, int stage)
    {
        if (_renderer == null || !_renderer.GiInitialized) return;
        // The pass must run in the FNA target's own DXGI format: CopyResource
        // requires an exact match and fails silently otherwise (black world).
        Format fmt = HostContext.QueryFormat(srcNative);
        if (fmt != _screenFmtLogged)
        {
            _screenFmtLogged = fmt;
            Log.Info($"[rc] screen pass source format {fmt} (typed D3D11 views: no shader R/B swap)");
        }
        _ctx.EnsureScreenTargets(w, h, fmt);
        _ctx.SetScreenSource(srcNative, w, h);
        if (stage < 1) { RcProfiler.GpuEndFrame(); return; }
        if (stage < 2)
        {
            _ctx.CopyNative(srcNative, dstNative);         // identity round trip
            RcProfiler.GpuEndFrame();
            return;
        }
        using (RcProfiler.Measure(ProfileMetric.Cpu_RelightComposite))
        {
            var weatherSrv = _weatherActiveThisFrame ? _ctx.WeatherInSrv : null;
            var bgWeatherSrv = _bgWeatherActiveThisFrame ? _ctx.BgWeatherInSrv : null;
            ID3D11RenderTargetView dstRtv = (_directRtvEnabled && stage >= 3 && _renderer.HasDirectRtvComposite)
                ? _ctx.SetScreenDst(dstNative, w, h)
                : null;
            using (_renderer.BeginComputeBatch())
            {
                if (dstRtv != null)
                {
                    // Direct-to-RTV Pixel Shader output straight into screenTarget1:
                    // zero ScreenOut UAV write and zero CopyResource blit.
                    if (_renderer.FogCompositeActive && _ctx.ScreenRelit != null)
                    {
                        _renderer.RecordRelight(_ctx.ScreenInSrv, _ctx.ScreenRelit, w, h, minGX, topGY, tileScale,
                            swapRB: false, linearHdrOut: true, weatherSrv: weatherSrv, bgWeatherSrv: bgWeatherSrv);
                        _renderer.RecordFogCompositeToRtv(_ctx.ScreenRelit.Srv, dstRtv, w, h, minGX, topGY, tileScale,
                            swapRB: false, linearHdrIn: true);
                    }
                    else
                    {
                        _renderer.RecordRelightToRtv(_ctx.ScreenInSrv, dstRtv, w, h, minGX, topGY, tileScale,
                            swapRB: false, weatherSrv: weatherSrv, bgWeatherSrv: bgWeatherSrv);
                    }
                    _ctx.LastCompositeWasDirectRtv = true;
                }
                else
                {
                    GpuTex screenOut = _ctx.EnsureScreenOutFallback(w, h, fmt);
                    if (_renderer.FogCompositeActive && _ctx.ScreenRelit != null)
                    {
                        _renderer.RecordRelight(_ctx.ScreenInSrv, _ctx.ScreenRelit, w, h, minGX, topGY, tileScale,
                            swapRB: false, linearHdrOut: true, weatherSrv: weatherSrv, bgWeatherSrv: bgWeatherSrv);
                        _renderer.RecordFogComposite(_ctx.ScreenRelit.Srv, screenOut, w, h, minGX, topGY, tileScale,
                            swapRB: false, linearHdrIn: true);
                    }
                    else
                    {
                        _renderer.RecordRelight(_ctx.ScreenInSrv, screenOut, w, h, minGX, topGY, tileScale,
                            swapRB: false, weatherSrv: weatherSrv, bgWeatherSrv: bgWeatherSrv);
                    }
                    // Release CS bindings before CopyResource hands ScreenOut back to FNA's target.
                    _renderer.FlushComputeBindings();
                    _ctx.LastCompositeWasDirectRtv = false;
                }
            }
            RcProfiler.GpuTimestamp(GpuTimestampPoint.RelightCompositeEnd);
            if (dstRtv == null)
            {
                if (stage >= 3)
                    _ctx.CopyToNative(_ctx.ScreenOut, dstNative);
                else
                    _ctx.CopyNative(srcNative, dstNative);
            }
            RcProfiler.GpuEndFrame();
        }
        _screenCalls++;
        if (_screenCalls == 1 || (RcLog.Verbose && _screenCalls % 300 == 0))
            Log.Info($"[rc] screen GI pass #{_screenCalls} stage={stage} {w}x{h} {fmt} " +
                $"minGX={minGX:F2} topGY={topGY:F2} scale={tileScale:F6}");
        // RC_AUTOTEST: one-shot dump of what the pass actually sees and produces
        if (_autotest && (_screenCalls == 600 || _screenCalls == 601 || _screenCalls == 602))
        {
            string dir = DiagDir();
            Directory.CreateDirectory(dir);
            string tag = _screenCalls == 600 ? "in" : _screenCalls == 601 ? "out" : "dst";
            byte[] px = _screenCalls == 600 ? _ctx.ReadbackNative(srcNative, w, h)
                       : _screenCalls == 601 ? _ctx.ReadbackFinalScreen(out _, out _)
                       : _ctx.ReadbackNative(dstNative, w, h);
            if (px != null)
            {
                double[] mean = _ctx.MeanRgba(px);
                fixed (byte* p = px)
                    PngDump.WriteRgbFromRgba(Path.Combine(dir, $"frame_{tag}.png"), p, w, h, w * 4);
                Log.Info($"[rc] dumped frame_{tag}.png {w}x{h} mean=({mean[0]:F1},{mean[1]:F1},{mean[2]:F1})");
            }
        }
    }

    private Format _screenFmtLogged = Format.Unknown;

    private static readonly bool _autotest =
        Environment.GetEnvironmentVariable("RC_AUTOTEST") == "1";
    private static readonly bool _directRtvEnabled =
        Environment.GetEnvironmentVariable("RC_DIRECT_RTV") != "0";

    public void Dispose()
    {
        RcProfiler.DisposeGpu();
        ReleaseShiftResources();
        _renderer?.Dispose();
        _renderer = null;
        _layers?.Dispose();
        _layers = null;
        _ctx?.Dispose();
        _ctx = null;
    }
}
