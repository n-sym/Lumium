using System;
using System.Collections.Generic;
using System.Numerics;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace RadianceCascadesTML.Gpu;

public sealed class GameState
{
    public int TilesX = 176;
    public int TilesY = 120;
    public int GiW = 352;
    public int GiH = 240;
    public int GridVersion = 1;
    public int TeleportVersion = 0;
    public PlayerState Player = PlayerState.Create(192f, 76f);
    public SolarState Solar = Weather.ComputeSolarState(16.4f);
    public float Time;
    // Terraria skyline in grid tile coords (grid y-up): the height above which
    // the sky dome feeds sun light into the cascades. 0/0 = no sky.
    public float SkyLineGridY;
    public float SkyFadeTiles = 1f;
    public float HellLineGridY = -100f;
    public float HellR, HellG, HellB;
    public bool HasStaticLitWalls;
    public int DebugMode;
    public int ToneMap;
    public float Exposure = 1f, Bloom = 0.15f;
    public int CascadeCount = 8;
    public float IntervalLength = 1.0f;
    public int PrecisionScale = 2;
    public int MaxAtlasShift = 4;
    public float DiffuseBounceScale = 0.10f; // Temporal Albedo Bounce (original DEFAULT_DIFFUSE_BOUNCE)
    public float Absorption = 1.0f;          // acrylic absorption scale (original absorptionScale)
    public float Scatter = 1.0f;             // gaussian SSS strength (original scatterStrength)
    public float BlockExtinction = 0.28f;    // per-block extinction (original blockExtinction)
    /// <summary>Grid-tile shift of the GI origin (Main.sceneTilePos) since the previous
    /// recorded frame. The whole field is anchored to sceneTilePos, and vanilla only
    /// moves that anchor when the tile layer re-renders (1 frame in 4), so the temporal
    /// history + block-light feedback have to be re-sampled by this offset. Without it
    /// the accumulated light jumps by the camera delta on every layer refresh.</summary>
    public float AnchorDeltaX, AnchorDeltaY;
    /// <summary>World-16px aligned BlockLight grid (tilesX+1 x tilesY+1): shift in tiles
    /// from the GI origin (Main.sceneTilePos) and integer tile delta since last frame.</summary>
    public float BlockAlignOffX, BlockAlignOffY;
    public int BlockDeltaX, BlockDeltaY;
    public int BlockTileX, BlockTileY;
    /// <summary>World-16px locked GI origin in Layer-RT tile coordinates (y-up).
    /// Zero when RC_GI_WORLD_LOCK=0.</summary>
    public float GiRectX, GiRectY;
    /// <summary>Live viewport velocity &amp; remaining off-screen margin telemetry (tiles) for adaptive cascade amortization.</summary>
    public float CamInstVelXTilesPerSec, CamInstVelYTilesPerSec;
    public float CamEmaVelXTilesPerSec, CamEmaVelYTilesPerSec;
    public float MarginLeftTiles, MarginRightTiles, MarginTopTiles, MarginBotTiles;
    public float FrameDtSec = 1f / 60f;
    /// <summary>Monotonic simulation tick (Main.GameUpdateCount). Used to recognise a
    /// duplicate render of the same 60 Hz tick at 120 fps.</summary>
    public uint SimTick;
    public bool ViewportDiscontinuity, ZoomChanged;
}

public sealed unsafe partial class RadianceRenderer
{
    private GiFeatures _features = new();
    public GiFeatures Features => _features; // UI-mutable feature flags
    private int _tilesW = 176, _tilesH = 120;
    private float _lastBlAlignOffX, _lastBlAlignOffY;
    private int _lastBlTileModX, _lastBlTileModY;
    private float _lastGiRectX, _lastGiRectY;
    private int _lastStMod4X = -1, _lastStMod4Y = -1;
    private int _lastGridVersion = -1;
    private int _lastTeleportVersion = -1;
    /// <summary>One-shot latch for the ConeEmit-without-MarchField warning: the condition is
    /// per-session (the resources are created once per device/resize), and a per-frame log would
    /// bury the message it is trying to deliver.</summary>
    private bool _warnedMarchFieldFallback;

    private double _cumOriginTileX, _cumOriginTileY;
    // K-frame far-bucket state: one entry per refresh bucket.
    private readonly double[] _bucketTileX = new double[GiConfig.MaxAmortBuckets];
    private readonly double[] _bucketTileY = new double[GiConfig.MaxAmortBuckets];
    private readonly double[] _bucketRootTileX = new double[GiConfig.MaxAmortBuckets];
    private readonly double[] _bucketRootTileY = new double[GiConfig.MaxAmortBuckets];
    private readonly bool[] _bucketValid = new bool[GiConfig.MaxAmortBuckets];
    private readonly int[] _bucketHi = new int[GiConfig.MaxAmortBuckets];
    private readonly int[] _bucketLo = new int[GiConfig.MaxAmortBuckets];
    private int _amortSigHash;
    private int _amortActiveK = 2, _amortAutoK = 2, _amortMarginCapK = GiConfig.MaxAmortBuckets;
    private int _amortNearCount = 1;
    private int _amortSteadyFrames;
    private int _amortCooldownFrames;
    private int _amortPhase;
    private float _emaFrameDtSec = 1f / 60f;
    private bool _lastAmortWasFull = true;
    private int _lastAmortPhase = -1;
    private float _lastAmortReqTiles, _lastAmortBudgetTiles;
    private bool _haveResolvedHist;
    private float _lastAmortPlayerX = float.NaN, _lastAmortPlayerY;
    private float _lastAmortPlayerW, _lastAmortPlayerH;
    private int _lastAmortPlayerFacing;
    private bool _lastAmortPlayerLantern;
    private readonly float[] _amortMsScratch = new float[GiConfig.MaxCascadeCount];

    // Cross-frame bookkeeping for the auxiliary-pass invariance signals.
    private int _mergedGbufVersion;
    private int _mergedStaticVersion;
    private int _lastFrameGeoVer = -1;
    private int _lastFrameEmitVer = -1;
    private int _lastFrameEntityVer = -1;
    private int _lastFrameDynVer = -1;
    private int _lastFrameStaticEmitVer = -1;
    private uint _lastSimTick;
    private int _lastAmortSkyKey;
    private bool _haveLastAmortSkyKey;
    private int _auxStandalonePhase;
    private bool _dbgJfaSkipped, _dbgSdfSkipped, _dbgMipReused, _dbgFogReused, _dbgBlReused, _dbgMode2Skipped;

    public void InvalidateCascadeAmortization()
    {
        for (int b = 0; b < GiConfig.MaxAmortBuckets; b++)
        {
            _bucketValid[b] = false;
            _bucketHi[b] = 0;
            _bucketLo[b] = 0;
            _bucketTileX[b] = 0.0;
            _bucketTileY[b] = 0.0;
            _bucketRootTileX[b] = 0.0;
            _bucketRootTileY[b] = 0.0;
        }
        _amortSteadyFrames = 0;
        _amortCooldownFrames = 0;
        _amortPhase = 0;
        _amortMarginCapK = GiConfig.MaxAmortBuckets;
        _haveResolvedHist = false;
        _lastAmortWasFull = true;
        _lastAmortPhase = -1;
        InvalidateAuxCaches();
    }

    /// <summary>Forces the next JFA seed rebuild without touching the SDF/aux caches.</summary>
    private void InvalidateJfaReuse()
    {
        _lastJfaGeoVer = -1;
        _lastJfaEmitVer = -1;
        _lastJfaStaticEmitVer = -1;
        _jfaSkippedFrames = 0;
    }

    /// <summary>Drops every per-pass cached result. Called on texture (re)creation, JFA/SDF
    /// input changes, teleports, viewport discontinuities and zoom changes.</summary>
    private void InvalidateAuxCaches()
    {
        _sdfCacheValid = false;
        _sdfSkippedFrames = 0;
        _mipValidCache = false;
        _bloomValidCache = false;
        _blValidCache = false;
        _fogVolValidCache = false;
        _fogPreValidCache = false;
        _fogPreBuiltVolVersion = -1;
        _dbgJfaSkipped = _dbgSdfSkipped = _dbgMipReused = _dbgFogReused = _dbgBlReused = _dbgMode2Skipped = false;
    }

    public string GetAmortStatusSummary()
    {
        if (_features.CascadeAmortMode <= 0 && _features.AmortAuxPasses <= 0) return "amort=off";
        string phase = _lastAmortWasFull ? "full" : $"p{_lastAmortPhase}";
        var sb = new System.Text.StringBuilder();
        sb.Append("amort=m").Append(_features.CascadeAmortMode).Append('(').Append(phase)
          .Append('/').Append(_amortActiveK).Append(",near=").Append(_amortNearCount).Append(",b=");
        bool first = true;
        int k = Math.Min(_amortActiveK, GiConfig.MaxAmortBuckets);
        for (int b = 0; b < k; b++)
        {
            if (!first) sb.Append('|');
            first = false;
            sb.Append(_bucketHi[b]).Append('-').Append(_bucketLo[b]);
        }
        sb.Append(",aux=").Append(_features.AmortAuxPasses)
          .Append("(jfa=").Append(_dbgJfaSkipped ? 1 : 0)
          .Append(",sdf=").Append(_dbgSdfSkipped ? 1 : 0)
          .Append(",mip=").Append(_dbgMipReused ? 1 : 0)
          .Append(",fog=").Append(_dbgFogReused ? 1 : 0)
          .Append(",bl=").Append(_dbgBlReused ? 1 : 0)
          .Append("),still=").Append(_dbgMode2Skipped ? 1 : 0)
          .Append(",cal=").Append(RcProfiler.IsCalibrating ? 1 : 0)
          .Append(",mv=").Append(_lastAmortReqTiles.ToString("F2"))
          .Append('/').Append(_lastAmortBudgetTiles.ToString("F1")).Append("t)");
        return sb.ToString();
    }

    /// <summary>Records the whole GI compute chain for one frame on FNA's
    /// immediate context (no command list, no barriers, no fences).</summary>
    public void RecordFrame(GameState st, int resW, int resH)
    {
        using var _ = RcProfiler.Measure(ProfileMetric.Cpu_GiCompute);
        try { RecordFrameCore(st, resW, resH); }
        finally { UnbindAfterPass(); }
    }

    /// <summary>Drop the compute bindings after a recorded pass, whether it completed or
    /// threw. The passes used to unbind only as their last statement, so an exception in the
    /// middle left whatever was bound at that point on FNA's context - and pinned everything
    /// it referenced. The unbind is plain context state, but a second exception thrown here
    /// would replace the one that matters, so it is reported instead of propagated.</summary>
    private void UnbindAfterPass()
    {
        if (_computeBatchDepth > 0) return;
        try { UnbindAll(); }
        catch (Exception e) { Log.Warn("[rc] unbind after a recorded pass failed: " + e.Message); }
    }

    private void RecordFrameCore(GameState st, int resW, int resH)
    {
        int tilesX = st.TilesX;
        int tilesY = st.TilesY;
        int precision = st.PrecisionScale;
        int giW = st.GiW;
        int giH = st.GiH;
        _tilesW = tilesX;
        _tilesH = tilesY;
        if (!st.ViewportDiscontinuity && st.FrameDtSec > 0f && st.FrameDtSec < 0.25f)
            _emaFrameDtSec = _emaFrameDtSec * 0.90f + st.FrameDtSec * 0.10f;

        if (_cachedJfaW != giW || _cachedJfaH != giH || _cachedJfaSteps.Length == 0)
        {
            _cachedJfaW = giW;
            _cachedJfaH = giH;
            int maxDim = Math.Max(giW, giH);
            int topStep = 1;
            while (topStep * 2 < maxDim) topStep *= 2;
            int count = 0;
            for (int s = topStep; s >= 1; s >>= 1) count++;
            _cachedJfaSteps = new int[count];
            int idx = 0;
            for (int s = topStep; s >= 1; s >>= 1) _cachedJfaSteps[idx++] = s;
        }
        var giSpec = _cachedGiSpec;
        giSpec.RangeId = "auto";
        giSpec.ScreenOverflow = 0.2f;
        giSpec.TilesX = tilesX;
        giSpec.TilesY = tilesY;
        giSpec.PrecisionScale = precision;
        giSpec.PixelsSquaredPerBlock = precision * precision;
        giSpec.FboWidth = giW;
        giSpec.FboHeight = giH;
        giSpec.WorldRect[0] = st.GiRectX; giSpec.WorldRect[1] = st.GiRectY;
        giSpec.WorldRect[2] = tilesX; giSpec.WorldRect[3] = tilesY;
        giSpec.JfaSteps = _cachedJfaSteps;

        EnsureGiTextures(giW, giH);
        EnsureAmortBucketTextures(giW, giH);
        EnsureBlockLightTextures(tilesX + 1, tilesY + 1);
        EnsureMaterialLut();

        var player = st.Player;
        var solar = st.Solar;
        float playerW = player.Width;
        float playerH = player.Height;
        float playerFlags = player.LanternOn ? 2f : 0f;
        float lanternX = player.X + player.Facing * 0.55f;
        float lanternY = player.Y + player.Height * 0.58f;
        float[] rect = giSpec.WorldRect;
        float rectX = rect[0], rectY = rect[1], rectW = rect[2], rectH = rect[3];
        bool blocksChanged = _lastGridVersion != st.GridVersion;
        _lastGridVersion = st.GridVersion;
        bool teleported = _lastTeleportVersion != st.TeleportVersion;
        _lastTeleportVersion = st.TeleportVersion;
        if (teleported)
        {
            // Discontinuity: drop temporal history, bounce, and JFA skip state.
            _prevRect = null;
            _jfaSkippedFrames = 0;
            _cumOriginTileX = 0.0;
            _cumOriginTileY = 0.0;
            InvalidateCascadeAmortization();
            InvalidateJfaReuse();
        }
        var prevRect = _prevRect ?? (rectX, rectY, rectW, rectH);
        double stepTileDx = (rectX - prevRect.Item1) + st.AnchorDeltaX;
        double stepTileDy = (rectY - prevRect.Item2) + st.AnchorDeltaY;
        if (!teleported)
        {
            if (st.ViewportDiscontinuity || _prevRect == null)
            {
                _cumOriginTileX = 0.0;
                _cumOriginTileY = 0.0;
                InvalidateCascadeAmortization();
                if (st.ViewportDiscontinuity) InvalidateJfaReuse();
            }
            else
            {
                _cumOriginTileX += stepTileDx;
                _cumOriginTileY += stepTileDy;
            }
        }

        var hierarchy = GiConfig.ComputeCascadeHierarchySpec(giW, giH, st.CascadeCount, st.IntervalLength, giSpec.PrecisionScale, st.MaxAtlasShift,
            classic4x: _features.Classic4xCascades, mergeFixMode: _features.MergeFixMode);
        int topCascade = hierarchy.CascadeCount - 1;
        int baseMaxSteps = 80;
        int perCascadeSteps = hierarchy.CascadeCount >= 12 ? Math.Max(6, (int)(baseMaxSteps * 0.65f)) : baseMaxSteps;

        float temporalWeight = _prevRect == null || !_features.TemporalResolve ? 0f
            : blocksChanged ? 0.58f : 0.78f;
        float effDiffuseBounce = _features.DiffuseBounce && _features.RcAirGi && _prevRect != null
            ? Math.Clamp(st.DiffuseBounceScale, 0f, 0.35f) : 0f;
        bool isColdBlockLight = !_blInitialized || blocksChanged || teleported;

        // --- frame uniform (GiFrame @ b0) ---
        float sunSkyOn = _features.SunSkyLight ? 1f : 0f;
        // _emitMip0Tex is in the predicate because the BUILD below is guarded by it too
        // (see the `buildMarchField && _emitMip0Tex != null` test): without it the predicate
        // says "ready" and the fill never runs, and because D3D11 zero-initialises a texture on
        // creation the shader then reads a perfectly valid-looking 0 rather than uninitialised
        // memory. That is the failure mode in useConeVariants' comment below, and it has no log.
        bool buildMarchField = _features.ConeEmit
            && _emitDistSeed != null && _emitDistStep != null && _emitDistTail != null && _marchFieldBuild != null
            && _emitDistTex != null && _marchFieldTex != null && _emitJfaTex[0] != null && _emitJfaTex[1] != null
            && _emitMip0Tex != null;

        // ConeEmit=1 without MarchField is not a "slightly worse" state, it is a silently broken
        // one, so it must not dispatch the cone variants at all:
        //
        //   mf = MarchFieldTex.Load(...) reads (0, 0)  ->  occDist = 0
        //   -> the air branch (occDist > 0.01) is skipped
        //   -> the loop falls through to SdfTex.Load and hands UnpackSdfBlock a POSITIVE air
        //      distance (e.g. 20), which it decodes as sigma = clamp(20, ...) = 4.0
        //   -> isOpaqueSolid && effAbs >= 0.60  ->  result.w = 0 and break on the first step.
        //
        // Every air texel becomes an opaque wall: the whole light field goes black in ~1 step per
        // ray, with no exception, no warning and no counter out of range. The legacy variants do
        // not have this failure mode because JfaLdsTailSdf writes OutSdfUAV(signedDist, emitRgb)
        // unconditionally (JfaLdsTailSdf.hlsl:400), so SdfTex carries the emitters either way.
        bool useConeVariants = _features.ConeEmit && buildMarchField;
        if (_features.ConeEmit && !buildMarchField && !_warnedMarchFieldFallback)
        {
            _warnedMarchFieldFallback = true;
            Log.Warn("[rc] ConeEmit requested but MarchField is unavailable (EmitDist/JFA/MarchFieldBuild " +
                     "not created, or EmitMip0 missing) -> dispatching the LEGACY RC variants for this session. " +
                     "The cone path reads MarchField=0 as 'inside an occluder' and would render the light field " +
                     "black with no error. Fix the missing resource (see the [rc] tex/buf lines) to restore it.");
        }
        var frame = new GiFrameCb
        {
            G_SizeAndWorld = new Vector4(giW, giH, tilesX, tilesY),
            G_GiWorldRect = new Vector4(rectX, rectY, rectW, rectH),
            G_PrevGiWorldRect = new Vector4(prevRect.Item1, prevRect.Item2, prevRect.Item3, prevRect.Item4),
            G_LanternLight = new Vector4(lanternX, lanternY, 0.38f, player.LanternOn ? 1f : 0f),
            G_SunColorAndDir = new Vector4(
                solar.SunColor[0] * sunSkyOn,
                solar.SunColor[1] * sunSkyOn,
                solar.SunColor[2] * sunSkyOn,
                solar.SunDirection),
            G_AmbientAndTime = new Vector4(
                solar.AmbientFloor[0] * sunSkyOn,
                solar.AmbientFloor[1] * sunSkyOn,
                solar.AmbientFloor[2] * sunSkyOn,
                st.Time),
            G_GiParams = new Vector4(
                giSpec.PrecisionScale,
                _features.AcrylicAbsorption ? st.Absorption : 0f,
                _features.BlockExtinction ? st.BlockExtinction : 0f,
                temporalWeight),
            G_RcFlags = new Vector4(
                Math.Clamp(_features.MergeFixMode, 0, 4),
                perCascadeSteps,
                isColdBlockLight ? 1f : 0f,
                effDiffuseBounce),
            G_PlayerRect = new Vector4(player.X, player.Y, playerW, playerH),
            G_PlayerAnim = new Vector4(player.Facing, 0f, playerFlags, 0f),
            G_SkyAndMisc = new Vector4(
                st.SkyLineGridY,
                st.SkyFadeTiles,
                sunSkyOn,
                (_features.SunSkyLight && solar.SkyTakeoverActive) ? 1f : 0f),
            G_AnchorDelta = new Vector4(
                st.AnchorDeltaX,
                st.AnchorDeltaY,
                _features.EmitterSelfSat ? 1f : 0f,
                _features.MultiLightSoftCap ? 1f : 0f),
            G_G0AndCorner = new Vector4(
                Math.Max(0, (G0?.W ?? 1) - 1),
                Math.Max(0, (G0?.H ?? 1) - 1),
                // DualCorner LUT allocation, i.e. one extra ring around the (tilesX+1)x(tilesY+1)
                // BlockLight grid: EnsureCornerTexture(cw,ch) is called with tilesX+2, tilesY+2
                // (see 6b below). R_CornerW/H carry the live built size (0 = no LUT this frame).
                _tilesW + 2,
                _tilesH + 2),
            G_SkyZenith = new Vector4(
                solar.SkyZenith[0] * sunSkyOn,
                solar.SkyZenith[1] * sunSkyOn,
                solar.SkyZenith[2] * sunSkyOn,
                solar.RayleighDensity),
            G_SkyHorizon = new Vector4(
                solar.SkyHorizon[0] * sunSkyOn,
                solar.SkyHorizon[1] * sunSkyOn,
                solar.SkyHorizon[2] * sunSkyOn,
                solar.AerosolDensity),
            G_SkyAmbientAniso = new Vector4(
                solar.AmbientFloor[0] * sunSkyOn,
                solar.AmbientFloor[1] * sunSkyOn,
                solar.AmbientFloor[2] * sunSkyOn,
                solar.AerosolAnisotropy),
            G_RcSolid = new Vector4(
                _features.SolidAnalytic ? 1f : 0f,
                Math.Clamp(_features.SkyTaps, 1, 3),
                0f,
                Math.Clamp(_features.MarchCapScale, 0.1f, 1f)),
            G_SkyEscape = new Vector4(
                Math.Clamp(_features.SkyEscapeDepth, 0.5f, 24f),
                Math.Clamp(_features.SunEscapeDepth, 2f, 48f),
                Math.Clamp(_features.SkyWindowGain, 0f, 1f),
                st.HasStaticLitWalls ? 3.2f : 0f),
            G_BlockAlign = new Vector4(st.BlockAlignOffX, st.BlockAlignOffY, st.BlockDeltaX, st.BlockDeltaY),
            G_BlockTileOrigin = new Vector4(st.BlockTileX, st.BlockTileY, _features.ConeEmit ? 1f : 0f, _features.Classic4xCascades ? 1f : 0f),
            G_BlockLightCtrl = new Vector4(
                Math.Max(0f, BlockLightEmitScale),
                Math.Clamp(BlockLightMipMix, 0f, 1f),
                Math.Clamp(BlockLightAirSpread, 0f, 1.5f),
                Math.Clamp(BlockLightPersistence, 0f, 1f)),
            G_BlockLightMask = new Vector4(
                Math.Max(0f, RelightBlGain),
                Math.Clamp(RelightBlAirWallMask, 0f, 1f),
                Math.Clamp(RelightBlDecoEntMask, 0f, 1f),
                Math.Clamp(RelightBlSolidSurfMask, 0f, 1f)),
            G_SubpixelCtrl = new Vector4(
                (_features.SubpixelEmitFilter && _features.ConeEmit && _emitPrefilter != null && _emitRawTex != null) ? 1f : 0f,
                0.90f, Math.Clamp(BlockLightSolidSpread, 0f, 1.5f),
                (float)((_features.AdaptiveConeStep ? 1 : 0)
                    | (_features.Barycentric3x ? 2 : 0)
                    | (_features.SdfTubeClearance ? 4 : 0))),
            G_HellDome = new Vector4(
                st.HellR * sunSkyOn,
                st.HellG * sunSkyOn,
                st.HellB * sunSkyOn,
                st.HellLineGridY),
            G_SoftCapCtrl = new Vector4(
                Math.Clamp(_features.MultiLightKnee, 0.10f, 2.50f),
                Math.Clamp(_features.MultiLightShoulder, 0.10f, 3.00f),
                0f, 0f),
        };
        _lastBlAlignOffX = st.BlockAlignOffX;
        _lastBlAlignOffY = st.BlockAlignOffY;
        _lastBlTileModX = st.BlockTileX & 63;
        _lastBlTileModY = st.BlockTileY & 63;
        _lastGiRectX = st.GiRectX;
        _lastGiRectY = st.GiRectY;
        if (_computeBatchDepth == 0)
        {
            _boundShader = null;
            Array.Clear(_boundCbs, 0, _boundCbs.Length);
            _samplersBound = false;
        }
        SetCb(0, _frameCb, in frame);

        // =================================================================
        // 1b. Amortization clock + exact invariance signals.
        //     Computed BEFORE section 2 so JFA/SDF, cascades, scatter mips,
        //     BlockLight and fog all share the same auxK/auxPhase clock.
        // =================================================================
        int skyKey = ComputeAmortSkyKey(in frame);
        bool skyChanged = !_haveLastAmortSkyKey || skyKey != _lastAmortSkyKey;
        _haveLastAmortSkyKey = true;
        _lastAmortSkyKey = skyKey;

        bool originUnchanged = !teleported && !st.ViewportDiscontinuity && !st.ZoomChanged
            && Math.Abs(stepTileDx) < 1e-4 && Math.Abs(stepTileDy) < 1e-4
            && st.BlockDeltaX == 0 && st.BlockDeltaY == 0;
        bool sameSimTick = st.SimTick != 0 && st.SimTick == _lastSimTick;
        bool geoChanged = GeoContentVer != _lastFrameGeoVer;
        bool emitChanged = EmitContentVer != _lastFrameEmitVer;
        bool entityChanged = EntityContentVer != _lastFrameEntityVer;
        bool dynLayerChanged = DynContentVer != _lastFrameDynVer;
        bool staticEmitChanged = _staticEmitVer != _lastFrameStaticEmitVer;
        if (!originUnchanged) InvalidateAuxCaches();
        if (st.ZoomChanged) InvalidateJfaReuse();
        _dbgJfaSkipped = _dbgSdfSkipped = _dbgMipReused = _dbgFogReused = _dbgBlReused = _dbgMode2Skipped = false;

        bool amortPlayerMoved = float.IsNaN(_lastAmortPlayerX)
            || _lastAmortPlayerX != player.X || _lastAmortPlayerY != player.Y
            || _lastAmortPlayerW != playerW || _lastAmortPlayerH != playerH
            || _lastAmortPlayerFacing != player.Facing || _lastAmortPlayerLantern != player.LanternOn;
        _lastAmortPlayerX = player.X; _lastAmortPlayerY = player.Y;
        _lastAmortPlayerW = playerW; _lastAmortPlayerH = playerH;
        _lastAmortPlayerFacing = player.Facing; _lastAmortPlayerLantern = player.LanternOn;

        // Complete configuration signature for the amortization solver: anything that changes
        // per-level cost or the stitch geometry must restart the bucket partition.
        int cfgSig = HashCode.Combine(
            HashCode.Combine(giW, giH, precision, hierarchy.CascadeCount, hierarchy.MaxAtlasShift, _features.MergeFixMode),
            HashCode.Combine(_features.ConeEmit, _features.AdaptiveBilinear4x, _features.Barycentric3x, _features.Classic4xCascades, _features.MarchCapScale, _features.CascadeAmortNearLevels),
            HashCode.Combine(_features.SdfTubeClearance, _features.AdaptiveConeStep, _features.SubpixelEmitFilter,
                (int)MathF.Round(st.IntervalLength * 100f), _features.CascadeAmortMode,
                _features.CascadeAmortPeriod, _features.AmortAuxPasses));
        if (cfgSig != _amortSigHash)
        {
            _amortSigHash = cfgSig;
            InvalidateCascadeAmortization();
            InvalidateJfaReuse();
            if (_features.CascadeAmortMode > 0) RcProfiler.RequestCalibration(12);
        }

        int requestedK;
        if (_features.CascadeAmortPeriod == 0)
        {
            _amortAutoK = GiConfig.ResolveAutoAmortPeriod(1f / MathF.Max(1e-4f, _emaFrameDtSec), _amortAutoK);
            requestedK = _amortAutoK;
        }
        else
        {
            requestedK = Math.Clamp(_features.CascadeAmortPeriod, 2, GiConfig.MaxAmortBuckets);
        }

        const float GuardTiles = 2.0f;
        float budgetFrac = Math.Clamp(_features.CascadeAmortMarginBudget, 0.10f, 1.00f);
        float vxRef = MathF.Abs(st.CamInstVelXTilesPerSec) >= MathF.Abs(st.CamEmaVelXTilesPerSec)
            ? st.CamInstVelXTilesPerSec : st.CamEmaVelXTilesPerSec;
        float vyRef = MathF.Abs(st.CamInstVelYTilesPerSec) >= MathF.Abs(st.CamEmaVelYTilesPerSec)
            ? st.CamInstVelYTilesPerSec : st.CamEmaVelYTilesPerSec;
        float leadMarginX = vxRef > 0.1f ? st.MarginRightTiles
            : (vxRef < -0.1f ? st.MarginLeftTiles : MathF.Min(st.MarginLeftTiles, st.MarginRightTiles));
        float leadMarginY = vyRef > 0.1f ? st.MarginBotTiles
            : (vyRef < -0.1f ? st.MarginTopTiles : MathF.Min(st.MarginTopTiles, st.MarginBotTiles));
        float allowedX = MathF.Max(0f, leadMarginX - GuardTiles) * budgetFrac;
        float allowedY = MathF.Max(0f, leadMarginY - GuardTiles) * budgetFrac;

        int nearEstimate = Math.Clamp(_features.CascadeAmortNearLevels, 1, Math.Max(1, hierarchy.CascadeCount - 2));
        int maxPossibleK = Math.Max(2, Math.Min(GiConfig.MaxAmortBuckets, hierarchy.CascadeCount - nearEstimate));
        int requestedClamped = Math.Clamp(requestedK, 2, maxPossibleK);

        // Graceful K downshift under fast camera motion: keep the bucket period short enough
        // that K frames of travel still fit inside 85% of the usable leading margin.
        float velAbsX = MathF.Max(MathF.Abs(st.CamInstVelXTilesPerSec), MathF.Abs(st.CamEmaVelXTilesPerSec));
        float velAbsY = MathF.Max(MathF.Abs(st.CamInstVelYTilesPerSec), MathF.Abs(st.CamEmaVelYTilesPerSec));
        int travelCapK = 2;
        for (int k = 2; k <= requestedClamped; k++)
        {
            if (k * st.FrameDtSec * velAbsX <= allowedX * 0.85f
                && k * st.FrameDtSec * velAbsY <= allowedY * 0.85f)
                travelCapK = k;
        }
        if (travelCapK < _amortMarginCapK)
        {
            _amortMarginCapK = travelCapK;
        }
        else
        {
            while (_amortMarginCapK < travelCapK)
            {
                int next = _amortMarginCapK + 1;
                bool fits = next * st.FrameDtSec * velAbsX <= allowedX * 0.60f
                    && next * st.FrameDtSec * velAbsY <= allowedY * 0.60f;
                if (!fits || _amortSteadyFrames < 15) break;
                _amortMarginCapK = next;
            }
        }
        _amortMarginCapK = Math.Clamp(_amortMarginCapK, 2, maxPossibleK);
        int targetK = Math.Clamp(Math.Min(requestedClamped, _amortMarginCapK), 2, maxPossibleK);

        int nearCount = nearEstimate;
        bool amortScheduleOk = false;
        if (_features.CascadeAmortMode > 0)
        {
            bool hasMeasured = RcProfiler.TryCopyRcLevelSmooth(_amortMsScratch, hierarchy.CascadeCount);
            Span<int> newHi = stackalloc int[GiConfig.MaxAmortBuckets];
            Span<int> newLo = stackalloc int[GiConfig.MaxAmortBuckets];
            int effectiveK = GiConfig.SolveAmortizationBuckets(
                hierarchy, _features,
                hasMeasured ? _amortMsScratch.AsSpan(0, hierarchy.CascadeCount) : ReadOnlySpan<float>.Empty,
                targetK, _bucketLo, _amortActiveK, out nearCount, newHi, newLo);
            if (effectiveK >= 2)
            {
                bool changed = effectiveK != _amortActiveK || nearCount != _amortNearCount;
                for (int b = 0; b < effectiveK && !changed; b++)
                    if (newHi[b] != _bucketHi[b] || newLo[b] != _bucketLo[b]) changed = true;
                if (changed)
                {
                    _amortActiveK = effectiveK;
                    _amortNearCount = nearCount;
                    for (int b = 0; b < GiConfig.MaxAmortBuckets; b++) _bucketValid[b] = false;
                    _amortPhase = 0;
                }
                for (int b = 0; b < effectiveK; b++)
                {
                    _bucketHi[b] = newHi[b];
                    _bucketLo[b] = newLo[b];
                }
                amortScheduleOk = true;
            }
        }

        int activeK = Math.Clamp(_amortActiveK, 2, GiConfig.MaxAmortBuckets);
        float refreshSpanSec = activeK * st.FrameDtSec;
        float travelKfX = velAbsX * refreshSpanSec;
        float travelKfY = velAbsY * refreshSpanSec;

        float cacheShiftX = 0f, cacheShiftY = 0f;
        bool allBucketsValid = true;
        for (int b = 0; b < activeK; b++)
        {
            if (!_bucketValid[b] || _casBucketTex[b] == null)
            {
                allBucketsValid = false;
                continue;
            }
            cacheShiftX = MathF.Max(cacheShiftX, (float)Math.Max(
                Math.Abs(_cumOriginTileX - _bucketTileX[b]),
                Math.Abs(_cumOriginTileX - _bucketRootTileX[b])));
            cacheShiftY = MathF.Max(cacheShiftY, (float)Math.Max(
                Math.Abs(_cumOriginTileY - _bucketTileY[b]),
                Math.Abs(_cumOriginTileY - _bucketRootTileY[b])));
        }

        float reqMarginX = travelKfX + cacheShiftX;
        float reqMarginY = travelKfY + cacheShiftY;
        _lastAmortReqTiles = MathF.Max(reqMarginX, reqMarginY);
        _lastAmortBudgetTiles = MathF.Min(allowedX, allowedY);

        bool featureOn = _features.CascadeAmortMode > 0 && _features.TemporalResolve
            && _levelDumpDir == null && amortScheduleOk && activeK >= 2;
        bool marginExceeded = allowedX <= 0.05f || allowedY <= 0.05f
            || reqMarginX > allowedX || reqMarginY > allowedY;
        bool marginEnterOk = !marginExceeded
            && reqMarginX <= allowedX * 0.75f && reqMarginY <= allowedY * 0.75f;
        bool hardFallback = !featureOn || teleported || st.ViewportDiscontinuity || st.ZoomChanged || marginExceeded;

        if (hardFallback)
        {
            _amortSteadyFrames = 0;
            if (featureOn && (marginExceeded || st.ZoomChanged))
                _amortCooldownFrames = 8;
        }
        else
        {
            if (_amortCooldownFrames > 0) _amortCooldownFrames--;
            if (marginEnterOk && _amortCooldownFrames == 0)
                _amortSteadyFrames = Math.Min(_amortSteadyFrames + 1, 100);
            else if (!marginEnterOk)
                _amortSteadyFrames = 0;
        }

        bool canAmort = featureOn && !hardFallback && _amortCooldownFrames == 0
            && _amortSteadyFrames >= 5 && allBucketsValid;

        // Mode 2 stationary skip: the ONLY thing that differs between this frame and the
        // previous one is the duplicated 60 Hz tick, so near cascades + temporal resolve can
        // be skipped on every bucket phase except the last (which refreshes the far field).
        bool strictlyStillMode2 = _features.CascadeAmortMode == 2
            && _haveResolvedHist
            && !blocksChanged && !DynamicLightDirty && !amortPlayerMoved
            && !geoChanged && !emitChanged && !staticEmitChanged
            && !entityChanged && !dynLayerChanged && !skyChanged
            && MathF.Abs(st.CamInstVelXTilesPerSec) < 0.05f && MathF.Abs(st.CamInstVelYTilesPerSec) < 0.05f
            && MathF.Abs(st.CamEmaVelXTilesPerSec) < 0.05f && MathF.Abs(st.CamEmaVelYTilesPerSec) < 0.05f
            && Math.Abs(stepTileDx) < 1e-4 && Math.Abs(stepTileDy) < 1e-4
            && MathF.Abs(rectX - prevRect.Item1) < 1e-4f && MathF.Abs(rectY - prevRect.Item2) < 1e-4f;
        bool mode2SkipThisFrame = canAmort && strictlyStillMode2 && _amortPhase < activeK - 1;
        _dbgMode2Skipped = mode2SkipThisFrame;

        // Shared auxiliary-pass clock. When cascades are amortizing, aux passes reuse their
        // phase; when they are not, advance a standalone clock from the requested K.
        int auxK = 1, auxPhase = 0;
        if (canAmort)
        {
            auxK = activeK;
            auxPhase = _amortPhase;
        }
        else if (_features.AmortAuxPasses > 0)
        {
            auxK = Math.Clamp(requestedClamped, 2, GiConfig.MaxAmortBuckets);
            _auxStandalonePhase = (_auxStandalonePhase + 1) % auxK;
            auxPhase = _auxStandalonePhase;
        }
        else
        {
            _auxStandalonePhase = 0;
        }

        var zeroSrv = _zeroTex.Srv;
        var g0Srv = G0?.Srv ?? zeroSrv;
        // The merged albedo is what "albedo at this pixel" means now: the top-most
        // surface of the current frame, correctly aligned across all layers.
        var layerSrv = G0Albedo?.Srv ?? zeroSrv;
        var lutSrv = _matLutTex.Srv;
        var dynLightSrv = DynamicLight?.Srv ?? zeroSrv;
        var staticEmitSrv = _staticEmitTex?.Srv ?? zeroSrv;
        var staticEmitDhSrv = _staticEmitDhTex?.Srv ?? zeroSrv;

        // --- 2. JFA seed + coarse steps + LDS tail -> SDF
        bool needMipPyramid = _features.SssScatter || _features.Bloom || RelightFogStrength > 0.0001f;
        bool needSdfBuild = _features.RcAirGi || needMipPyramid || st.DebugMode == 2;
        if (needSdfBuild)
        {
            // JFA seed only depends on block geometry in cone mode (its field is a pure
            // occluder distance), and on dynamic emitters in legacy mode. Both the dirty-skip
            // toggle and aux amortization may reuse the retained seed texture.
            bool playerMoved = _lastJfaPlayerX != player.X || _lastJfaPlayerY != player.Y
                || _lastJfaPlayerW != playerW || _lastJfaPlayerH != playerH;
            bool rectMoved = _lastJfaRectX != rectX || _lastJfaRectY != rectY || _lastJfaRectW != rectW || _lastJfaRectH != rectH;
            bool dynDirtyForJfa = !_features.ConeEmit && DynamicLightDirty;
            bool skipJfa = (_features.DirtySkipJfa || _features.AmortAuxPasses > 0)
                && originUnchanged && !blocksChanged && !playerMoved
                && _jfaReadIdx >= 0 && GeoContentVer == _lastJfaGeoVer
                && (_features.ConeEmit || (EmitContentVer == _lastJfaEmitVer && _staticEmitVer == _lastJfaStaticEmitVer))
                && !dynDirtyForJfa && (SpikeGpu.WorldLockGi || !rectMoved)
                && _jfaSkippedFrames < 240;
            // Safety net: the signature is quantised, so a light dimming below the 0.08 seed
            // threshold without moving could in principle go unnoticed. A skipped run is
            // therefore only ever trusted for 240 frames (~4 s at 60 fps).
            if (skipJfa && ++_jfaSkippedFrames > 240) skipJfa = false;
            if (!skipJfa) _jfaSkippedFrames = 0;
            _lastJfaPlayerX = player.X; _lastJfaPlayerY = player.Y;
            _lastJfaPlayerW = playerW; _lastJfaPlayerH = playerH;
            _lastJfaRectX = rectX; _lastJfaRectY = rectY; _lastJfaRectW = rectW; _lastJfaRectH = rectH;
            int jfaRead;
            if (skipJfa)
            {
                jfaRead = _jfaReadIdx;
            }
            else
            {
                _srvs5[0] = g0Srv; _srvs5[1] = layerSrv; _srvs5[2] = lutSrv; _srvs5[3] = dynLightSrv; _srvs5[4] = staticEmitSrv;
                Dispatch(_jfaSeed, _srvs5, _jfaTex[0], giW, giH, warmFrame: false);
                jfaRead = 0;
                foreach (int stepSize in giSpec.JfaSteps)
                {
                    if (stepSize < 4) continue;
                    int writeIdx = 1 - jfaRead;
                    var step = new StepCb { S6 = stepSize };
                    _srvs1[0] = _jfaTex[jfaRead].Srv;
                    Dispatch(_jfaStep, _srvs1, _jfaTex[writeIdx], giW, giH, in step);
                    jfaRead = writeIdx;
                }
                _jfaReadIdx = jfaRead;
                _lastJfaGeoVer = GeoContentVer;
                _lastJfaEmitVer = EmitContentVer;
                _lastJfaStaticEmitVer = _staticEmitVer;
            }

            bool useSubpixelFilter = _features.SubpixelEmitFilter && _features.ConeEmit && _emitPrefilter != null && _emitRawTex != null;
            bool sdfParamsChanged = _lastSdfAbsScale != st.Absorption
                || _lastSdfConeEmit != _features.ConeEmit
                || _lastSdfSubpix != _features.SubpixelEmitFilter
                || _lastSdfStaticWalls != st.HasStaticLitWalls
                || _lastSdfBounce != effDiffuseBounce;
            bool sdfInputsStatic = _features.AmortAuxPasses > 0 && _sdfCacheValid
                && originUnchanged && !blocksChanged && !amortPlayerMoved && !playerMoved
                && !DynamicLightDirty
                && GeoContentVer == _lastSdfGeoVer
                && EmitContentVer == _lastSdfEmitVer
                && _staticEmitVer == _lastSdfStaticEmitVer
                && !staticEmitChanged
                && !skyChanged && !sdfParamsChanged && _sdfSkippedFrames < 120;
            bool skipSdfTail = sdfInputsStatic
                && (sameSimTick || mode2SkipThisFrame || effDiffuseBounce <= 0.001f || auxPhase != 0);

            if (!skipSdfTail)
            {
                _srvs8[0] = _jfaTex[jfaRead].Srv; _srvs8[1] = g0Srv; _srvs8[2] = lutSrv;
                _srvs8[3] = layerSrv; _srvs8[4] = _histTex[_histIdx].Srv; _srvs8[5] = dynLightSrv;
                _srvs8[6] = staticEmitSrv; _srvs8[7] = staticEmitDhSrv;
                Dispatch4(_jfaTail, _srvs8, _sdfTex.Uav, _skyWinTex.Uav, useSubpixelFilter ? _emitRawTex.Uav : _emitMip0Tex.Uav, _wallEmitTex.Uav, giW, giH);
                if (useSubpixelFilter)
                {
                    _srvs2[0] = _emitRawTex.Srv;
                    _srvs2[1] = dynLightSrv;
                    DispatchView(_emitPrefilter, _srvs2, _emitMip0Tex.Uav, giW, giH, default);
                }
                if (buildMarchField && _emitMip0Tex != null)
                {
                    // Option B2: half-res Euclidean emitter distance JFA (R16_Float) fused with occDist
                    // and a 7x7 full-GI-res LDS near-emitter pass into a single 4-byte R16G16F MarchFieldTex.
                    var seedStep = new StepCb
                    {
                        S4 = giW,
                        S5 = giH,
                        S6 = _emitDistW,
                        S7 = _emitDistH,
                    };
                    _srvs1[0] = _emitMip0Tex.Srv;
                    Dispatch(_emitDistSeed, _srvs1, _emitJfaTex[0], _emitDistW, _emitDistH, in seedStep);
                    int eRead = 0;
                    int maxEmitDim = Math.Max(_emitDistW, _emitDistH);
                    int topEmitStep = 4;
                    while (topEmitStep * 2 < maxEmitDim) topEmitStep <<= 1;
                    for (int stepSize = topEmitStep; stepSize >= 4; stepSize >>= 1)
                    {
                        int eWrite = 1 - eRead;
                        var jStep = new StepCb { S4 = _emitDistW, S5 = _emitDistH, S6 = stepSize };
                        _srvs1[0] = _emitJfaTex[eRead].Srv;
                        Dispatch(_emitDistStep, _srvs1, _emitJfaTex[eWrite], _emitDistW, _emitDistH, in jStep);
                        eRead = eWrite;
                    }
                    var tailStep = new StepCb
                    {
                        S4 = _emitDistW,
                        S5 = _emitDistH,
                        S6 = (float)giW / Math.Max(1, _emitDistW),
                        S7 = (float)giH / Math.Max(1, _emitDistH),
                    };
                    _srvs1[0] = _emitJfaTex[eRead].Srv;
                    Dispatch(_emitDistTail, _srvs1, _emitDistTex, _emitDistW, _emitDistH, in tailStep);

                    var mfStep = new StepCb
                    {
                        S4 = giW,
                        S5 = giH,
                        S6 = _emitDistW,
                        S7 = _emitDistH,
                    };
                    _srvs4[0] = _sdfTex.Srv;
                    _srvs4[1] = _skyWinTex.Srv;
                    _srvs4[2] = _emitMip0Tex.Srv;
                    _srvs4[3] = _emitDistTex.Srv;
                    Dispatch(_marchFieldBuild, _srvs4, _marchFieldTex, giW, giH, in mfStep);
                }
                _lastSdfGeoVer = GeoContentVer;
                _lastSdfEmitVer = EmitContentVer;
                _lastSdfStaticEmitVer = _staticEmitVer;
                _lastSdfAbsScale = st.Absorption;
                _lastSdfConeEmit = _features.ConeEmit;
                _lastSdfSubpix = _features.SubpixelEmitFilter;
                _lastSdfStaticWalls = st.HasStaticLitWalls;
                _lastSdfBounce = effDiffuseBounce;
                _sdfCacheValid = true;
                _sdfSkippedFrames = 0;
            }
            else
            {
                _sdfSkippedFrames++;
            }
            _dbgSdfSkipped = skipSdfTail;
            _dbgJfaSkipped = skipJfa;
            RcProfiler.GpuTimestamp(GpuTimestampPoint.JfaSdfEnd);
        }

        // --- 3. Radiance Cascades top->0 (or adaptive multi-frame amortized / offline reference)
        GpuTex rawCas0Tex = _zeroTex;
        bool usedRefRaymarch = false;
        bool skipTemporalThisFrame = false;

        if (_features.RcAirGi)
        {
            UpdateSkyPhaseLutIfNeeded(in frame);
            var skyWinSrv = _skyWinTex.Srv;
            var wallEmitSrv = _wallEmitTex?.Srv ?? zeroSrv;
            var sdfSrv = _sdfTex.Srv;
            var skyLutSrv = _skyPhaseLut.Srv;
            var emitMipSrv = (_features.ConeEmit && _emitMip0Tex != null) ? _emitMip0Tex.Srv : zeroSrv;
            var marchFieldSrv = (buildMarchField && _marchFieldTex != null) ? _marchFieldTex.Srv : zeroSrv;
            int refSpp = Math.Clamp(_features.RefRaymarchSpp, 0, 4096);
            bool runRefNow = refSpp > 0 && _rcRefRaymarch != null && buildMarchField
#if RC_DEV_TOOLS
                && (!LightStressTest.Enabled || LightStressTest.InRefDumpWindow)
#endif
                ;
            if (runRefNow)
            {
                usedRefRaymarch = true;
                InvalidateCascadeAmortization();
                int cascadeRead = 0;
                int raysPerPass = 64;
                int numPasses = Math.Max(1, (refSpp + raysPerPass - 1) / raysPerPass);
                float maxReachGi = hierarchy.Levels[topCascade].TMin + hierarchy.Levels[topCascade].SegLen;
                RcProfiler.GpuRcBegin(0);
                for (int pass = 0; pass < numPasses; pass++)
                {
                    int writeIdx = 1 - cascadeRead;
                    var refStep = new StepCb
                    {
                        S0 = pass,
                        S1 = numPasses,
                        S2 = raysPerPass,
                        S3 = pass == numPasses - 1 ? 1 : 0,
                        S4 = maxReachGi,
                        S5 = 0.35f,
                    };
                    _srvs9[0] = sdfSrv;
                    _srvs9[1] = pass > 0 ? _casTex[cascadeRead].Srv : zeroSrv;
                    _srvs9[2] = skyWinSrv;
                    _srvs9[3] = skyLutSrv;
                    _srvs9[4] = emitMipSrv;
                    _srvs9[5] = marchFieldSrv;
                    _srvs9[6] = zeroSrv;
                    _srvs9[7] = zeroSrv;
                    _srvs9[8] = wallEmitSrv;
                    Dispatch(_rcRefRaymarch, _srvs9, _casTex[writeIdx], giW, giH, in refStep);
                    cascadeRead = writeIdx;
                }
                RcProfiler.GpuRcLevelEnd(0);
                RcProfiler.GpuRcEnd();
                rawCas0Tex = _casTex[cascadeRead];
            }
            else
            {
                bool useXfade = _features.ConeEmit && (_features.MergeFixMode == 0 || _features.MergeFixMode == 4);
                bool canAdaptiveM1 = _features.MergeFixMode == 1 && _features.AdaptiveBilinear4x
                    && _rcHardUav != null && _rcHardSrv != null && _rcHardCountSrv != null && _rcHardCountUav != null
                    && _rcIndirectArgsBuf != null && _rcBuildIndirectArgs != null;

                bool useBuckets = _features.CascadeAmortMode > 0 && amortScheduleOk && activeK >= 2;
                int near = _amortNearCount;

                int nextCasSlot = 0;
                GpuTex lastOutTex = null;

                GpuTex AllocCasTex()
                {
                    GpuTex t = _casTex[nextCasSlot];
                    nextCasSlot = 1 - nextCasSlot;
                    return t;
                }

                RcProfiler.GpuRcBegin(topCascade);
                if (_rcProfEnabled)
                {
                    EnsureRcProfResources();
                    _rcProfFrame++;
                    _rcProfActiveThisFrame = (_rcProfFrame % 60 == 30) && !canAmort && _rcProfDisjoint != null;
                    if (_rcProfActiveThisFrame)
                    {
                        _rcProfTopCasc = topCascade;
                        _rcProfHasFogVol = false;
                        Array.Clear(_rcProfLevelTwoPass, 0, _rcProfLevelTwoPass.Length);
                        _ctx.Begin(_rcProfDisjoint);
                    }
                }
                if (!canAmort)
                {
                    // Full refresh: every level runs top -> 0. When the feature is enabled the
                    // bucket sinks are filled at their bucketLo so the next K-1 frames can
                    // stitch from a complete far field.
                    for (int c = topCascade; c >= 0; c--)
                    {
                        var inSrv = c == topCascade ? zeroSrv : lastOutTex.Srv;
                        GpuTex outTex = null;
                        if (useBuckets)
                        {
                            for (int b = 0; b < activeK; b++)
                                if (c == _bucketLo[b]) { outTex = _casBucketTex[b]; break; }
                        }
                        outTex ??= AllocCasTex();
                        DispatchCascadeLevel(c, hierarchy, topCascade, useConeVariants, useXfade, canAdaptiveM1,
                            in frame,
                            sdfSrv, skyWinSrv, skyLutSrv, emitMipSrv, marchFieldSrv, wallEmitSrv,
                            inSrv, outTex, 0f, 0f, giW, giH);
                        lastOutTex = outTex;
                        if (useBuckets)
                        {
                            for (int b = 0; b < activeK; b++)
                            {
                                if (c != _bucketLo[b]) continue;
                                _bucketTileX[b] = _cumOriginTileX;
                                _bucketTileY[b] = _cumOriginTileY;
                                _bucketRootTileX[b] = _cumOriginTileX;
                                _bucketRootTileY[b] = _cumOriginTileY;
                                _bucketValid[b] = true;
                            }
                        }
                    }
                    rawCas0Tex = lastOutTex;
                    _amortPhase = 0;
                    _lastAmortWasFull = true;
                    _lastAmortPhase = -1;
                }
                else
                {
                    int p = Math.Clamp(_amortPhase, 0, activeK - 1);
                    int hi = _bucketHi[p];
                    int lo = _bucketLo[p];

                    // --- bucket p: stitches onto bucket p-1's sink texture ---
                    float dPrevX = 0f, dPrevY = 0f;
                    if (p > 0)
                    {
                        dPrevX = (float)((_cumOriginTileX - _bucketTileX[p - 1]) * precision);
                        dPrevY = (float)((_cumOriginTileY - _bucketTileY[p - 1]) * precision);
                    }
                    for (int c = hi; c >= lo; c--)
                    {
                        bool isStitch = c == hi;
                        var inSrv = isStitch
                            ? (p == 0 ? zeroSrv : _casBucketTex[p - 1].Srv)
                            : lastOutTex.Srv;
                        var outTex = c == lo ? _casBucketTex[p] : AllocCasTex();
                        DispatchCascadeLevel(c, hierarchy, topCascade, useConeVariants, useXfade, canAdaptiveM1,
                            in frame,
                            sdfSrv, skyWinSrv, skyLutSrv, emitMipSrv, marchFieldSrv, wallEmitSrv,
                            inSrv, outTex, isStitch ? dPrevX : 0f, isStitch ? dPrevY : 0f, giW, giH);
                        lastOutTex = outTex;
                        if (c == lo)
                        {
                            _bucketTileX[p] = _cumOriginTileX;
                            _bucketTileY[p] = _cumOriginTileY;
                            _bucketRootTileX[p] = p == 0 ? _cumOriginTileX : _bucketRootTileX[p - 1];
                            _bucketRootTileY[p] = p == 0 ? _cumOriginTileY : _bucketRootTileY[p - 1];
                            _bucketValid[p] = true;
                        }
                    }

                    // --- near cascades, stitched onto the freshest (last) bucket ---
                    if (mode2SkipThisFrame)
                    {
                        skipTemporalThisFrame = true;
                    }
                    else
                    {
                        float dLastX = (float)((_cumOriginTileX - _bucketTileX[activeK - 1]) * precision);
                        float dLastY = (float)((_cumOriginTileY - _bucketTileY[activeK - 1]) * precision);
                        for (int c = near - 1; c >= 0; c--)
                        {
                            bool isStitch = c == near - 1;
                            var inSrv = isStitch ? _casBucketTex[activeK - 1].Srv : lastOutTex.Srv;
                            var outTex = AllocCasTex();
                            float dx = isStitch && p != activeK - 1 ? dLastX : 0f;
                            float dy = isStitch && p != activeK - 1 ? dLastY : 0f;
                            DispatchCascadeLevel(c, hierarchy, topCascade, useConeVariants, useXfade, canAdaptiveM1,
                                in frame,
                                sdfSrv, skyWinSrv, skyLutSrv, emitMipSrv, marchFieldSrv, wallEmitSrv,
                                inSrv, outTex, dx, dy, giW, giH);
                            lastOutTex = outTex;
                        }
                        rawCas0Tex = lastOutTex;
                    }

                    _lastAmortWasFull = false;
                    _lastAmortPhase = p;
                    _amortPhase = (p + 1) % activeK;
                }
                RcProfiler.GpuRcEnd();
            }
        }
        else
        {
            InvalidateCascadeAmortization();
        }
        _levelDumpDir = null;   // per-level capture is one-shot

        // --- 4. Temporal resolve
        GpuTex resolvedTex = rawCas0Tex;
        if (_features.RcAirGi && _features.TemporalResolve && !usedRefRaymarch)
        {
            if (skipTemporalThisFrame)
            {
                resolvedTex = _histTex[_histIdx];
            }
            else
            {
                int nextHist = 1 - _histIdx;
                _srvs3[0] = rawCas0Tex.Srv; _srvs3[1] = _histTex[_histIdx].Srv; _srvs3[2] = _sdfTex.Srv;
                Dispatch(_temporal, _srvs3, _histTex[nextHist], giW, giH);
                _histIdx = nextHist;
                _prevRect = (rectX, rectY, rectW, rectH);
                _haveResolvedHist = true;
                resolvedTex = _histTex[_histIdx];
            }
        }
        else
        {
            _prevRect = null;
            _haveResolvedHist = false;
        }
        _resolvedGi = resolvedTex;   // the composite shades with this

        // --- 5. Scatter mips + global bloom pre-composite (GiW/2 x GiH/2)
        bool mipOn = needMipPyramid;
        _mipValidThisFrame = false;
        _bloomValidThisFrame = false;
        _dbgMipReused = false;
        if (mipOn)
        {
            bool needBloom = _features.Bloom && RelightBloom > 0.001f
                && _bloomComposite != null && _bloomTex != null;
            float openSkyLuma = (0.2126f * RelightSunR + 0.7152f * RelightSunG + 0.0722f * RelightSunB) * 0.50f;
            bool cacheInputsOk = _mipValidCache && (!needBloom || _bloomValidCache)
                && originUnchanged && !blocksChanged && !geoChanged && !skyChanged
                && (!needBloom || MathF.Abs(openSkyLuma - _lastMipOpenSkyLuma) < 5e-3f);

            // Lossless: the temporal resolve output did not change at all this frame.
            bool reuse = skipTemporalThisFrame && cacheInputsOk && !emitChanged && !staticEmitChanged;
            if (!reuse && _features.AmortAuxPasses > 0 && cacheInputsOk)
            {
                if (sameSimTick && !DynamicLightDirty && !emitChanged && !staticEmitChanged)
                {
                    reuse = true;   // duplicate 60 Hz tick at 120 fps
                }
                else if (_features.AmortAuxPasses == 2 || !DynamicLightDirty)
                {
                    int runPhase = auxK - 1;   // freshest far bucket
                    int extraPhase = (_features.AmortAuxPasses == 1 && auxK >= 4) ? 1 : -1;
                    bool shouldRun = auxPhase == runPhase || auxPhase == extraPhase;
                    reuse = !shouldRun;
                }
            }

            if (reuse)
            {
                _mipValidThisFrame = true;
                _bloomValidThisFrame = needBloom && _bloomValidCache;
                _dbgMipReused = true;
            }
            else
            {
                for (int i = 0; i < 3; i++)
                {
                    GpuTex src = i == 0 ? resolvedTex : _mipTex[i - 1];
                    int sW = i == 0 ? giW : _mipW[i - 1];
                    int sH = i == 0 ? giH : _mipH[i - 1];
                    int dW = _mipW[i], dH = _mipH[i];
                    var step = new StepCb { S4 = sW, S5 = sH, S6 = dW, S7 = dH };
                    _srvs3[0] = src.Srv; _srvs3[1] = layerSrv; _srvs3[2] = _sdfTex.Srv;
                    Dispatch(_scatterMip, _srvs3, _mipTex[i], dW, dH, in step);
                }
                if (needBloom)
                {
                    var step = new StepCb
                    {
                        S0 = Math.Max(0f, openSkyLuma),
                        S4 = giW,
                        S5 = giH,
                        S6 = _mipW[0],
                        S7 = _mipH[0]
                    };
                    _srvs3[0] = _mipTex[0].Srv; _srvs3[1] = _mipTex[1].Srv; _srvs3[2] = _mipTex[2].Srv;
                    Dispatch(_bloomComposite, _srvs3, _bloomTex, _mipW[0], _mipH[0], in step);
                    _bloomValidThisFrame = true;
                }
                _mipValidThisFrame = true;
                _mipValidCache = true;
                _bloomValidCache = needBloom;
                _lastMipOpenSkyLuma = openSkyLuma;
            }
            RcProfiler.GpuTimestamp(GpuTimestampPoint.ScatterMipEnd);
        }
        else
        {
            _mipValidCache = false;
            _bloomValidCache = false;
        }

        // --- 6. Block light (precompute Seed+Decay once per tile, then zero-overlap 4-pass LDS)
        int blParamsKey = HashCode.Combine(
            HashCode.Combine(BlockLightEmitScale, BlockLightMipMix, BlockLightAirSpread, BlockLightPersistence),
            HashCode.Combine(RelightBlGain, RelightBlAirWallMask, RelightBlDecoEntMask, RelightBlSolidSurfMask, BlockLightSolidSpread),
            HashCode.Combine(st.Absorption, st.BlockExtinction));
        bool blParamsChanged = blParamsKey != _lastBlParamsKey;
        bool blBaseOk = _blValidCache && _blInitialized && !isColdBlockLight
            && originUnchanged && !blocksChanged && !geoChanged && !skyChanged && !blParamsChanged;
        bool blStrictOk = blBaseOk && !DynamicLightDirty && !amortPlayerMoved && !emitChanged && !staticEmitChanged;
        bool blReuse = false;
        _dbgBlReused = false;
        if (_features.BlockLight)
        {
            if (skipTemporalThisFrame)
            {
                blReuse = blStrictOk;
            }
            else if (_features.AmortAuxPasses > 0 && blBaseOk)
            {
                if (sameSimTick && blStrictOk)
                {
                    blReuse = true;
                }
                else if (_features.AmortAuxPasses == 2 && !DynamicLightDirty)
                {
                    // Staggered between FogVolume (phase 0) and ScatterMip (phase auxK-1).
                    int runPhase = auxK >= 3 ? 1 : 0;
                    blReuse = auxPhase != runPhase;
                }
            }

            if (blReuse)
            {
                _dbgBlReused = true;
            }
            else
            {
                if (isColdBlockLight)
                {
                    // warm copy for the 2nd BlockLight pass: identical frame uniform but
                    // isColdStart=0, so pass 2 BUILDS on pass 1's 4-block penetration instead
                    // of restarting from scratch. Uploaded only on cold-start frames.
                    GiFrameCb warmFrame = frame;
                    warmFrame.G_RcFlags.Z = 0f;
                    // Pass 2 reads pass 1's output, which is already in the current frame's grid.
                    warmFrame.G_BlockAlign.Z = 0f;
                    warmFrame.G_BlockAlign.W = 0f;
                    WriteCb(_frameCbWarm, in warmFrame);
                }
                int blkW = tilesX + 1, blkH = tilesY + 1;
                int dispatches = isColdBlockLight ? 2 : 1;
                var mip1Srv = mipOn ? _mipTex[0].Srv : zeroSrv;
                for (int d = 0; d < dispatches; d++)
                {
                    int nextBlk = 1 - _blIdx;
                    _srvs8[0] = _blTex[_blIdx].Srv; _srvs8[1] = resolvedTex.Srv; _srvs8[2] = mip1Srv;
                    _srvs8[3] = g0Srv; _srvs8[4] = lutSrv; _srvs8[5] = layerSrv; _srvs8[6] = dynLightSrv; _srvs8[7] = staticEmitSrv;
                    Dispatch3(_blockLightSeed, _srvs8, _blSeedTex, _blDecayTex, _blWaterTex, blkW, blkH, warmFrame: d == 1);

                    _srvs2[0] = _blSeedTex.Srv; _srvs2[1] = _blDecayTex.Srv;
                    Dispatch(_blockLight, _srvs2, _blTex[nextBlk], blkW, blkH, warmFrame: d == 1);
                    _blIdx = nextBlk;
                }
                _blInitialized = true;
                _blValidCache = true;
                _lastBlParamsKey = blParamsKey;
            }
            RcProfiler.GpuTimestamp(GpuTimestampPoint.BlockLightEnd);
        }
        else
        {
            _blValidCache = false;
        }

        // --- 6b. dual-grid corner light LUT
        // Relight used to run evalDualCornerLight() four times per screen pixel (4 loads + 4
        // exp each), i.e. the same four corner values recomputed for all 256 pixels of a tile.
        // They are a pure function of the corner's integer coordinate, so one tiny pass over
        // (tilesX+1)x(tilesY+1) corners replaces all of it. FP32 output keeps the values
        // bit-identical; Relight still does its own bilinear blend of the same four corners.
        if (_features.BlockLight && !blReuse)
        {
            int cw = tilesX + 2, ch = tilesY + 2;
            EnsureCornerTexture(cw, ch);
            if (_cornerTex != null)
            {
                _srvs2[0] = _blTex[_blIdx].Srv;
                _srvs2[1] = _blWaterTex?.Srv ?? zeroSrv;
                Dispatch(_cornerLut, _srvs2, _cornerTex, cw, ch);
            }
        }

        // --- 6c. Volumetric Fog & Tyndall Shafts Pass (giW x giH)
        _fogVolValidThisFrame = false;
        _dbgFogReused = false;
        bool fogOn = RelightFogStrength > 0.0001f && _fogVolume != null && _fogVolTex != null;
        int fogParamsKey = HashCode.Combine(
            HashCode.Combine(RelightFogStrength, RelightFogSigma, RelightFogKnee, RelightFogDepth),
            HashCode.Combine(RelightFogTyndall, RelightFogAlbR, RelightFogAlbG, RelightFogAlbB),
            HashCode.Combine(RelightLightScale, RelightBlGain, RelightBlAirWallMask));
        bool fogParamsChanged = fogParamsKey != _lastFogParamsKey;
        bool fogBaseOk = _fogVolValidCache && originUnchanged && !blocksChanged
            && !geoChanged && !skyChanged && !fogParamsChanged;
        bool fogStrictOk = fogBaseOk && !DynamicLightDirty && !emitChanged && !staticEmitChanged;
        bool fogReuse = false;
        if (fogOn)
        {
            if (skipTemporalThisFrame)
            {
                fogReuse = fogStrictOk;
            }
            else if (_features.AmortAuxPasses > 0 && fogBaseOk)
            {
                if (sameSimTick && fogStrictOk)
                {
                    fogReuse = true;
                }
                else if (_features.AmortAuxPasses == 1)
                {
                    // Balanced: phase 0, plus phase 2 when K >= 4 (60 Hz refresh at 120 fps).
                    bool shouldRun = auxPhase == 0 || (auxK >= 4 && auxPhase == 2);
                    fogReuse = !shouldRun;
                }
                else
                {
                    fogReuse = auxPhase != 0;   // Max: once per K frames
                }
            }
        }

        if (fogReuse)
        {
            _fogVolValidThisFrame = true;
            _dbgFogReused = true;
        }
        else if (fogOn)
        {
            var fogCb = BuildFogCb(0f, 0f, 1f, _lastRtW, _lastRtH, false, preSample: false);
            _srvs7[0] = resolvedTex.Srv;
            _srvs7[1] = (needSdfBuild && _sdfTex != null) ? _sdfTex.Srv : zeroSrv;
            _srvs7[2] = (needSdfBuild && _skyWinTex != null) ? _skyWinTex.Srv : zeroSrv;
            _srvs7[3] = mipOn ? _mipTex[0].Srv : resolvedTex.Srv;
            _srvs7[4] = mipOn ? _mipTex[1].Srv : resolvedTex.Srv;
            _srvs7[5] = dynLightSrv;
            _srvs7[6] = (_features.BlockLight && _cornerTex != null) ? _cornerTex.Srv : zeroSrv;

            SetShader(_fogVolume);
            BindPass(_srvs7, _fogVolTex);
            BindSampler();
            SetCb(1, _fogCb, in fogCb);
            BindCb(0, _frameCb);
            if (_rcProfActiveThisFrame) { _rcProfHasFogVol = true; _ctx.End(_rcProfTs[18]); }
            _ctx.Dispatch((uint)((giW + 7) / 8), (uint)((giH + 7) / 8), 1);
            if (_rcProfActiveThisFrame) _ctx.End(_rcProfTs[19]);
            _fogVolValidThisFrame = true;
            _fogVolValidCache = true;
            _lastFogParamsKey = fogParamsKey;
            _fogVolVersion++;
        }
        else
        {
            _fogVolValidCache = false;
        }

        // --- 7. debug view: resample one intermediate into the small debug RT
        if (DebugView > 0 && _host.DebugTarget != null && _features.RcAirGi)
        {
            GpuTex blTexCur = _features.BlockLight ? _blTex[_blIdx] : _zeroTex;
            GpuTex[] dbgSrc =
            [
                resolvedTex,
                mipOn ? _mipTex[0] : _zeroTex,
                mipOn ? _mipTex[1] : _zeroTex,
                mipOn ? _mipTex[2] : _zeroTex,
                needSdfBuild ? _sdfTex : _zeroTex,
                blTexCur,
                G0 ?? _zeroTex,
                _matLutTex,
                _zeroTex               // slot 8 is the layer albedo, handled below as an SRV
            ];
            int idx = Math.Clamp(DebugView - 1, 0, dbgSrc.Length - 1);
            if (idx == 8)
                RecordDebugView(_host.LayerAlbedoSrv(0) ?? _zeroTex.Srv, 0f);
            else
                RecordDebugView(dbgSrc[idx], 0f);
        }

        _lastFrameGeoVer = GeoContentVer;
        _lastFrameEmitVer = EmitContentVer;
        _lastFrameEntityVer = EntityContentVer;
        _lastFrameDynVer = DynContentVer;
        _lastFrameStaticEmitVer = _staticEmitVer;
        _lastSimTick = st.SimTick;
    }

    // (DebugTex(int) was removed: it had no callers, and its "8 = layer RT albedo" arm is
    //  now an SRV on vanilla's RT - see RecordFrame's debug view, which binds it directly.)

    /// <summary>Blit one intermediate into the small debug target (F9 thumbnail).</summary>
    public void RecordDebugView(GpuTex src, float fmt)
    {
        if (src == null) return;
        RecordDebugView(src.Srv, fmt);
    }

    /// <summary>Same, for an input that only exists as a plain view: the layer albedo is now
    /// an SRV on vanilla's own render target, not a texture of ours.</summary>
    public void RecordDebugView(ID3D11ShaderResourceView src, float fmt)
    {
        var dst = _host.DebugTarget;
        if (src == null || dst == null) return;
        var dbg = new DbgCb { W = dst.W, H = dst.H, Fmt = fmt, Alpha = 1f };
        SetShader(_dbgShader);
        _srvs1[0] = src;
        BindPass(_srvs1, dst);
        _srvs1[0] = null;
        SetCb(0, _dbgCb, in dbg);
        BindSampler();
        _ctx.Dispatch((uint)((dst.W + 7) / 8), (uint)((dst.H + 7) / 8), 1);
    }

    public void InvalidateStaticCache()
    {
        _staticCacheValid = false;
        for (int i = 0; i < 4; i++) _lastStEmpty[i] = false;
    }

    /// <summary>
    /// Stage 0: merge the per-layer G-buffers (each captured on the frame its vanilla
    /// layer was re-rendered) onto the current frame's origin.
    ///
    /// Only the offsets are needed, because the geometry itself was captured in the
    /// layer's own pixel space: layerPixel = giPixel + R_XxxOff, R_XxxOff = P_gi - P_L.
    /// This is what removes the 1..4 frame tearing between the layers.
    /// </summary>
    public void RecordMergeGbuffers(LayerGbuffer layers, HostContext host,
        ReadOnlySpan<LayerMergeOffsets> layerOffsets,
        int dynOffX, int dynOffY,
        float dynBaseX, float dynBaseY, float dynScale, bool dynEnabled,
        int screenW, int screenH,
        int anchorMod4X = 0, int anchorMod4Y = 0)
    {
        if (_mergeGbuffer == null || layers == null || !layers.Ready || layerOffsets.Length < 4) return;
        try
        {
            RecordMergeGbuffersCore(layers, host, layerOffsets, dynOffX, dynOffY, dynBaseX, dynBaseY, dynScale,
                dynEnabled, screenW, screenH, anchorMod4X, anchorMod4Y);
        }
        finally { UnbindAfterPass(); }
    }

    private void RecordMergeGbuffersCore(LayerGbuffer layers, HostContext host,
        ReadOnlySpan<LayerMergeOffsets> layerOffsets,
        int dynOffX, int dynOffY,
        float dynBaseX, float dynBaseY, float dynScale, bool dynEnabled,
        int screenW, int screenH,
        int anchorMod4X, int anchorMod4Y)
    {
        _layersRef = layers;
        var dstG = layers.Merged;
        var dstA = layers.MergedAlbedo;
        var staticG = layers.StaticG0;
        var staticA = layers.StaticAlbedo;
        if (dstG == null || dstA == null || staticG == null || staticA == null) return;
        int rtW = dstG.W, rtH = dstG.H;
        int mod4X = anchorMod4X & 3;
        int mod4Y = anchorMod4Y & 3;

        bool offsetsMoved = _lastStaticRtW != rtW || _lastStaticRtH != rtH
            || _lastStMod4X != mod4X || _lastStMod4Y != mod4Y;
        bool staticChanged = layers.StaticDirty || !_staticCacheValid;
        for (int i = 0; i < 4; i++)
        {
            bool curEmpty = layers.IsLayerEmpty(i);
            var cur = layerOffsets[i];
            var curSrv = host.LayerAlbedoSrv(i);

            // An empty layer (e.g. Water on dry land where vanilla 15 Hz RenderWater still moves
            // sceneWaterPos every 4 frames, or Wall in open sky) contributes 0 coverage regardless
            // of its anchor offset or albedo SRV. Skip full BuildGiGbuffer rebuilds for it.
            if (!staticChanged && curEmpty && _lastStEmpty[i])
            {
                _prevInOffsets[i] = cur;
                continue;
            }

            if (_prevInOffsets[i] != cur)
                offsetsMoved = true;
            _prevInOffsets[i] = cur;

            if (curEmpty != _lastStEmpty[i] || !ReferenceEquals(_lastStSrvs[i], curSrv) || _lastStOffsets[i] != cur)
                staticChanged = true;
        }
        staticChanged |= offsetsMoved;

        bool fullRebuild = staticChanged || _mergeDynOverlay == null || layers.DynMaskTex == null;
        bool writeStaticCache = fullRebuild && _mergeDynOverlay != null && layers.DynMaskTex != null;
        bool hasDynTiles = layers.BuildAndUploadUnionDynMask(
            dynEnabled, dynOffX, dynOffY, mod4X, mod4Y, uploadToGpu: !fullRebuild,
            out int uMinTx, out int uMinTy, out int uMaxTx, out int uMaxTy);

        // Static-clean frame with zero previous or current dynamic tiles: MergedG0/Albedo already match.
        if (!fullRebuild && !hasDynTiles)
            return;

        // Only an actual merge dispatch changes the merged G-buffer. Versioning here (and not
        // on entry) is what lets the auxiliary amortization reuse caches on static frames.
        _mergedGbufVersion++;
        if (fullRebuild) _mergedStaticVersion++;

        ref readonly var wall = ref layerOffsets[0];
        ref readonly var tile2 = ref layerOffsets[1];
        ref readonly var tile = ref layerOffsets[2];
        ref readonly var water = ref layerOffsets[3];
        var layersCb = new GiLayersCb
        {
            WallOffX = wall.AlbedoX, WallOffY = wall.AlbedoY, Tile2OffX = tile2.AlbedoX, Tile2OffY = tile2.AlbedoY,
            TileOffX = tile.AlbedoX, TileOffY = tile.AlbedoY, WaterOffX = water.AlbedoX, WaterOffY = water.AlbedoY,
            WallGX = wall.GeoX, WallGY = wall.GeoY, Tile2GX = tile2.GeoX, Tile2GY = tile2.GeoY,
            TileGX = tile.GeoX, TileGY = tile.GeoY, WaterGX = water.GeoX, WaterGY = water.GeoY,
            RtW = rtW, RtH = rtH, DynEnabled = dynEnabled ? 1f : 0f, WriteStaticCache = writeStaticCache ? 1f : 0f,
            DynBaseX = dynBaseX, DynBaseY = dynBaseY, DynScale = dynScale, AnchorMod4 = mod4X + mod4Y * 16,
            ScreenW = screenW, ScreenH = screenH, DynOffX = dynOffX, DynOffY = dynOffY,
        };

        var zero = _zeroTex.Srv;
        SetCb(3, _layersCb, in layersCb);

        if (fullRebuild)
        {
            EnsureMaterialLut();
            var s = _mergeSrvs;
            s[0] = layers.LayerTex(LayerGbuffer.Wall)?.Srv ?? zero;
            s[1] = layers.LayerTex(LayerGbuffer.Tile2)?.Srv ?? zero;
            s[2] = layers.LayerTex(LayerGbuffer.Tile)?.Srv ?? zero;
            s[3] = layers.LayerTex(LayerGbuffer.Water)?.Srv ?? zero;
            s[4] = layers.LayerTex(LayerGbuffer.Dynamic)?.Srv ?? zero;
            for (int i = 0; i < 4; i++)
                s[5 + i] = host.LayerAlbedoSrv(i) ?? zero;
            s[9] = host.ScreenInSrv ?? zero;       // captured world image (dynamic albedo, zero-copy SRV)
            s[10] = _matLutTex?.Srv ?? zero;       // material LUT (row 1 .g = wall SkyOpenness)

            SetShader(_mergeGbuffer);
            ClearBoundUavs();
            BindSrvsExact(s);
            _uavFour[0] = dstG.Uav;
            _uavFour[1] = dstA.Uav;
            _uavFour[2] = writeStaticCache ? staticG.Uav : null;
            _uavFour[3] = writeStaticCache ? staticA.Uav : null;
            _ctx.CSSetUnorderedAccessViews(0, 4, _uavFour);
            _boundUavCount = writeStaticCache ? 4 : 2;
            _csDirty = true;
            BindSampler();
            _ctx.Dispatch((uint)((rtW + 3 + 7) / 8), (uint)((rtH + 3 + 7) / 8), 1);

            layers.ClearStaticDirty();
            _staticCacheValid = writeStaticCache;
            for (int i = 0; i < 4; i++)
            {
                _lastStEmpty[i] = layers.IsLayerEmpty(i);
                _lastStSrvs[i] = host.LayerAlbedoSrv(i);
                _lastStOffsets[i] = layerOffsets[i];
            }
            _lastStaticRtW = rtW; _lastStaticRtH = rtH;
            _lastStMod4X = mod4X; _lastStMod4Y = mod4Y;
        }
        else
        {
            uint tileW = (uint)(uMaxTx - uMinTx + 1);
            uint tileH = (uint)(uMaxTy - uMinTy + 1);
            var step = new StepCb { S0 = uMinTx, S1 = uMinTy };
            SetCb(1, _stepCb, in step);

            _srvs5[0] = staticG.Srv;
            _srvs5[1] = staticA.Srv;
            _srvs5[2] = layers.LayerTex(LayerGbuffer.Dynamic)?.Srv ?? zero;
            _srvs5[3] = host.ScreenInSrv ?? zero;
            _srvs5[4] = layers.DynMaskTex.Srv;

            SetShader(_mergeDynOverlay);
            ClearBoundUavs();
            BindSrvsExact(_srvs5);
            _uavTwo[0] = dstG.Uav;
            _uavTwo[1] = dstA.Uav;
            _ctx.CSSetUnorderedAccessViews(0, 2, _uavTwo);
            _boundUavCount = 2;
            _csDirty = true;
            BindSampler();
            _ctx.Dispatch(tileW, tileH, 1);
        }
    }

    /// <summary>
    /// Deferred composite over one vanilla RT-sized target. The binding order below and in
    /// Relight.hlsl (t0..t8) is the contract; the previous revision of this comment listed a
    /// different order (block light on t1, G0 on t2, SDF on t4, mips on t5..t7), and
    /// "correcting" the code to match it would have swapped G0 with block light and the mips
    /// with the SDF, shading every surface from the wrong pass with no error at all.
    /// t0 albedo, t1 G0, t2 block light, t3 cascade0, t4 SDF, t5..t7 scatter mips, t8 material LUT.
    /// </summary>
    public void RecordRelight(GpuTex albedoTex, GpuTex litOut, int rtW, int rtH,
        float rtMinGX, float rtTopGY, float tileScale, bool swapRB = false,
        bool linearHdrOut = false, ID3D11ShaderResourceView weatherSrv = null,
        ID3D11ShaderResourceView bgWeatherSrv = null)
        => RecordRelight(albedoTex?.Srv ?? _zeroTex.Srv, litOut, rtW, rtH, rtMinGX, rtTopGY, tileScale, swapRB,
            linearHdrOut, weatherSrv, bgWeatherSrv);

    public void RecordRelight(ID3D11ShaderResourceView albedoSrv, GpuTex litOut, int rtW, int rtH,
        float rtMinGX, float rtTopGY, float tileScale, bool swapRB = false,
        bool linearHdrOut = false, ID3D11ShaderResourceView weatherSrv = null,
        ID3D11ShaderResourceView bgWeatherSrv = null)
    {
        try
        {
            RecordRelightCore(albedoSrv, litOut, rtW, rtH, rtMinGX, rtTopGY, tileScale, swapRB,
                linearHdrOut, weatherSrv, bgWeatherSrv);
        }
        finally { UnbindAfterPass(); }
    }

    public void RecordRelightToRtv(ID3D11ShaderResourceView albedoSrv, ID3D11RenderTargetView dstRtv,
        int rtW, int rtH, float rtMinGX, float rtTopGY, float tileScale, bool swapRB = false,
        ID3D11ShaderResourceView weatherSrv = null, ID3D11ShaderResourceView bgWeatherSrv = null)
    {
        if (dstRtv == null || !HasDirectRtvComposite) return;
        PrepareRelightBindings(albedoSrv, rtW, rtH, rtMinGX, rtTopGY, tileScale, swapRB,
            linearHdrOut: false, weatherSrv, bgWeatherSrv, out RelightCb relightCb);
        FlushComputeBindings();
        WriteCb(_relightCb, in relightCb);
        ID3D11PixelShader ps = (RelightDebug < 0.5f && _relightProdPs != null) ? _relightProdPs : _relightPs;
        using var scope = _fsStateScope.Begin();
        _ctx.OMSetRenderTargets(dstRtv);
        _ctx.RSSetViewport(new Vortice.Mathematics.Viewport(0, 0, rtW, rtH, 0f, 1f));
        _ctx.RSSetState(_fsRaster);
        _ctx.OMSetBlendState(_fsBlend);
        _ctx.OMSetDepthStencilState(_fsDepth);
        _ctx.IASetInputLayout(null);
        _ctx.IASetPrimitiveTopology(Vortice.Direct3D.PrimitiveTopology.TriangleList);
        _ctx.VSSetShader(_fsTriVs);
        _ctx.PSSetShader(ps);
        _ctx.PSSetConstantBuffer(0, _relightCb);
        _ctx.PSSetSamplers(0, 1, _psSamplers1);
        _ctx.PSSetShaderResources(0, 17, _relightSrvs);
        try
        {
            if (_rcProfActiveThisFrame) _ctx.End(_rcProfTs[20]);
            _ctx.Draw(3u, 0u);
            if (_rcProfActiveThisFrame) _ctx.End(_rcProfTs[21]);
        }
        finally
        {
            _ctx.PSSetShaderResources(0, 17, _nullPsSrvs17);
        }
        if (_rcProfActiveThisFrame) FlushRcProfLog(fogCompRan: false);
    }

    private void PrepareRelightBindings(ID3D11ShaderResourceView albedoSrv, int rtW, int rtH,
        float rtMinGX, float rtTopGY, float tileScale, bool swapRB,
        bool linearHdrOut, ID3D11ShaderResourceView weatherSrv,
        ID3D11ShaderResourceView bgWeatherSrv, out RelightCb relightCb)
    {
        _lastRtW = rtW; _lastRtH = rtH;
        if (_lastLoggedDbg != RelightDebug)
        {
            _lastLoggedDbg = RelightDebug;
            Log.Info($"[rc] relight pass debug now {RelightDebug} (0=relight 1=light 2=albedo 3=probe), " +
                $"lightScale={RelightLightScale:F2} ambient=({RelightAmbientR:F2},{RelightAmbientG:F2},{RelightAmbientB:F2})");
        }

        bool cornerOn = _features.BlockLight && _cornerTex != null;
        bool hasWeather = weatherSrv != null && RelightDebug < 0.5f;
        bool hasBgWeather = bgWeatherSrv != null && RelightDebug < 0.5f;
        relightCb = new RelightCb
        {
            R_RtMinGX = rtMinGX,
            R_RtTopGY = rtTopGY,
            R_TileScale = tileScale,
            R_RtW = rtW,
            R_RtH = rtH,
            R_GridW = _tilesW,
            R_GridH = _tilesH,
            R_LightScale = RelightLightScale,
            R_Dbg = RelightDebug,
            R_AmbientR = RelightAmbientR,
            R_AmbientG = RelightAmbientG,
            R_AmbientB = RelightAmbientB,
            R_AbsorptionScale = RelightAbsorptionScale,
            R_BlockExtinction = RelightBlockExtinction,
            R_SunAngle = RelightSunAngle,
            R_SunR = RelightSunR,
            R_SunG = RelightSunG,
            R_SunB = RelightSunB,
            R_Exposure = RelightExposure,
            R_ToneMap = RelightToneMap,
            R_Time = RelightTime,
            R_ConservativeFusion = RelightConservativeFusion,
            R_GiRectX = _lastGiRectX,
            R_GiRectY = _lastGiRectY,
            R_GiRectW = _tilesW,
            R_GiRectH = _tilesH,
            R_ScatterWeight = RelightScatterWeight,
            R_ProbeX = RelightProbeX,
            R_ProbeY = RelightProbeY,
            R_SkyLine = RelightSkyLine,
            R_SwapRB = swapRB ? 1f : 0f,
            R_SelfGlowLerp = RelightSelfGlowLerp,
            R_Bloom = Math.Max(0f, RelightBloom),
            R_GiW = _fboW,
            R_GiH = _fboH,
            R_CornerW = cornerOn ? _cornerTex.W : 0f,
            R_CornerH = cornerOn ? _cornerTex.H : 0f,
            R_RimLightScale = Math.Max(0f, RelightRimLightScale),
            R_FilterBgLocalGi = RelightFilterBgLocalGi,
            R_LinearHdrOut = linearHdrOut ? 1f : 0f,
            R_WeatherActive = hasWeather ? 1f : 0f,
            R_WeatherFogWeight = (hasWeather || hasBgWeather) && _fogVolValidThisFrame ? Math.Clamp(RelightFogStrength, 0f, 1f) : 0f,
            R_BlOffX = _lastBlAlignOffX,
            R_BlOffY = _lastBlAlignOffY,
            R_BlGain = Math.Max(0f, RelightBlGain),
            R_BlAirWallMask = Math.Clamp(RelightBlAirWallMask, 0f, 1f),
            R_BlDecoEntMask = Math.Clamp(RelightBlDecoEntMask, 0f, 1f),
            R_BlSolidSurfMask = Math.Clamp(RelightBlSolidSurfMask, 0f, 1f),
            R_BgWeatherActive = hasBgWeather ? 1f : 0f,
            R_SubpixelEmitFilter = _features.SubpixelEmitFilter ? 1f : 0f,
            R_HellLine = RelightHellLine,
            R_HellR = RelightHellR,
            R_HellG = RelightHellG,
            R_HellB = RelightHellB,
            R_WaterCaustics = (_layersRef == null || _layersRef.HasCausticLiquid)
                ? Math.Max(0f, RelightWaterCaustics)
                : 0f,
            R_BlTileModX = _lastBlTileModX,
            R_BlTileModY = _lastBlTileModY,
        };

        var s = _relightSrvs;
        s[0] = albedoSrv ?? _zeroTex.Srv;
        s[1] = G0?.Srv ?? _zeroTex.Srv;
        s[2] = CurrentBlockLightTex.Srv;
        s[3] = _resolvedGi?.Srv ?? _zeroTex.Srv;
        s[4] = _sdfTex?.Srv ?? _zeroTex.Srv;
        s[5] = _mipValidThisFrame && _mipTex[0] != null ? _mipTex[0].Srv : _zeroTex.Srv;
        s[6] = _mipValidThisFrame && _mipTex[1] != null ? _mipTex[1].Srv : _zeroTex.Srv;
        s[7] = _mipValidThisFrame && _mipTex[2] != null ? _mipTex[2].Srv : _zeroTex.Srv;
        s[8] = _matLutTex.Srv;
        s[9] = DynamicLight?.Srv ?? _zeroTex.Srv;
        s[10] = cornerOn ? _cornerTex.Srv : _zeroTex.Srv;
        s[11] = _layersRef?.LayerTex(LayerGbuffer.Entity)?.Srv ?? _zeroTex.Srv;
        s[12] = _bloomValidThisFrame && _bloomTex != null ? _bloomTex.Srv : _zeroTex.Srv;
        s[13] = hasWeather ? weatherSrv : _zeroTex.Srv;
        s[14] = _fogVolValidThisFrame && _fogVolTex != null ? _fogVolTex.Srv : _zeroTex.Srv;
        s[15] = _staticEmitTex?.Srv ?? _zeroTex.Srv;
        s[16] = hasBgWeather ? bgWeatherSrv : _zeroTex.Srv;
    }

    private void RecordRelightCore(ID3D11ShaderResourceView albedoSrv, GpuTex litOut, int rtW, int rtH,
        float rtMinGX, float rtTopGY, float tileScale, bool swapRB,
        bool linearHdrOut, ID3D11ShaderResourceView weatherSrv,
        ID3D11ShaderResourceView bgWeatherSrv)
    {
        PrepareRelightBindings(albedoSrv, rtW, rtH, rtMinGX, rtTopGY, tileScale, swapRB,
            linearHdrOut, weatherSrv, bgWeatherSrv, out RelightCb relightCb);

        ID3D11ComputeShader relightSh = _relight;
        if (RelightDebug < 0.5f)
        {
            if (linearHdrOut && _relightProdHdr != null) relightSh = _relightProdHdr;
            else if (_relightProd != null) relightSh = _relightProd;
        }
        SetShader(relightSh);
        BindPass(_relightSrvs, litOut);
        SetCb(0, _relightCb, in relightCb);
        BindSampler();
        if (_rcProfActiveThisFrame) _ctx.End(_rcProfTs[20]);
        _ctx.Dispatch((uint)((rtW + 7) / 8), (uint)((rtH + 7) / 8), 1);
        if (_rcProfActiveThisFrame) _ctx.End(_rcProfTs[21]);
        if (_rcProfActiveThisFrame && !linearHdrOut) FlushRcProfLog(fogCompRan: false);
    }

    private FogCb BuildFogCb(float rtMinGX, float rtTopGY, float tileScale, int rtW, int rtH, bool swapRB,
        bool linearHdrIn = false, bool preSample = false) => new()
    {
        F_RtMinGX = rtMinGX,
        F_RtTopGY = rtTopGY,
        F_TileScale = tileScale,
        F_RtW = rtW,
        F_RtH = rtH,
        F_GridW = _tilesW,
        F_GridH = _tilesH,
        F_GiW = _fboW,
        F_GiH = _fboH,
        F_SkyLine = RelightSkyLine,
        F_SwapRB = swapRB ? 1f : 0f,
        F_LightScale = RelightLightScale,
        F_FogSigma = Math.Max(0f, RelightFogSigma),
        F_FogKnee = Math.Max(1e-3f, RelightFogKnee),
        F_FogAlbR = RelightFogAlbR,
        F_FogAlbG = RelightFogAlbG,
        F_FogAlbB = RelightFogAlbB,
        F_FogStrength = RelightFogStrength,
        F_FogDepth = Math.Max(0f, RelightFogDepth),
        F_TyndallScale = Math.Max(0f, RelightFogTyndall),
        F_OpenSunR = RelightSunR,
        F_OpenSunG = RelightSunG,
        F_OpenSunB = RelightSunB,
        F_SunAngle = RelightSunAngle,
        F_Exposure = RelightExposure,
        F_ToneMap = RelightToneMap,
        F_LinearHdrIn = linearHdrIn ? 1f : 0f,
        F_Bloom = _features.Bloom ? Math.Max(0f, RelightBloom) : 0f,
        F_PreSample = preSample ? 1f : 0f,
        F_GiRectX = _lastGiRectX,
        F_GiRectY = _lastGiRectY,
        F_HellLine = RelightHellLine,
    };

    /// <summary>
    /// Separate post-relight volumetric fog and Tyndall composite pass at render-target resolution.
    /// Reads the finished relit image (linear HDR RGBA16F) from a distinct SRV and writes into fogOut UAV.
    /// The 9-tap tent/sun-direction fog filter is computed once per GI texel in a pre-pass
    /// (F_PreSample = 1 writes <see cref="_fogPreTex"/>); the full-screen composite then reads it
    /// with a single bilinear sample instead of issuing nine taps per screen pixel.
    /// </summary>
    public void RecordFogComposite(ID3D11ShaderResourceView relitSrv, GpuTex fogOut, int rtW, int rtH,
        float rtMinGX, float rtTopGY, float tileScale, bool swapRB = false, bool linearHdrIn = false)
    {
        if (_fogComposite == null || fogOut == null || _fogVolTex == null) return;
        try
        {
            RecordFogCompositeCore(relitSrv, fogOut, rtW, rtH, rtMinGX, rtTopGY, tileScale, swapRB, linearHdrIn);
        }
        finally { UnbindAfterPass(); }
    }

    private void EnsureFogPreSampled(float rtMinGX, float rtTopGY, float tileScale, bool swapRB, bool linearHdrIn)
    {
        bool fogOn = RelightFogStrength > 0.0001f;
        bool fogPreNeeds = !_fogPreValidCache || _fogPreBuiltVolVersion != _fogVolVersion
            || MathF.Abs(RelightSunAngle - _lastFogPreSunAngle) > 0.002f
            || MathF.Abs(_lastGiRectX - _lastFogPreGiRectX) > 1e-4f
            || MathF.Abs(_lastGiRectY - _lastFogPreGiRectY) > 1e-4f;
        if (fogOn && _fogPreTex != null && fogPreNeeds)
        {
            var preFogCb = BuildFogCb(rtMinGX, rtTopGY, tileScale, _fboW, _fboH, swapRB, linearHdrIn, preSample: true);
            _srvsFog[0] = _zeroTex.Srv;
            _srvsFog[1] = _zeroTex.Srv;
            _srvsFog[2] = _zeroTex.Srv;
            _srvsFog[3] = _fogVolTex.Srv;
            _srvsFog[4] = _zeroTex.Srv;
            SetShader(_fogPreSample ?? _fogComposite);
            BindPass(_srvsFog, _fogPreTex);
            SetCb(0, _fogCb, in preFogCb);
            BindSampler();
            _ctx.Dispatch((uint)((_fboW + 7) / 8), (uint)((_fboH + 7) / 8), 1);
            _fogPreValidCache = true;
            _fogPreBuiltVolVersion = _fogVolVersion;
            _lastFogPreSunAngle = RelightSunAngle;
            _lastFogPreGiRectX = _lastGiRectX;
            _lastFogPreGiRectY = _lastGiRectY;
        }
    }

    /// <summary>Direct-to-RTV fullscreen-triangle PS version of FogComposite: runs GI-res
    /// FogPreSample on CS if needed, unbinds CS, then draws directly into screenTarget1's RTV
    /// with zero ScreenOut UAV write and zero CopyResource blit.</summary>
    public void RecordFogCompositeToRtv(ID3D11ShaderResourceView relitSrv, ID3D11RenderTargetView dstRtv,
        int rtW, int rtH, float rtMinGX, float rtTopGY, float tileScale, bool swapRB = false, bool linearHdrIn = false)
    {
        if (dstRtv == null || _fogVolTex == null || !HasDirectRtvComposite) return;
        EnsureFogPreSampled(rtMinGX, rtTopGY, tileScale, swapRB, linearHdrIn);
        FlushComputeBindings();

        bool fogOn = RelightFogStrength > 0.0001f;
        var fogCb = BuildFogCb(rtMinGX, rtTopGY, tileScale, rtW, rtH, swapRB, linearHdrIn, preSample: false);
        WriteCb(_fogCb, in fogCb);

        _srvsFog[0] = relitSrv ?? _zeroTex.Srv;
        _srvsFog[1] = G0?.Srv ?? _zeroTex.Srv;
        _srvsFog[2] = _layersRef?.LayerTex(LayerGbuffer.Entity)?.Srv ?? _zeroTex.Srv;
        _srvsFog[3] = _fogVolTex.Srv;
        _srvsFog[4] = (fogOn && _fogPreTex != null) ? _fogPreTex.Srv : _zeroTex.Srv;

        ID3D11PixelShader ps = (linearHdrIn && _fogCompositeHdrPs != null) ? _fogCompositeHdrPs : _fogCompositePs;
        using var scope = _fsStateScope.Begin();
        _ctx.OMSetRenderTargets(dstRtv);
        _ctx.RSSetViewport(new Vortice.Mathematics.Viewport(0, 0, rtW, rtH, 0f, 1f));
        _ctx.RSSetState(_fsRaster);
        _ctx.OMSetBlendState(_fsBlend);
        _ctx.OMSetDepthStencilState(_fsDepth);
        _ctx.IASetInputLayout(null);
        _ctx.IASetPrimitiveTopology(Vortice.Direct3D.PrimitiveTopology.TriangleList);
        _ctx.VSSetShader(_fsTriVs);
        _ctx.PSSetShader(ps);
        _ctx.PSSetConstantBuffer(0, _fogCb);
        _ctx.PSSetSamplers(0, 1, _psSamplers1);
        _ctx.PSSetShaderResources(0, 5, _srvsFog);
        try
        {
            if (_rcProfActiveThisFrame) _ctx.End(_rcProfTs[22]);
            _ctx.Draw(3u, 0u);
            if (_rcProfActiveThisFrame) _ctx.End(_rcProfTs[23]);
        }
        finally
        {
            _ctx.PSSetShaderResources(0, 5, _nullPsSrvs5);
        }
        if (_rcProfActiveThisFrame) FlushRcProfLog(fogCompRan: true);
    }

    private void RecordFogCompositeCore(ID3D11ShaderResourceView relitSrv, GpuTex fogOut, int rtW, int rtH,
        float rtMinGX, float rtTopGY, float tileScale, bool swapRB, bool linearHdrIn)
    {
        bool fogOn = RelightFogStrength > 0.0001f;
        EnsureFogPreSampled(rtMinGX, rtTopGY, tileScale, swapRB, linearHdrIn);

        var fogCb = BuildFogCb(rtMinGX, rtTopGY, tileScale, rtW, rtH, swapRB, linearHdrIn, preSample: false);
        _srvsFog[0] = relitSrv ?? _zeroTex.Srv;
        _srvsFog[1] = G0?.Srv ?? _zeroTex.Srv;
        _srvsFog[2] = _layersRef?.LayerTex(LayerGbuffer.Entity)?.Srv ?? _zeroTex.Srv;
        _srvsFog[3] = _fogVolTex.Srv;
        _srvsFog[4] = (fogOn && _fogPreTex != null) ? _fogPreTex.Srv : _zeroTex.Srv;

        SetShader(linearHdrIn && _fogCompositeHdr != null ? _fogCompositeHdr : _fogComposite);
        BindPass(_srvsFog, fogOut);
        SetCb(0, _fogCb, in fogCb);
        BindSampler();
        if (_rcProfActiveThisFrame) _ctx.End(_rcProfTs[22]);
        _ctx.Dispatch((uint)((rtW + 7) / 8), (uint)((rtH + 7) / 8), 1);
        if (_rcProfActiveThisFrame) _ctx.End(_rcProfTs[23]);
        if (_rcProfActiveThisFrame) FlushRcProfLog(fogCompRan: true);
    }

    /// <summary>Last temporal-resolved cascade 0, i.e. the radiance the composite shades with.</summary>
    private GpuTex _resolvedGi;

    private LayerGbuffer _layersRef;

    /// <summary>Diagnostics: write the merged G-buffer and every per-layer G-buffer as PNG.
    /// A run of consecutive frames of this is what shows whether a flicker comes from the
    /// capture, the merge, or the composite.</summary>
    public void DumpLayerGbuffers(string dir, string prefix = "g0")
    {
        var L = _layersRef;
        if (L == null) return;
        DumpTex(dir, prefix + "_merged", L.Merged, 0, 0);
        DumpTex(dir, prefix + "_dynlight", DynamicLight, 0, 0);
        // Light-field stages, same frame, so a jump can be attributed to one of them.
        DumpTex(dir, prefix + "_gi", _resolvedGi, 0, 0);
        DumpTex(dir, prefix + "_sdf", _sdfTex, 0, 0);
        DumpTex(dir, prefix + "_bl", _features.BlockLight ? _blTex[_blIdx] : _zeroTex, 0, 0);
        DumpTex(dir, prefix + "_albedo", L.MergedAlbedo, 0, 0);
        DumpTex(dir, prefix + "_fog", _fogVolValidThisFrame ? _fogVolTex : _zeroTex, 0, 0);
        string[] names = ["wall", "tile2", "tile", "water", "dynamic", "entity"];
        for (int i = 0; i < LayerGbuffer.LayerCount; i++)
            DumpTex(dir, prefix + "_L" + i + "_" + names[i], L.LayerTex(i), 0, 0);
    }

    private void DispatchCascadeLevel(
        int c, CascadeHierarchySpec hierarchy, int topCascade,
        bool useConeVariants, bool useXfade, bool canAdaptiveM1,
        in GiFrameCb frame,
        ID3D11ShaderResourceView sdfSrv, ID3D11ShaderResourceView skyWinSrv,
        ID3D11ShaderResourceView skyLutSrv, ID3D11ShaderResourceView emitMipSrv,
        ID3D11ShaderResourceView marchFieldSrv, ID3D11ShaderResourceView wallEmitSrv,
        ID3D11ShaderResourceView lastCascadeSrv, GpuTex outTex, float prevDeltaGiX, float prevDeltaGiY, int giW, int giH)
    {
        var level = hierarchy.Levels[c];
        var nextLevel = c < topCascade ? hierarchy.Levels[c + 1] : level;
        float fadeInLen = 0f;
        float fadeOutLen = 0f;
        if (useXfade)
        {
            if (c > 0 && level.EffShift > hierarchy.Levels[c - 1].EffShift)
            {
                float spacing = 1 << level.EffShift;
                fadeInLen = MathF.Min(2.2f * spacing, 0.85f * level.SegLen);
            }
            if (c < topCascade && nextLevel.EffShift > level.EffShift)
            {
                float nextSpacing = 1 << nextLevel.EffShift;
                fadeOutLen = MathF.Min(2.2f * nextSpacing, 0.85f * nextLevel.SegLen);
            }
        }
        // Precompute dispatch-invariant cascade geometry, exponentials, and step budgets on CPU
        // so RcCascade PSOs read them from cb1 (0 VGPRs -> higher SM occupancy).
        float skyLine = frame.G_SkyAndMisc.X;
        float skyFade = MathF.Max(1f, frame.G_SkyAndMisc.Y);
        float hellLineMax = frame.G_HellDome.W + 8f;
        bool hasSkyInDomain = (frame.G_GiWorldRect.Y + frame.G_GiWorldRect.W) > (skyLine - skyFade);
        bool hasHellInDomain = frame.G_GiWorldRect.Y < hellLineMax;
        float invPrec = 1f / MathF.Max(1f, frame.G_GiParams.X);
        float t0Tiles = level.TMin * invPrec;
        float t1Tiles = (level.TMin + level.SegLen) * invPrec;
        bool sunSkyOn = Math.Clamp(frame.G_SkyAndMisc.Z, 0f, 1f) > 0.001f;
        float invDSky = 1f / MathF.Max(0.5f, frame.G_SkyEscape.X);
        float invDSun = 1f / MathF.Max(1f, frame.G_SkyEscape.Y);
        float eSky0 = 0f, eSky1Full = 0f, eSun0 = 0f, eSun1Full = 0f;
        if (sunSkyOn && (hasSkyInDomain || hasHellInDomain))
        {
            eSky0 = t0Tiles <= 0f ? 1f : MathF.Exp(-t0Tiles * invDSky);
            eSun0 = t0Tiles <= 0f ? 1f : MathF.Exp(-t0Tiles * invDSun);
            eSky1Full = MathF.Exp(-t1Tiles * invDSky);
            eSun1Full = MathF.Exp(-t1Tiles * invDSun);
        }
        float wallDepth = frame.G_SkyEscape.W;
        float eWall0 = 0f, eWall1Full = 0f;
        if (wallDepth > 0.01f)
        {
            float invDWall = 1f / MathF.Max(0.5f, wallDepth);
            eWall0 = t0Tiles <= 0f ? 1f : MathF.Exp(-t0Tiles * invDWall);
            eWall1Full = MathF.Exp(-t1Tiles * invDWall);
        }

        int sqrtN = 1 << level.EffShift;
        int nextSqrtN = 1 << nextLevel.EffShift;
        float nProbeX = MathF.Max(2f, MathF.Floor(giW / (float)sqrtN));
        float nProbeY = MathF.Max(2f, MathF.Floor(giH / (float)sqrtN));
        float nextNProbeX = MathF.Max(2f, MathF.Floor(giW / (float)nextSqrtN));
        float nextNProbeY = MathF.Max(2f, MathF.Floor(giH / (float)nextSqrtN));
        float parentCellX = giW / nextNProbeX;
        float parentCellY = giH / nextNProbeY;

        int baseCap = c switch { <= 0 => 12, 1 => 20, 2 => 36, 3 => 56, 4 => 72, _ => 80 };
        float capScale = frame.G_RcSolid.W > 0.05f ? frame.G_RcSolid.W : 1f;
        int effMaxSteps = Math.Min((int)frame.G_RcFlags.Y, Math.Max(1, (int)(baseCap * capScale + 0.5f)));
        // Shared with the amortization cost model (GiConfig.CascadeStepPx): the legacy path
        // ignores S_LevelPre.y, the ConeEmit MarchField path marches at exactly this step.
        float cascadeStep = GiConfig.CascadeStepPx(c, _features.ConeEmit);
        bool bary3 = (((uint)(frame.G_SubpixelCtrl.W + 0.5f)) & 2u) != 0u;
        float tubeSlopeBase = ((bary3 ? 0.80f : 1.07f) * MathF.Max(parentCellX, parentCellY)) / MathF.Max(level.SegLen, 0.001f);
        float dOmega = 6.283185307f / (4f * sqrtN * sqrtN);
        const float NegLog2E = -1.4426950408889634f;
        float rateSky = NegLog2E * invPrec * invDSky;
        float rateSun = NegLog2E * invPrec * invDSun;
        float rateWall = wallDepth > 0.01f ? (NegLog2E * invPrec / MathF.Max(0.5f, wallDepth)) : 0f;

        float precF = frame.G_GiParams.X;
        float absF = frame.G_GiParams.Y;
        float minGrazing = precF < 1.5f ? 0.45f : (c <= 0 ? 0.55f : 0.70f);
        float semiStepPx = Math.Clamp(0.60f * precF, 0.78f, 2.60f);
        float invOnePlusTube = 1f / (1f + tubeSlopeBase);
        float semiAbsScale = MathF.Max(0.35f, absF);
        float effAbsScale = MathF.Max(0f, absF);
        float nonOccStepPx = MathF.Max(0.80f, 0.50f * precF);
        float tubeEndThresh = level.SegLen * tubeSlopeBase + 0.75f;
        float adaptConeStepOn = ((((uint)(frame.G_SubpixelCtrl.W + 0.5f)) & 1u) != 0u) ? 1f : 0f;

        var step = new StepCb
        {
            S0 = c,
            S1 = level.EffShift,
            S2 = nextLevel.EffShift,
            S3 = c == topCascade ? 1 : 0,
            S4 = level.TMin,
            S5 = level.SegLen,
            S6 = fadeInLen,
            S7 = fadeOutLen,
            S8 = prevDeltaGiX,
            S9 = prevDeltaGiY,
            S10 = hasSkyInDomain ? 1f : 0f,
            S11 = hasHellInDomain ? 1f : 0f,
            S12 = eSky0,
            S13 = eSky1Full,
            S14 = eSun0,
            S15 = eSun1Full,
            S16 = eWall0,
            S17 = eWall1Full,
            S18 = 1f / MathF.Max(1f, giW),
            S19 = 1f / MathF.Max(1f, giH),
            S20 = sqrtN,
            S21 = nProbeX,
            S22 = nProbeY,
            S23 = nextSqrtN,
            S24 = nextNProbeX,
            S25 = nextNProbeY,
            S26 = parentCellX,
            S27 = parentCellY,
            S28 = effMaxSteps,
            S29 = cascadeStep,
            S30 = tubeSlopeBase,
            S31 = dOmega,
            S32 = rateSky,
            S33 = rateSun,
            S34 = rateWall,
            S35 = invPrec,
            S36 = minGrazing,
            S37 = semiStepPx,
            S38 = invOnePlusTube,
            S39 = semiAbsScale,
            S40 = effAbsScale,
            S41 = nonOccStepPx,
            S42 = tubeEndThresh,
            S43 = adaptConeStepOn,
        };
        bool subdivides = c < topCascade && nextLevel.EffShift > level.EffShift;
        bool probeCoherent = useConeVariants && level.EffShift >= 2
            && ((int)nProbeX * sqrtN == giW) && ((int)nProbeY * sqrtN == giH);
        uint groupsPerProbe = (uint)((sqrtN * sqrtN) >> 4);
        float maxReach = level.TMin + level.SegLen
            + (c < topCascade ? MathF.Sqrt(parentCellX * parentCellX + parentCellY * parentCellY) : 0f);
        bool useNarrow = (maxReach * dOmega) <= 1.14f;

        if (canAdaptiveM1 && subdivides && c >= 1)
        {
            // Option A2: 2-pass 4-lane cooperative workgroup-compacted Adaptive Bilinear 4x (all c >= 1).
            // Pass 1 uses 1-ray/thread 4-lane cooperative dispatch:
            //   mode 1 (effShift >= 2: c2/c3/c4): 1 probe x 16 consecutive pixels x 4 dirs = 64 threads
            //   mode 2 (effShift == 1: c1):       2x2 adjacent probes x 4 pixels x 4 dirs = 64 threads
            // Pass 2 uses 3-warp 12-lane Bary3 dispatch (1 ray/thread, dcl_temps=21).
            int pcMode = 0;
            if (probeCoherent && bary3 && _rcM1P1PC != null)
                pcMode = 1;
            else if (useConeVariants && bary3 && level.EffShift == 1 && _rcM1P1P2 != null
                && ((int)nProbeX * 2 == giW) && ((int)nProbeY * 2 == giH)
                && (((int)nProbeX & 1) == 0) && (((int)nProbeY & 1) == 0))
                pcMode = 2;

            ID3D11ComputeShader p1Shader;
            ID3D11ComputeShader p2Shader;
            bool useLane12P2 = false;
            if (useConeVariants)
            {
                if (pcMode == 1)
                    p1Shader = (useNarrow && _rcM1P1PCN != null) ? _rcM1P1PCN : _rcM1P1PC;
                else if (pcMode == 2)
                    p1Shader = _rcM1P1P2;
                else
                    p1Shader = (bary3 && _rcM1P1B3 != null) ? _rcM1P1B3 : _rcM1P1;

                if (bary3 && _rcM1P2B3 != null)
                {
                    p2Shader = (useNarrow && _rcM1P2B3N != null) ? _rcM1P2B3N : _rcM1P2B3;
                    useLane12P2 = true;
                }
                else
                {
                    p2Shader = _rcM1P2;
                }
            }
            else
            {
                p1Shader = _rcLegM1P1;
                p2Shader = _rcLegM1P2;
            }
            bool profC = _rcProfActiveThisFrame && c >= 0 && c < 6;
            if (profC) { _rcProfLevelTwoPass[c] = true; _ctx.End(_rcProfTs[c * 3]); }
            _srvs9[0] = sdfSrv; _srvs9[1] = lastCascadeSrv; _srvs9[2] = skyWinSrv;
            _srvs9[3] = skyLutSrv; _srvs9[4] = emitMipSrv; _srvs9[5] = marchFieldSrv;
            _srvs9[6] = _zeroTex.Srv; _srvs9[7] = _zeroTex.Srv; _srvs9[8] = wallEmitSrv;
            DispatchM1P1(p1Shader, _srvs9, outTex, giW, giH, in step,
                probeCoherentMode: pcMode, groupsPerProbe: groupsPerProbe,
                nProbeX: (uint)nProbeX, nProbeY: (uint)nProbeY);
            DispatchBuildIndirectArgs(lane12: useLane12P2);
            if (profC) { _ctx.End(_rcProfTs[c * 3 + 1]); RcProfCaptureHardSample(c); }
            _srvs9[0] = sdfSrv; _srvs9[1] = lastCascadeSrv; _srvs9[2] = skyWinSrv;
            _srvs9[3] = skyLutSrv; _srvs9[4] = emitMipSrv; _srvs9[5] = marchFieldSrv;
            _srvs9[6] = _rcHardSrv; _srvs9[7] = _rcHardCountSrv; _srvs9[8] = wallEmitSrv;
            DispatchIndirect(p2Shader, _srvs9, outTex, _rcIndirectArgsBuf);
            if (profC) _ctx.End(_rcProfTs[c * 3 + 2]);
        }
        else
        {
            bool profC = _rcProfActiveThisFrame && c >= 0 && c < 6;
            if (profC) { _rcProfLevelTwoPass[c] = false; _ctx.End(_rcProfTs[c * 3]); }
            bool usePcTop = useConeVariants && !useXfade && c == topCascade && probeCoherent && useNarrow && level.TMin > 0.0001f && _rcTopPC != null;
            _srvs9[0] = sdfSrv; _srvs9[1] = lastCascadeSrv; _srvs9[2] = skyWinSrv;
            _srvs9[3] = skyLutSrv; _srvs9[4] = emitMipSrv; _srvs9[5] = marchFieldSrv;
            _srvs9[6] = _zeroTex.Srv; _srvs9[7] = _zeroTex.Srv; _srvs9[8] = wallEmitSrv;
            if (usePcTop)
            {
                DispatchProbeCoherent(_rcTopPC, _srvs9, outTex, groupsPerProbe, (uint)nProbeX, (uint)nProbeY, in step);
            }
            else
            {
                ID3D11ComputeShader rcShader;
                if (useConeVariants)
                {
                    if (c == topCascade)
                        rcShader = _rcTop;
                    else if (!subdivides)
                        rcShader = _rcM0;
                    else
                        rcShader = _features.MergeFixMode switch
                        {
                            1 => (c == 0 && bary3 && level.EffShift == 0 && level.TMin <= 0.0001f && _rcM1C0 != null) ? _rcM1C0 : _rcM1,
                            2 or 3 => _rcM23,
                            4 => _rcM4,
                            _ => _rcM0,
                        };
                }
                else
                {
                    if (c == topCascade)
                        rcShader = _rcLegTop;
                    else if (!subdivides)
                        rcShader = _rcLegM0;
                    else
                        rcShader = _features.MergeFixMode switch
                        {
                            1 => _rcLegM1,
                            2 or 3 => _rcLegM23,
                            4 => _rcLegM4,
                            _ => _rcLegM0,
                        };
                }
                if (rcShader == _rcM1C0)
                {
                    // 3-warp 12-lane cooperative M1C0: 4x2 tile per [numthreads(96,1,1)] group.
                    DispatchProbeCoherent(rcShader, _srvs9, outTex,
                        (uint)((giW + 3) / 4), (uint)((giH + 1) / 2), 1u, in step);
                }
                else
                {
                    Dispatch(rcShader, _srvs9, outTex, giW, giH, in step);
                }
            }
            if (profC) _ctx.End(_rcProfTs[c * 3 + 2]);
        }
        RcProfiler.GpuRcLevelEnd(c);
        MaybeDumpCascadeLevel(c, outTex);
    }

    public void Dispose()
    {
        // Drop the CS-stage bindings BEFORE releasing anything: D3D11 defers destruction of
        // device children still referenced by pipeline slots, and FNA never clears the CS
        // stage during play (its ClearState runs only on device destroy / swapchain resets).
        // UnbindAll's CB/sampler half is the part that matters here - the SRV/UAV/shader
        // half was already cleared at the end of every rendered frame.
        try { UnbindAll(); } catch { }
        try { _ctx.Flush(); } catch { }   // release deferred-destruction refs first

        _sdfTex?.Dispose(); _skyWinTex?.Dispose(); _wallEmitTex?.Dispose(); _emitRawTex?.Dispose(); _emitMip0Tex?.Dispose(); _zeroTex?.Dispose();
        _marchFieldTex?.Dispose();
        DisposeRcIndirectBuffers();
        _emitDistTex?.Dispose();
        for (int i = 0; i < 2; i++) _emitJfaTex[i]?.Dispose();
        _cornerTex?.Dispose(); _skyTex?.Dispose();
        _blSeedTex?.Dispose(); _blDecayTex?.Dispose(); _blWaterTex?.Dispose();
        for (int i = 0; i < 2; i++)
        {
            _jfaTex[i]?.Dispose();
            _casTex[i]?.Dispose();
            _histTex[i]?.Dispose();
            _blTex[i]?.Dispose();
        }
        for (int i = 0; i < GiConfig.MaxAmortBuckets; i++)
        {
            _casBucketTex[i]?.Dispose();
            _casBucketTex[i] = null;
        }
        for (int i = 0; i < 3; i++) _mipTex[i]?.Dispose();
        _bloomTex?.Dispose();
        _fogVolTex?.Dispose();
        _fogPreTex?.Dispose();
        _matLutTex?.Dispose();
        _skyPhaseLut?.Dispose();
        _staticEmitTex?.Dispose();
        _staticEmitDhTex?.Dispose();

        foreach (var sh in new[] { _jfaSeed, _jfaStep, _jfaTail, _emitPrefilter,
                     _emitDistSeed, _emitDistStep, _emitDistTail, _marchFieldBuild, _rcBuildIndirectArgs,
                     _rcTop, _rcTopPC, _rcM0, _rcM1, _rcM1C0, _rcM23, _rcM4, _rcM1P1, _rcM1P1B3, _rcM1P1P2, _rcM1P1PC, _rcM1P1PCN,
                     _rcM1P2, _rcM1P2B3, _rcM1P2B3N, _rcRefRaymarch,
                     _rcLegTop, _rcLegM0, _rcLegM1, _rcLegM23, _rcLegM4, _rcLegM1P1, _rcLegM1P2, _temporal,
                     _scatterMip, _bloomComposite, _blockLightSeed, _blockLight, _cornerLut, _mergeGbuffer, _mergeDynOverlay, _dbgShader, _relight, _relightProd, _relightProdHdr, _fogVolume, _fogComposite, _fogPreSample, _fogCompositeHdr, _skyCs })
            sh?.Dispose();
        _fsTriVs?.Dispose(); _fsTriVs = null;
        _relightPs?.Dispose(); _relightPs = null;
        _relightProdPs?.Dispose(); _relightProdPs = null;
        _fogCompositePs?.Dispose(); _fogCompositePs = null;
        _fogCompositeHdrPs?.Dispose(); _fogCompositeHdrPs = null;
        _fsRaster?.Dispose(); _fsRaster = null;
        _fsBlend?.Dispose(); _fsBlend = null;
        _fsDepth?.Dispose(); _fsDepth = null;
        if (_ownsFsStateScope) _fsStateScope?.Dispose();
        _fsStateScope = null;
        _ownsFsStateScope = false;
        _psSamplers1[0] = null;
        _linearSampler?.Dispose();
        _skyLutSampler?.Dispose();
        // Every buffer created in GiRenderer.cs / RadianceRenderer.Sky.cs must appear here.
        foreach (var cb in new[] { _frameCb, _frameCbWarm, _stepCb, _relightCb, _fogCb, _dbgCb,
                     _layersCb, _skyCb, _indirectShift3Cb, _indirectShift4Cb })
            cb?.Dispose();
        DisposeClouds();
    }

    private static float SmoothStep(float e0, float e1, float x)
    {
        float t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static Vector4 QuantizeVec4(Vector4 v, float sX, float sY, float sZ, float sW)
        => new(MathF.Round(v.X * sX), MathF.Round(v.Y * sY), MathF.Round(v.Z * sZ), MathF.Round(v.W * sW));

    /// <summary>Lightweight quantized sky/atmosphere/hell key, compared once per frame to decide
    /// whether cached SDF/mip/bloom/fog results can still be reused. Underworld magma pulse
    /// (G_HellDome.xyz) is masked out whenever the Underworld horizon is well below the GI domain
    /// so the 0.3 Hz magma sine wave does not needlessly bust surface/cavern caches.</summary>
    private static int ComputeAmortSkyKey(in GiFrameCb f)
    {
        const float AngleQuant = 512f / (2f * MathF.PI);
        Vector4 hellQ = f.G_HellDome.W > -16f
            ? QuantizeVec4(f.G_HellDome, 32f, 32f, 32f, 16f)
            : Vector4.Zero;
        return HashCode.Combine(
            HashCode.Combine(
                QuantizeVec4(f.G_SunColorAndDir, 256f, 256f, 256f, AngleQuant),
                QuantizeVec4(f.G_SkyAndMisc, 256f, 256f, 256f, 256f),
                QuantizeVec4(f.G_SkyZenith, 256f, 256f, 256f, 128f)),
            HashCode.Combine(
                QuantizeVec4(f.G_SkyHorizon, 256f, 256f, 256f, 128f),
                QuantizeVec4(f.G_SkyAmbientAniso, 256f, 256f, 256f, 256f),
                hellQ));
    }

    /// <summary>
    /// Pre-bakes the 512x2 sky angular phase LUT on CPU whenever any solar/atmosphere parameter changes
    /// beyond quantization tolerance (~1/256 color, ~1/512 full-turn angle):
    /// row 0 stores EvaluateSkyPhaseRadianceFast(d, 1, 0), row 1 stores (d, 0, 1).
    /// Zero work when solar state matches the previous frame within tolerance.
    /// </summary>
    private void UpdateSkyPhaseLutIfNeeded(in GiFrameCb frame)
    {
        const float AngleQuant = 512f / (2f * MathF.PI); // 1 LUT texel angular resolution
        var key = new SkyPhaseLutKey(
            QuantizeVec4(frame.G_SunColorAndDir, 256f, 256f, 256f, AngleQuant),
            MathF.Round(frame.G_SkyAndMisc.Z * 256f),
            frame.G_SkyAndMisc.W >= 0.5f ? 1f : 0f,
            QuantizeVec4(frame.G_SkyZenith, 256f, 256f, 256f, 128f),
            QuantizeVec4(frame.G_SkyHorizon, 256f, 256f, 256f, 128f),
            QuantizeVec4(frame.G_SkyAmbientAniso, 256f, 256f, 256f, 256f));
        if (!_skyLutDirty && key == _skyLutKey) return;
        _skyLutDirty = false;
        _skyLutKey = key;

        float rawSunR = frame.G_SunColorAndDir.X, rawSunG = frame.G_SunColorAndDir.Y, rawSunB = frame.G_SunColorAndDir.Z;
        float sunAngle = frame.G_SunColorAndDir.W;
        float sunSkyScale = Math.Clamp(frame.G_SkyAndMisc.Z, 0f, 1f);
        bool skyPhaseActive = frame.G_SkyAndMisc.W >= 0.5f;
        float sunR = rawSunR * sunSkyScale, sunG = rawSunG * sunSkyScale, sunB = rawSunB * sunSkyScale;
        float sunDx = MathF.Cos(sunAngle), sunDy = MathF.Sin(sunAngle);

        float zenR = frame.G_SkyZenith.X, zenG = frame.G_SkyZenith.Y, zenB = frame.G_SkyZenith.Z;
        float betaR = MathF.Max(0.15f, frame.G_SkyZenith.W);
        float invBetaR = 1f / Math.Clamp(betaR, 0.25f, 2.5f);
        float horR = frame.G_SkyHorizon.X, horG = frame.G_SkyHorizon.Y, horB = frame.G_SkyHorizon.Z;
        float betaM = MathF.Max(0f, frame.G_SkyHorizon.W);
        float ambR = frame.G_SkyAmbientAniso.X, ambG = frame.G_SkyAmbientAniso.Y, ambB = frame.G_SkyAmbientAniso.Z;
        float anisoG = Math.Clamp(frame.G_SkyAmbientAniso.W, 0f, 0.92f);

        float avgR = horR + (zenR - horR) * 0.46f + ambR * 0.20f;
        float avgG = horG + (zenG - horG) * 0.46f + ambG * 0.20f;
        float avgB = horB + (zenB - horB) * 0.46f + ambB * 0.20f;
        float lumaSun = sunR * 0.2126f + sunG * 0.7152f + sunB * 0.0722f;
        float lumaSky = MathF.Max(1e-4f, avgR * 0.2126f + avgG * 0.7152f + avgB * 0.0722f);
        float domeNorm = Math.Clamp(lumaSun / lumaSky, 0f, 8f);
        // Let direct sunlight stand out over diffuse sky fill both during golden hour (lumaSun > 0.3)
        // and high-noon HDR sun (lumaSun up to 3.6+), and prevent blue zenith scatter from washing out
        // warm sunrise/sunset surface tinting while leaving moonlight/eclipse/storm ambient unchanged.
        float warmSun = Math.Clamp((sunR - sunB) / MathF.Max(0.25f, lumaSun + 0.15f), 0f, 1f);
        float warmT = SmoothStep(0.20f, 0.85f, warmSun);
        float sunActiveT = SmoothStep(0.28f, 0.70f, lumaSun);
        float brightSunT = SmoothStep(1.25f, 3.60f, lumaSun);
        float skyDomeWeight = MathF.Max(0.16f, 0.38f - 0.08f * sunActiveT - 0.06f * brightSunT - 0.14f * warmT);
        float dirSunWeight = 0.62f + 0.12f * sunActiveT + 0.12f * brightSunT + 0.18f * warmT * (1f - brightSunT);

        float gEff = Math.Clamp(anisoG * (0.42f + 0.28f * Math.Clamp(betaM, 0f, 1f)), 0f, 0.78f);
        float gEffSq = gEff * gEff;
        float gEffNum = 1f - gEffSq;
        float mieWeight = Math.Clamp(0.45f + 0.35f * betaM, 0f, 1f);
        float blushScale = MathF.Min(0.45f, Math.Clamp(betaM * 0.35f, 0f, 1f) * 0.28f + 0.25f * warmT);
        float skirtScale = Math.Clamp(betaM * 0.30f, 0f, 1f);
        float blushTargetR = horR + (rawSunR - horR) * 0.35f;
        float blushTargetG = horG + (rawSunG - horG) * 0.35f;
        float blushTargetB = horB + (rawSunB - horB) * 0.35f;

        const float dTheta = 2f * MathF.PI / SkyLutWidth;
        ushort[] cpu = _skyPhaseLutCpu;
        int row1Base = SkyLutWidth * 4;

        for (int x = 0; x < SkyLutWidth; x++)
        {
            float omega = (x + 0.5f) * dTheta;
            float dx = MathF.Cos(omega), dy = MathF.Sin(omega);
            float cosT = dx * sunDx + dy * sunDy;
            float ambientDomeUnit = 0.35f + 0.65f * SmoothStep(-0.75f, 0.25f, dy);
            float ambientDomePhase = ambientDomeUnit * 0.38f;
            float elevFactor = SmoothStep(-0.55f, 0.05f, dy);

            float skyR, skyG, skyB, dirR, dirG, dirB;
            if (!skyPhaseActive)
            {
                float skyDomePhase = elevFactor * (1f + cosT) * 0.5f;
                float directSunPhase = skyDomePhase * 0.62f;
                skyR = sunR * ambientDomePhase; skyG = sunG * ambientDomePhase; skyB = sunB * ambientDomePhase;
                dirR = sunR * directSunPhase;   dirG = sunG * directSunPhase;   dirB = sunB * directSunPhase;
            }
            else
            {
                float elev = Math.Clamp(dy, 0f, 1f);
                float rayleighGrad = MathF.Pow(elev, invBetaR);
                float dR = horR + (zenR - horR) * rayleighGrad;
                float dG = horG + (zenG - horG) * rayleighGrad;
                float dB = horB + (zenB - horB) * rayleighGrad;
                float downT = Math.Clamp(-dy, 0f, 1f) * 0.45f;
                dR += (ambR * 2.4f - dR) * downT;
                dG += (ambG * 2.4f - dG) * downT;
                dB += (ambB * 2.4f - dB) * downT;
                float mieBlush = Math.Clamp(cosT, 0f, 1f) * blushScale;
                dR += (blushTargetR - dR) * mieBlush;
                dG += (blushTargetG - dG) * mieBlush;
                dB += (blushTargetB - dB) * mieBlush;
                float domR = dR * domeNorm, domG = dG * domeNorm, domB = dB * domeNorm;

                float denom = MathF.Max(0.03f, 1f + gEffSq - 2f * gEff * cosT);
                float hg2d = gEffNum / denom;
                float rayleighPhase = (1f + 0.35f * cosT * cosT) * 0.8510638f;
                float phase2d = rayleighPhase + (hg2d - rayleighPhase) * mieWeight;
                float skyDomePhase = elevFactor * ((1f + cosT) + (phase2d - (1f + cosT)) * 0.65f) * 0.5f;
                float directSunPhase = skyDomePhase * dirSunWeight;

                float skirt = Math.Clamp((0.75f - cosT) * 0.8f, 0f, 1f) * skirtScale;
                float beamR = sunR + (domR - sunR) * skirt;
                float beamG = sunG + (domG - sunG) * skirt;
                float beamB = sunB + (domB - sunB) * skirt;

                float domeAmp = ambientDomeUnit * skyDomeWeight;
                skyR = domeAmp * domR; skyG = domeAmp * domG; skyB = domeAmp * domB;
                dirR = directSunPhase * beamR;  dirG = directSunPhase * beamG;  dirB = directSunPhase * beamB;
            }

            int o0 = x * 4;
            cpu[o0]     = BitConverter.HalfToUInt16Bits((Half)skyR);
            cpu[o0 + 1] = BitConverter.HalfToUInt16Bits((Half)skyG);
            cpu[o0 + 2] = BitConverter.HalfToUInt16Bits((Half)skyB);
            cpu[o0 + 3] = 0;

            int o1 = row1Base + o0;
            cpu[o1]     = BitConverter.HalfToUInt16Bits((Half)dirR);
            cpu[o1 + 1] = BitConverter.HalfToUInt16Bits((Half)dirG);
            cpu[o1 + 2] = BitConverter.HalfToUInt16Bits((Half)dirB);
            cpu[o1 + 3] = 0;
        }

        fixed (ushort* p = cpu)
            _ctx.UpdateSubresource(_skyPhaseLut.Tex, 0, null, (IntPtr)p,
                (uint)(SkyLutWidth * 8), (uint)(SkyLutWidth * 2 * 8));
    }
}
