// The project compiles with <Nullable>disable</Nullable>, but this file annotates the D3D
// resources that are created lazily and are genuinely null until then. Turning on only the
// ANNOTATION context keeps those '?' meaningful (and CS8632 quiet) without enabling flow
// analysis for a file whose fields are all assigned after construction.
#nullable enable annotations

using System;
using System.Collections.Generic;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace RadianceCascadesTML.Gpu;

/// <summary>
/// Per-layer deferred G-buffer + the merged, current-frame aligned one.
///
/// Vanilla re-renders its four world layers on different frames (renderCount 0..3), so
/// each layer needs its OWN companion geometry buffer, captured on the same frame it was
/// drawn; <see cref="Merge"/> (BuildGiGbuffer.hlsl) then re-aligns all of them onto the
/// current frame's origin. One RGBA8 texture per layer:
///
///   R = coverage        (texture alpha of the sprite that was drawn)
///   G = semantic material id (PbrMaterialRegistry.MatId)
///   B = (shape &amp; 0x0F) | ((layerIndex + 1) &lt;&lt; 4)
///   A = emissive strength 0..1 (intrinsic tile emission, glow masks = 1)
///
/// The paint order of the merge is Wall -> Tile2 -> Dynamic -> Tile -> Water, and a layer
/// only contributes where BOTH its G-buffer coverage and vanilla's own RT alpha are
/// non-zero - that double check keeps slopes, half bricks, platform ledges and hollow
/// sprite pixels exactly as vanilla drew them instead of trusting our CPU-side guess.
/// </summary>
public sealed class LayerGbuffer : IDisposable
{
    /// <summary>GPU layer indices. Must match DrawCaptureSystem.LayerIndex.</summary>
    public const int Wall = 0, Tile2 = 1, Tile = 2, Water = 3, Dynamic = 4, Entity = 5;
    public const int LayerCount = 6;

    /// <summary>G-buffer draw calls issued so far: one per texture run per layer pass. Counted
    /// because that number IS the submission half of a world-layer pass.</summary>
    internal static long Draws;

    /// <summary>Tile2 (non-solid sprites: torches, candles, lanterns, furniture) companion-buffer
    /// rasterisations so far. This is the one world-pass signal that also fires in vanilla RT
    /// mode, where <c>ManagedRtDispatcher.PassRanThisFrame</c> is never set because every call is
    /// passed through. <c>DynamicLightCapture</c> rebuilds StaticEmitTex on this cadence, so the
    /// frozen <c>st.a</c> strength normalizer is sampled in the same frame as the live
    /// <c>g0.a</c> it gates instead of drifting against it.</summary>
    internal static long Tile2Passes;

    /// <summary>Monotonic counter bumped when the Water layer's captured geometry or emission
    /// signature changes (e.g. flowing lava/shimmer), letting DynamicLightCapture skip full 22k-cell
    /// static emitter scans on stationary periodic Tile2 redraws.</summary>
    internal static long WaterChanges;

    private readonly HostContext _host;
    private readonly ID3D11Device _dev;
    private readonly ID3D11DeviceContext _ctx;

    private readonly GpuTex[] _layer = new GpuTex[LayerCount];
    private readonly ID3D11RenderTargetView[] _rtv = new ID3D11RenderTargetView[LayerCount];
    // Ping-pong spare targets allocated lazily only for layers that scroll (Tile / Wall),
    // turning the 2-copy (src -> scratch -> src) scroll into 1 single CopySubresourceRegion + swap.
    private readonly GpuTex?[] _layerAlt = new GpuTex?[LayerCount];
    private readonly ID3D11RenderTargetView?[] _rtvAlt = new ID3D11RenderTargetView?[LayerCount];
    private readonly Vortice.RawRect[] _clearRectBuf = new Vortice.RawRect[1];

    /// <summary>Per layer: the buffer is known to be empty (cleared, nothing drawn since).
    /// Lets an empty pass cost nothing while still forcing ONE clear on the transition from
    /// "had content" to "empty", and after a resize (fresh targets are uninitialised).</summary>
    private readonly bool[] _layerEmpty = new bool[LayerCount];
    // Tracks whether any caustic liquid (MatId.Water = 32 or MatId.Shimmer = 35, GBLAYER_LIQUID = 4)
    // is present in the Water layer or Dynamic layer (waterfalls), letting Relight skip 9-tap water
    // adjacency probes on dry / lava-only screens with zero visual change.
    private bool _waterHasCausticLiquid = true;
    private bool _dynHasCausticLiquid;
    public bool HasCausticLiquid => _waterHasCausticLiquid || _dynHasCausticLiquid;
    private int _w, _h;

    private GpuTex _mergedG0, _mergedAlbedo;
    private GpuTex _staticG0, _staticAlbedo;
    private GpuTex _dynMaskTex;
    private int _maskW, _maskH;
    private byte[] _dynLayerTileMask = Array.Empty<byte>();
    private byte[] _dynCurrMergedMask = Array.Empty<byte>();
    private byte[] _dynPrevMergedMask = Array.Empty<byte>();
    private byte[] _dynUnionMask = Array.Empty<byte>();
    private bool _prevMaskHasTiles;
    private int _prevMaskMinTx, _prevMaskMinTy, _prevMaskMaxTx, _prevMaskMaxTy;
    private bool _staticDirty = true;
    private bool _dynHasBounds;
    private int _dynMinX, _dynMinY, _dynMaxX, _dynMaxY;

    // Deferred dynamic light RT (giW x giH, R16G16B16A16_Float, BlendOperation.Max)
    private GpuTex _dynLight;
    private ID3D11RenderTargetView? _dynLightRtv;
    private int _dynW, _dynH;
    private bool _dynHadLight;
    private ulong _dynSig, _dynSigPrev;
    // Lightweight per-layer content signatures for all world/entity/dynamic layers.
    // Vanilla RT mode redraws 1 static layer per frame (15 Hz) even on a 100% static world,
    // which forces RecordMergeGbuffers to rebuild MergedG0 every frame. Hashing vertex content
    // cleanly separates real geometry/emitter changes from identical vanilla layer redraws so
    // Mode 2 stillness and Stage 3 auxiliary-pass caching work at full efficiency in Vanilla RT mode.
    private readonly ulong[] _layerGeoSig = new ulong[LayerCount];
    private readonly ulong[] _layerEmitSig = new ulong[LayerCount];
    private int _geoContentVersion;
    private int _emitContentVersion;
    private int _entityContentVersion;
    private int _dynContentVersion;
    private ulong _entitySig, _entitySigPrev;
    private ulong _dynLayerSig, _dynLayerSigPrev;

    // World-aligned tile-resolution dynamic light grid ((tilesX+4) x (tilesY+4), RGBA16F)
    // for integer Lighting.AddLight(int, int, ...) calls reconstructed via 4-tap B2 spline.
    private GpuTex? _tileDynLight;
    private int _tileDynW, _tileDynH;

    /// <summary>Current-frame aligned G-buffer (RGBA8, layer RT sized).</summary>
    public GpuTex Merged => _mergedG0;
    /// <summary>Current-frame aligned albedo of whatever surface is on top (RGBA8).</summary>
    public GpuTex MergedAlbedo => _mergedAlbedo;
    /// <summary>Cached static-only merge (Wall -> Tile2 -> Tile -> Water, hasWall packed).</summary>
    public GpuTex StaticG0 => _staticG0;
    public GpuTex StaticAlbedo => _staticAlbedo;
    public GpuTex DynMaskTex => _dynMaskTex;
    public bool StaticDirty => _staticDirty;
    public void ClearStaticDirty() => _staticDirty = false;
    public void MarkStaticDirty() => _staticDirty = true;
    public bool HasDynBounds => _dynHasBounds;
    public void GetDynBounds(out int minX, out int minY, out int maxX, out int maxY)
    { minX = _dynMinX; minY = _dynMinY; maxX = _dynMaxX; maxY = _dynMaxY; }

    public bool BuildAndUploadUnionDynMask(bool dynEnabled, int dynOffX, int dynOffY,
        int mod4X, int mod4Y, bool uploadToGpu,
        out int uMinTx, out int uMinTy, out int uMaxTx, out int uMaxTy)
    {
        uMinTx = int.MaxValue; uMinTy = int.MaxValue;
        uMaxTx = -1; uMaxTy = -1;
        if (_dynMaskTex == null || _maskW <= 0 || _maskH <= 0) return false;

        int mw = _maskW, mh = _maskH;
        bool currHas = false;
        int cMinTx = int.MaxValue, cMinTy = int.MaxValue, cMaxTx = -1, cMaxTy = -1;

        if (dynEnabled && _dynHasBounds)
        {
            int srcMinTx = Math.Clamp(_dynMinX >> 4, 0, mw - 1);
            int srcMinTy = Math.Clamp(_dynMinY >> 4, 0, mh - 1);
            int srcMaxTx = Math.Clamp(_dynMaxX >> 4, 0, mw - 1);
            int srcMaxTy = Math.Clamp(_dynMaxY >> 4, 0, mh - 1);
            int dx0 = -dynOffX + mod4X, dy0 = -dynOffY + mod4Y;
            int shiftTx = dx0 >> 4, shiftTy = dy0 >> 4;
            int padX = ((dx0 & 15) != 0) ? 1 : 0;
            int padY = ((dy0 & 15) != 0) ? 1 : 0;

            for (int sy = srcMinTy; sy <= srcMaxTy; sy++)
            {
                int dy = sy + shiftTy;
                if (dy + padY < 0 || dy >= mh) continue;
                int dyLo = Math.Max(0, dy);
                int dyHi = Math.Min(mh - 1, dy + padY);
                int rowBase = sy * mw;
                for (int sx = srcMinTx; sx <= srcMaxTx; sx++)
                {
                    if (_dynLayerTileMask[rowBase + sx] == 0) continue;
                    int dx = sx + shiftTx;
                    if (dx + padX < 0 || dx >= mw) continue;
                    int dxLo = Math.Max(0, dx);
                    int dxHi = Math.Min(mw - 1, dx + padX);
                    for (int ty = dyLo; ty <= dyHi; ty++)
                    {
                        int outRow = ty * mw;
                        for (int tx = dxLo; tx <= dxHi; tx++)
                            _dynCurrMergedMask[outRow + tx] = 1;
                    }
                    if (dxLo < cMinTx) cMinTx = dxLo;
                    if (dxHi > cMaxTx) cMaxTx = dxHi;
                    if (dyLo < cMinTy) cMinTy = dyLo;
                    if (dyHi > cMaxTy) cMaxTy = dyHi;
                    currHas = true;
                }
            }
        }

        if (!currHas && !_prevMaskHasTiles)
            return false;

        int bMinTx = currHas ? (_prevMaskHasTiles ? Math.Min(cMinTx, _prevMaskMinTx) : cMinTx) : _prevMaskMinTx;
        int bMinTy = currHas ? (_prevMaskHasTiles ? Math.Min(cMinTy, _prevMaskMinTy) : cMinTy) : _prevMaskMinTy;
        int bMaxTx = currHas ? (_prevMaskHasTiles ? Math.Max(cMaxTx, _prevMaskMaxTx) : cMaxTx) : _prevMaskMaxTx;
        int bMaxTy = currHas ? (_prevMaskHasTiles ? Math.Max(cMaxTy, _prevMaskMaxTy) : cMaxTy) : _prevMaskMaxTy;

        bool any = false;
        for (int ty = bMinTy; ty <= bMaxTy; ty++)
        {
            int row = ty * mw;
            for (int tx = bMinTx; tx <= bMaxTx; tx++)
            {
                int idx = row + tx;
                byte curr = _dynCurrMergedMask[idx];
                byte v = (byte)(curr | _dynPrevMergedMask[idx]);
                _dynUnionMask[idx] = v;
                _dynPrevMergedMask[idx] = curr;
                _dynCurrMergedMask[idx] = 0;
                if (v != 0)
                {
                    if (tx < uMinTx) uMinTx = tx;
                    if (tx > uMaxTx) uMaxTx = tx;
                    if (ty < uMinTy) uMinTy = ty;
                    if (ty > uMaxTy) uMaxTy = ty;
                    any = true;
                }
            }
        }

        _prevMaskHasTiles = currHas;
        _prevMaskMinTx = cMinTx; _prevMaskMinTy = cMinTy;
        _prevMaskMaxTx = cMaxTx; _prevMaskMaxTy = cMaxTy;

        if (!any) return false;

        if (uploadToGpu)
        {
            unsafe
            {
                fixed (byte* p = _dynUnionMask)
                {
                    var box = new Vortice.Mathematics.Box(uMinTx, uMinTy, 0, uMaxTx + 1, uMaxTy + 1, 1);
                    _ctx.UpdateSubresource(_dynMaskTex.Tex, 0, box, (IntPtr)(p + uMinTy * mw + uMinTx), (uint)mw, 0);
                }
            }
        }
        return true;
    }
    /// <summary>Deferred dynamic light buffer rasterised from Lighting.AddLight calls.</summary>
    public GpuTex DynamicLight => _dynLight;
    /// <summary>
    /// True when the set of dynamic-light emitters CHANGED since the previous frame.
    ///
    /// This used to be "any AddLight was recorded this frame", which is true on every single
    /// frame the world contains a torch, a lantern, a pet, a glowing mushroom or a burning
    /// object - i.e. essentially always - so <c>DirtySkipJfa</c> could never fire and the JFA
    /// ran eight passes per frame for nothing. The only thing the JFA seed reads is the
    /// rasterised footprint (<c>DynamicLightTex.a &gt; 0.08</c> per GI texel), so the
    /// signature quantises emitter positions to whole GI texels and colours to 1/16 steps: a
    /// few-percent flicker leaves it unchanged, while any real motion or a light burning out
    /// changes it.
    /// </summary>
    public bool DynamicLightDirty => _dynSig != _dynSigPrev;
    /// <summary>True when the captured Entity layer's vertex content changed since the last
    /// layer pass (or its empty state changed). Used as an auxiliary-pass stillness guard.</summary>
    public bool EntityDirty => _entitySig != _entitySigPrev;
    /// <summary>True when the captured Dynamic (item/projectile/player) layer's vertex content
    /// changed since the last layer pass. Used as an auxiliary-pass stillness guard.</summary>
    public bool DynLayerDirty => _dynLayerSig != _dynLayerSigPrev;
    /// <summary>Monotonic counter bumped only when occluder geometry (position/material/shape/count)
    /// changes on Wall/Tile2/Tile/Water/Dynamic; ignores identical vanilla 15 Hz redraws and pure torch flicker.</summary>
    public int GeoContentVersion => _geoContentVersion;
    /// <summary>Monotonic counter bumped when intrinsic emission changes on Wall/Tile2/Tile/Water/Dynamic.</summary>
    public int EmitContentVersion => _emitContentVersion;
    /// <summary>Monotonic counter bumped when Entity layer vertices change.</summary>
    public int EntityContentVersion => _entityContentVersion;
    /// <summary>Monotonic counter bumped when Dynamic layer vertices change.</summary>
    public int DynContentVersion => _dynContentVersion;
    public GpuTex LayerTex(int i) => (uint)i < LayerCount ? _layer[i] : null;

    /// <summary>G-buffer rasterisations skipped because the layer's RGBA target already holds a
    /// bit-identical image for the incoming vertex stream (see <see cref="RenderLayer"/>).</summary>
    internal static long RasterSkips;

    /// <summary>True if the most recent Tile2 full pass was bit-identical to the previous one
    /// (zero animation frame/geometry change). Used by ManagedRtDispatcher for stationary Tile2 backoff.</summary>
    internal static bool LastTile2RasterSame;

    /// <summary>Bumped every time a layer is ACTUALLY re-rasterised (draw or clear). The GI frame
    /// reuse guard in LightingSystem needs this: the Geo/Emit/Entity/Dyn versions only track what
    /// the light field consumes, while a UV-only animation still changes the layer's albedo and
    /// therefore must force a fresh GI frame. A skipped raster does not bump it.</summary>
    public int RasterStamp => _rasterStamp;
    private int _rasterStamp;

    /// <summary>Per-layer raster signature of the content currently in <c>_layer[i]</c>, and
    /// whether it is known (false = the target was just (re)created, so it must be rasterised
    /// once). Cleared with the textures in <see cref="EnsureSize"/>.</summary>
    private readonly ulong[] _layerRasterSig = new ulong[LayerCount];
    private readonly bool[] _layerRasterValid = new bool[LayerCount];

    // ---- rasteriser ---------------------------------------------------------
    private ID3D11VertexShader? _vs;
    private ID3D11PixelShader? _ps;
    private ID3D11InputLayout? _layout;

    /// <summary>
    /// One dynamic vertex buffer PER LAYER (index LayerCount is the deferred-light
    /// squares). Not one shared buffer, and this is a measured decision, not tidiness:
    ///
    /// a WRITE_DISCARD Map on a buffer the GPU may still be reading forces the driver to
    /// rename it. A single 13.2 MB buffer mapped once per layer, five times back to back
    /// inside one pass, hit that path constantly. Measured on the target machine
    /// (RTX 4060 Laptop, 13.78 MB / 5 layers / one managed pass, with the draw submitted
    /// after each map):
    ///
    ///   one shared buffer : median 0.82 ms   p90 5.83 ms   &lt;-- 5.8 ms hitch
    ///   per-layer buffers : median 0.48 ms   p90 0.64 ms
    ///
    /// The mean is a 42% win; the tail is the point, because a 5.8 ms stall on the main
    /// thread is a dropped frame. Total allocation is unchanged (~14.5 MB).
    /// </summary>
    private readonly ID3D11Buffer?[] _vb = new ID3D11Buffer?[LayerCount + 1];
    private readonly int[] _vbCapacity = new int[LayerCount + 1];

    private ID3D11Buffer? _cb;
    private ID3D11Buffer? _eraseCb;
    private ID3D11Buffer? _eraseVb;
    private ID3D11SamplerState? _sampler;
    private ID3D11SamplerState? _linearSampler;
    private readonly ID3D11SamplerState?[] _samplersTwo = new ID3D11SamplerState?[2];
    private readonly ID3D11ShaderResourceView?[] _nullSrvsTwo = new ID3D11ShaderResourceView?[2];
    private readonly ID3D11ShaderResourceView?[] _eraseSrvsTwo = new ID3D11ShaderResourceView?[2];
    private ID3D11RasterizerState? _raster;
    private ID3D11RasterizerState? _rasterScissor;
    private ID3D11BlendState? _blend;
    private ID3D11BlendState? _blendMax;
    private ID3D11BlendState? _blendMaskErase;
    private ID3D11BlendState? _blendEmitAdd;
    private ID3D11DepthStencilState? _depth;
    private GpuTex? _whiteMaskTex;
    private readonly Dictionary<IntPtr, GpuTex?> _emitMaskByNative = new();
    private readonly Dictionary<byte[], GpuTex> _emitMaskByData = new();
    private Func<IntPtr, (bool Cacheable, byte[]? Data, int W, int H)>? _emitMaskProvider;

    /// <summary>Optional provider returning a pre-baked R8_UNorm sub-tile emission mask
    /// (same dimensions as the tile atlas) for an emitting atlas native pointer.</summary>
    public void SetEmitMaskProvider(Func<IntPtr, (bool Cacheable, byte[]? Data, int W, int H)>? provider)
    {
        _emitMaskProvider = provider;
        ClearEmitMaskCache();
    }

    public void ClearEmitMaskCache()
    {
        foreach (var kv in _emitMaskByData) kv.Value?.Dispose();
        _emitMaskByData.Clear();
        _emitMaskByNative.Clear();
        // The layer pixel shader samples this mask, so a cleared mask cache means the SAME vertex
        // stream would now rasterise a DIFFERENT image. The raster-skip signatures therefore stop
        // being valid here: device reset, sub-tile-emitter toggle and every cache invalidation go
        // through this method, and keeping the old signatures would freeze the old emission.
        for (int i = 0; i < LayerCount; i++) _layerRasterValid[i] = false;
    }

    // SRVs wrap borrowed FNA texture pointers and each holds a COM reference to its
    // resource, so a cached entry keeps the underlying texture alive until unload. Bound
    // the cache FIFO: capture/paint-system textures churn, and an unbounded cache would
    // retain every one of them for the whole session. Eviction is safe even while the SRV
    // is still bound to a slot - D3D11 defers destruction of bound device children.
    private const int SrvCacheCap = 512;
    private readonly Dictionary<IntPtr, ID3D11ShaderResourceView> _srv = new();
    private readonly Queue<IntPtr> _srvOrder = new();
    private readonly D3DGraphicsStateScope _stateScope;

    private const int FloatsPerVertex = 8;   // pos.xy, uv.xy, mat, shapeLayer, emit, pad
    private const int Stride = FloatsPerVertex * 4;

    /// <summary>Vertex-buffer slot for the deferred dynamic-light quads.</summary>
    private const int DynLightVb = LayerCount;

    public LayerGbuffer(HostContext host)
    {
        _host = host;
        _dev = host.Device;
        _ctx = host.Ctx;
        // Shared with RadianceRenderer's direct-RTV composite PS (Relight binds t0..t16),
        // so preserve all 17 PS SRV slots instead of wiping FNA's cached t2..t16 on restore.
        _stateScope = new D3DGraphicsStateScope(_ctx, srvSlots: 17);
    }

    internal D3DGraphicsStateScope StateScope => _stateScope;

    internal D3DGraphicsStateScope.BatchGuard BeginGraphicsBatch() => _stateScope.BeginBatch();

    internal void UnbindGraphicsRtvIfActive() => _stateScope.UnbindRtvIfActive();

    public bool Ready => _vs != null && _mergedG0 != null;

    /// <summary>DIAGNOSTIC ONLY. When set, the layer pixel shader skips the atlas alpha test
    /// and writes full coverage, so the dumped layer buffers show pure GEOMETRY. That is the
    /// one measurement that separates "the captured quads are wrong" from "the quads are right
    /// and the atlas sampling is wrong"; both look identical in a coverage comparison otherwise.
    /// Must be false in a shipping build.</summary>
    public static bool NoAlphaTest;

    public void EnsureSize(int w, int h)
    {
        if (w <= 0 || h <= 0) return;
        if (_mergedG0 != null && _w == w && _h == h) return;
        _w = w; _h = h;

        for (int i = 0; i < LayerCount; i++)
        {
            _rtv[i]?.Dispose(); _rtv[i] = null;
            _layer[i]?.Dispose(); _layer[i] = null;
            _rtvAlt[i]?.Dispose(); _rtvAlt[i] = null;
            _layerAlt[i]?.Dispose(); _layerAlt[i] = null;
        }
        _mergedG0?.Dispose(); _mergedG0 = null;
        _mergedAlbedo?.Dispose(); _mergedAlbedo = null;
        _staticG0?.Dispose(); _staticG0 = null;
        _staticAlbedo?.Dispose(); _staticAlbedo = null;
        _dynMaskTex?.Dispose(); _dynMaskTex = null;
        _staticDirty = true;
        _dynHasBounds = false;
        _prevMaskHasTiles = false;
        _maskW = (w + 3 + 15) / 16;
        _maskH = (h + 3 + 15) / 16;
        int maskBytes = _maskW * _maskH;
        _dynLayerTileMask = new byte[maskBytes];
        _dynCurrMergedMask = new byte[maskBytes];
        _dynPrevMergedMask = new byte[maskBytes];
        _dynUnionMask = new byte[maskBytes];

        for (int i = 0; i < LayerCount; i++)
        {
            Format fmt = (i == Entity) ? Format.R8G8_UNorm : Format.R8G8B8A8_UNorm;
            _layer[i] = GpuTex.Create(_dev, "LayerG0_" + i, fmt, w, h,
                srv: true, uav: false, rt: true);
            _rtv[i] = _dev.CreateRenderTargetView(_layer[i].Tex, null);
            // Fresh D3D11 targets are uninitialised, so every layer must take one clear on
            // its next pass even if that pass turns out to be empty.
            _layerEmpty[i] = false;
            // ... and uninitialised also means "we do not know what is in it": the raster-skip
            // signature must not survive a target (re)creation.
            _layerRasterValid[i] = false;
            _layerRasterSig[i] = 0UL;
        }
        _waterHasCausticLiquid = true;
        _dynHasCausticLiquid = false;
        int albW = Math.Max(1, (w >> 2) + 1), albH = Math.Max(1, (h >> 2) + 1);
        _mergedG0 = GpuTex.Create(_dev, "MergedG0", Format.R8G8B8A8_UNorm, w, h, srv: true, uav: true);
        _mergedAlbedo = GpuTex.Create(_dev, "MergedAlbedo", Format.R8G8B8A8_UNorm, albW, albH, srv: true, uav: true);
        _staticG0 = GpuTex.Create(_dev, "MergedStaticG0", Format.R8G8B8A8_UNorm, w, h, srv: true, uav: true);
        _staticAlbedo = GpuTex.Create(_dev, "MergedStaticAlbedo", Format.R8G8B8A8_UNorm, albW, albH, srv: true, uav: true);
        _dynMaskTex = GpuTex.Create(_dev, "DynTileMask", Format.R8_UInt, _maskW, _maskH, srv: true, uav: false);

        EnsurePipeline();
        Log.Info($"[rc] layer g-buffer {w}x{h}: {LayerCount} layers + merged ({LayerCount * 2 + 2} targets)");
    }

    private void EnsureDynamicLightSize(int giW, int giH)
    {
        if (giW <= 0 || giH <= 0) return;
        if (_dynLight != null && _dynW == giW && _dynH == giH) return;
        _dynW = giW; _dynH = giH;
        _dynLightRtv?.Dispose(); _dynLightRtv = null;
        _dynLight?.Dispose(); _dynLight = null;

        _dynLight = GpuTex.Create(_dev, "DynamicLightG0", Format.R16G16B16A16_Float, giW, giH,
            srv: true, uav: false, rt: true);
        _dynLightRtv = _dev.CreateRenderTargetView(_dynLight.Tex, null);
        _ctx.ClearRenderTargetView(_dynLightRtv, new Color4(0f, 0f, 0f, 0f));
        _dynHadLight = false;
    }

    private void EnsurePipeline()
    {
        if (_vs != null) return;
        byte[] vsBlob = _host.LoadCso("TileQuad_vs.cso");
        byte[] psBlob = _host.LoadCso("TileQuad_ps.cso");
        _vs = _dev.CreateVertexShader(vsBlob);
        _ps = _dev.CreatePixelShader(psBlob);
        _layout = _dev.CreateInputLayout(new[]
        {
            new InputElementDescription("POSITION", 0, Format.R32G32_Float, 0, 0),
            new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 8, 0),
            new InputElementDescription("TEXCOORD", 1, Format.R32G32B32A32_Float, 16, 0),
        }, vsBlob);

        _cb = _dev.CreateBuffer(new BufferDescription(16, BindFlags.ConstantBuffer, ResourceUsage.Dynamic,
            CpuAccessFlags.Write, ResourceOptionFlags.None, 0));
        _sampler = _dev.CreateSamplerState(new SamplerDescription(Filter.MinMagMipPoint,
            TextureAddressMode.Clamp, TextureAddressMode.Clamp, TextureAddressMode.Clamp));
        _linearSampler = _dev.CreateSamplerState(new SamplerDescription(Filter.MinMagMipLinear,
            TextureAddressMode.Clamp, TextureAddressMode.Clamp, TextureAddressMode.Clamp));
        _samplersTwo[0] = _sampler;
        _samplersTwo[1] = _linearSampler;
        _raster = _dev.CreateRasterizerState(new RasterizerDescription(CullMode.None, FillMode.Solid)
        { ScissorEnable = false, MultisampleEnable = false });
        _rasterScissor = _dev.CreateRasterizerState(new RasterizerDescription(CullMode.None, FillMode.Solid)
        { ScissorEnable = true, MultisampleEnable = false });
        _blend = _dev.CreateBlendState(BlendDescription.Opaque);

        var maxDesc = new BlendDescription
        {
            AlphaToCoverageEnable = false,
            IndependentBlendEnable = false,
        };
        maxDesc.RenderTarget[0] = new RenderTargetBlendDescription
        {
            BlendEnable = true,
            SourceBlend = Blend.One,
            DestinationBlend = Blend.One,
            BlendOperation = BlendOperation.Max,
            SourceBlendAlpha = Blend.One,
            DestinationBlendAlpha = Blend.One,
            BlendOperationAlpha = BlendOperation.Max,
            RenderTargetWriteMask = ColorWriteEnable.All,
        };
        _blendMax = _dev.CreateBlendState(maxDesc);

        var maskEraseDesc = new BlendDescription
        {
            AlphaToCoverageEnable = false,
            IndependentBlendEnable = false,
        };
        maskEraseDesc.RenderTarget[0] = new RenderTargetBlendDescription
        {
            BlendEnable = true,
            SourceBlend = Blend.Zero,
            DestinationBlend = Blend.InverseSourceAlpha,
            BlendOperation = BlendOperation.Add,
            SourceBlendAlpha = Blend.Zero,
            DestinationBlendAlpha = Blend.InverseSourceAlpha,
            BlendOperationAlpha = BlendOperation.Add,
            RenderTargetWriteMask = ColorWriteEnable.All,
        };
        _blendMaskErase = _dev.CreateBlendState(maskEraseDesc);

        var emitAddDesc = new BlendDescription
        {
            AlphaToCoverageEnable = false,
            IndependentBlendEnable = false,
        };
        emitAddDesc.RenderTarget[0] = new RenderTargetBlendDescription
        {
            BlendEnable = true,
            SourceBlend = Blend.Zero,
            DestinationBlend = Blend.One,
            BlendOperation = BlendOperation.Add,
            SourceBlendAlpha = Blend.One,
            DestinationBlendAlpha = Blend.One,
            BlendOperationAlpha = BlendOperation.Add,
            RenderTargetWriteMask = ColorWriteEnable.Alpha,
        };
        _blendEmitAdd = _dev.CreateBlendState(emitAddDesc);

        _depth = _dev.CreateDepthStencilState(DepthStencilDescription.None);

        unsafe
        {
            byte white = 255;
            var init = new SubresourceData((IntPtr)(&white), 1, 1);
            _whiteMaskTex = GpuTex.Create(_dev, "WhiteEmitMask1x1", Format.R8_UNorm, 1, 1,
                srv: true, uav: false, init: init);
            _eraseSrvsTwo[0] = _whiteMaskTex.Srv;
            _eraseSrvsTwo[1] = _whiteMaskTex.Srv;

            // Immutable erase CB: TargetSize=(1,1), NoAlphaTest=1, mode=0 (eliminates a WriteDiscard Map per band erase).
            float* ecb = stackalloc float[4] { 1f, 1f, 1f, 0f };
            var ecbDesc = new BufferDescription(16u, BindFlags.ConstantBuffer,
                ResourceUsage.Immutable, CpuAccessFlags.None, ResourceOptionFlags.None, 0);
            _eraseCb = _dev.CreateBuffer(ecbDesc, new SubresourceData((IntPtr)ecb, 16u, 0));

            // Unit full-target quad (0..1 x 0..1) with Props.w = -1 for scissor-clipped band erase:
            // with TargetSize=(1,1), NoAlphaTest=1, and _blendMaskErase, PSMain returns (0,0,0,1)
            // and Zero + (1 - srcA) * dst zeroes every pixel strictly inside the active ScissorRect.
            float* eq = stackalloc float[6 * FloatsPerVertex]
            {
                0f, 0f, 0f, 0f,  0f, 0f, 0f, -1f,
                1f, 0f, 1f, 0f,  0f, 0f, 0f, -1f,
                1f, 1f, 1f, 1f,  0f, 0f, 0f, -1f,
                0f, 0f, 0f, 0f,  0f, 0f, 0f, -1f,
                1f, 1f, 1f, 1f,  0f, 0f, 0f, -1f,
                0f, 1f, 0f, 1f,  0f, 0f, 0f, -1f,
            };
            var vbDesc = new BufferDescription((uint)(6 * Stride), BindFlags.VertexBuffer,
                ResourceUsage.Immutable, CpuAccessFlags.None, ResourceOptionFlags.None, 0);
            _eraseVb = _dev.CreateBuffer(vbDesc, new SubresourceData((IntPtr)eq, (uint)(6 * Stride), 0));
        }
    }

    public bool IsLayerEmpty(int layer) => (uint)layer < LayerCount && _layerEmpty[layer];

    /// <summary>Invalidates full-stream hashes and bumps content versions after a GPU-side
    /// CopySubresourceRegion scroll of a companion layer target.</summary>
    public void MarkLayerShifted(int layer)
    {
        if ((uint)layer >= LayerCount) return;
        _layerRasterValid[layer] = false;
        _layerRasterSig[layer] = 0UL;
        _layerGeoSig[layer] = 0UL;
        _layerEmitSig[layer] = 0UL;
        _rasterStamp++;
        if (layer != Entity)
        {
            _geoContentVersion++;
            _emitContentVersion++;
            if (layer != Dynamic) _staticDirty = true;
        }
    }

    /// <summary>
    /// Single-copy ping-pong scroll for a companion G-buffer layer: copies the overlap region
    /// directly into the spare target (1 CopySubresourceRegion instead of 2) and swaps the active
    /// target/RTV pair.
    /// </summary>
    public bool ShiftLayerPingPong(int layer, int w, int h, int dx, int dy)
    {
        if ((uint)layer >= LayerCount || !Ready) return false;
        GpuTex cur = _layer[layer];
        if (cur == null || cur.Tex == null || cur.W != w || cur.H != h) return false;
        if (dx == 0 && dy == 0) return true;
        if (_layerEmpty[layer])
        {
            MarkLayerShifted(layer);
            return true;
        }
        int copyW = w - Math.Abs(dx), copyH = h - Math.Abs(dy);
        if (copyW <= 0 || copyH <= 0) return false;
        int srcX = dx < 0 ? -dx : 0;
        int dstX = dx > 0 ? dx : 0;
        int srcY = dy < 0 ? -dy : 0;
        int dstY = dy > 0 ? dy : 0;

        GpuTex? alt = _layerAlt[layer];
        if (alt == null || alt.W != w || alt.H != h || alt.Format != cur.Format)
        {
            _rtvAlt[layer]?.Dispose(); _rtvAlt[layer] = null;
            alt?.Dispose();
            alt = GpuTex.Create(_dev, "LayerG0_Alt_" + layer, cur.Format, w, h, srv: true, uav: false, rt: true);
            _layerAlt[layer] = alt;
            _rtvAlt[layer] = _dev.CreateRenderTargetView(alt.Tex, null);
        }

        _ctx.CopySubresourceRegion(alt.Tex, 0u, (uint)dstX, (uint)dstY, 0u, cur.Tex, 0u,
            new Box(srcX, srcY, 0, srcX + copyW, srcY + copyH, 1));
        (_layer[layer], _layerAlt[layer]) = (alt, cur);
        (_rtv[layer], _rtvAlt[layer]) = (_rtvAlt[layer]!, _rtv[layer]);
        MarkLayerShifted(layer);
        return true;
    }

    /// <summary>
    /// Scissor-clipped rectangular update of one companion G-buffer layer, run in lockstep with
    /// <see cref="RadianceCascadesTML.PatchScope"/> so GTile/GTile2 stay anchored 1:1 with
    /// vanilla's scrolled tileTarget/tile2Target (zero companion lag, zero GI margin cliff).
    /// </summary>
    public void RenderLayerBand(int layer, int bx, int by, int bw, int bh,
        IntPtr[] textures, int[] counts, int texCount,
        IntPtr verts, int vertexCount, int w, int h, bool bumpTile2Passes)
    {
        using var _ = RcProfiler.Measure(ProfileMetric.Cpu_GbufferRaster);
        if ((uint)layer >= LayerCount) return;
        if (layer == Tile2 && bumpTile2Passes) Tile2Passes++;
        EnsureSize(w, h);
        if (!Ready || w != _w || h != _h || _rasterScissor == null || _eraseVb == null) return;

        int x0 = Math.Clamp(bx, 0, w);
        int y0 = Math.Clamp(by, 0, h);
        int x1 = Math.Clamp(bx + bw, 0, w);
        int y1 = Math.Clamp(by + bh, 0, h);
        if (x1 <= x0 || y1 <= y0) return;

        bool hasVerts = vertexCount > 0 && verts != IntPtr.Zero;

        _layerRasterValid[layer] = false;
        _layerRasterSig[layer] = 0UL;
        _layerGeoSig[layer] = 0UL;
        _layerEmitSig[layer] = 0UL;
        _rasterStamp++;
        if (layer != Entity)
        {
            _geoContentVersion++;
            _emitContentVersion++;
            if (layer != Dynamic) _staticDirty = true;
        }

        if (!hasVerts && _layerEmpty[layer]) return;

        long up0 = RcProfiler.Stamp();
        try
        {
            var ctx1 = _host.Ctx1;
            if (ctx1 != null)
            {
                // Hardware partial-rect clear via D3D11.1 ClearView: zero state-scope/pipeline setup
                // needed when the band has no vertices, and skips the _eraseVb quad draw when it does.
                _clearRectBuf[0] = new Vortice.RawRect(x0, y0, x1, y1);
                ctx1.ClearView(_rtv[layer]!, new Color4(0f, 0f, 0f, 0f), _clearRectBuf);
                if (!hasVerts)
                    return;
            }

            using var scope = _stateScope.Begin();

            _ctx.OMSetRenderTargets(_rtv[layer]!);
            _ctx.RSSetViewport(new Viewport(0, 0, w, h, 0f, 1f));
            _ctx.RSSetScissorRect(x0, y0, x1, y1);
            _ctx.RSSetState(_rasterScissor);
            _ctx.OMSetDepthStencilState(_depth);
            _ctx.IASetInputLayout(_layout);
            _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            _ctx.VSSetShader(_vs);
            _ctx.PSSetShader(_ps);
            _ctx.PSSetSamplers(0, 2, _samplersTwo);

            ID3D11ShaderResourceView? lastTexSrv = null;
            ID3D11ShaderResourceView? lastMaskSrv = null;
            if (ctx1 == null)
            {
                // Fallback for D3D11.0: erase strictly inside [x0..x1) x [y0..y1) via _blendMaskErase.
                _ctx.VSSetConstantBuffer(0, _eraseCb);
                _ctx.PSSetConstantBuffer(0, _eraseCb);
                _ctx.OMSetBlendState(_blendMaskErase);
                _ctx.IASetVertexBuffer(0, _eraseVb, Stride, 0);
                _ctx.PSSetShaderResources(0, 2, _eraseSrvsTwo);
                _ctx.Draw(6u, 0u);

                if (!hasVerts)
                {
                    _ctx.PSSetShaderResources(0, 2, _nullSrvsTwo);
                    return;
                }
                lastTexSrv = _eraseSrvsTwo[0];
                lastMaskSrv = _eraseSrvsTwo[1];
            }

            _layerEmpty[layer] = false;
            ID3D11Buffer vb = EnsureVb(layer, vertexCount);
            unsafe
            {
                MappedSubresource map = _ctx.Map(vb!, MapMode.WriteDiscard);
                long bytes = (long)vertexCount * Stride;
                System.Buffer.MemoryCopy((void*)verts, (void*)map.DataPointer, bytes, bytes);
                _ctx.Unmap(vb!, 0);
            }

            unsafe
            {
                MappedSubresource cbm = _ctx.Map(_cb!, MapMode.WriteDiscard);
                float* d = (float*)cbm.DataPointer;
                d[0] = w; d[1] = h; d[2] = NoAlphaTest ? 1f : 0f;
                // Same TargetU.w contract as RenderLayer: 2 = Entity (coverage, emit) output.
                // Leaving this at 0 meant a future Entity band would silently write the full
                // material G-buffer payload into the R8G8 entity layer.
                d[3] = (layer == Entity) ? 2f : 0f;
                _ctx.Unmap(_cb!, 0);
            }
            _ctx.VSSetConstantBuffer(0, _cb);
            _ctx.PSSetConstantBuffer(0, _cb);
            _ctx.OMSetBlendState(_blend);
            _ctx.IASetVertexBuffer(0, vb!, Stride, 0);

            int offset = 0;
            int curBlendMode = 0;
            bool hasBoundTex = lastTexSrv != null;
            ID3D11ShaderResourceView? defaultMaskSrv = _whiteMaskTex?.Srv;
            for (int i = 0; i < texCount; i++)
            {
                int count = counts[i];
                if (count <= 0) continue;
                int runBlendMode;
                unsafe
                {
                    float runW = ((float*)verts)[offset * FloatsPerVertex + 7];
                    runBlendMode = runW < -2.5f ? 3 : (runW < -1.5f ? 2 : (runW < -0.5f ? 1 : 0));
                }
                if (runBlendMode != curBlendMode)
                {
                    _ctx.OMSetBlendState(runBlendMode == 3 ? _blendEmitAdd
                        : runBlendMode == 2 ? _blendMax
                        : runBlendMode == 1 ? _blendMaskErase : _blend);
                    curBlendMode = runBlendMode;
                }
                IntPtr nat = textures[i];
                ID3D11ShaderResourceView? texSrv = nat != IntPtr.Zero ? GetSrv(nat) : null;
                if (!hasBoundTex || !ReferenceEquals(texSrv, lastTexSrv))
                {
                    _ctx.PSSetShaderResource(0, texSrv);
                    lastTexSrv = texSrv;
                    hasBoundTex = true;
                }
                ID3D11ShaderResourceView? maskSrv = ((runBlendMode == 0 || runBlendMode == 3) && layer != Entity && nat != IntPtr.Zero)
                    ? GetEmitMaskSrv(nat, defaultMaskSrv)
                    : defaultMaskSrv;
                if (!ReferenceEquals(maskSrv, lastMaskSrv))
                {
                    _ctx.PSSetShaderResource(1, maskSrv);
                    lastMaskSrv = maskSrv;
                }
                _ctx.Draw((uint)count, (uint)offset);
                Draws++;
                offset += count;
            }
            _ctx.PSSetShaderResources(0, 2, _nullSrvsTwo);
        }
        finally { RcProfiler.AddUploadTicks(RcProfiler.Stamp() - up0); }
    }

    /// <summary>Rasterise one layer's captured quads into its own companion buffer.
    /// The layer's buffer is cleared on every call that carries no vertices: the clear is what
    /// keeps this buffer on the same update cadence as the vanilla RT it belongs to, and vanilla
    /// clears its RT on every pass (an empty frame in the sky is a cleared tileTarget, not the
    /// previous frame's tiles). The ONE exception is a vertex stream whose raster signature is
    /// unchanged (see the skip below): the target already holds that exact image, so clearing and
    /// redrawing it would reproduce the same texels for the cost of a full-target pass.</summary>
    public void RenderLayer(int layer, IntPtr[] textures, int[] counts, int texCount,
        IntPtr verts, int vertexCount, ulong geoSig, ulong emitSig, ulong rasterSig, bool hasCaustic,
        int w, int h)
    {
        using var _ = RcProfiler.Measure(ProfileMetric.Cpu_GbufferRaster);
        if ((uint)layer >= LayerCount) return;
        // Counted before the early-outs: even an empty pass is a world re-render of this layer,
        // which is exactly the cadence the static emitter scan must follow.
        if (layer == Tile2) Tile2Passes++;
        EnsureSize(w, h);
        if (!Ready) return;
        if (w != _w || h != _h) return;

        bool hasVerts = vertexCount > 0 && verts != IntPtr.Zero;

        // Content signatures arrive folded per quad from TileVertexCapture.EmitQuad and finalised
        // with the vertex count in TryGetStream, so this pass no longer walks the arena to hash it.
        // They are still consumed BEFORE every early return, so empty -> empty clears dirty flags
        // and identical vanilla 15 Hz redraws do not bump Geo/Emit content versions.
        if (!hasVerts)
        {
            geoSig = 0UL;
            emitSig = 0UL;
            rasterSig = 0UL;
        }

        bool geoChanged = geoSig != _layerGeoSig[layer];
        bool emitChanged = emitSig != _layerEmitSig[layer];
        _layerGeoSig[layer] = geoSig;
        _layerEmitSig[layer] = emitSig;

        if (layer == Entity)
        {
            _entitySigPrev = _entitySig;
            _entitySig = geoSig ^ (emitSig * 1099511628211UL);
            if (geoChanged || emitChanged) _entityContentVersion++;
        }
        else
        {
            if (geoChanged) _geoContentVersion++;
            if (emitChanged) _emitContentVersion++;
            if (layer == Water && (geoChanged || emitChanged)) WaterChanges++;
            if (layer == Dynamic)
            {
                _dynLayerSigPrev = _dynLayerSig;
                _dynLayerSig = geoSig ^ (emitSig * 1099511628211UL);
                if (geoChanged || emitChanged) _dynContentVersion++;
            }
        }

        // P1: IDENTICAL-STREAM RASTER SKIP. rasterSig folds the exact corners, source rect, atlas
        // and property dword, i.e. every input of the RGBA write - not just the subset the light
        // field cares about. When it matches, _layer[layer] ALREADY holds a bit-identical image
        // (nothing else ever writes that target except this method, and EnsureSize invalidates the
        // signature whenever the texture is recreated), so re-clearing and re-drawing it would
        // reproduce the same texels at the cost of a full-target Map + clear + draws.
        //
        // This must stay BEFORE the Dynamic bookkeeping below: that block CLEARS _dynLayerTileMask
        // and refills it, so skipping it is what keeps the mask/has-bounds state (which describes
        // _layer[Dynamic] exactly) valid. _staticDirty is not bumped either - the cached static
        // merge and the merged G-buffer still describe this target's unchanged content.
        bool rasterSame = hasVerts && _layerRasterValid[layer] && rasterSig == _layerRasterSig[layer];
        if (layer == Tile2) LastTile2RasterSame = rasterSame;
        _layerRasterSig[layer] = rasterSig;
        _layerRasterValid[layer] = hasVerts;
        if (rasterSame)
        {
            RasterSkips++;
            return;
        }

        if (layer == Dynamic)
        {
            if (_dynHasBounds && _dynLayerTileMask.Length > 0)
            {
                int prevMinTx = Math.Clamp(_dynMinX >> 4, 0, _maskW - 1);
                int prevMinTy = Math.Clamp(_dynMinY >> 4, 0, _maskH - 1);
                int prevMaxTx = Math.Clamp(_dynMaxX >> 4, 0, _maskW - 1);
                int prevMaxTy = Math.Clamp(_dynMaxY >> 4, 0, _maskH - 1);
                int spanTx = prevMaxTx - prevMinTx + 1;
                for (int ty = prevMinTy; ty <= prevMaxTy; ty++)
                    Array.Clear(_dynLayerTileMask, ty * _maskW + prevMinTx, spanTx);
            }
            if (!hasVerts)
            {
                _dynHasBounds = false;
                _dynHasCausticLiquid = false;
            }
            else
            {
                unsafe
                {
                    float* fv = (float*)verts;
                    int minPxX = int.MaxValue, minPxY = int.MaxValue;
                    int maxPxX = -1, maxPxY = -1;
                    int mw = _maskW, mh = _maskH;
                    int i = 0;
                    for (; i + 2 < vertexCount; i += 3)
                    {
                        int b0 = i * FloatsPerVertex;
                        int b1 = b0 + FloatsPerVertex;
                        int b2 = b1 + FloatsPerVertex;
                        float x0 = fv[b0], y0 = fv[b0 + 1];
                        float x1 = fv[b1], y1 = fv[b1 + 1];
                        float x2 = fv[b2], y2 = fv[b2 + 1];
                        float tMinX = x0 < x1 ? (x0 < x2 ? x0 : x2) : (x1 < x2 ? x1 : x2);
                        float tMaxX = x0 > x1 ? (x0 > x2 ? x0 : x2) : (x1 > x2 ? x1 : x2);
                        float tMinY = y0 < y1 ? (y0 < y2 ? y0 : y2) : (y1 < y2 ? y1 : y2);
                        float tMaxY = y0 > y1 ? (y0 > y2 ? y0 : y2) : (y1 > y2 ? y1 : y2);
                        if (!float.IsFinite(tMinX) || !float.IsFinite(tMaxX) || !float.IsFinite(tMinY) || !float.IsFinite(tMaxY))
                            continue;
                        if (tMaxX < -1f || tMinX > w || tMaxY < -1f || tMinY > h)
                            continue;
                        int px0 = Math.Clamp((int)MathF.Floor(tMinX) - 1, 0, w - 1);
                        int py0 = Math.Clamp((int)MathF.Floor(tMinY) - 1, 0, h - 1);
                        int px1 = Math.Clamp((int)MathF.Ceiling(tMaxX) + 1, 0, w - 1);
                        int py1 = Math.Clamp((int)MathF.Ceiling(tMaxY) + 1, 0, h - 1);
                        if (px0 < minPxX) minPxX = px0;
                        if (px1 > maxPxX) maxPxX = px1;
                        if (py0 < minPxY) minPxY = py0;
                        if (py1 > maxPxY) maxPxY = py1;
                        int tx0 = px0 >> 4, ty0 = py0 >> 4;
                        int tx1 = px1 >> 4, ty1 = py1 >> 4;
                        for (int ty = ty0; ty <= ty1; ty++)
                        {
                            int row = ty * mw;
                            for (int tx = tx0; tx <= tx1; tx++)
                                _dynLayerTileMask[row + tx] = 1;
                        }
                    }
                    if (minPxX <= maxPxX && minPxY <= maxPxY)
                    {
                        _dynMinX = minPxX; _dynMinY = minPxY;
                        _dynMaxX = maxPxX; _dynMaxY = maxPxY;
                        _dynHasBounds = true;
                    }
                    else
                    {
                        _dynHasBounds = false;
                    }
                    // Caustics were folded into the signature walk in TileVertexCapture.EmitQuad;
                    // this pass only needs the aggregate.
                    _dynHasCausticLiquid = hasCaustic;
                }
            }
        }
        else if (layer == Water)
        {
            if (!hasVerts)
            {
                _waterHasCausticLiquid = false;
            }
            else
            {
                // Same aggregate TileVertexCapture.EmitQuad already folded while the quad's mat was
                // live: the Water pass no longer needs its own walk over the stream.
                _waterHasCausticLiquid = hasCaustic;
            }
        }

        // Nothing to draw and the buffer is already known empty: the vanilla RT was cleared
        // on this same pass too, so the pair is already consistent and there is no work to do
        // (this is the "flying in the sky" case - it must not cost a 5.7 Mpx clear per frame).
        if (!hasVerts && _layerEmpty[layer]) return;

        // From here the target is really written (a clear or a draw), so the GI frame reuse guard
        // must see a new stamp even when Geo/Emit did not change (UV-only animation).
        _rasterStamp++;

        if (layer != Dynamic && layer != Entity)
            _staticDirty = true;

        // P0: "upload" = our share of the layer pass that is NOT vertex collection: the
        // Map + memcpy of the whole vertex stream plus the per-texture-run draw calls. It is
        // reported separately from the capture so the 24ms can be attributed honestly.
        long up0 = RcProfiler.Stamp();
        try
        {
            if (!hasVerts)
            {
                // ClearRenderTargetView does not require OMSetRenderTargets or state backup.
                _ctx.ClearRenderTargetView(_rtv[layer]!, new Color4(0f, 0f, 0f, 0f));
                _layerEmpty[layer] = true;
                return;
            }

            ID3D11Buffer vb = EnsureVb(layer, vertexCount);

            unsafe
            {
                MappedSubresource map = _ctx.Map(vb!, MapMode.WriteDiscard);
                long bytes = (long)vertexCount * Stride;
                System.Buffer.MemoryCopy((void*)verts, (void*)map.DataPointer, bytes, bytes);
                _ctx.Unmap(vb!, 0);
            }

            // FNA caches blend/depth by object reference and never re-issues them, so binding
            // our own states without restoring them leaves every later SpriteBatch batch drawn
            // with Opaque blending (the 15 Hz flicker). Snapshot and restore everything.
            using var scope = _stateScope.Begin();

            _ctx.OMSetRenderTargets(_rtv[layer]!);
            _ctx.ClearRenderTargetView(_rtv[layer]!, new Color4(0f, 0f, 0f, 0f));
            _layerEmpty[layer] = false;

            _ctx.RSSetViewport(new Viewport(0, 0, w, h, 0f, 1f));
            _ctx.OMSetBlendState(_blend);
            _ctx.OMSetDepthStencilState(_depth);
            _ctx.RSSetState(_raster);
            _ctx.IASetInputLayout(_layout);
            _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            _ctx.IASetVertexBuffer(0, vb!, Stride, 0);
            _ctx.VSSetShader(_vs);
            _ctx.PSSetShader(_ps);
            unsafe
            {
                MappedSubresource cbm = _ctx.Map(_cb!, MapMode.WriteDiscard);
                float* d = (float*)cbm.DataPointer;
                d[0] = w; d[1] = h; d[2] = NoAlphaTest ? 1f : 0f;
                // Must match RenderLayer's packing: 2 = Entity (coverage, emit) output, 0 = normal
                // layer G-buffer. The old Dynamic tag (1) was never read by TileQuad.hlsl.
                d[3] = (layer == Entity) ? 2f : 0f;
                _ctx.Unmap(_cb!, 0);
            }
            _ctx.VSSetConstantBuffer(0, _cb);
            _ctx.PSSetConstantBuffer(0, _cb);   // TargetU is read by the PS too (the diagnostic flag)
            _ctx.PSSetSamplers(0, 2, _samplersTwo);

            int offset = 0;
            int curBlendMode = 0; // 0 = _blend, 1 = _blendMaskErase, 2 = _blendMax
            ID3D11ShaderResourceView? lastTexSrv = null;
            bool hasBoundTex = false;
            ID3D11ShaderResourceView? lastMaskSrv = null;
            ID3D11ShaderResourceView? defaultMaskSrv = _whiteMaskTex?.Srv;
            for (int i = 0; i < texCount; i++)
            {
                int count = counts[i];
                if (count <= 0) continue;
                int runBlendMode;
                unsafe
                {
                    float runW = ((float*)verts)[offset * FloatsPerVertex + 7];
                    runBlendMode = runW < -2.5f ? 3 : (runW < -1.5f ? 2 : (runW < -0.5f ? 1 : 0));
                }
                if (runBlendMode != curBlendMode)
                {
                    _ctx.OMSetBlendState(runBlendMode == 3 ? _blendEmitAdd
                        : runBlendMode == 2 ? _blendMax
                        : runBlendMode == 1 ? _blendMaskErase : _blend);
                    curBlendMode = runBlendMode;
                }
                IntPtr nat = textures[i];
                ID3D11ShaderResourceView? texSrv = nat != IntPtr.Zero ? GetSrv(nat) : null;
                if (!hasBoundTex || !ReferenceEquals(texSrv, lastTexSrv))
                {
                    _ctx.PSSetShaderResource(0, texSrv);
                    lastTexSrv = texSrv;
                    hasBoundTex = true;
                }
                ID3D11ShaderResourceView? maskSrv = ((runBlendMode == 0 || runBlendMode == 3) && layer != Entity && nat != IntPtr.Zero)
                    ? GetEmitMaskSrv(nat, defaultMaskSrv)
                    : defaultMaskSrv;
                if (!ReferenceEquals(maskSrv, lastMaskSrv))
                {
                    _ctx.PSSetShaderResource(1, maskSrv);
                    lastMaskSrv = maskSrv;
                }
                _ctx.Draw((uint)count, (uint)offset);
                Draws++;
                offset += count;
            }
            _ctx.PSSetShaderResources(0, 2, _nullSrvsTwo);
        }
        finally { RcProfiler.AddUploadTicks(RcProfiler.Stamp() - up0); }
    }

    private void EnsureTileDynLightSize(int gridW, int gridH)
    {
        if (gridW <= 0 || gridH <= 0) return;
        if (_tileDynLight != null && _tileDynW == gridW && _tileDynH == gridH) return;
        _tileDynW = gridW;
        _tileDynH = gridH;
        _tileDynLight?.Dispose();
        _tileDynLight = null;

        ushort[] zeros = new ushort[gridW * gridH * 4];
        unsafe
        {
            fixed (ushort* p = zeros)
            {
                var init = new SubresourceData((IntPtr)p, (uint)(gridW * 8), (uint)(gridW * gridH * 8));
                _tileDynLight = GpuTex.Create(_dev, "TileDynLight", Format.R16G16B16A16_Float, gridW, gridH,
                    srv: true, uav: false, rt: false, init: init);
            }
        }
    }

    public void UploadTileDynLights(ushort[] half4, int gridW, int gridH,
        bool hasUpload, int uMinX, int uMinY, int uMaxX, int uMaxY)
    {
        if (gridW <= 0 || gridH <= 0) return;
        EnsureTileDynLightSize(gridW, gridH);
        if (!hasUpload || _tileDynLight == null || half4 == null || half4.Length < gridW * gridH * 4) return;
        if (uMinX < 0 || uMinY < 0 || uMaxX >= gridW || uMaxY >= gridH || uMinX > uMaxX || uMinY > uMaxY) return;

        unsafe
        {
            fixed (ushort* p = half4)
            {
                var box = new Vortice.Mathematics.Box(uMinX, uMinY, 0, uMaxX + 1, uMaxY + 1, 1);
                _ctx.UpdateSubresource(_tileDynLight.Tex, 0, box,
                    (IntPtr)(p + (uMinY * gridW + uMinX) * 4), (uint)(gridW * 8), 0);
            }
        }
    }

    /// <summary>
    /// Batch-rasterise all recorded <c>Lighting.AddLight</c> quads for the frame into
    /// <c>DynamicLight</c> (<c>giW x giH</c>, <c>R16G16B16A16_Float</c>) in a single draw
    /// call using hardware <c>BlendOperation.Max</c>.
    /// </summary>
    public void RenderDynamicLights(float[] verts, int vertexCount, int giW, int giH,
        ulong tileDynHash = 0UL, bool bindTileDyn = false)
    {
        using var _ = RcProfiler.Measure(ProfileMetric.Cpu_GbufferRaster);
        if (giW <= 0 || giH <= 0) return;
        EnsurePipeline();
        EnsureDynamicLightSize(giW, giH);
        if (_vs == null || _dynLightRtv == null) return;

        if (vertexCount <= 0)
        {
            _dynSigPrev = _dynSig; _dynSig = 0;
            if (_dynHadLight)
            {
                _ctx.ClearRenderTargetView(_dynLightRtv, new Color4(0f, 0f, 0f, 0f));
                _dynHadLight = false;
            }
            return;
        }

        _dynSigPrev = _dynSig;
        _dynSig = HashDynLightStream(verts, vertexCount) ^ tileDynHash;
        _dynHadLight = true;
        ID3D11Buffer vb = EnsureVb(DynLightVb, vertexCount);

        unsafe
        {
            MappedSubresource map = _ctx.Map(vb!, MapMode.WriteDiscard);
            fixed (float* src = verts)
            {
                long bytes = (long)vertexCount * Stride;
                System.Buffer.MemoryCopy(src, (void*)map.DataPointer, bytes, bytes);
            }
            _ctx.Unmap(vb!, 0);
        }

        using var scope = _stateScope.Begin();

        _ctx.OMSetRenderTargets(_dynLightRtv);
        _ctx.ClearRenderTargetView(_dynLightRtv, new Color4(0f, 0f, 0f, 0f));
        _ctx.RSSetViewport(new Viewport(0, 0, giW, giH, 0f, 1f));
        _ctx.OMSetBlendState(_blendMax);
        _ctx.OMSetDepthStencilState(_depth);
        _ctx.RSSetState(_raster);
        _ctx.IASetInputLayout(_layout);
        _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        _ctx.IASetVertexBuffer(0, vb!, Stride, 0);
        _ctx.VSSetShader(_vs);
        _ctx.PSSetShader(_ps);
        unsafe
        {
            MappedSubresource cbm = _ctx.Map(_cb!, MapMode.WriteDiscard);
            float* d = (float*)cbm.DataPointer;
            d[0] = giW; d[1] = giH; d[2] = 0f; d[3] = 0f;
            _ctx.Unmap(_cb!, 0);
        }
        _ctx.VSSetConstantBuffer(0, _cb);
        _ctx.PSSetConstantBuffer(0, _cb);
        _ctx.PSSetSampler(1, _linearSampler);
        _ctx.PSSetShaderResource(0, (bindTileDyn && _tileDynLight != null) ? _tileDynLight.Srv : null);
        _ctx.Draw((uint)vertexCount, 0);
        _ctx.PSSetShaderResource(0, null);
    }

    /// <summary>
    /// Quantised signature of the dynamic-light vertex stream (see <see cref="DynamicLightDirty"/>).
    /// One hash per quad: every light is 6 vertices whose first is (x0,y0,r,g,b), and since the
    /// radial footprint is a function of the peak channel, position + colour fully determines
    /// which GI texels the quad covers.
    /// </summary>
    private static ulong HashDynLightStream(float[] v, int vertexCount)
    {
        const int QuadFloats = 6 * FloatsPerVertex;   // 6 vertices per LightEntry quad
        ulong h = 14695981039346656037UL;
        int n = vertexCount * FloatsPerVertex;
        for (int i = 0; i + QuadFloats <= n; i += QuadFloats)
        {
            h = (h ^ (uint)Q(v[i])) * 1099511628211UL;
            h = (h ^ (uint)Q(v[i + 1])) * 1099511628211UL;
            h = (h ^ (uint)Q(v[i + 4] * 16f)) * 1099511628211UL;
            h = (h ^ (uint)Q(v[i + 5] * 16f)) * 1099511628211UL;
            h = (h ^ (uint)Q(v[i + 6] * 16f)) * 1099511628211UL;
        }
        return h;
    }

    /// <summary>Finite, range-clamped, rounded int. Guards the NaN/Inf -&gt; int.MinValue cast
    /// that has already produced one crash in this pipeline.</summary>
    private static int Q(float f)
        => float.IsFinite(f) ? (int)MathF.Round(Math.Clamp(f, -1e6f, 1e6f)) : 0;

    private ID3D11ShaderResourceView GetSrv(IntPtr texture)
    {
        if (_srv.TryGetValue(texture, out var srv)) return srv;
        var tex = new ID3D11Texture2D(texture);   // borrowed wrapper, never disposed
        srv = _dev.CreateShaderResourceView(tex, null);
        _srv[texture] = srv;
        _srvOrder.Enqueue(texture);
        while (_srv.Count > SrvCacheCap && _srvOrder.Count > 0)
        {
            IntPtr oldest = _srvOrder.Dequeue();
            if (_srv.TryGetValue(oldest, out var stale))
            {
                stale.Dispose();
                _srv.Remove(oldest);
            }
        }
        return srv;
    }

    private ID3D11ShaderResourceView? GetEmitMaskSrv(IntPtr atlasNative, ID3D11ShaderResourceView? defaultWhite)
    {
        if (_emitMaskProvider == null) return defaultWhite;
        if (_emitMaskByNative.TryGetValue(atlasNative, out var cached))
            return cached != null ? cached.Srv : defaultWhite;

        var (cacheable, data, mw, mh) = _emitMaskProvider(atlasNative);
        if (data == null || mw <= 0 || mh <= 0)
        {
            if (cacheable)
                _emitMaskByNative[atlasNative] = null;
            return defaultWhite;
        }
        if (!_emitMaskByData.TryGetValue(data, out GpuTex? tex))
        {
            unsafe
            {
                fixed (byte* p = data)
                {
                    var init = new SubresourceData((IntPtr)p, (uint)mw, (uint)(mw * mh));
                    tex = GpuTex.Create(_dev, "EmitMask", Format.R8_UNorm, mw, mh,
                        srv: true, uav: false, init: init);
                }
            }
            _emitMaskByData[data] = tex;
        }
        if (cacheable)
            _emitMaskByNative[atlasNative] = tex;
        return tex.Srv;
    }

    /// <summary>Vertex buffer for one layer. Returns the existing buffer when it is already
    /// big enough; grows only between passes, never while mapped.</summary>
    private ID3D11Buffer EnsureVb(int slot, int vertexCount)
    {
        int need = Math.Max(1024, vertexCount);
        ID3D11Buffer? cur = _vb[slot];
        if (cur != null && _vbCapacity[slot] >= need) return cur;
        cur?.Dispose();
        _vbCapacity[slot] = need;
        cur = _dev.CreateBuffer(new BufferDescription((uint)(need * Stride), BindFlags.VertexBuffer,
            ResourceUsage.Dynamic, CpuAccessFlags.Write, ResourceOptionFlags.None, 0));
        _vb[slot] = cur;
        return cur;
    }

    public void ClearSrvCache()
    {
        foreach (var kv in _srv) kv.Value.Dispose();
        _srv.Clear();
        _srvOrder.Clear();
        ClearEmitMaskCache();
    }

    public void Dispose()
    {
        _vs?.Dispose(); _ps?.Dispose(); _layout?.Dispose();
        for (int i = 0; i < _vb.Length; i++) { _vb[i]?.Dispose(); _vb[i] = null; _vbCapacity[i] = 0; }
        _cb?.Dispose(); _eraseCb?.Dispose(); _eraseCb = null; _eraseVb?.Dispose(); _eraseVb = null;
        _samplersTwo[0] = null; _samplersTwo[1] = null;
        _eraseSrvsTwo[0] = null; _eraseSrvsTwo[1] = null;
        _sampler?.Dispose(); _linearSampler?.Dispose(); _raster?.Dispose(); _rasterScissor?.Dispose(); _rasterScissor = null;
        _blend?.Dispose(); _blendMax?.Dispose(); _blendMaskErase?.Dispose(); _blendEmitAdd?.Dispose(); _depth?.Dispose();
        _whiteMaskTex?.Dispose(); _whiteMaskTex = null;
        for (int i = 0; i < LayerCount; i++)
        {
            _rtv[i]?.Dispose(); _layer[i]?.Dispose(); _rtv[i] = null; _layer[i] = null;
            _rtvAlt[i]?.Dispose(); _layerAlt[i]?.Dispose(); _rtvAlt[i] = null; _layerAlt[i] = null;
        }
        _dynLightRtv?.Dispose(); _dynLight?.Dispose(); _dynLightRtv = null; _dynLight = null;
        _tileDynLight?.Dispose(); _tileDynLight = null; _tileDynW = 0; _tileDynH = 0;
        _mergedG0?.Dispose(); _mergedAlbedo?.Dispose(); _mergedG0 = null; _mergedAlbedo = null;
        _staticG0?.Dispose(); _staticAlbedo?.Dispose(); _staticG0 = null; _staticAlbedo = null;
        _dynMaskTex?.Dispose(); _dynMaskTex = null;
        ClearSrvCache();
    }
}
