using System;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using Vortice.Direct3D11;
using Vortice.DXGI;
using MapFlags = Vortice.Direct3D11.MapFlags;

namespace RadianceCascadesTML.Gpu;

/// <summary>
/// Radiance Cascades GI renderer - D3D11 port of webgpuRenderer.ts, running on
/// FNA's own device/immediate context.
///
/// D3D11 differences that removed whole subsystems from the retired D3D12 backend
/// (this renderer is D3D11-only; there is no D3D12 path left in the project):
///   * no command lists/allocators/descriptor heaps/root signatures/fences: the
///     immediate context executes in order, so a pass is "bind views, dispatch";
///   * no resource states: D3D11 tracks hazards, so no explicit barriers and no
///     "return the texture to COMMON before the other API touches it" dance;
///   * no per-dispatch descriptor slots: bindings are captured at call time;
///   * no fp16 variant (SM6.2/DXIL); every PSO is DXBC cs_5_0 from fxc.
/// </summary>
public sealed unsafe partial class RadianceRenderer : IDisposable
{
    private readonly HostContext _host;
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _ctx;
    private int _fboW, _fboH;

    // ---- GI intermediates (R11G11B10_FLOAT where supported / R16G16B16A16_FLOAT fallback, SRV + UAV) ----
    private GpuTex _zeroTex, _sdfTex, _skyWinTex, _wallEmitTex, _emitRawTex, _emitMip0Tex, _bloomTex, _fogVolTex;
    // Option B2: half-res Euclidean emitter distance JFA (R16_Float) + fused full-GI-res 4-byte
    // MarchFieldTex (R16G16_Float: .x = occDist, .y = tight conservative emitDist with 7x7 LDS near-field).
    private Format _emitDistFormat = Format.R16_Float;
    private GpuTex _emitDistTex, _marchFieldTex;
    private readonly GpuTex[] _emitJfaTex = new GpuTex[2];
    private int _emitDistW, _emitDistH;
    // Option A2: stream-compacted 2-pass Adaptive Bilinear 4x indirect buffers (zero warp lockstep).
    private ID3D11Buffer _rcHardBuf, _rcHardCountBuf, _rcIndirectArgsBuf;
    private ID3D11ShaderResourceView _rcHardSrv, _rcHardCountSrv;
    private ID3D11UnorderedAccessView _rcHardUav, _rcHardCountUav, _rcIndirectArgsUav;

    // Env-gated deep GPU sub-pass profiler (RC_RC_PROF=1 only; zero cost when off).
    private static readonly bool _rcProfEnabled = Environment.GetEnvironmentVariable("RC_RC_PROF") == "1";
    private int _rcProfFrame;
    private bool _rcProfActiveThisFrame;
    private ID3D11Query _rcProfDisjoint;
    private ID3D11Query[] _rcProfTs; // 0..11: c0..c5 start/mid/end (3 per level -> 18), 18..23: fogVol/relit/fogComp
    private ID3D11Buffer _rcProfCountStaging; // 6 * 4B staging for hardCount per cascade
    private ID3D11Buffer _rcProfSampleStaging; // 4096 * 16B staging for hardMask histogram
    private readonly bool[] _rcProfLevelTwoPass = new bool[6];
    private int _rcProfTopCasc;
    private bool _rcProfHasFogVol;
    /// <summary>GI-resolution pre-sampled fog field (FogComposite's 9-tap filter moved here),
    /// so the full-screen composite reads one bilinear sample instead of nine.</summary>
    private GpuTex _fogPreTex;
    private GpuTex[] _jfaTex = new GpuTex[2];
    private GpuTex[] _casTex = new GpuTex[2];
    /// <summary>One sink texture per far-cascade refresh bucket (K-frame amortization).
    /// Allocated lazily only while <see cref="GiFeatures.CascadeAmortMode"/> is enabled.</summary>
    private readonly GpuTex[] _casBucketTex = new GpuTex[GiConfig.MaxAmortBuckets];
    private GpuTex[] _histTex = new GpuTex[2];
    private GpuTex[] _mipTex = new GpuTex[3];
    private GpuTex[] _blTex = new GpuTex[2];
    private GpuTex _blSeedTex, _blDecayTex, _blWaterTex;
    private Format _blWaterFormat = Format.R8_UNorm;
    /// <summary>Dual-grid corner light LUT, (tilesX+1) x (tilesY+1) R16G16B16A16_FLOAT.
    /// Relight samples this via hardware bilinear instead of loading four texels per pixel
    /// (loading 4 texels only when specular/normal debug explicitly requires light gradients).</summary>
    private GpuTex _cornerTex;
    private int _worldW, _worldH;
    private int _lastRtW, _lastRtH;
    private readonly int[] _mipW = new int[3];
    private readonly int[] _mipH = new int[3];

    // ---- Material LUT (256x3 lookup) & Static Emit Color/Area Grid ((tilesX+1)x(tilesY+1)) ----
    private GpuTex _matLutTex, _skyPhaseLut, _staticEmitTex, _staticEmitDhTex;
    private int _lastStaticEmitVersion = -1;
    /// <summary>Monotonic counter bumped every time a NEW static-emitter grid is uploaded.
    /// Auxiliary passes compare it against their cached version instead of the raw capture
    /// version, which also changes when the texture is recreated at a new size.</summary>
    private int _staticEmitVer;
    private float[] _matLutCpu;
    private ushort[] _skyPhaseLutCpu;
    private SkyPhaseLutKey _skyLutKey;
    private bool _skyLutDirty = true;
    private bool _matLutUploaded;
    private Format _giHdrFormat = Format.R16G16B16A16_Float;
    private const int SkyLutWidth = 512;

    // ---- shaders / sampler ----
    private ID3D11ComputeShader _jfaSeed, _jfaStep, _jfaTail, _emitPrefilter,
        _emitDistSeed, _emitDistStep, _emitDistTail, _marchFieldBuild, _rcBuildIndirectArgs,
        _rcTop, _rcTopPC, _rcM0, _rcM1, _rcM1C0, _rcM23, _rcM4, _rcM1P1, _rcM1P1B3, _rcM1P1P2, _rcM1P1PC, _rcM1P1PCN,
        _rcM1P2, _rcM1P2B3, _rcM1P2B3N, _rcRefRaymarch,
        _rcLegTop, _rcLegM0, _rcLegM1, _rcLegM23, _rcLegM4, _rcLegM1P1, _rcLegM1P2, _temporal,
        _scatterMip, _bloomComposite, _blockLightSeed, _blockLight, _cornerLut, _dbgShader, _relight, _relightProd, _relightProdHdr,
        _fogVolume, _fogComposite, _fogPreSample, _fogCompositeHdr, _mergeGbuffer, _mergeDynOverlay;
    // Direct-to-RTV fullscreen-triangle PS pipeline for the final screen composite
    // (eliminates ScreenOut UAV write + full-screen CopyResource back into screenTarget1).
    private ID3D11VertexShader _fsTriVs;
    private ID3D11PixelShader _relightPs, _relightProdPs, _fogCompositePs, _fogCompositeHdrPs;
    private ID3D11RasterizerState _fsRaster;
    private ID3D11BlendState _fsBlend;
    private ID3D11DepthStencilState _fsDepth;
    private D3DGraphicsStateScope _fsStateScope;
    private bool _ownsFsStateScope;
    private readonly ID3D11SamplerState[] _psSamplers1 = new ID3D11SamplerState[1];
    private readonly ID3D11ShaderResourceView[] _nullPsSrvs17 = new ID3D11ShaderResourceView[17];
    private readonly ID3D11ShaderResourceView[] _nullPsSrvs5 = new ID3D11ShaderResourceView[5];
    public bool HasDirectRtvComposite => _fsTriVs != null && _relightPs != null && _fogCompositePs != null && _fsStateScope != null;

    /// <summary>Share LayerGbuffer's D3DGraphicsStateScope so ApplyScreenGi's BeginGraphicsBatch
    /// snapshots/restores FNA's graphics state ONCE across Dynamic/Entity/DynLight + direct-RTV PS.</summary>
    internal void SetSharedGraphicsStateScope(D3DGraphicsStateScope scope)
    {
        if (scope == null) return;
        if (_ownsFsStateScope) _fsStateScope?.Dispose();
        _fsStateScope = scope;
        _ownsFsStateScope = false;
    }
    private ID3D11SamplerState _linearSampler, _skyLutSampler;
    private ID3D11ComputeShader _boundShader;
    private readonly ID3D11Buffer[] _boundCbs = new ID3D11Buffer[4]; // slots b0..b3
    private int _boundSrvCount;
    private int _boundUavCount;
    private bool _samplersBound;
    private bool _csDirty;
    private int _computeBatchDepth;

    public readonly struct ComputeBatchScope : IDisposable
    {
        private readonly RadianceRenderer _owner;
        internal ComputeBatchScope(RadianceRenderer owner) => _owner = owner;
        public void Dispose() => _owner?.EndComputeBatch();
    }

    /// <summary>
    /// Ref-counted batch scope for back-to-back compute passes (Merge -> GI -> Relight -> Fog).
    /// Defers CS teardown until the outermost scope exits while keeping standalone passes safe.
    /// </summary>
    public ComputeBatchScope BeginComputeBatch()
    {
        _computeBatchDepth++;
        return new ComputeBatchScope(this);
    }

    internal void EndComputeBatch()
    {
        if (_computeBatchDepth > 0 && --_computeBatchDepth == 0)
            UnbindAfterPass();
    }

    /// <summary>Drops active CS bindings immediately (used before CopyResource to FNA targets).</summary>
    public void FlushComputeBindings()
    {
        try { UnbindAll(); }
        catch (Exception e) { Log.Warn("[rc] flush compute bindings failed: " + e.Message); }
    }

    // ---- constant buffers (dynamic, written with Map/WriteDiscard) ----
    private ID3D11Buffer _frameCb, _frameCbWarm, _stepCb, _relightCb, _fogCb, _dbgCb, _layersCb;
    private ID3D11Buffer _indirectShift3Cb, _indirectShift4Cb;
    private readonly ID3D11ShaderResourceView[] _mergeSrvs = new ID3D11ShaderResourceView[11];
    private readonly ID3D11UnorderedAccessView[] _uavTwo = new ID3D11UnorderedAccessView[2];
    private readonly ID3D11UnorderedAccessView[] _uavThree = new ID3D11UnorderedAccessView[3];
    private readonly ID3D11UnorderedAccessView[] _uavFour = new ID3D11UnorderedAccessView[4];
    private bool _staticCacheValid;
    private int _lastStaticRtW, _lastStaticRtH;
    private readonly LayerMergeOffsets[] _prevInOffsets = new LayerMergeOffsets[4];
    private readonly LayerMergeOffsets[] _lastStOffsets = new LayerMergeOffsets[4];
    private readonly ID3D11ShaderResourceView[] _lastStSrvs = new ID3D11ShaderResourceView[4];
    private readonly bool[] _lastStEmpty = new bool[4];
    private readonly ID3D11ShaderResourceView[] _srvs1 = new ID3D11ShaderResourceView[1];
    private readonly ID3D11ShaderResourceView[] _srvs2 = new ID3D11ShaderResourceView[2];
    private readonly ID3D11ShaderResourceView[] _srvs3 = new ID3D11ShaderResourceView[3];
    private readonly ID3D11ShaderResourceView[] _srvs4 = new ID3D11ShaderResourceView[4];
    private readonly ID3D11ShaderResourceView[] _srvs5 = new ID3D11ShaderResourceView[5];
    private readonly ID3D11ShaderResourceView[] _srvs6 = new ID3D11ShaderResourceView[6];
    private readonly ID3D11ShaderResourceView[] _srvs7 = new ID3D11ShaderResourceView[7];
    private readonly ID3D11ShaderResourceView[] _srvs8 = new ID3D11ShaderResourceView[8];
    private readonly ID3D11ShaderResourceView[] _srvs9 = new ID3D11ShaderResourceView[9];
    private readonly GiViewportSpec _cachedGiSpec = new();
    private int[] _cachedJfaSteps = Array.Empty<int>();
    private int _cachedJfaW, _cachedJfaH;

    /// <summary>Current-frame aligned deferred G-buffer, produced by BuildGiGbuffer.hlsl:
    /// R = coverage, G = materialId/255, B = (shape|layer&lt;&lt;4)/255, A = emission.</summary>
    public GpuTex G0;
    /// <summary>Albedo of whatever surface is top-most in the merged G-buffer.</summary>
    public GpuTex G0Albedo;
    /// <summary>Deferred dynamic light RT rasterised from Lighting.AddLight calls (giW x giH).</summary>
    public GpuTex DynamicLight;
    /// <summary>True when dynamic lights were drawn or cleared this frame.</summary>
    public bool DynamicLightDirty;
    /// <summary>Forwarded from LayerGbuffer: the Entity layer capture changed this frame.</summary>
    public bool EntityDirty;
    /// <summary>Forwarded from LayerGbuffer: the Dynamic (item/projectile) layer changed this frame.</summary>
    public bool DynLayerDirty;
    /// <summary>Monotonic layer content versions forwarded from LayerGbuffer (distinguish real
    /// geometry/emitter/entity changes from identical vanilla 15 Hz layer redraws).</summary>
    public int GeoContentVer, EmitContentVer, EntityContentVer, DynContentVer;


    // scratch (no per-frame allocation)
    private readonly ID3D11ShaderResourceView[] _srvsFog = new ID3D11ShaderResourceView[5];
    private readonly ID3D11ShaderResourceView[] _relightSrvs = new ID3D11ShaderResourceView[17];
    private bool _bloomValidThisFrame;
    private bool _mipValidThisFrame;
    private bool _fogVolValidThisFrame;

    private bool _blInitialized;
    private (float x, float y, float w, float h)? _prevRect;
    private int _jfaReadIdx, _histIdx, _blIdx;
    /// <summary>Consecutive frames the JFA was skipped; capped so a quantised dynamic-light
    /// signature can never suppress the seed rebuild indefinitely.</summary>
    private int _jfaSkippedFrames;
    private int _lastJfaGeoVer = -1;
    private int _lastJfaEmitVer = -1;
    private int _lastJfaStaticEmitVer = -1;
    /// <summary>Cached JFA/SDF tail validity (Stage 3 auxiliary amortization). The SDF tail is
    /// a pure function of the merged G-buffer, static emit grid, sky, player and temporal
    /// history, so it can be reused while all of those are unchanged.</summary>
    private bool _sdfCacheValid;
    private int _lastSdfGeoVer = -1;
    private int _lastSdfEmitVer = -1;
    private int _lastSdfStaticEmitVer = -1;
    private float _lastSdfAbsScale = float.NaN;
    private bool _lastSdfConeEmit;
    private bool _lastSdfSubpix;
    private bool _lastSdfStaticWalls;
    private float _lastSdfBounce;
    private int _sdfSkippedFrames;
    /// <summary>Scatter-mip + bloom cache validity.</summary>
    private bool _mipValidCache;
    private bool _bloomValidCache;
    private float _lastMipOpenSkyLuma = float.NaN;
    /// <summary>BlockLight + corner LUT cache validity and its parameter key.</summary>
    private bool _blValidCache;
    private int _lastBlParamsKey;
    /// <summary>Fog volume cache validity, version and parameter key.</summary>
    private bool _fogVolValidCache;
    private int _fogVolVersion;
    private int _lastFogParamsKey;
    /// <summary>GI-resolution FogPreSample cache (reused until the volume or an input moves).</summary>
    private bool _fogPreValidCache;
    private int _fogPreBuiltVolVersion = -1;
    private float _lastFogPreSunAngle = float.NaN;
    private float _lastFogPreGiRectX = float.NaN, _lastFogPreGiRectY = float.NaN;
    private float _lastJfaPlayerX, _lastJfaPlayerY, _lastJfaPlayerW, _lastJfaPlayerH;
    private float _lastJfaRectX = float.NaN, _lastJfaRectY, _lastJfaRectW, _lastJfaRectH;
    private float _lastLoggedDbg = -1f;

    // ---- tuning (mirrored into Relight.hlsl) ----
    /// <summary>Tuning multiplier applied to the light field inside the relight pass.</summary>
    public float RelightLightScale = 1f;
    /// <summary>0 = relight, 1 = light field only, 2 = albedo only, 3 = alignment probe.</summary>
    public float RelightDebug;
    /// <summary>Ambient colour floor for the composite (time-of-day dependent).</summary>
    public float RelightAmbientR = 0.05f, RelightAmbientG = 0.055f, RelightAmbientB = 0.075f;
    /// <summary>SharpPort material-response knobs mirrored into the composite.</summary>
    public float RelightAbsorptionScale = 0.55f, RelightBlockExtinction = 0.22f,
        RelightScatterWeight = 0.22f;
    /// <summary>Legacy PBR specular knob. No HLSL variant reads it any more, so it is NOT in
    /// RelightCb; kept only so the existing SpikeGpu tuning call site keeps compiling.</summary>
    public float RelightSpecularScale = 0.5f;
    public float RelightSunAngle = 1.2f;
    public float RelightSunR = 0.2f, RelightSunG = 0.2f, RelightSunB = 0.2f;
    public float RelightExposure = 1f, RelightToneMap;
    /// <summary>Grid-space point the alignment probe (RelightDebug 3) marks.</summary>
    public float RelightProbeX, RelightProbeY;
    public float RelightSkyLine;
    public float RelightHellLine = -100f;
    public float RelightHellR, RelightHellG, RelightHellB;
    /// <summary>Seconds since world load (R_Time in the relight CB).</summary>
    public float RelightTime;
    public float RelightConservativeFusion = 1f;
    public float RelightSelfGlowLerp = 1f;
    /// <summary>Fast Dual-Kawase multi-mip HDR bloom strength (R_Bloom). Reuses the
    /// 3-level scatter pyramid the GI chain already builds, so it costs no extra pass;
    /// 0 disables it and the composite then fetches no bloom samples at all.</summary>
    public float RelightBloom = 0.15f;
    /// <summary>GI-driven block &amp; foliage rim lighting multiplier (R_RimLightScale).</summary>
    public float RelightRimLightScale = 0.65f;
    /// <summary>World-locked water scattering, volumetric shafts &amp; caustics toggle/strength (R_WaterCaustics).</summary>
    public float RelightWaterCaustics = 1f;
    /// <summary>Distant background isolation mode for gbLayer == 0:
    /// 0 = off, 1 = above horizon (world.y >= R_SkyLine), 2 = all.</summary>
    public float RelightFilterBgLocalGi = 1f;
    /// <summary>BlockLight live calibration knobs (default values match shipped behavior).</summary>
    public float BlockLightEmitScale = 0f;
    public float BlockLightMipMix = 0.30f;
    public float BlockLightAirSpread = 0.85f;
    public float BlockLightSolidSpread = 0.80f;
    public float BlockLightPersistence = 1f;
    public float RelightBlGain = 1f;
    public float RelightBlAirWallMask = 1f;
    public float RelightBlDecoEntMask = 1f;
    public float RelightBlSolidSurfMask = 1f;
    /// <summary>0 = off; 1 cascade0, 2-4 scatter mips, 5 SDF, 6 BlockLight,
    /// 7 world data, 8 material albedo, 9 emitters.</summary>
    public int DebugView;

    /// <summary>Vanilla emitter byte -> HDR emitter scale (SharpPort torch ~3.8).</summary>
    public const float EmitGain = 2.6f / 255f;

    public bool GiInitialized => _fboW > 0 && _fboH > 0
        && _sdfTex != null && _casTex[0] != null && _histTex[0] != null;

    /// <summary>Current (just-written) BlockLight texture, for the heatmap dump.</summary>
    public GpuTex CurrentBlockLightTex => Features.BlockLight ? _blTex[_blIdx] : _zeroTex;

    public RadianceRenderer(HostContext host)
    {
        _host = host;
        _device = host.Device;
        _ctx = host.Ctx;
        try
        {
            CreateSampler();
            CreateUniforms();
            CreateComputePipelines();
            CreateWorldTextures();
        }
        catch
        {
            // a mid-construction failure (e.g. a missing cso in CreateCompute) leaves the
            // caller no reference to Dispose, so roll back the created COM objects here
            try { Dispose(); } catch { }
            throw;
        }
        Log.Info("GI pipelines ready (D3D11, DXBC cs_5_0)");
    }

    // ================================================================== setup
    private void CreateSampler()
    {
        // Trilinear clamp sampler: identical to bilinear on 1-mip textures and gives smooth
        // hardware LOD interpolation across the 4-level EmitMipTex pyramid in RcCascade.
        _linearSampler = _device.CreateSamplerState(new SamplerDescription(
            Filter.MinMagMipLinear,
            TextureAddressMode.Clamp, TextureAddressMode.Clamp, TextureAddressMode.Clamp,
            0f, 1, ComparisonFunction.Never, 0f, float.MaxValue));
        // Periodic azimuthal angle LUT (U wraps over 2*pi, V clamps to exact row 0/1)
        _skyLutSampler = _device.CreateSamplerState(new SamplerDescription(
            Filter.MinMagLinearMipPoint,
            TextureAddressMode.Wrap, TextureAddressMode.Clamp, TextureAddressMode.Clamp,
            0f, 1, ComparisonFunction.Never, 0f, float.MaxValue));
        _samplersTwo[0] = _linearSampler;
        _samplersTwo[1] = _skyLutSampler;
        _psSamplers1[0] = _linearSampler;
    }

    private ID3D11Buffer NewCb(int bytes, string name)
    {
        ID3D11Buffer cb = _device.CreateBuffer((uint)bytes, BindFlags.ConstantBuffer,
            ResourceUsage.Dynamic, CpuAccessFlags.Write, ResourceOptionFlags.None, 0);
        Log.Info($"  cb {name} {bytes}B (dynamic)");
        return cb;
    }

    private ID3D11Buffer NewCb<T>(string name) where T : unmanaged
        => NewCb((sizeof(T) + 15) & ~15, name);

    private ID3D11Buffer NewImmutableFloat4Cb(float x, float y, float z, float w)
    {
        Vector4 v = new(x, y, z, w);
        var desc = new BufferDescription(16u, BindFlags.ConstantBuffer, ResourceUsage.Immutable, CpuAccessFlags.None, ResourceOptionFlags.None, 0u);
        return _device.CreateBuffer(desc, new SubresourceData((IntPtr)(&v), 16u, 16u));
    }

    private void CreateUniforms()
    {
        _frameCb = NewCb<GiFrameCb>("GiFrameCb");
        _frameCbWarm = NewCb<GiFrameCb>("GiFrameCbWarm");
        _stepCb = NewCb<StepCb>("GiStepCb");
        _relightCb = NewCb<RelightCb>("RelightCb");
        _fogCb = NewCb<FogCb>("FogCb");
        _dbgCb = NewCb<DbgCb>("DebugViewCb");
        _layersCb = NewCb<GiLayersCb>("GiLayersCb");
        _indirectShift3Cb = NewImmutableFloat4Cb(3f, 0f, 0f, 0f);
        _indirectShift4Cb = NewImmutableFloat4Cb(4f, 0f, 0f, 0f);
    }

    private ID3D11ComputeShader CreateCompute(string file)
    {
        byte[] blob = _host.LoadCso(Path.ChangeExtension(file, ".cso"));
        if (blob == null || blob.Length == 0)
            throw new InvalidOperationException("missing shader bytecode: " + file);
        ID3D11ComputeShader sh = _device.CreateComputeShader(blob, null);
        Log.Info($"  compute PSO ok: {file} ({blob.Length}B, DXBC cs_5_0)");
        return sh;
    }

    private void CreateComputePipelines()
    {
        Log.Info("Compiling GI compute pipelines...");
        _jfaSeed = CreateCompute("JfaSeed.hlsl");            // t0..t4; u0 jfa (R16G16_UInt)
        _jfaStep = CreateCompute("JfaStep.hlsl");            // b1 step; t0 prev; u0 jfa
        _jfaTail = CreateCompute("JfaLdsTailSdf.hlsl");      // t0..t6; u0 sdf, u1 skyWin+occDist, u2 emitMip0 / rawEmit
        _emitPrefilter = CreateCompute("EmitPrefilter.hlsl"); // t0 rawEmit, t1 dynLight; u0 emitMip0
        _emitDistSeed = CreateCompute("EmitDistSeed.hlsl");  // b1 step; t0 emitMip0; u0 emitJfa
        _emitDistStep = CreateCompute("EmitDistStep.hlsl");  // b1 step; t0 prevEmitJfa; u0 emitJfa
        _emitDistTail = CreateCompute("EmitDistTail.hlsl");  // b1 step; t0 emitJfa; u0 emitDist (R16F)
        _marchFieldBuild = CreateCompute("MarchFieldBuild.hlsl"); // b1 step; t0..t3; u0 marchField (R16G16F)
        _rcBuildIndirectArgs = CreateCompute("RcBuildIndirectArgs.hlsl"); // t0 hardCount; u0 indirectArgs
        _rcTop     = CreateCompute("RcCascade_Top.cso");       // ConeEmit specialized: top cascade (isFinalPass)
        _rcTopPC   = CreateCompute("RcCascade_TopPC.cso");     // ConeEmit specialized: probe-coherent narrow-cone top (c5)
        _rcM0      = CreateCompute("RcCascade_M0.cso");        // ConeEmit specialized: Mode 0 / non-subdividing
        _rcM1      = CreateCompute("RcCascade_M1.cso");        // ConeEmit specialized: Mode 1 (pure classic Bilinear 4x)
        _rcM1C0    = CreateCompute("RcCascade_M1C0.cso");      // ConeEmit specialized: Mode 1 c0 Bary3 (hoisted solid exit)
        _rcM23     = CreateCompute("RcCascade_M23.cso");       // ConeEmit specialized: Mode 2/3 (Interlaced / Nearest 1x)
        _rcM4      = CreateCompute("RcCascade_M4.cso");        // ConeEmit specialized: Mode 4 (TileClamp 1x)
        _rcM1P1    = CreateCompute("RcCascade_M1P1.cso");      // ConeEmit specialized: Mode 1 Adaptive Pass 1 (general)
        _rcM1P1B3  = CreateCompute("RcCascade_M1P1B3.cso");    // ConeEmit specialized: Mode 1 Pass 1 Bary3 (c1)
        _rcM1P1P2  = CreateCompute("RcCascade_M1P1P2.cso");    // ConeEmit specialized: Mode 1 Pass 1 2x2 Probe-Coherent Bary3 (c2)
        _rcM1P1PC  = CreateCompute("RcCascade_M1P1PC.cso");    // ConeEmit specialized: Mode 1 Pass 1 Probe-Coherent Bary3 (c3)
        _rcM1P1PCN = CreateCompute("RcCascade_M1P1PCN.cso");   // ConeEmit specialized: Mode 1 Pass 1 Probe-Coherent Narrow (c4)
        _rcM1P2    = CreateCompute("RcCascade_M1P2.cso");      // ConeEmit specialized: Mode 1 Pass 2 4-lane cooperative (general)
        _rcM1P2B3  = CreateCompute("RcCascade_M1P2B3.cso");    // ConeEmit specialized: Mode 1 Pass 2 3-warp 12-lane Bary3 (c1..c3)
        _rcM1P2B3N = CreateCompute("RcCascade_M1P2B3N.cso");   // ConeEmit specialized: Mode 1 Pass 2 3-warp 12-lane Bary3 Narrow (c4)
        _rcRefRaymarch = CreateCompute("RcRefRaymarch.cso"); // Offline non-RC brute-force reference (always compiled; Features.RefRaymarchSpp > 0 at runtime)
        _rcLegTop  = CreateCompute("RcCascade_LegTop.cso");  // Legacy (ConeEmit=OFF): top cascade
        _rcLegM0   = CreateCompute("RcCascade_LegM0.cso");   // Legacy (ConeEmit=OFF): Mode 0 / non-subdividing
        _rcLegM1   = CreateCompute("RcCascade_LegM1.cso");   // Legacy (ConeEmit=OFF): Mode 1 (pure classic Bilinear 4x)
        _rcLegM23  = CreateCompute("RcCascade_LegM23.cso");  // Legacy (ConeEmit=OFF): Mode 2/3 (Interlaced / Nearest 1x)
        _rcLegM4   = CreateCompute("RcCascade_LegM4.cso");   // Legacy (ConeEmit=OFF): Mode 4 (TileClamp 1x)
        _rcLegM1P1 = CreateCompute("RcCascade_LegM1P1.cso"); // Legacy (ConeEmit=OFF): Mode 1 Adaptive Pass 1
        _rcLegM1P2 = CreateCompute("RcCascade_LegM1P2.cso"); // Legacy (ConeEmit=OFF): Mode 1 Adaptive Pass 2
        // (the skyline moved out of a texture slot into G_SkyAndMisc.x - see RcCascade.hlsl:10-12)
        _temporal = CreateCompute("TemporalResolve.hlsl");   // t0 cas0, t1 prevGi, t2 sdf; u0 hist
        _scatterMip = CreateCompute("ScatterMip.hlsl");      // b1 step; t0 src, t1 albedo, t2 sdf; u0 mip
        _bloomComposite = CreateCompute("BloomComposite.hlsl"); // b1 step; t0..t2 mips; u0 bloom
        _blockLightSeed = CreateCompute("BlockLightSeed.hlsl"); // t0..t6; u0 seed, u1 decay
        _blockLight = CreateCompute("BlockLight.hlsl");      // t0 seed, t1 decay; u0 bl
        _cornerLut = CreateCompute("CornerLight.hlsl");      // t0 bl; u0 dual-grid corner LUT
        _dbgShader = CreateCompute("DebugView.hlsl");        // t0 any intermediate; u0 debug RT
        _relight = CreateCompute("Relight.hlsl");            // t0..t16; u0 lit (all debug views)
        _relightProd = CreateCompute("Relight_Prod.cso");    // t0..t16; u0 lit (R_Dbg == 0 SDR specialized)
        _relightProdHdr = CreateCompute("Relight_ProdHdr.cso"); // t0..t16; u0 lit (R_Dbg == 0 linear HDR -> FogComposite)
        _fogVolume = CreateCompute("FogVolume.hlsl");        // t0..t6; u0 fogVol
        _fogComposite = CreateCompute("FogComposite.hlsl");  // t0..t4; u0 lit (generic fallback)
        _fogPreSample = CreateCompute("FogPreSample.cso");   // t3 fogVol; u0 fogPre (GI-res 9-tap)
        _fogCompositeHdr = CreateCompute("FogCompositeHdr.cso"); // t0..t4; u0 lit (full-screen HDR)
        _mergeGbuffer = CreateCompute("BuildGiGbuffer.hlsl"); // t0..t9; u0..u3 merged/static g0+albedo
        _mergeDynOverlay = CreateCompute("MergeDynOverlay.hlsl"); // t0..t4; u0..u1 merged g0+albedo
        CreateScreenPsPipelines();
        EnsureSkyShader();
        EnsureCloudShaders();
    }

    private ID3D11PixelShader TryCreatePixel(string csoName)
    {
        try
        {
            byte[] blob = _host.LoadCso(csoName);
            if (blob == null || blob.Length == 0) return null;
            return _device.CreatePixelShader(blob);
        }
        catch (Exception e)
        {
            Log.Warn($"[rc] pixel shader {csoName} unavailable (will use CS fallback): {e.Message}");
            return null;
        }
    }

    private void CreateScreenPsPipelines()
    {
        try
        {
            byte[] vsBlob = _host.LoadCso("FullscreenTri_vs.cso");
            if (vsBlob == null || vsBlob.Length == 0) return;
            _fsTriVs = _device.CreateVertexShader(vsBlob);
            _relightPs = TryCreatePixel("Relight_ps.cso");
            _relightProdPs = TryCreatePixel("Relight_Prod_ps.cso");
            _fogCompositePs = TryCreatePixel("FogComposite_ps.cso");
            _fogCompositeHdrPs = TryCreatePixel("FogCompositeHdr_ps.cso");
            _fsRaster = _device.CreateRasterizerState(new RasterizerDescription(CullMode.None, FillMode.Solid)
            { ScissorEnable = false, MultisampleEnable = false });
            _fsBlend = _device.CreateBlendState(BlendDescription.Opaque);
            _fsDepth = _device.CreateDepthStencilState(DepthStencilDescription.None);
            if (_fsStateScope == null)
            {
                _fsStateScope = new D3DGraphicsStateScope(_ctx, srvSlots: 17);
                _ownsFsStateScope = true;
            }
            Log.Info($"  screen PS direct-RTV pipeline ok (relight={_relightProdPs != null}, fog={_fogCompositeHdrPs != null})");
        }
        catch (Exception e)
        {
            Log.Warn($"[rc] screen PS pipeline init failed (falling back to CS+CopyResource): {e.Message}");
        }
    }

    /// <summary>Dual-grid corner light LUT: (tilesX+2) x (tilesY+2) corners, one ring around the
    /// (tilesX+1) x (tilesY+1) BlockLight grid. R16G16B16A16_FLOAT supports native hardware
    /// bilinear filtering.</summary>
    private void EnsureCornerTexture(int W, int H)
    {
        if (_cornerTex != null && _cornerTex.W == W && _cornerTex.H == H) return;
        _cornerTex?.Dispose();
        _cornerTex = GpuTex.Create(_device, "DualCorner", Format.R16G16B16A16_Float, W, H, true, true);
        _blValidCache = false;   // corner LUT is part of the BlockLight output
    }

    private void EnsureBlockLightTextures(int W, int H)
    {
        if (_blTex[0] != null && _worldW == W && _worldH == H) return;
        for (int i = 0; i < 2; i++) { _blTex[i]?.Dispose(); _blTex[i] = null; }
        _blSeedTex?.Dispose(); _blSeedTex = null;
        _blDecayTex?.Dispose(); _blDecayTex = null;
        _blWaterTex?.Dispose(); _blWaterTex = null;
        _worldW = W; _worldH = H;
        for (int i = 0; i < 2; i++)
            _blTex[i] = GpuTex.Create(_device, "BlockLight" + i, Format.R16G16B16A16_Float, W, H, true, true);
        _blSeedTex = GpuTex.Create(_device, "BlockLightSeed", Format.R16G16B16A16_Float, W, H, true, true);
        _blDecayTex = GpuTex.Create(_device, "BlockLightDecay", Format.R16G16B16A16_Float, W, H, true, true);
        _blWaterTex = GpuTex.Create(_device, "BlockLightWater", _blWaterFormat, W, H, true, true);
        _blInitialized = false;
        _blValidCache = false;
    }

    private void CreateWorldTextures()
    {
        var r11Support = _device.CheckFormatSupport(Format.R11G11B10_Float);
        const FormatSupport requiredR11 = FormatSupport.Texture2D | FormatSupport.ShaderSample | FormatSupport.TypedUnorderedAccessView;
        _giHdrFormat = (r11Support & requiredR11) == requiredR11
            ? Format.R11G11B10_Float
            : Format.R16G16B16A16_Float;
        Log.Info($"  GI HDR target format: {_giHdrFormat} (R11G11B10 support={r11Support})");

        var r16fSupport = _device.CheckFormatSupport(Format.R16_Float);
        _emitDistFormat = (r16fSupport & requiredR11) == requiredR11
            ? Format.R16_Float
            : Format.R32_Float;
        var r8Support = _device.CheckFormatSupport(Format.R8_UNorm);
        _blWaterFormat = (r8Support & requiredR11) == requiredR11
            ? Format.R8_UNorm
            : _emitDistFormat;
        Log.Info($"  EmitDist format: {_emitDistFormat}, MarchField: R16G16_Float, BlWater: {_blWaterFormat}");

        EnsureBlockLightTextures(177, 121);

        // 1x1 zero (used as the "pass is off" input for several stages)
        short[] zeros = new short[4];
        fixed (short* pz = zeros)
        {
            var init = new SubresourceData((IntPtr)pz, 8, 8);
            _zeroTex = GpuTex.Create(_device, "ZeroTex", Format.R16G16B16A16_Float, 1, 1,
                true, true, init);
        }

        _skyPhaseLut = GpuTex.Create(_device, "SkyPhaseLut", Format.R16G16B16A16_Float,
            SkyLutWidth, 2, true, false, null);
        _skyPhaseLutCpu = new ushort[SkyLutWidth * 2 * 4];
        _skyLutDirty = true;

        CreateMaterialLut();
    }
    /// <summary>
    /// 256x3 R32G32B32A32 semantic material lookup: row 0 = (albedo.rgb, roughness),
    /// row 1 = (emitScale, skyOpenness, acrylicTint, absorption),
    /// row 2 = (castsShadow, rimStyle, 0, 0). The index is the semantic
    /// material id that PbrMaterialRegistry derives from Terraria's tile/wall metadata.
    /// </summary>
    private void CreateMaterialLut()
    {
        const int LutW = PbrMaterialRegistry.LutW, LutH = PbrMaterialRegistry.LutH;
        _matLutCpu = new float[LutW * LutH * 4];
        _matLutTex = GpuTex.Create(_device, "Material_Lut", Format.R32G32B32A32_Float, LutW, LutH,
            true, false, null);
        PbrMaterialRegistry.FillLut(_matLutCpu);
    }

    /// <summary>One-shot upload of the material LUT.</summary>
    private void EnsureMaterialLut()
    {
        if (_matLutUploaded) return;
        _matLutUploaded = true;
        const int LutW = PbrMaterialRegistry.LutW, LutH = PbrMaterialRegistry.LutH;
        fixed (float* p = _matLutCpu)
            _ctx.UpdateSubresource(_matLutTex.Tex, 0, null, (IntPtr)p,
                (uint)(LutW * 16), (uint)(LutW * LutH * 16));
    }

    /// <summary>Runtime re-upload of the material LUT (triggered when modified in UI or reloaded).</summary>
    public void ReloadMaterialLut()
    {
        if (_matLutTex == null || _matLutCpu == null) return;
        PbrMaterialRegistry.FillLut(_matLutCpu);
        const int LutW = PbrMaterialRegistry.LutW, LutH = PbrMaterialRegistry.LutH;
        fixed (float* p = _matLutCpu)
            _ctx.UpdateSubresource(_matLutTex.Tex, 0, null, (IntPtr)p,
                (uint)(LutW * 16), (uint)(LutW * LutH * 16));
        _matLutUploaded = true;
        InvalidateJfa(); // material absorption/emit edits must rerun JFA seed on still camera
    }

    /// <summary>Uploads the world-aligned (tilesX+1 x tilesY+1) RGBA16F static emitter color grid
    /// and companion R16F Crofton hydraulic-diameter grid ONLY when DynamicLightCapture.RebuildStatic()
    /// has produced a new version (~200 KB total, 0 cost on static frames).</summary>
    public void UploadStaticEmitIfDirty(ushort[] half4, ushort[] dhHalf, int w, int h, int version)
    {
        if (half4 == null || w <= 0 || h <= 0 || half4.Length < w * h * 4) return;
        if (_staticEmitTex == null || _staticEmitTex.W != w || _staticEmitTex.H != h)
        {
            _staticEmitTex?.Dispose();
            _staticEmitTex = GpuTex.Create(_device, "StaticEmitColor", Format.R16G16B16A16_Float,
                w, h, srv: true, uav: false);
            _staticEmitDhTex?.Dispose();
            _staticEmitDhTex = GpuTex.Create(_device, "StaticEmitDh", Format.R16_Float,
                w, h, srv: true, uav: false);
            _lastStaticEmitVersion = -1;
        }
        if (version == _lastStaticEmitVersion) return;
        _lastStaticEmitVersion = version;
        _staticEmitVer++;
        fixed (ushort* p = half4)
            _ctx.UpdateSubresource(_staticEmitTex.Tex, 0, null, (IntPtr)p,
                (uint)(w * 8), (uint)(w * h * 8));
        if (_staticEmitDhTex != null && dhHalf != null && dhHalf.Length >= w * h)
        {
            fixed (ushort* pd = dhHalf)
                _ctx.UpdateSubresource(_staticEmitDhTex.Tex, 0, null, (IntPtr)pd,
                    (uint)(w * 2), (uint)(w * h * 2));
        }
        // The SDF tail reads StaticEmitTex directly, so any new static emit grid invalidates
        // its cached result. The JFA seed only needs a rerun in legacy (non-cone) mode: the
        // cone path's JFA is a pure occluder field and ignores emitter colours.
        _sdfCacheValid = false;
        if (!_features.ConeEmit) _lastJfaRectX = float.NaN;
    }

    private void EnsureGiTextures(int giW, int giH)
    {
        if (_fboW == giW && _fboH == giH && GiInitialized) return;
        DisposeGiTextures();          // a size change (precision/resize) rebuilds the set
        _prevRect = null;

        GpuTex Gi(string name, int w, int h)
            => GpuTex.Create(_device, name, Format.R16G16B16A16_Float, w, h, true, true);

        GpuTex GiHdr(string name, int w, int h)
            => GpuTex.Create(_device, name, _giHdrFormat, w, h, true, true);

        // 12.4 fixed-point sub-pixel JFA seed field (R16G16_UInt): same 4B/texel footprint as
        // RG16F with constant 1/16 GI-texel precision across [0, 4095.875] (fixes FP16 >512 truncation).
        GpuTex GiJfa(string name, int w, int h)
            => GpuTex.Create(_device, name, Format.R16G16_UInt, w, h, true, true);

        try
        {
            _sdfTex = Gi("SDF", giW, giH);
            _skyWinTex = GpuTex.Create(_device, "SkyWinOcc", Format.R16G16_Float, giW, giH, true, true);
            _wallEmitTex = GpuTex.Create(_device, "WallEmit", _host.ScreenHdrFormat, giW, giH, true, true);
            _emitRawTex = Gi("EmitRaw", giW, giH);
            _emitMip0Tex = GiHdr("EmitMip0", giW, giH);
            _emitDistW = Math.Max(1, giW >> 1);
            _emitDistH = Math.Max(1, giH >> 1);
            _emitJfaTex[0] = GiJfa("EmitJFA0", _emitDistW, _emitDistH);
            _emitJfaTex[1] = GiJfa("EmitJFA1", _emitDistW, _emitDistH);
            _emitDistTex = GpuTex.Create(_device, "EmitDist", _emitDistFormat, _emitDistW, _emitDistH, true, true);
            _marchFieldTex = GpuTex.Create(_device, "MarchField", Format.R16G16_Float, giW, giH, true, true);
            CreateRcIndirectBuffers(giW, giH);
            for (int i = 0; i < 2; i++)
            {
                _jfaTex[i] = GiJfa($"JFA{i}", giW, giH);
                _casTex[i] = GiHdr($"Cascade{i}", giW, giH);
                _histTex[i] = GiHdr($"Temporal{i}", giW, giH);
            }
            InvalidateCascadeAmortization();
            if (_features.CascadeAmortMode > 0)
                RcProfiler.RequestCalibration(12);
            _mipW[0] = Math.Max(16, giW >> 1); _mipH[0] = Math.Max(8, giH >> 1);
            _mipW[1] = Math.Max(8, giW >> 2); _mipH[1] = Math.Max(4, giH >> 2);
            _mipW[2] = Math.Max(4, giW >> 3); _mipH[2] = Math.Max(2, giH >> 3);
            for (int i = 0; i < 3; i++) _mipTex[i] = GiHdr($"ScatterMip{i + 1}", _mipW[i], _mipH[i]);
            _bloomTex = GiHdr("BloomComposite", _mipW[0], _mipH[0]);
            _fogVolTex = Gi("FogVolume", giW, giH);
            _fogPreTex = Gi("FogPre", giW, giH);
            EnsureAmortBucketTextures(giW, giH);

            _jfaReadIdx = 0;
            _blInitialized = false;
            _lastJfaRectX = float.NaN; // force JFA re-run after texture (re)creation
            _fboW = giW;
            _fboH = giH;
        }
        catch
        {
            DisposeGiTextures();
            throw;
        }
    }

    /// <summary>Lazily creates the K-frame far-bucket sinks. Nothing is allocated while the
    /// feature is off, and an already-correct set is left untouched across frames.</summary>
    private void EnsureAmortBucketTextures(int giW, int giH)
    {
        if (_features.CascadeAmortMode <= 0) return;
        for (int i = 0; i < GiConfig.MaxAmortBuckets; i++)
        {
            GpuTex t = _casBucketTex[i];
            if (t != null && t.W == giW && t.H == giH) continue;
            t?.Dispose();
            _casBucketTex[i] = GpuTex.Create(_device, $"CascadeBucket{i}", _giHdrFormat,
                giW, giH, srv: true, uav: true);
        }
    }

    public void InvalidateJfa()
    {
        _lastJfaRectX = float.NaN;
        _lastJfaGeoVer = -1;
        _lastJfaEmitVer = -1;
        _lastJfaStaticEmitVer = -1;
        _jfaSkippedFrames = 0;
        // Occluder/emitter inputs changed: anything derived from the SDF is stale too.
        InvalidateAuxCaches();
    }

    private void CreateRcIndirectBuffers(int giW, int giH)
    {
        // HardPixel.packedPosMask (RcCascade.hlsl) packs the pixel into [11:0] x + [23:12] y, so
        // a 12-bit field holds indices 0..4095 and a dimension of 4096 is the last one that fits.
        // Today's MaxGiFboDim=2048 keeps us far inside that, but this is an invariant of the
        // buffer layout, not a property of the current solver: SpikeGpu.ApplySettings also does
        // `GiW = TilesX * PrecisionScale` with no FBO clamp, so one changed guard upstream would
        // silently wrap the index. Throw, do not Debug.Assert - asserts are compiled out in
        // Release and the symptom (light sampled from a wrapped pixel) reads as a rendering bug.
        if ((uint)giW > 4096u || (uint)giH > 4096u)
            throw new InvalidOperationException(
                $"[rc] RC hard-pixel list packs giW/giH into 12 bits (0..4095): refusing a {giW}x{giH} GI domain");

        uint maxHard = (uint)Math.Max(1, giW * giH);
        _rcHardBuf = _device.CreateBuffer(maxHard * 16u, BindFlags.ShaderResource | BindFlags.UnorderedAccess,
            ResourceUsage.Default, CpuAccessFlags.None, ResourceOptionFlags.BufferStructured, 16u);
        _rcHardSrv = _device.CreateShaderResourceView(_rcHardBuf, new ShaderResourceViewDescription
        {
            Format = Format.Unknown,
            ViewDimension = Vortice.Direct3D.ShaderResourceViewDimension.Buffer,
            Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = maxHard },
        });
        _rcHardUav = _device.CreateUnorderedAccessView(_rcHardBuf, new UnorderedAccessViewDescription
        {
            Format = Format.Unknown,
            ViewDimension = UnorderedAccessViewDimension.Buffer,
            Buffer = new BufferUnorderedAccessView
            {
                FirstElement = 0,
                NumElements = maxHard,
                Flags = BufferUnorderedAccessViewFlags.None,
            },
        });

        _rcHardCountBuf = _device.CreateBuffer(16u, BindFlags.ShaderResource | BindFlags.UnorderedAccess,
            ResourceUsage.Default, CpuAccessFlags.None, ResourceOptionFlags.BufferAllowRawViews, 0u);
        _rcHardCountSrv = _device.CreateShaderResourceView(_rcHardCountBuf, new ShaderResourceViewDescription
        {
            Format = Format.R32_Typeless,
            ViewDimension = Vortice.Direct3D.ShaderResourceViewDimension.BufferExtended,
            BufferEx = new BufferExtendedShaderResourceView
            {
                FirstElement = 0,
                NumElements = 4,
                Flags = BufferExtendedShaderResourceViewFlags.Raw,
            },
        });
        _rcHardCountUav = _device.CreateUnorderedAccessView(_rcHardCountBuf, new UnorderedAccessViewDescription
        {
            Format = Format.R32_Typeless,
            ViewDimension = UnorderedAccessViewDimension.Buffer,
            Buffer = new BufferUnorderedAccessView
            {
                FirstElement = 0,
                NumElements = 4,
                Flags = BufferUnorderedAccessViewFlags.Raw,
            },
        });

        _rcIndirectArgsBuf = _device.CreateBuffer(16u, BindFlags.UnorderedAccess,
            ResourceUsage.Default, CpuAccessFlags.None,
            ResourceOptionFlags.DrawIndirectArguments | ResourceOptionFlags.BufferAllowRawViews, 0u);
        _rcIndirectArgsUav = _device.CreateUnorderedAccessView(_rcIndirectArgsBuf, new UnorderedAccessViewDescription
        {
            Format = Format.R32_Typeless,
            ViewDimension = UnorderedAccessViewDimension.Buffer,
            Buffer = new BufferUnorderedAccessView
            {
                FirstElement = 0,
                NumElements = 4,
                Flags = BufferUnorderedAccessViewFlags.Raw,
            },
        });
        Log.Info($"  buf RcHardList {maxHard} x 16B ({maxHard * 16 / 1024} KB) + DispatchIndirect args");
    }

    private void DisposeRcIndirectBuffers()
    {
        _rcIndirectArgsUav?.Dispose(); _rcIndirectArgsUav = null;
        _rcIndirectArgsBuf?.Dispose(); _rcIndirectArgsBuf = null;
        _rcHardCountUav?.Dispose(); _rcHardCountUav = null;
        _rcHardCountSrv?.Dispose(); _rcHardCountSrv = null;
        _rcHardCountBuf?.Dispose(); _rcHardCountBuf = null;
        _rcHardUav?.Dispose(); _rcHardUav = null;
        _rcHardSrv?.Dispose(); _rcHardSrv = null;
        _rcHardBuf?.Dispose(); _rcHardBuf = null;
        DisposeRcProfResources();
    }

    private void EnsureRcProfResources()
    {
        if (!_rcProfEnabled || _rcProfDisjoint != null) return;
        _rcProfDisjoint = _device.CreateQuery(new QueryDescription(QueryType.TimestampDisjoint));
        _rcProfTs = new ID3D11Query[24];
        for (int i = 0; i < _rcProfTs.Length; i++)
            _rcProfTs[i] = _device.CreateQuery(new QueryDescription(QueryType.Timestamp));
        _rcProfCountStaging = _device.CreateBuffer(64u, BindFlags.None, ResourceUsage.Staging,
            CpuAccessFlags.Read, ResourceOptionFlags.None, 0u);
        _rcProfSampleStaging = _device.CreateBuffer(6u * 4096u * 16u, BindFlags.None, ResourceUsage.Staging,
            CpuAccessFlags.Read, ResourceOptionFlags.None, 0u);
    }

    private void DisposeRcProfResources()
    {
        _rcProfDisjoint?.Dispose(); _rcProfDisjoint = null;
        if (_rcProfTs != null)
        {
            for (int i = 0; i < _rcProfTs.Length; i++) _rcProfTs[i]?.Dispose();
            _rcProfTs = null;
        }
        _rcProfCountStaging?.Dispose(); _rcProfCountStaging = null;
        _rcProfSampleStaging?.Dispose(); _rcProfSampleStaging = null;
    }

    private void RcProfCaptureHardSample(int c)
    {
        if (!_rcProfActiveThisFrame || c < 0 || c >= 6 || _rcProfCountStaging == null) return;
        _ctx.CopySubresourceRegion(_rcProfCountStaging, 0u, (uint)(c * 4), 0u, 0u, _rcHardCountBuf, 0u, new Vortice.Mathematics.Box(0, 0, 0, 4, 1, 1));
        if (_rcProfSampleStaging != null && _rcHardBuf != null)
        {
            uint copyBytes = (uint)Math.Min(4096u * 16u, (uint)Math.Max(16, _fboW * _fboH * 16));
            _ctx.CopySubresourceRegion(_rcProfSampleStaging, 0u, (uint)(c * 4096 * 16), 0u, 0u,
                _rcHardBuf, 0u, new Vortice.Mathematics.Box(0, 0, 0, (int)copyBytes, 1, 1));
        }
    }

    private void FlushRcProfLog(bool fogCompRan)
    {
        if (!_rcProfActiveThisFrame || _rcProfDisjoint == null) return;
        _rcProfActiveThisFrame = false;
        _ctx.End(_rcProfDisjoint);
        QueryDataTimestampDisjoint disj;
        while (!_ctx.GetData(_rcProfDisjoint, AsyncGetDataFlags.None, out disj)) { }
        if (disj.Disjoint || disj.Frequency == 0) return;
        double toMs = 1000.0 / disj.Frequency;
        ulong GetTs(int idx)
        {
            ulong v;
            while (!_ctx.GetData(_rcProfTs[idx], AsyncGetDataFlags.None, out v)) { }
            return v;
        }
        float Dt(int a, int b)
        {
            ulong va = GetTs(a), vb = GetTs(b);
            return vb >= va ? (float)((vb - va) * toMs) : 0f;
        }
        var mc = _ctx.Map(_rcProfCountStaging, 0, MapMode.Read, MapFlags.None);
        var ms = _ctx.Map(_rcProfSampleStaging, 0, MapMode.Read, MapFlags.None);
        uint* counts = (uint*)mc.DataPointer;
        uint* samples = (uint*)ms.DataPointer;
        int totalPx = Math.Max(1, _fboW * _fboH);
        var sb = new System.Text.StringBuilder();
        sb.Append($"[rc-prof] gi={_fboW}x{_fboH} rt={_lastRtW}x{_lastRtH} ");
        for (int c = Math.Min(_rcProfTopCasc, 5); c >= 0; c--)
        {
            int idx = c * 3;
            if (_rcProfLevelTwoPass[c])
            {
                float p1 = Dt(idx, idx + 1);
                float p2 = Dt(idx + 1, idx + 2);
                uint cnt = counts[c];
                uint n = Math.Min(cnt, 4096u);
                uint* p = samples + c * 4096 * 4;
                int h1 = 0, h2 = 0, h3 = 0, h4 = 0;
                for (uint i = 0; i < n; i++)
                {
                    uint mask = (p[i * 4] >> 24) & 0xFu;
                    int pop = System.Numerics.BitOperations.PopCount(mask);
                    if (pop == 1) h1++; else if (pop == 2) h2++; else if (pop == 3) h3++; else if (pop == 4) h4++;
                }
                int hSum = Math.Max(1, h1 + h2 + h3 + h4);
                float avgPop = (h1 + 2 * h2 + 3 * h3 + 4 * h4) / (float)hSum;
                sb.Append($"c{c}(P1={p1:F2},P2={p2:F2},tot={p1+p2:F2},hard={cnt}({100f*cnt/totalPx:F1}%),pop={avgPop:F2}[{100*h1/hSum}/{100*h2/hSum}/{100*h3/hSum}/{100*h4/hSum}%]) ");
            }
            else
            {
                float tot = Dt(idx, idx + 2);
                sb.Append($"c{c}={tot:F2} ");
            }
        }
        _ctx.Unmap(_rcProfSampleStaging, 0);
        _ctx.Unmap(_rcProfCountStaging, 0);
        float fogVolMs = _rcProfHasFogVol ? Dt(18, 19) : 0f;
        float relitMs = Dt(20, 21);
        float fogCompMs = fogCompRan ? Dt(22, 23) : 0f;
        sb.Append($"| fogVol={fogVolMs:F2} relit={relitMs:F2} fogComp={fogCompMs:F2} caustic={(_layersRef?.HasCausticLiquid ?? true ? 1 : 0)} fogOn={(FogCompositeActive ? 1 : 0)}");
        Log.Info(sb.ToString());
    }

    private void DisposeGiTextures()
    {
        _sdfTex?.Dispose(); _sdfTex = null;
        _skyWinTex?.Dispose(); _skyWinTex = null;
        _wallEmitTex?.Dispose(); _wallEmitTex = null;
        _emitRawTex?.Dispose(); _emitRawTex = null;
        _emitMip0Tex?.Dispose(); _emitMip0Tex = null;
        _marchFieldTex?.Dispose(); _marchFieldTex = null;
        DisposeRcIndirectBuffers();
        _emitDistTex?.Dispose(); _emitDistTex = null;
        for (int i = 0; i < 2; i++) { _emitJfaTex[i]?.Dispose(); _emitJfaTex[i] = null; }
        _emitDistW = 0; _emitDistH = 0;
        for (int i = 0; i < 2; i++)
        {
            _jfaTex[i]?.Dispose(); _jfaTex[i] = null;
            _casTex[i]?.Dispose(); _casTex[i] = null;
            _histTex[i]?.Dispose(); _histTex[i] = null;
        }
        for (int i = 0; i < GiConfig.MaxAmortBuckets; i++)
        {
            _casBucketTex[i]?.Dispose();
            _casBucketTex[i] = null;
        }
        _lastJfaGeoVer = -1;
        _lastJfaEmitVer = -1;
        _lastJfaStaticEmitVer = -1;
        _jfaSkippedFrames = 0;
        InvalidateCascadeAmortization();
        InvalidateAuxCaches();
        for (int i = 0; i < 3; i++) { _mipTex[i]?.Dispose(); _mipTex[i] = null; }
        _bloomTex?.Dispose(); _bloomTex = null;
        _fogVolTex?.Dispose(); _fogVolTex = null;
        _fogPreTex?.Dispose(); _fogPreTex = null;
        _fboW = 0; _fboH = 0;
    }

    // =============================================================== bindings
    // Vortice only exposes array/span overloads of the CSSet* calls (no raw
    // void** overloads in this version), so the views are kept in reusable
    // one-element arrays. Rebinding slot 0 before every dispatch is what makes
    // the previous pass's inputs irrelevant - D3D11 captures bindings at call
    // time, so there is no descriptor-table aliasing to worry about.
    private readonly ID3D11UnorderedAccessView[] _uavOne = new ID3D11UnorderedAccessView[1];
    private readonly uint[] _uavAppendInitCounts = [uint.MaxValue, 0u];
    private readonly ID3D11Buffer[] _cbOne = new ID3D11Buffer[1];
    private readonly ID3D11SamplerState[] _samplerOne = new ID3D11SamplerState[1];
    private readonly ID3D11SamplerState[] _samplersTwo = new ID3D11SamplerState[2];
    private static readonly ID3D11UnorderedAccessView[] NoUavs = new ID3D11UnorderedAccessView[0];

    private void SetShader(ID3D11ComputeShader sh)
    {
        if (_boundShader == sh) return;
        _boundShader = sh;
        if (sh != null) _csDirty = true;
        _ctx.CSSetShader(sh);
    }

    private void BindSrvsExact(ID3D11ShaderResourceView[] views)
    {
        int newCount = views?.Length ?? 0;
        if (newCount > 0)
        {
            _ctx.CSSetShaderResources(0, (uint)newCount, views);
            _csDirty = true;
        }
        if (_boundSrvCount > newCount)
        {
            _ctx.CSUnsetShaderResources((uint)newCount, (uint)(_boundSrvCount - newCount));
        }
        _boundSrvCount = newCount;
    }

    private void ClearBoundUavs()
    {
        int n = _boundUavCount;
        if (n <= 0) return;
        _boundUavCount = 0;
        if (n == 1)
        {
            _uavOne[0] = null;
            _ctx.CSSetUnorderedAccessViews(0, 1, _uavOne);
        }
        else if (n == 2)
        {
            _uavTwo[0] = null; _uavTwo[1] = null;
            _ctx.CSSetUnorderedAccessViews(0, 2, _uavTwo);
        }
        else if (n == 3)
        {
            _uavThree[0] = null; _uavThree[1] = null; _uavThree[2] = null;
            _ctx.CSSetUnorderedAccessViews(0, 3, _uavThree);
        }
        else
        {
            _uavFour[0] = null; _uavFour[1] = null; _uavFour[2] = null; _uavFour[3] = null;
            _ctx.CSSetUnorderedAccessViews(0, 4, _uavFour);
        }
    }

    private void BindUav(int slot, ID3D11UnorderedAccessView uav)
    {
        if (uav == null && slot >= _boundUavCount) return;
        _uavOne[0] = uav;
        _ctx.CSSetUnorderedAccessViews((uint)slot, 1, _uavOne);
        if (uav != null)
        {
            if (slot + 1 > _boundUavCount) _boundUavCount = slot + 1;
            _csDirty = true;
        }
        else if (slot + 1 == _boundUavCount)
        {
            _boundUavCount = slot;
        }
    }

    private void BindCb(int slot, ID3D11Buffer cb)
    {
        if ((uint)slot < (uint)_boundCbs.Length)
        {
            if (ReferenceEquals(_boundCbs[slot], cb)) return;
            _boundCbs[slot] = cb;
        }
        if (cb != null) _csDirty = true;
        _cbOne[0] = cb;
        _ctx.CSSetConstantBuffers((uint)slot, 1, _cbOne);
    }

    private void BindSampler()
    {
        if (_samplersBound) return;
        _samplersBound = true;
        _csDirty = true;
        _ctx.CSSetSamplers(0, 2, _samplersTwo);
    }

    private void WriteCb(ID3D11Buffer cb, float[] data, int bytes)
    {
        // Map(WriteDiscard) makes every byte that is NOT copied undefined rather than zero,
        // and a copy past the end of the array reads off the end of the pinned heap block.
        // Neither is checked by the API, and the only size contract anywhere is the literal
        // at the call site, so check it here: an over-long copy fails loudly instead of
        // feeding a garbage tail into a pass that cannot report anything.
        if (bytes <= 0 || (bytes & 3) != 0 || bytes > data.Length * 4)
            throw new ArgumentOutOfRangeException(nameof(bytes),
                $"cbuffer write of {bytes} B from a {data.Length * 4} B float array");
        var m = _ctx.Map(cb, MapMode.WriteDiscard, MapFlags.None);
        fixed (float* src = data)
            Buffer.MemoryCopy(src, (void*)m.DataPointer, bytes, bytes);
        _ctx.Unmap(cb);
    }

    private void WriteCb<T>(ID3D11Buffer cb, in T data) where T : unmanaged
    {
        int bytes = sizeof(T);
        var m = _ctx.Map(cb, MapMode.WriteDiscard, MapFlags.None);
        void* src = Unsafe.AsPointer(ref Unsafe.AsRef(in data));
        Buffer.MemoryCopy(src, (void*)m.DataPointer, bytes, bytes);
        _ctx.Unmap(cb);
    }

    /// <summary>
    /// Update a dynamic constant buffer via Map(WriteDiscard) and ensure it is bound on <paramref name="slot"/>.
    /// Per D3D11 spec, WriteDiscard renames the dynamic backing allocation safely while bound, so
    /// unbinding and rebinding the same buffer slot on every dispatch is unnecessary driver churn.
    /// </summary>
    private void SetCb<T>(int slot, ID3D11Buffer cb, in T data) where T : unmanaged
    {
        WriteCb(cb, in data);
        BindCb(slot, cb);
    }

    private void SetCb(int slot, ID3D11Buffer cb, float[] data, int bytes)
    {
        WriteCb(cb, data, bytes);
        BindCb(slot, cb);
    }

    /// <summary>
    /// Bind one pass input/output set using exact SRV/UAV high-water tracking.
    /// Active UAVs are cleared BEFORE SRVs are set, and trailing stale SRVs are cleared
    /// BEFORE the new UAV is bound — preventing all D3D11 ping-pong aliasing hazards with
    /// minimum API calls.
    /// </summary>
    private void BindPass(ID3D11ShaderResourceView[] srvs, GpuTex uav)
    {
        ClearBoundUavs();
        BindSrvsExact(srvs);
        BindUav(0, uav?.Uav);
    }

    /// <summary>
    /// Dump every stage of our own pipeline as PNG (diagnostics only). Includes the GI
    /// INPUTS (world/emitter/sky/material LUT) so geometry and emission can be checked
    /// against the passes that consume them.
    /// </summary>
    public void DumpPasses(string dir)
    {
        Directory.CreateDirectory(dir);
        int giW = _fboW, giH = _fboH;
        // inputs
        DumpTex(dir, "00_g0", G0, _lastRtW, _lastRtH);
        DumpTex(dir, "00_dyn_light", DynamicLight, giW, giH);
        DumpTex(dir, "00_mat_lut", _matLutTex, PbrMaterialRegistry.LutW, PbrMaterialRegistry.LutH);
        // 00_layer0 is vanilla's own tile RT, read back directly from the albedo source the
        // merge samples (there is no copy texture to dump any more).
        _host.DumpLayerSource(dir, "00_layer0", 0);
        _host.DumpScreenSource(dir, "00_screen_in");
        DumpTex(dir, "01_jfa0", _jfaTex[0], giW, giH);
        DumpTex(dir, "02_jfa1", _jfaTex[1], giW, giH);
        DumpTex(dir, "03_sdf", _sdfTex, giW, giH);
        for (int i = 0; i < _casTex.Length; i++) DumpTex(dir, $"04_cascade{i}", _casTex[i], giW, giH);
        for (int i = 0; i < GiConfig.MaxAmortBuckets; i++)
            if (_casBucketTex[i] != null) DumpTex(dir, $"04_cascade_bucket{i}", _casBucketTex[i], giW, giH);
        for (int i = 0; i < 3; i++) DumpTex(dir, $"05_mip{i + 1}", _mipTex[i], _mipW[i], _mipH[i]);
        DumpTex(dir, "05b_fog_vol", _fogVolTex, giW, giH);
        DumpTex(dir, "06_hist0", _histTex[0], giW, giH);
        DumpTex(dir, "06_hist1", _histTex[1], giW, giH);
        DumpTex(dir, "07_blocklight0", _blTex[0], _worldW, _worldH);
        DumpTex(dir, "07_blocklight1", _blTex[1], _worldW, _worldH);
        if (_host.ScreenOut != null)
        {
            DumpTex(dir, "08_screen_out", _host.ScreenOut, _lastRtW, _lastRtH);
        }
        else
        {
            byte[] rgba = _host.ReadbackFinalScreen(out int sw, out int sh);
            if (rgba != null && sw > 0 && sh > 0)
            {
                try
                {
                    fixed (byte* p = rgba)
                    {
                        PngDump.WriteRgbFromRgba(Path.Combine(dir, "08_screen_out.png"), p, sw, sh, sw * 4);
                        PngDump.WriteAlpha(Path.Combine(dir, "08_screen_out_a.png"), p, sw, sh, sw * 4);
                    }
                }
                catch { }
            }
        }
    }

    private void DumpTex(string dir, string name, GpuTex t, int w, int h)
    {
        if (t == null) return;
        int tw = t.W > 0 ? t.W : w;
        int th = t.H > 0 ? t.H : h;
        if (tw <= 0 || th <= 0) return;
        try
        {
            byte[] rgba = _host.ReadbackRgba8(t, tw, th);
            w = tw; h = th;
            unsafe
            {
                fixed (byte* p = rgba)
                {
                    PngDump.WriteRgbFromRgba(Path.Combine(dir, name + ".png"), p, w, h, w * 4);
                    // alpha as greyscale: our output is premultiplied and vanilla blits it
                    // with AlphaBlend, so alpha decides how much of the cleared target (black)
                    // leaks through - a semi-transparent dark overlay is low alpha, not darkness.
                    PngDump.WriteAlpha(Path.Combine(dir, name + "_a.png"), p, w, h, w * 4);
                }
            }
        }
        catch { /* diagnostics must never break the frame */ }
    }

    /// <summary>Per-level cascade capture: the cascade ping-pongs into the same two
    /// textures, so the individual levels can only be captured while the frame runs.
    /// Enabled for ONE frame by the dump hotkey.</summary>
    public void CaptureNextFrameLevels(string dir)
    {
        _levelDumpDir = dir;
    }

    private string _levelDumpDir;

    private void MaybeDumpCascadeLevel(int level, GpuTex tex)
    {
        if (_levelDumpDir == null) return;
        DumpTex(_levelDumpDir, $"04_cascade_L{level}", tex, _fboW, _fboH);
    }


    /// <summary>One dispatch: bind views, optional step CB, dispatch, unbind the UAV.</summary>
    private void Dispatch(ID3D11ComputeShader sh, ID3D11ShaderResourceView[] srvs, GpuTex uav,
        int w, int h, bool warmFrame = false)
    {
        SetShader(sh);
        BindPass(srvs, uav);
        // D3D11 has no root signature: the sampler is a separate CS slot, so every
        // dispatch that uses SampleLevel needs it bound at s0.
        BindSampler();
        BindCb(0, warmFrame ? _frameCbWarm : _frameCb);
        _ctx.Dispatch((uint)((w + 7) / 8), (uint)((h + 7) / 8), 1);
    }

    private void Dispatch(ID3D11ComputeShader sh, ID3D11ShaderResourceView[] srvs, GpuTex uav,
        int w, int h, in StepCb step, bool warmFrame = false)
    {
        SetShader(sh);
        BindPass(srvs, uav);
        BindSampler();
        SetCb(1, _stepCb, in step);
        BindCb(0, warmFrame ? _frameCbWarm : _frameCb);
        _ctx.Dispatch((uint)((w + 7) / 8), (uint)((h + 7) / 8), 1);
    }

    private void Dispatch2(ID3D11ComputeShader sh, ID3D11ShaderResourceView[] srvs,
        GpuTex uav0, GpuTex uav1, int w, int h, bool warmFrame = false)
    {
        SetShader(sh);
        ClearBoundUavs();
        BindSrvsExact(srvs);
        _uavTwo[0] = uav0?.Uav;
        _uavTwo[1] = uav1?.Uav;
        _ctx.CSSetUnorderedAccessViews(0, 2, _uavTwo);
        _boundUavCount = 2;
        _csDirty = true;
        BindSampler();
        BindCb(0, warmFrame ? _frameCbWarm : _frameCb);
        _ctx.Dispatch((uint)((w + 7) / 8), (uint)((h + 7) / 8), 1);
    }

    private void Dispatch3(ID3D11ComputeShader sh, ID3D11ShaderResourceView[] srvs,
        GpuTex uav0, GpuTex uav1, GpuTex uav2, int w, int h, bool warmFrame = false)
    {
        SetShader(sh);
        ClearBoundUavs();
        BindSrvsExact(srvs);
        _uavThree[0] = uav0?.Uav;
        _uavThree[1] = uav1?.Uav;
        _uavThree[2] = uav2?.Uav;
        _ctx.CSSetUnorderedAccessViews(0, 3, _uavThree);
        _boundUavCount = 3;
        _csDirty = true;
        BindSampler();
        BindCb(0, warmFrame ? _frameCbWarm : _frameCb);
        _ctx.Dispatch((uint)((w + 7) / 8), (uint)((h + 7) / 8), 1);
    }

    private void DispatchView(ID3D11ComputeShader sh, ID3D11ShaderResourceView[] srvs,
        ID3D11UnorderedAccessView uav, int w, int h, in StepCb step, bool warmFrame = false)
    {
        SetShader(sh);
        ClearBoundUavs();
        BindSrvsExact(srvs);
        BindUav(0, uav);
        BindSampler();
        SetCb(1, _stepCb, in step);
        BindCb(0, warmFrame ? _frameCbWarm : _frameCb);
        _ctx.Dispatch((uint)((w + 7) / 8), (uint)((h + 7) / 8), 1);
    }

    private void Dispatch4(ID3D11ComputeShader sh, ID3D11ShaderResourceView[] srvs,
        ID3D11UnorderedAccessView uav0, ID3D11UnorderedAccessView uav1,
        ID3D11UnorderedAccessView uav2, ID3D11UnorderedAccessView uav3,
        int w, int h, bool warmFrame = false)
    {
        SetShader(sh);
        ClearBoundUavs();
        BindSrvsExact(srvs);
        _uavFour[0] = uav0;
        _uavFour[1] = uav1;
        _uavFour[2] = uav2;
        _uavFour[3] = uav3;
        _ctx.CSSetUnorderedAccessViews(0, 4, _uavFour);
        _boundUavCount = 4;
        _csDirty = true;
        BindSampler();
        BindCb(0, warmFrame ? _frameCbWarm : _frameCb);
        _ctx.Dispatch((uint)((w + 7) / 8), (uint)((h + 7) / 8), 1);
    }

    /// <summary>Probe-coherent 3D dispatch: (groupsPerProbe, nProbeX, nProbeY) with [numthreads(64,1,1)].</summary>
    private void DispatchProbeCoherent(ID3D11ComputeShader sh, ID3D11ShaderResourceView[] srvs, GpuTex uav,
        uint groupsPerProbe, uint nProbeX, uint nProbeY, in StepCb step)
    {
        SetShader(sh);
        BindPass(srvs, uav);
        BindSampler();
        SetCb(1, _stepCb, in step);
        BindCb(0, _frameCb);
        _ctx.Dispatch(groupsPerProbe, nProbeX, nProbeY);
    }

    /// <summary>Option A2 Pass 1: clears HardCountUAV, binds (outTex, HardPixelList, HardCountUAV),
    /// and dispatches probe-coherent 3D (mode 1), 2x2 probe-coherent c2 (mode 2), or spatial 8x8 (mode 0).</summary>
    private void DispatchM1P1(ID3D11ComputeShader sh, ID3D11ShaderResourceView[] srvs,
        GpuTex uav0, int w, int h, in StepCb step,
        int probeCoherentMode = 0, uint groupsPerProbe = 1u, uint nProbeX = 1u, uint nProbeY = 1u)
    {
        SetShader(sh);
        ClearBoundUavs();
        BindSrvsExact(srvs);
        _ctx.ClearUnorderedAccessView(_rcHardCountUav, new Vortice.Mathematics.Int4(0, 0, 0, 0));
        _uavThree[0] = uav0?.Uav;
        _uavThree[1] = _rcHardUav;
        _uavThree[2] = _rcHardCountUav;
        _ctx.CSSetUnorderedAccessViews(0, 3, _uavThree);
        _boundUavCount = 3;
        _csDirty = true;
        BindSampler();
        SetCb(1, _stepCb, in step);
        BindCb(0, _frameCb);
        if (probeCoherentMode == 1)
            _ctx.Dispatch(groupsPerProbe, nProbeX, nProbeY);
        else if (probeCoherentMode == 2)
            _ctx.Dispatch(nProbeX >> 1, nProbeY >> 1, 1);
        else
            _ctx.Dispatch((uint)((w + 7) / 8), (uint)((h + 7) / 8), 1);
    }

    /// <summary>Option A2 helper: builds cooperative (groupsX, 1, 1) indirect args from HardCountBuf
    /// (shift=3 for 3-warp 12-lane Bary3 M1P2, shift=4 for 4-lane fallback M1P2) without touching _stepCb.</summary>
    private void DispatchBuildIndirectArgs(bool lane12)
    {
        SetShader(_rcBuildIndirectArgs);
        ClearBoundUavs();
        _srvs1[0] = _rcHardCountSrv;
        BindSrvsExact(_srvs1);
        BindUav(0, _rcIndirectArgsUav);
        BindCb(1, lane12 ? _indirectShift3Cb : _indirectShift4Cb);
        _ctx.Dispatch(1, 1, 1);
    }

    /// <summary>Option A2 Pass 2: executes compacted 4-ray Bilinear pass via DispatchIndirect.</summary>
    private void DispatchIndirect(ID3D11ComputeShader sh, ID3D11ShaderResourceView[] srvs,
        GpuTex uav, ID3D11Buffer indirectArgs)
    {
        SetShader(sh);
        BindPass(srvs, uav);
        BindSampler();
        BindCb(0, _frameCb);
        BindCb(1, _stepCb);
        _ctx.DispatchIndirect(indirectArgs, 0);
    }

    /// <summary>Drop every compute binding so FNA's own pipeline starts clean.</summary>
    private void UnbindAll()
    {
        if (!_csDirty && _boundUavCount == 0 && _boundSrvCount == 0 && _boundShader == null && !_samplersBound)
            return;
        ClearBoundUavs();
        if (_boundShader != null)
        {
            _ctx.CSSetShader(null);
            _boundShader = null;
        }
        if (_boundSrvCount > 0)
        {
            _ctx.CSUnsetShaderResources(0, (uint)_boundSrvCount);
            _boundSrvCount = 0;
        }
        bool anyCb = false;
        for (int i = 0; i < _boundCbs.Length; i++)
        {
            if (_boundCbs[i] != null)
            {
                anyCb = true;
                _boundCbs[i] = null;
            }
        }
        // Measured on this exact Vortice build with CSGet* readback: CSSet*(start, 0,
        // emptyArray) is a NO-OP - the slot keeps its previous binding. Only CSUnset* actually
        // clears slots, and FNA never clears the CS stage during play, so every slot we bound
        // (b0..b3 and s0..s1) must be explicitly cleared before returning to FNA.
        if (anyCb)
            _ctx.CSUnsetConstantBuffers(0, (uint)_boundCbs.Length);
        if (_samplersBound)
        {
            _ctx.CSUnsetSamplers(0, 2);
            _samplersBound = false;
        }
        _csDirty = false;
    }


}
