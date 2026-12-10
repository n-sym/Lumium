using System;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace RadianceCascadesTML.Gpu;

/// <summary>
/// Full snapshot + restore of the D3D11 **graphics** pipeline state around the G-buffer
/// raster pass - the only place the mod touches the graphics pipeline on FNA's device.
///
/// FNA keeps a *state cache* and only forwards a change when the object it is asked for
/// differs from the one it last applied (GraphicsDevice.ApplyState: blend / depth are
/// compared by reference, samplers/SRVs only when marked modified, vertex/pixel constant
/// buffers only when the effect is applied). Binding anything directly on the device is
/// therefore invisible to FNA and silently persists into vanilla's later draws of the
/// same frame.
///
/// The visible symptom of an incomplete restore is the sky / parallax background /
/// cave-background layer vanishing for one frame: those are the first SpriteBatch draws
/// after our pass, so a leaked vertex-shader constant buffer, sampler or SRV makes them
/// land wrong or sample nothing. It happens exactly on the frames where vanilla
/// re-renders the tile layer (1 frame in 4), and never in the sky because there are no
/// captured quads there, which is why the pass is skipped entirely.
///
/// So: snapshot everything we may touch, restore everything on dispose.
/// </summary>
internal sealed class D3DGraphicsStateScope : IDisposable
{
    // Default LayerGbuffer binds b0 (VS/PS), t0..t1 (PS: texture + emit mask), and s0..s1 (PS).
    // Fullscreen composite PS passes pass a larger srvSlots count (e.g. 17 for Relight t0..t16).
    private const int CbSlots = 1;     // b0
    private const int SampSlots = 2;   // s0..s1
    private readonly int _srvSlots;

    private readonly ID3D11DeviceContext _ctx;

    private ID3D11BlendState _blend;
    private readonly float[] _blendFactor = new float[4];
    private uint _sampleMask;
    private ID3D11DepthStencilState _depth;
    private uint _stencilRef;
    private ID3D11RasterizerState _raster;
    private Viewport _viewport;
    private readonly Vortice.RawRect[] _scissors = new Vortice.RawRect[1];
    private uint _scissorCount;

    private ID3D11InputLayout _layout;
    private readonly ID3D11Buffer[] _vb = new ID3D11Buffer[1];
    private readonly uint[] _vbStride = new uint[1];
    private readonly uint[] _vbOffset = new uint[1];
    private PrimitiveTopology _topology;

    private ID3D11VertexShader _vs;
    private ID3D11PixelShader _ps;
    private readonly ID3D11Buffer[] _vsCb = new ID3D11Buffer[CbSlots];
    private readonly ID3D11Buffer[] _psCb = new ID3D11Buffer[CbSlots];
    private readonly ID3D11SamplerState[] _psSamplers = new ID3D11SamplerState[SampSlots];
    private readonly ID3D11ShaderResourceView[] _psSrvs;

    private readonly ID3D11RenderTargetView[] _rtv = new ID3D11RenderTargetView[1];
    private ID3D11DepthStencilView _dsv;

    private bool _active;
    private int _batchDepth;
    private static bool _logged;

    public readonly struct Guard : IDisposable
    {
        private readonly D3DGraphicsStateScope _owner;
        private readonly bool _restoreOnDispose;
        internal Guard(D3DGraphicsStateScope owner, bool restoreOnDispose)
        {
            _owner = owner;
            _restoreOnDispose = restoreOnDispose;
        }
        public void Dispose()
        {
            if (_restoreOnDispose)
                _owner?.RestoreNow();
        }
    }

    public readonly struct BatchGuard : IDisposable
    {
        private readonly D3DGraphicsStateScope _owner;
        internal BatchGuard(D3DGraphicsStateScope owner) => _owner = owner;
        public void Dispose() => _owner?.EndBatch();
    }

    /// <summary>True when this scope currently holds a live snapshot of FNA's graphics state.</summary>
    public bool IsActive => _active;

    /// <summary>
    /// Detaches OM render targets only if this scope has ALREADY snapshotted FNA's active
    /// targets. Calling <c>OMSetRenderTargets(null)</c> before <see cref="Begin"/> runs inside a
    /// lazy <see cref="BeginBatch"/> wipes FNA's bound backbuffer RTV before it is saved, causing
    /// a subsequent <see cref="Begin"/> (e.g. direct-RTV composite) to snapshot and restore a NULL
    /// RTV so FNA's cached <c>SetRenderTarget(null)</c> skips rebinding the backbuffer.
    /// </summary>
    public void UnbindRtvIfActive()
    {
        if (_active)
            _ctx.OMSetRenderTargets((ID3D11RenderTargetView)null);
    }

    /// <summary>
    /// Lazy re-entrant batch scope for consecutive G-buffer / dynamic-light raster passes.
    /// Captures FNA's graphics state only if at least one pass actually draws, and restores it
    /// once when the outermost batch scope exits.
    /// </summary>
    public BatchGuard BeginBatch()
    {
        _batchDepth++;
        return new BatchGuard(this);
    }

    private void EndBatch()
    {
        if (_batchDepth > 0 && --_batchDepth == 0)
            RestoreNow();
    }

    /// <summary>
    /// SharpGen's <c>OMGet*</c> / <c>*Get*</c> helpers wrap whatever pointer COM returned,
    /// including <c>null</c> ("nothing bound"). A wrapper around IntPtr.Zero still looks
    /// non-null to C# and would make <see cref="Dispose"/> call Release() on address 0,
    /// so every captured view is normalised to a real null reference.
    /// </summary>
    private static T Nz<T>(T obj) where T : ComObject
        => (obj == null || obj.NativePointer == IntPtr.Zero) ? null : obj;

    private static void NzArray<T>(T[] a) where T : ComObject
    {
        for (int i = 0; i < a.Length; i++) a[i] = Nz(a[i]);
    }

    private static void DisposeAndClearArray<T>(T[] a) where T : ComObject
    {
        for (int i = 0; i < a.Length; i++)
        {
            a[i]?.Dispose();
            a[i] = null;
        }
    }

    public D3DGraphicsStateScope(ID3D11DeviceContext ctx, int srvSlots = 2)
    {
        _ctx = ctx ?? throw new ArgumentNullException(nameof(ctx));
        _srvSlots = Math.Max(1, srvSlots);
        _psSrvs = new ID3D11ShaderResourceView[_srvSlots];
    }

    /// <summary>Snapshot FNA's active graphics state into this reusable scope (zero heap allocs).
    /// When called inside <see cref="BeginBatch"/>, reuses the batch snapshot if already captured.</summary>
    public unsafe Guard Begin()
    {
        if (_active)
        {
            if (_batchDepth > 0)
                return new Guard(this, restoreOnDispose: false);
            throw new InvalidOperationException("D3DGraphicsStateScope re-entered before Dispose");
        }

        try
        {
            fixed (float* factor = _blendFactor)
                _ctx.OMGetBlendState(out _blend, factor, out _sampleMask);
            _blend = Nz(_blend);

            _ctx.OMGetDepthStencilState(out _depth, out _stencilRef);
            _depth = Nz(_depth);

            _raster = Nz(_ctx.RSGetState());
            _viewport = _ctx.RSGetViewport();
            _scissorCount = 1u;
            _ctx.RSGetScissorRects(ref _scissorCount, _scissors);
            _layout = Nz(_ctx.IAGetInputLayout());

            _ctx.IAGetVertexBuffers(0u, 1u, _vb, _vbStride, _vbOffset);
            _vb[0] = Nz(_vb[0]);

            _topology = _ctx.IAGetPrimitiveTopology();
            _vs = Nz(_ctx.VSGetShader());
            _ps = Nz(_ctx.PSGetShader());

            _ctx.VSGetConstantBuffers(0u, CbSlots, _vsCb);
            _ctx.PSGetConstantBuffers(0u, CbSlots, _psCb);
            _ctx.PSGetSamplers(0u, SampSlots, _psSamplers);
            _ctx.PSGetShaderResources(0u, (uint)_srvSlots, _psSrvs);
            NzArray(_vsCb);
            NzArray(_psCb);
            NzArray(_psSamplers);
            NzArray(_psSrvs);

            _ctx.OMGetRenderTargets(1u, _rtv, out _dsv);
            _rtv[0] = Nz(_rtv[0]);
            _dsv = Nz(_dsv);
            _active = true;
        }
        catch
        {
            ReleaseCapturedRefs();
            throw;
        }

        if (!_logged)
        {
            _logged = true;
            Log.Info($"[rc] d3d state scope: blend={_blend != null} depth={_depth != null}" +
                     $" raster={_raster != null} rtv={_rtv[0] != null} dsv={_dsv != null}" +
                     $" vp={_viewport.Width}x{_viewport.Height}" +
                     $" vsCb0={_vsCb[0] != null} psCb0={_psCb[0] != null}" +
                     $" psSamp0={_psSamplers[0] != null} psSrv0={_psSrvs[0] != null}");
        }
        return new Guard(this, restoreOnDispose: _batchDepth == 0);
    }

    public void Dispose() => RestoreNow();

    private unsafe void RestoreNow()
    {
        if (!_active) return;
        _active = false;

        // Restore in reverse bind order, then drop the references the Get* calls added.
        _ctx.OMSetRenderTargets(1u, _rtv, _dsv);
        _ctx.PSSetShader(_ps);
        _ctx.VSSetShader(_vs);
        _ctx.PSSetConstantBuffers(0u, CbSlots, _psCb);
        _ctx.VSSetConstantBuffers(0u, CbSlots, _vsCb);
        _ctx.PSSetSamplers(0u, SampSlots, _psSamplers);
        _ctx.PSSetShaderResources(0u, (uint)_srvSlots, _psSrvs);
        _ctx.IASetPrimitiveTopology(_topology);
        _ctx.IASetVertexBuffer(0u, _vb[0], _vbStride[0], _vbOffset[0]);
        _ctx.IASetInputLayout(_layout);
        _ctx.RSSetViewport(_viewport);
        if (_scissorCount > 0u)
            _ctx.RSSetScissorRects(_scissorCount, _scissors);
        _ctx.RSSetState(_raster);
        _ctx.OMSetDepthStencilState(_depth, _stencilRef);
        if (_blend == null)
        {
            _ctx.OMSetBlendState(null, null, _sampleMask);
        }
        else
        {
            fixed (float* factor = _blendFactor)
                _ctx.OMSetBlendState(_blend, factor, _sampleMask);
        }

        ReleaseCapturedRefs();
    }

    private void ReleaseCapturedRefs()
    {
        DisposeAndClearArray(_psSrvs);
        DisposeAndClearArray(_psSamplers);
        DisposeAndClearArray(_psCb);
        DisposeAndClearArray(_vsCb);
        _rtv[0]?.Dispose(); _rtv[0] = null;
        _dsv?.Dispose(); _dsv = null;
        _ps?.Dispose(); _ps = null;
        _vs?.Dispose(); _vs = null;
        _layout?.Dispose(); _layout = null;
        _vb[0]?.Dispose(); _vb[0] = null;
        _raster?.Dispose(); _raster = null;
        _depth?.Dispose(); _depth = null;
        _blend?.Dispose(); _blend = null;
    }
}
