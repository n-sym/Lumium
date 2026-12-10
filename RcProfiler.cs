using System;
using System.Diagnostics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Vortice.Direct3D11;

namespace RadianceCascadesTML;

public enum ProfileMetric : int
{
    // CPU Metrics
    Cpu_TotalFrame = 0,
    /// <summary>Time inside Main.DoUpdate, i.e. the half of the frame DoDraw does not cover.
    /// Without it every "frame budget" this mod printed was a DRAW budget only.</summary>
    Cpu_UpdateFrame,
    /// <summary>One call to the active light engine's ProcessArea - vanilla's per-frame light
    /// propagation, which albedo mode then throws away.</summary>
    Cpu_LightProcess,
    /// <summary>Of that, the minimap export: the part of the light field that is NOT
    /// discarded, so it bounds how much of ProcessArea could ever be removed.</summary>
    Cpu_LightMinimap,
    Cpu_ManagedRtTotal,
    Cpu_RtTile,
    Cpu_RtTile2,
    Cpu_RtWall,
    Cpu_RtWater,
    Cpu_RtBackground,
    Cpu_DynLights,
    Cpu_GbufferRaster,
    Cpu_GbufferMerge,
    Cpu_GiCompute,
    Cpu_RelightComposite,
    Cpu_ScreenBlit,

    // --- P0: the world-RT block, split into "ours" and "vanilla's" -------------
    // The per-pass metrics above describe ONE managed pass, which is only useful while
    // the pass runs every frame. These four describe a FRAME, so they are comparable to
    // a frame budget and to Cpu_TotalFrame:
    //   Cpu_RtFrameTotal   = everything Main.DoDraw spent inside the world-RT block
    //                        (managed passes + the pass-through background)
    //   Cpu_RtFrameCapture =   of which OUR vertex collection (TileVertexCapture)
    //   Cpu_RtFrameUpload  =   of which OUR vertex upload + raster submission (LayerGbuffer)
    //   Cpu_RtFrameVanilla =   of which vanilla's own drawing (derived: total - the two)
    Cpu_RtFrameTotal,
    Cpu_RtFrameCapture,
    Cpu_RtFrameUpload,
    Cpu_RtFrameVanilla,
    /// <summary>ALL vertex collection in the frame, including the Dynamic/Entity passes that run
    /// outside the world-layer hooks. <see cref="Cpu_RtFrameCapture"/> stays gated on
    /// InManagedPass || InWorldLayerHook so that vanilla = total - capture - upload keeps
    /// balancing; this one is the honest "how much does capture cost per frame" number.</summary>
    Cpu_RtFrameCaptureAll,

    // GPU Metrics
    Gpu_TotalFrame,
    Gpu_GbufferRaster,
    Gpu_GbufferMerge,
    Gpu_JfaSdf,
    Gpu_RcCascades,
    Gpu_BlockLight,
    Gpu_ScatterMip,
    Gpu_RelightComposite,

    Count
}

public enum GpuTimestampPoint : int
{
    FrameBegin = 0,
    GbufferMergeEnd,
    DynLightRasterEnd,
    JfaSdfEnd,
    RcCascadesBegin,
    RcCascadesEnd,
    ScatterMipEnd,
    BlockLightEnd,
    RelightCompositeEnd,
    FrameEnd,

    Count
}

/// <summary>
/// High-precision, zero-allocation profiler tracking both CPU thread execution
/// and GPU physical pipeline execution via D3D11 asynchronous timestamp queries.
/// </summary>
public static class RcProfiler
{
    /// <summary>Maximum individually timed RC cascade levels (covers CascadeCount up to 12).</summary>
    public const int MaxRcLevels = 12;

    private static readonly long[] _cpuStart = new long[(int)ProfileMetric.Count];
    private static readonly float[] _lastMs = new float[(int)ProfileMetric.Count];
    private static readonly float[] _smoothMs = new float[(int)ProfileMetric.Count];
    private static readonly float[] _maxMs = new float[(int)ProfileMetric.Count];
    private static readonly float[] _rcLevelLastMs = new float[MaxRcLevels];
    private static readonly float[] _rcLevelSmoothMs = new float[MaxRcLevels];
    private static readonly float[] _rcLevelMaxMs = new float[MaxRcLevels];
    private static int _lastRcTopCascade = -1;
    private static int _spikeDecayCounter;

    public static bool ShowMiniHud { get; set; } = false;

    /// <summary>Set every frame by the frame hook: true only while a surface that can
    /// actually display the numbers is up (profile panel or mini HUD). The GPU side issues
    /// 1 disjoint + timestamp queries and polls them with DoNotFlush every frame - real
    /// CPU spent on numbers nobody is reading, so GpuBeginFrame skips it while false unless
    /// a temporary calibration window is active.</summary>
    public static bool MetricsVisible;
    private static int _calibrationFrames;
    /// <summary>Per-cascade bitmask of the levels the profiler has actually seen during the
    /// current calibration window. Amortized schedules run only part of the hierarchy per
    /// frame, so "every level ran in ONE frame" can never be true in Even/Odd/K-frame mode;
    /// the mask accumulates coverage across frames instead.</summary>
    private static uint _calibrationSeenMask;
    /// <summary>Top cascade of the previous readback: a resize/solver change restarts the mask.</summary>
    private static int _calibrationTopCascade = -1;
    /// <summary>Hard safety cap on how many calibration frames may pass before the window is
    /// abandoned. Without it a schedule that never completes every level would keep the D3D11
    /// timestamp/disjoint queries alive forever (even with the metrics HUD closed).</summary>
    private static int _calibrationMaxFrames;

    /// <summary>Requests a short GPU timestamp sampling window (e.g. after resize/preset switch)
    /// so adaptive cascade splitting can read true per-level GPU ms without permanent profiler overhead.</summary>
    public static void RequestCalibration(int frames = 12)
    {
        if (frames > _calibrationFrames) _calibrationFrames = frames;
        if (frames * 8 > _calibrationMaxFrames) _calibrationMaxFrames = frames * 8;
        _calibrationSeenMask = 0u;
    }

    /// <summary>True while a temporary calibration window is open (diagnostics only).</summary>
    public static bool IsCalibrating => _calibrationFrames > 0;

    private static bool GpuTimingActive => MetricsVisible || _calibrationFrames > 0;

    // GPU Timestamp Query Ring (8-slot FIFO ring so multi-frame GPU queues at >16.6ms never overwrite in-flight queries)
    private const int QueryRingSize = 8;

    private sealed class GpuQueryFrame
    {
        public ID3D11Query DisjointQuery;
        public ID3D11Query[] Timestamps = new ID3D11Query[(int)GpuTimestampPoint.Count];
        public bool[] PointRecorded = new bool[(int)GpuTimestampPoint.Count];
        // Per-cascade end timestamps for c = 0..MaxRcLevels-1 (RcCascadesEnd is recorded explicitly via GpuRcEnd).
        public ID3D11Query[] RcLevelTimestamps = new ID3D11Query[MaxRcLevels];
        public bool[] RcLevelRecorded = new bool[MaxRcLevels];
        public int RcTopCascade = -1;
        public bool IsPending;

        public void Reset()
        {
            Array.Clear(PointRecorded, 0, PointRecorded.Length);
            Array.Clear(RcLevelRecorded, 0, RcLevelRecorded.Length);
            RcTopCascade = -1;
            IsPending = false;
        }
    }

    private static ID3D11Device _gpuDevice;
    private static ID3D11DeviceContext _gpuCtx;
    private static GpuQueryFrame[] _queryFrames;
    private static readonly ulong[] _tsScratch = new ulong[(int)GpuTimestampPoint.Count];
    private static readonly ulong[] _rcTsScratch = new ulong[MaxRcLevels];
    private static int _writeSlot = 0;
    private static int _readSlot = 0;
    private static int _pendingCount = 0;
    private static bool _gpuProfilingSupported = false;
    private static bool _gpuFrameOpen = false;

    public static void InitGpu(ID3D11Device device, ID3D11DeviceContext ctx)
    {
        _gpuDevice = device;
        _gpuCtx = ctx;
        if (device == null || ctx == null) return;

        try
        {
            _queryFrames = new GpuQueryFrame[QueryRingSize];
            for (int f = 0; f < QueryRingSize; f++)
            {
                var qf = new GpuQueryFrame();
                qf.DisjointQuery = device.CreateQuery(new QueryDescription(QueryType.TimestampDisjoint));
                for (int t = 0; t < (int)GpuTimestampPoint.Count; t++)
                {
                    qf.Timestamps[t] = device.CreateQuery(new QueryDescription(QueryType.Timestamp));
                }
                for (int c = 0; c < MaxRcLevels; c++)
                {
                    qf.RcLevelTimestamps[c] = device.CreateQuery(new QueryDescription(QueryType.Timestamp));
                }
                _queryFrames[f] = qf;
            }
            _writeSlot = 0;
            _readSlot = 0;
            _pendingCount = 0;
            _gpuProfilingSupported = true;
            Logx.Info($"[rc] GPU timestamp profiling queries initialized successfully ({QueryRingSize}-slot FIFO ring).");
        }
        catch (Exception ex)
        {
            _gpuProfilingSupported = false;
            DisposeGpu();   // queries created before the failure must not leak
            Logx.Warn($"[rc] GPU profiling query initialization failed: {ex.Message}");
        }
    }

    public static void DisposeGpu()
    {
        if (_queryFrames != null)
        {
            for (int f = 0; f < _queryFrames.Length; f++)
            {
                _queryFrames[f]?.DisjointQuery?.Dispose();
                if (_queryFrames[f]?.Timestamps != null)
                {
                    foreach (var q in _queryFrames[f].Timestamps)
                        q?.Dispose();
                }
                if (_queryFrames[f]?.RcLevelTimestamps != null)
                {
                    foreach (var q in _queryFrames[f].RcLevelTimestamps)
                        q?.Dispose();
                }
            }
            _queryFrames = null;
        }
        _gpuProfilingSupported = false;
        _gpuFrameOpen = false;
        _writeSlot = 0;
        _readSlot = 0;
        _pendingCount = 0;
        _lastRcTopCascade = -1;
        Array.Clear(_rcLevelLastMs, 0, MaxRcLevels);
        Array.Clear(_rcLevelSmoothMs, 0, MaxRcLevels);
        Array.Clear(_rcLevelMaxMs, 0, MaxRcLevels);
        _gpuDevice = null;
        _gpuCtx = null;
        _calibrationFrames = 0;
        _calibrationMaxFrames = 0;
        _calibrationSeenMask = 0u;
        _calibrationTopCascade = -1;
    }

    // --- P0: frame-scoped accumulators ---------------------------------------
    // Raw Stopwatch ticks, added from the three places that actually spend the time and
    // folded into the frame metrics once per frame (RtFrameFlush). Ticks instead of ms so
    // the hot paths (one call per SpriteBatch flush, one per LayerGbuffer.RenderLayer) pay
    // two Stopwatch.GetTimestamp() and one add.
    private static long _rtTotalTicks, _rtCaptureTicks, _rtCaptureAllTicks, _rtUploadTicks;

    /// <summary>Managed world passes executed in the current frame (0 or 1 today).</summary>
    public static int RtPassesThisFrame { get; private set; }

    public static long Stamp() => Stopwatch.GetTimestamp();

    public static float SinceMs(long since)
        => (float)((Stopwatch.GetTimestamp() - since) * 1000.0 / Stopwatch.Frequency);

    internal static void AddRtFrameTicks(long ticks) => _rtTotalTicks += ticks;
    internal static void AddRtPass() => RtPassesThisFrame++;

    /// <summary>One whole Main.DoUpdate, recorded as a metric so the draw half and the update
    /// half of the frame can finally be compared in the same log line.</summary>
    internal static void RecordUpdateTicks(long ticks)
    {
        float ms = (float)(ticks * 1000.0 / Stopwatch.Frequency);
        RecordValue(ProfileMetric.Cpu_UpdateFrame, ms);
        if (!Main.gameMenu && !Main.gamePaused)
            _cpuUpdateSeries.Push(ms);
    }

    internal static void RecordLightProcessTicks(long ticks)
        => RecordValue(ProfileMetric.Cpu_LightProcess, (float)(ticks * 1000.0 / Stopwatch.Frequency));

    internal static void RecordLightMinimapTicks(long ticks)
        => RecordValue(ProfileMetric.Cpu_LightMinimap, (float)(ticks * 1000.0 / Stopwatch.Frequency));

    /// <summary>Vertex collection time. <see cref="ProfileMetric.Cpu_RtFrameCapture"/> is counted
    /// while a world layer is actually being rendered - a managed pass OR a pass-through of one of
    /// the four layer hooks - so it is always a SUBSET of Cpu_RtFrameTotal: the per-frame dynamic
    /// layer capture (PostDrawTiles, ~240 sprites) happens outside the block and would otherwise
    /// make "vanilla" underflow to zero. <paramref name="ticks"/> is ALWAYS added to
    /// Cpu_RtFrameCaptureAll, which is the ungated total across every layer.</summary>
    internal static void AddCaptureTicks(long ticks)
    {
        _rtCaptureAllTicks += ticks;
        if (ManagedRtDispatcher.InManagedPass || ManagedRtDispatcher.InWorldLayerHook)
            _rtCaptureTicks += ticks;
    }

    /// <summary>Vertex upload + raster submission of one world layer. Inside a managed pass
    /// this already sits in the ExecuteManagedPass stamp, so it only joins the frame total on
    /// the pass-through path, where it happens outside every stamp of ours.</summary>
    internal static void AddUploadTicks(long ticks)
    {
        _rtUploadTicks += ticks;
        if (!ManagedRtDispatcher.InManagedPass) _rtTotalTicks += ticks;
    }

    /// <summary>Time one pass-through call to a world layer's vanilla renderer, so that
    /// Cpu_RtFrameTotal means the same thing in every mode instead of only covering the
    /// background (which is all Vanilla mode used to report). Skipped inside a managed pass,
    /// where ExecuteManagedPass already wraps the very same calls.</summary>
    internal static void AddPassThroughTicks(long ticks)
    {
        if (ManagedRtDispatcher.InManagedPass) return;
        _rtTotalTicks += ticks;
    }

    public static void RtFrameReset()
    {
        _rtTotalTicks = _rtCaptureTicks = _rtCaptureAllTicks = _rtUploadTicks = 0;
        RtPassesThisFrame = 0;
    }

    /// <summary>Fold this frame's RT-block accumulators into the smooth/max ring.</summary>
    public static void RtFrameFlush()
    {
        double toMs = 1000.0 / Stopwatch.Frequency;
        float total = (float)(_rtTotalTicks * toMs);
        float cap = (float)(_rtCaptureTicks * toMs);
        float capAll = (float)(_rtCaptureAllTicks * toMs);
        float up = (float)(_rtUploadTicks * toMs);
        RecordValue(ProfileMetric.Cpu_RtFrameTotal, total);
        RecordValue(ProfileMetric.Cpu_RtFrameCapture, cap);
        RecordValue(ProfileMetric.Cpu_RtFrameCaptureAll, capAll);
        RecordValue(ProfileMetric.Cpu_RtFrameUpload, up);
        RecordValue(ProfileMetric.Cpu_RtFrameVanilla, Math.Max(0f, total - cap - up));
        _rtTotalTicks = _rtCaptureTicks = _rtCaptureAllTicks = _rtUploadTicks = 0;
    }

    // --- CPU Scopes ---
    public static void BeginCpu(ProfileMetric metric)
    {
        _cpuStart[(int)metric] = Stopwatch.GetTimestamp();
    }

    public static void EndCpu(ProfileMetric metric)
    {
        long now = Stopwatch.GetTimestamp();
        long diff = now - _cpuStart[(int)metric];
        float ms = (float)(diff * 1000.0 / Stopwatch.Frequency);
        RecordValue(metric, ms);
    }

    public readonly struct Scope : IDisposable
    {
        private readonly ProfileMetric _metric;
        public Scope(ProfileMetric metric)
        {
            _metric = metric;
            BeginCpu(metric);
        }
        public void Dispose() => EndCpu(_metric);
    }

    public static Scope Measure(ProfileMetric metric) => new(metric);

    // --- GPU Scopes ---
    //
    // D3D11 note: ID3D11DeviceContext::GetData with flags == 0 SUBMITS AND FLUSHES the command
    // buffer before it checks the query state. This readback loop issues one GetData for the
    // disjoint query plus one per recorded timestamp point - up to ten per frame - so with
    // AsyncGetDataFlags.None it was forcing up to ten command-buffer flushes every frame, purely
    // to display a number. DoNotFlush makes it a pure poll: when the GPU is behind, GetData
    // simply reports "not ready" and the previous smoothed value stays.
    private const AsyncGetDataFlags PollFlags = AsyncGetDataFlags.DoNotFlush;

    public static void GpuBeginFrame()
    {
        if (_gpuFrameOpen) GpuEndFrame();
        // Hard safety cap: an amortized schedule may never present all levels in one frame,
        // so a calibration request must expire on its own instead of pinning GPU queries.
        if (_calibrationFrames > 0 && --_calibrationMaxFrames <= 0)
        {
            _calibrationFrames = 0;
            _calibrationSeenMask = 0u;
        }
        if (!GpuTimingActive && _pendingCount == 0) return;
        if (!_gpuProfilingSupported || _gpuCtx == null || _queryFrames == null) return;

        // 1. Drain completed frames from the FIFO ring in chronological order without stalling
        while (_pendingCount > 0)
        {
            var prev = _queryFrames[_readSlot];
            if (prev == null || !prev.IsPending)
            {
                prev?.Reset();
                _readSlot = (_readSlot + 1) % QueryRingSize;
                _pendingCount--;
                continue;
            }

            if (!_gpuCtx.GetData(prev.DisjointQuery, PollFlags, out QueryDataTimestampDisjoint disjointData))
                break;

            if (disjointData.Disjoint || disjointData.Frequency == 0)
            {
                prev.Reset();
                _readSlot = (_readSlot + 1) % QueryRingSize;
                _pendingCount--;
                continue;
            }

            ulong freq = disjointData.Frequency;
            Array.Clear(_tsScratch, 0, _tsScratch.Length);
            Array.Clear(_rcTsScratch, 0, _rcTsScratch.Length);
            bool allRecordedReady = true;

            for (int t = 0; t < (int)GpuTimestampPoint.Count; t++)
            {
                if (prev.PointRecorded[t])
                {
                    if (_gpuCtx.GetData(prev.Timestamps[t], PollFlags, out ulong tsVal))
                    {
                        _tsScratch[t] = tsVal;
                    }
                    else
                    {
                        allRecordedReady = false;
                        break;
                    }
                }
            }

            if (allRecordedReady && prev.RcTopCascade >= 0)
            {
                int top = Math.Min(prev.RcTopCascade, MaxRcLevels - 1);
                for (int c = 0; c <= top; c++)
                {
                    if (prev.RcLevelRecorded[c])
                    {
                        if (_gpuCtx.GetData(prev.RcLevelTimestamps[c], PollFlags, out ulong tsVal))
                        {
                            _rcTsScratch[c] = tsVal;
                        }
                        else
                        {
                            allRecordedReady = false;
                            break;
                        }
                    }
                }
            }

            if (!allRecordedReady)
                break;

            float ToMs(GpuTimestampPoint start, GpuTimestampPoint end)
            {
                if (!prev.PointRecorded[(int)start] || !prev.PointRecorded[(int)end]) return 0f;
                if (_tsScratch[(int)end] < _tsScratch[(int)start]) return 0f;
                return (float)((_tsScratch[(int)end] - _tsScratch[(int)start]) * 1000.0 / freq);
            }

            // Total GPU
            float gpuTotalMs = ToMs(GpuTimestampPoint.FrameBegin, GpuTimestampPoint.FrameEnd);
            RecordValue(ProfileMetric.Gpu_TotalFrame, gpuTotalMs);
            _gpuTotalSeries.Push(gpuTotalMs);

            // GBuffer Merge & Dynamic Lights Raster (support both Graphics-before-Merge and legacy order)
            bool rasterBeforeMerge = prev.PointRecorded[(int)GpuTimestampPoint.DynLightRasterEnd]
                && prev.PointRecorded[(int)GpuTimestampPoint.GbufferMergeEnd]
                && _tsScratch[(int)GpuTimestampPoint.DynLightRasterEnd] <= _tsScratch[(int)GpuTimestampPoint.GbufferMergeEnd];
            if (rasterBeforeMerge)
            {
                RecordValue(ProfileMetric.Gpu_GbufferRaster, ToMs(GpuTimestampPoint.FrameBegin, GpuTimestampPoint.DynLightRasterEnd));
                RecordValue(ProfileMetric.Gpu_GbufferMerge, ToMs(GpuTimestampPoint.DynLightRasterEnd, GpuTimestampPoint.GbufferMergeEnd));
            }
            else
            {
                RecordValue(ProfileMetric.Gpu_GbufferMerge, ToMs(GpuTimestampPoint.FrameBegin, GpuTimestampPoint.GbufferMergeEnd));
                RecordValue(ProfileMetric.Gpu_GbufferRaster, ToMs(GpuTimestampPoint.GbufferMergeEnd, GpuTimestampPoint.DynLightRasterEnd));
            }

            // JFA + SDF
            var jfaStart = (!rasterBeforeMerge && prev.PointRecorded[(int)GpuTimestampPoint.DynLightRasterEnd])
                ? GpuTimestampPoint.DynLightRasterEnd
                : GpuTimestampPoint.GbufferMergeEnd;
            RecordValue(ProfileMetric.Gpu_JfaSdf, ToMs(jfaStart, GpuTimestampPoint.JfaSdfEnd));

            // RC Cascades (whole chain + per-level telescoping breakdown over executed levels)
            var rcStart = prev.PointRecorded[(int)GpuTimestampPoint.RcCascadesBegin]
                ? GpuTimestampPoint.RcCascadesBegin
                : GpuTimestampPoint.JfaSdfEnd;
            float gpuRcMs = ToMs(rcStart, GpuTimestampPoint.RcCascadesEnd);
            RecordValue(ProfileMetric.Gpu_RcCascades, gpuRcMs);
            _gpuRcSeries.Push(gpuRcMs);
            if (prev.RcTopCascade >= 0
                && prev.PointRecorded[(int)rcStart]
                && prev.PointRecorded[(int)GpuTimestampPoint.RcCascadesEnd])
            {
                int top = Math.Min(prev.RcTopCascade, MaxRcLevels - 1);
                ulong prevTs = _tsScratch[(int)rcStart];
                if (top != _calibrationTopCascade)
                {
                    _calibrationSeenMask = 0u;
                    _calibrationTopCascade = top;
                }
                for (int c = top; c >= 0; c--)
                {
                    if (!prev.RcLevelRecorded[c])
                    {
                        _rcLevelLastMs[c] = 0f;
                        continue;
                    }
                    if (c < 32) _calibrationSeenMask |= 1u << c;
                    ulong endTs = _rcTsScratch[c];
                    float lvlMs = endTs >= prevTs ? (float)((endTs - prevTs) * 1000.0 / freq) : 0f;
                    RecordRcLevel(c, lvlMs);
                    prevTs = endTs;
                }
                for (int c = top + 1; c < MaxRcLevels; c++)
                {
                    _rcLevelLastMs[c] = 0f;
                    _rcLevelSmoothMs[c] = 0f;
                    _rcLevelMaxMs[c] = 0f;
                }
                _lastRcTopCascade = top;
                // Amortized schedules execute only a contiguous bucket per frame, so coverage
                // accumulates across frames. The descending readback still produces exact
                // per-level deltas because bucketHi >= bucketLo > nearCount-1 >= 0 and the
                // recorded levels are read in GPU execution order.
                uint fullMask = top >= 31 ? uint.MaxValue : ((1u << (top + 1)) - 1u);
                if (_calibrationFrames > 0 && (_calibrationSeenMask & fullMask) == fullMask)
                {
                    _calibrationSeenMask = 0u;
                    _calibrationFrames--;
                }
            }
            else if (!prev.PointRecorded[(int)GpuTimestampPoint.RcCascadesEnd])
            {
                Array.Clear(_rcLevelLastMs, 0, MaxRcLevels);
                Array.Clear(_rcLevelSmoothMs, 0, MaxRcLevels);
                Array.Clear(_rcLevelMaxMs, 0, MaxRcLevels);
                _lastRcTopCascade = -1;
            }

            // Scatter Mips
            RecordValue(ProfileMetric.Gpu_ScatterMip, ToMs(GpuTimestampPoint.RcCascadesEnd, GpuTimestampPoint.ScatterMipEnd));

            // BlockLight
            var blStart = prev.PointRecorded[(int)GpuTimestampPoint.ScatterMipEnd]
                ? GpuTimestampPoint.ScatterMipEnd
                : GpuTimestampPoint.RcCascadesEnd;
            RecordValue(ProfileMetric.Gpu_BlockLight, ToMs(blStart, GpuTimestampPoint.BlockLightEnd));

            // Relight Composite
            var relightStart = prev.PointRecorded[(int)GpuTimestampPoint.BlockLightEnd]
                ? GpuTimestampPoint.BlockLightEnd
                : prev.PointRecorded[(int)GpuTimestampPoint.ScatterMipEnd]
                    ? GpuTimestampPoint.ScatterMipEnd
                    : prev.PointRecorded[(int)GpuTimestampPoint.RcCascadesEnd]
                        ? GpuTimestampPoint.RcCascadesEnd
                        : prev.PointRecorded[(int)GpuTimestampPoint.JfaSdfEnd]
                            ? GpuTimestampPoint.JfaSdfEnd
                            : prev.PointRecorded[(int)GpuTimestampPoint.GbufferMergeEnd]
                                ? GpuTimestampPoint.GbufferMergeEnd
                                : GpuTimestampPoint.FrameBegin;
            RecordValue(ProfileMetric.Gpu_RelightComposite, ToMs(relightStart, GpuTimestampPoint.RelightCompositeEnd));

            prev.Reset();
            _readSlot = (_readSlot + 1) % QueryRingSize;
            _pendingCount--;
        }

        // 2. Begin current frame query if active and a free slot is available (never overwrite uncollected GPU queries)
        if (!GpuTimingActive || _pendingCount >= QueryRingSize)
            return;

        var cur = _queryFrames[_writeSlot];
        if (cur != null)
        {
            cur.Reset();
            _gpuCtx.Begin(cur.DisjointQuery);
            _gpuCtx.End(cur.Timestamps[(int)GpuTimestampPoint.FrameBegin]);
            cur.PointRecorded[(int)GpuTimestampPoint.FrameBegin] = true;
            cur.IsPending = true;
            _gpuFrameOpen = true;
        }
    }

    public static void GpuTimestamp(GpuTimestampPoint point)
    {
        if (!_gpuProfilingSupported || _gpuCtx == null || _queryFrames == null || !_gpuFrameOpen) return;
        var cur = _queryFrames[_writeSlot];
        if (cur != null && cur.IsPending)
        {
            _gpuCtx.End(cur.Timestamps[(int)point]);
            cur.PointRecorded[(int)point] = true;
        }
    }

    /// <summary>Marks the start of the RC cascade dispatch loop and records topCascade for per-level timing.</summary>
    public static void GpuRcBegin(int topCascade)
    {
        if (!_gpuProfilingSupported || _gpuCtx == null || _queryFrames == null || !_gpuFrameOpen) return;
        var cur = _queryFrames[_writeSlot];
        if (cur != null && cur.IsPending)
        {
            cur.RcTopCascade = Math.Clamp(topCascade, 0, MaxRcLevels - 1);
            _gpuCtx.End(cur.Timestamps[(int)GpuTimestampPoint.RcCascadesBegin]);
            cur.PointRecorded[(int)GpuTimestampPoint.RcCascadesBegin] = true;
        }
    }

    /// <summary>Marks the end of cascade level <paramref name="cascadeId"/>.</summary>
    public static void GpuRcLevelEnd(int cascadeId)
    {
        if (!_gpuProfilingSupported || _gpuCtx == null || _queryFrames == null || !_gpuFrameOpen) return;
        var cur = _queryFrames[_writeSlot];
        if (cur == null || !cur.IsPending) return;
        if ((uint)cascadeId < (uint)MaxRcLevels)
        {
            _gpuCtx.End(cur.RcLevelTimestamps[cascadeId]);
            cur.RcLevelRecorded[cascadeId] = true;
        }
    }

    /// <summary>Marks the end of the RC cascade dispatch loop regardless of which levels ran this frame.</summary>
    public static void GpuRcEnd()
    {
        GpuTimestamp(GpuTimestampPoint.RcCascadesEnd);
    }

    public static void GpuEndFrame()
    {
        if (!_gpuProfilingSupported || _gpuCtx == null || _queryFrames == null || !_gpuFrameOpen) return;
        _gpuFrameOpen = false;
        var cur = _queryFrames[_writeSlot];
        if (cur != null && cur.IsPending)
        {
            _gpuCtx.End(cur.Timestamps[(int)GpuTimestampPoint.FrameEnd]);
            _gpuCtx.End(cur.DisjointQuery);
            cur.PointRecorded[(int)GpuTimestampPoint.FrameEnd] = true;
            _writeSlot = (_writeSlot + 1) % QueryRingSize;
            _pendingCount++;
        }
    }

    // --- Aggregation & Smoothing ---
    private static void RecordValue(ProfileMetric metric, float ms)
    {
        int idx = (int)metric;
        if (idx < 0 || idx >= (int)ProfileMetric.Count) return;

        _lastMs[idx] = ms;
        if (_smoothMs[idx] <= 0.0001f)
            _smoothMs[idx] = ms;
        else
            _smoothMs[idx] = _smoothMs[idx] * 0.92f + ms * 0.08f;

        if (ms > _maxMs[idx])
            _maxMs[idx] = ms;
    }

    private static void RecordRcLevel(int cascadeId, float ms)
    {
        _rcLevelLastMs[cascadeId] = ms;
        if (_rcLevelSmoothMs[cascadeId] <= 0.0001f)
            _rcLevelSmoothMs[cascadeId] = ms;
        else
            _rcLevelSmoothMs[cascadeId] = _rcLevelSmoothMs[cascadeId] * 0.92f + ms * 0.08f;

        if (ms > _rcLevelMaxMs[cascadeId])
            _rcLevelMaxMs[cascadeId] = ms;
    }

    public static void TickFrameSpikes()
    {
        _spikeDecayCounter++;
        if (_spikeDecayCounter >= 60) // Decay peak spikes once every 60 frames (~1 sec)
        {
            _spikeDecayCounter = 0;
            for (int i = 0; i < (int)ProfileMetric.Count; i++)
            {
                _maxMs[i] = Math.Max(_smoothMs[i], _maxMs[i] * 0.70f);
            }
            for (int c = 0; c < MaxRcLevels; c++)
            {
                _rcLevelMaxMs[c] = Math.Max(_rcLevelSmoothMs[c], _rcLevelMaxMs[c] * 0.70f);
            }
        }
    }

    public static int LastRcTopCascade => _lastRcTopCascade;
    public static float GetRcLevelLast(int cascadeId)
        => (uint)cascadeId < (uint)MaxRcLevels ? _rcLevelLastMs[cascadeId] : 0f;
    public static float GetRcLevelSmooth(int cascadeId)
        => (uint)cascadeId < (uint)MaxRcLevels ? _rcLevelSmoothMs[cascadeId] : 0f;
    public static float GetRcLevelMax(int cascadeId)
        => (uint)cascadeId < (uint)MaxRcLevels ? _rcLevelMaxMs[cascadeId] : 0f;

    /// <summary>Copies smoothed per-level GPU ms (up to <paramref name="count"/> levels) into <paramref name="dst"/>.
    /// Returns true if all requested levels have active measurements for the current cascade count.</summary>
    public static bool TryCopyRcLevelSmooth(Span<float> dst, int count)
    {
        if (_lastRcTopCascade < count - 1 || count <= 0 || dst.Length < count) return false;
        int n = Math.Min(count, MaxRcLevels);
        for (int c = 0; c < n; c++)
        {
            if (_rcLevelSmoothMs[c] <= 0.005f) return false;
            dst[c] = _rcLevelSmoothMs[c];
        }
        return count <= MaxRcLevels;
    }

    public static float GetSmooth(ProfileMetric metric) => _smoothMs[(int)metric];

    /// <summary>True when the timestamp queries were created AND GPU timing is actively being
    /// recorded (<see cref="MetricsVisible"/>), so the spans are real numbers rather than zeros.</summary>
    public static bool GpuReady => _gpuProfilingSupported && _gpuCtx != null && MetricsVisible;

    /// <summary>
    /// One line of GPU-side (physical pipeline) timings, in ms.
    ///
    /// These are D3D11 timestamp queries resolved through an 8-slot FIFO ring, so the numbers are
    /// what the GPU actually spent, not how long the CPU waited. They are the only way to tell
    /// which stage is fill/bandwidth bound - the CPU meters cannot: the whole G-buffer merge and
    /// the cascade chain are submitted from one thread and return immediately.
    ///
    /// Reading them: `frame` is the measured span (our GI block only, it starts inside RunFrame),
    /// and the stages are successive deltas of the nine timestamp points. `merge` is the one to
    /// watch: it dispatches at RENDER TARGET resolution (rtW*rtH / 64 thread groups,
    /// GiRenderer.Frame.cs:394) while the cascades consume a grid-resolution result.
    /// </summary>
    internal static string GpuSummary()
    {
        if (!GpuReady) return "gpu=[off]";
        string rcLvl = string.Empty;
        if (_lastRcTopCascade >= 0)
        {
            var sb = new System.Text.StringBuilder(64);
            sb.Append(" rcLvl=[");
            for (int c = 0; c <= _lastRcTopCascade; c++)
            {
                if (c > 0) sb.Append(' ');
                sb.Append('c').Append(c).Append('=').Append(_rcLevelSmoothMs[c].ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
            }
            sb.Append(']');
            rcLvl = sb.ToString();
        }
        return $"gpu=[frame={GetSmooth(ProfileMetric.Gpu_TotalFrame):F2}" +
               $" max={GetMax(ProfileMetric.Gpu_TotalFrame):F2}" +
               $" merge={GetSmooth(ProfileMetric.Gpu_GbufferMerge):F2}" +
               $" gbr={GetSmooth(ProfileMetric.Gpu_GbufferRaster):F2}" +
               $" jfa={GetSmooth(ProfileMetric.Gpu_JfaSdf):F2}" +
               $" rc={GetSmooth(ProfileMetric.Gpu_RcCascades):F2}{rcLvl}" +
               $" scat={GetSmooth(ProfileMetric.Gpu_ScatterMip):F2}" +
               $" blk={GetSmooth(ProfileMetric.Gpu_BlockLight):F2}" +
               $" relit={GetSmooth(ProfileMetric.Gpu_RelightComposite):F2}]";
    }
    public static float GetLast(ProfileMetric metric) => _lastMs[(int)metric];
    public static float GetMax(ProfileMetric metric) => _maxMs[(int)metric];

    // --- Rolling Percentile & Frame-Pacing Engine (zero-alloc hot path) ---
    public const int RollingWindowSize = 600; // ~10s at 60fps, ~5s at 120fps
    private const float MaxContinuousFrameMs = 500f; // gaps > 500ms (alt-tab/load/pause) break continuity

    public readonly struct FrameTimeStats
    {
        public readonly int Count;
        public readonly float LastMs;
        public readonly float AvgMs;
        public readonly float P50Ms;
        public readonly float P90Ms;
        public readonly float P95Ms;
        public readonly float P99Ms;
        public readonly float P999Ms;
        public readonly float MaxMs;
        public readonly float AvgFps;
        public readonly float Low10Fps;
        public readonly float Low1Fps;
        public readonly float Low01Fps;
        public readonly float StutterPct;
        public readonly float Over16Pct;
        public readonly float Over33Pct;

        public FrameTimeStats(int count, float lastMs, float avgMs,
            float p50, float p90, float p95, float p99, float p999, float maxMs,
            float avgFps, float low10Fps, float low1Fps, float low01Fps,
            float stutterPct, float over16Pct, float over33Pct)
        {
            Count = count;
            LastMs = lastMs;
            AvgMs = avgMs;
            P50Ms = p50;
            P90Ms = p90;
            P95Ms = p95;
            P99Ms = p99;
            P999Ms = p999;
            MaxMs = maxMs;
            AvgFps = avgFps;
            Low10Fps = low10Fps;
            Low1Fps = low1Fps;
            Low01Fps = low01Fps;
            StutterPct = stutterPct;
            Over16Pct = over16Pct;
            Over33Pct = over33Pct;
        }
    }

    public readonly struct MetricPercentiles
    {
        public readonly int Count;
        public readonly float Avg;
        public readonly float P50;
        public readonly float P90;
        public readonly float P95;
        public readonly float P99;
        public readonly float Max;

        public MetricPercentiles(int count, float avg, float p50, float p90, float p95, float p99, float max)
        {
            Count = count;
            Avg = avg;
            P50 = p50;
            P90 = p90;
            P95 = p95;
            P99 = p99;
            Max = max;
        }
    }

    private sealed class RollingSeries
    {
        public readonly float[] Ring = new float[RollingWindowSize];
        public int Head;
        public int Count;
        public bool Dirty;
        public MetricPercentiles Stats;

        public void Push(float value)
        {
            Ring[Head] = value;
            Head = (Head + 1) % RollingWindowSize;
            if (Count < RollingWindowSize) Count++;
            Dirty = true;
        }

        public void Clear()
        {
            Array.Clear(Ring, 0, Ring.Length);
            Head = 0;
            Count = 0;
            Dirty = false;
            Stats = default;
        }

        public void Recompute(float[] scratch)
        {
            if (!Dirty) return;
            Dirty = false;
            int n = Count;
            if (n <= 0) { Stats = default; return; }
            CopyChronological(scratch, n);
            Array.Sort(scratch, 0, n);
            double sum = 0.0;
            for (int i = 0; i < n; i++) sum += scratch[i];
            Stats = new MetricPercentiles(
                n,
                (float)(sum / n),
                PercentileSorted(scratch, n, 0.50f),
                PercentileSorted(scratch, n, 0.90f),
                PercentileSorted(scratch, n, 0.95f),
                PercentileSorted(scratch, n, 0.99f),
                scratch[n - 1]);
        }

        public void CopyChronological(float[] dst, int n)
        {
            int start = (Head - n + RollingWindowSize) % RollingWindowSize;
            int first = Math.Min(n, RollingWindowSize - start);
            Array.Copy(Ring, start, dst, 0, first);
            if (first < n)
                Array.Copy(Ring, 0, dst, first, n - first);
        }

        public float GetChronological(int indexFromOldest)
        {
            int start = (Head - Count + RollingWindowSize) % RollingWindowSize;
            return Ring[(start + indexFromOldest) % RollingWindowSize];
        }
    }

    private static readonly float[] _sortScratch = new float[RollingWindowSize];
    private static readonly RollingSeries _frameTimeSeries = new();
    private static readonly RollingSeries _cpuDrawSeries = new();
    private static readonly RollingSeries _cpuUpdateSeries = new();
    private static readonly RollingSeries _cpuRtSeries = new();
    private static readonly RollingSeries _gpuTotalSeries = new();
    private static readonly RollingSeries _gpuRcSeries = new();

    private static long _lastFrameStamp;
    private static long _lastStatsRecomputeStamp;
    private static float _lastFrameIntervalMs;
    private static FrameTimeStats _frameStats;
    private static float _graphScaleMs = 25f;

    public static FrameTimeStats FrameStats => _frameStats;
    public static float LastFrameIntervalMs => _lastFrameIntervalMs;
    public static MetricPercentiles GetCpuDrawStats() => _cpuDrawSeries.Stats;
    public static MetricPercentiles GetCpuUpdateStats() => _cpuUpdateSeries.Stats;
    public static MetricPercentiles GetCpuRtStats() => _cpuRtSeries.Stats;
    public static MetricPercentiles GetGpuTotalStats() => _gpuTotalSeries.Stats;
    public static MetricPercentiles GetGpuRcStats() => _gpuRcSeries.Stats;

    internal static float PercentileSorted(float[] sorted, int n, float q)
    {
        if (n <= 0) return 0f;
        int idx = (int)MathF.Ceiling(q * n) - 1;
        return sorted[Math.Clamp(idx, 0, n - 1)];
    }

    internal static float TailLowFpsSorted(float[] sorted, int n, float worstFraction)
    {
        if (n <= 0) return 0f;
        int k = Math.Max(1, (int)MathF.Ceiling(n * worstFraction));
        double sum = 0.0;
        for (int i = n - k; i < n; i++) sum += sorted[i];
        float meanMs = (float)(sum / k);
        return meanMs > 0.01f ? 1000f / meanMs : 0f;
    }

    /// <summary>Break wall-clock frame interval continuity after pause, alt-tab, menu, map, or world reload.</summary>
    public static void BreakContinuity()
    {
        _lastFrameStamp = 0L;
        _lastFrameIntervalMs = 0f;
    }

    /// <summary>Clear all rolling percentile windows and decayed peaks for clean A/B measurements.</summary>
    public static void ResetStats()
    {
        _lastFrameStamp = 0L;
        _lastStatsRecomputeStamp = 0L;
        _lastFrameIntervalMs = 0f;
        _frameStats = default;
        _graphScaleMs = 25f;
        _frameTimeSeries.Clear();
        _cpuDrawSeries.Clear();
        _cpuUpdateSeries.Clear();
        _cpuRtSeries.Clear();
        _gpuTotalSeries.Clear();
        _gpuRcSeries.Clear();
        Array.Clear(_maxMs, 0, _maxMs.Length);
        Array.Clear(_rcLevelMaxMs, 0, _rcLevelMaxMs.Length);
    }

    /// <summary>Record one completed rendered frame at the end of Main.DoDraw (after EndCpu(Cpu_TotalFrame)).</summary>
    public static void RecordFrameBoundary()
    {
        long now = Stopwatch.GetTimestamp();
        long prev = _lastFrameStamp;
        _lastFrameStamp = now;

        float dtMs = 0f;
        if (prev != 0L)
        {
            dtMs = (float)((now - prev) * 1000.0 / Stopwatch.Frequency);
            if (dtMs > 0.05f && dtMs < MaxContinuousFrameMs)
            {
                _lastFrameIntervalMs = dtMs;
                _frameTimeSeries.Push(dtMs);
                _cpuDrawSeries.Push(_lastMs[(int)ProfileMetric.Cpu_TotalFrame]);
                _cpuRtSeries.Push(_lastMs[(int)ProfileMetric.Cpu_RtFrameTotal]);
            }
            else
            {
                _lastFrameIntervalMs = 0f;
            }
        }

        // Recompute sorted percentiles at ~4 Hz (or immediately during initial 30-frame warmup).
        // Sorting 600 floats takes ~15 us, so 4 Hz adds <0.0001 ms/frame on average.
        long recomputeInterval = Stopwatch.Frequency / 4;
        if (_frameTimeSeries.Dirty && (_frameTimeSeries.Count <= 30 || now - _lastStatsRecomputeStamp >= recomputeInterval))
        {
            _lastStatsRecomputeStamp = now;
            RecomputeAllRollingStats();
        }
    }

    private static void RecomputeAllRollingStats()
    {
        if (_frameTimeSeries.Dirty)
        {
            _frameTimeSeries.Dirty = false;
            int n = _frameTimeSeries.Count;
            if (n > 0)
            {
                _frameTimeSeries.CopyChronological(_sortScratch, n);
                Array.Sort(_sortScratch, 0, n);

                double sum = 0.0;
                int over16 = 0, over33 = 0;
                for (int i = 0; i < n; i++)
                {
                    float v = _sortScratch[i];
                    sum += v;
                    if (v > 16.67f) over16++;
                    if (v > 33.33f) over33++;
                }

                float avgMs = (float)(sum / n);
                float p50 = PercentileSorted(_sortScratch, n, 0.50f);
                float p90 = PercentileSorted(_sortScratch, n, 0.90f);
                float p95 = PercentileSorted(_sortScratch, n, 0.95f);
                float p99 = PercentileSorted(_sortScratch, n, 0.99f);
                float p999 = PercentileSorted(_sortScratch, n, 0.999f);
                float maxMs = _sortScratch[n - 1];

                float stutterThresh = MathF.Max(p50 * 2f, p50 + 8f);
                int stutters = 0;
                for (int i = n - 1; i >= 0 && _sortScratch[i] > stutterThresh; i--)
                    stutters++;

                float avgFps = avgMs > 0.01f ? 1000f / avgMs : 0f;
                float low10 = TailLowFpsSorted(_sortScratch, n, 0.10f);
                float low1 = TailLowFpsSorted(_sortScratch, n, 0.01f);
                float low01 = TailLowFpsSorted(_sortScratch, n, 0.001f);

                _frameStats = new FrameTimeStats(
                    n, _lastFrameIntervalMs, avgMs,
                    p50, p90, p95, p99, p999, maxMs,
                    avgFps, low10, low1, low01,
                    100f * stutters / n,
                    100f * over16 / n,
                    100f * over33 / n);
            }
        }

        _cpuDrawSeries.Recompute(_sortScratch);
        _cpuUpdateSeries.Recompute(_sortScratch);
        _cpuRtSeries.Recompute(_sortScratch);
        _gpuTotalSeries.Recompute(_sortScratch);
        _gpuRcSeries.Recompute(_sortScratch);
    }

    internal static string FrameTimeSummary()
    {
        var fs = _frameStats;
        if (fs.Count == 0) return "fps=[n=0]";
        return string.Format(System.Globalization.CultureInfo.InvariantCulture,
            "fps=[avg={0:F1} 10%L={1:F1} 1%L={2:F1} 0.1%L={3:F1}] ft=[avg={4:F2} p50={5:F2} p90={6:F2} p99={7:F2} max={8:F2} stut={9:F1}% n={10}]",
            fs.AvgFps, fs.Low10Fps, fs.Low1Fps, fs.Low01Fps,
            fs.AvgMs, fs.P50Ms, fs.P90Ms, fs.P99Ms, fs.MaxMs, fs.StutterPct, fs.Count);
    }

    // --- On-Screen Mini-HUD ---
    public static void DrawMiniHud(SpriteBatch sb)
    {
        if (!ShowMiniHud || sb == null) return;

        var font = Terraria.GameContent.FontAssets.MouseText.Value;
        var pxTex = Terraria.GameContent.TextureAssets.MagicPixel.Value;
        if (font == null || pxTex == null) return;

        var fs = _frameStats;
        var drawSt = _cpuDrawSeries.Stats;
        var updSt = _cpuUpdateSeries.Stats;
        var rtSt = _cpuRtSeries.Stats;
        var gpuSt = _gpuTotalSeries.Stats;

        float cpuTotal = GetSmooth(ProfileMetric.Cpu_TotalFrame);
        float updTotal = GetSmooth(ProfileMetric.Cpu_UpdateFrame);
        float gpuTotal = GetSmooth(ProfileMetric.Gpu_TotalFrame);
        float rcGpu = GetSmooth(ProfileMetric.Gpu_RcCascades);
        float jfaGpu = GetSmooth(ProfileMetric.Gpu_JfaSdf);
        float blGpu = GetSmooth(ProfileMetric.Gpu_BlockLight);
        float relightGpu = GetSmooth(ProfileMetric.Gpu_RelightComposite);

        float frameRt = GetSmooth(ProfileMetric.Cpu_RtFrameTotal);
        float frameCap = GetSmooth(ProfileMetric.Cpu_RtFrameCapture);
        float frameUp = GetSmooth(ProfileMetric.Cpu_RtFrameUpload);
        float frameVan = GetSmooth(ProfileMetric.Cpu_RtFrameVanilla);

        string lineFps = fs.Count > 0
            ? $"[RC-GI Perf] FPS {fs.AvgFps:F1} | 10%L {fs.Low10Fps:F1} | 1%L {fs.Low1Fps:F1} | 0.1%L {fs.Low01Fps:F1}  (stut {fs.StutterPct:F1}%, n={fs.Count})"
            : "[RC-GI Perf] Collecting frame samples...";
        string lineFt = fs.Count > 0
            ? $"Frame: avg {fs.AvgMs:F2} | p50 {fs.P50Ms:F2} | p90 {fs.P90Ms:F2} | p99 {fs.P99Ms:F2} | max {fs.MaxMs:F1} ms"
            : "Frame: --";
        string lineCpu = $"CPU Draw {cpuTotal:F2} (p90 {drawSt.P90:F1} / p99 {drawSt.P99:F1}) | Upd {updTotal:F2} (p99 {updSt.P99:F1}) | RT {frameRt:F2} (p90 {rtSt.P90:F1} / p99 {rtSt.P99:F1}) ms";
        string lineRt = $"  RT/frame: van {frameVan:F2} + cap {frameCap:F2} + up {frameUp:F2} ms | passes/s {ManagedRtDispatcher.PassesLastSecond}, skip/s {ManagedRtDispatcher.SkippedLastSecond}";
        string lineGpu = GpuReady
            ? $"GPU GI {gpuTotal:F2} (p90 {gpuSt.P90:F1} / p99 {gpuSt.P99:F1}) ms | RC {rcGpu:F2}  JFA {jfaGpu:F2}  BL {blGpu:F2}  Relit {relightGpu:F2}"
            : "GPU GI: waiting for timestamp queries...";
        var exportKeys = LightingSystem.ExportDiagKeybind?.GetAssignedKeys();
        string exportHint = (exportKeys != null && exportKeys.Count > 0)
            ? $"[{exportKeys[0]}] Export"
            : "Export: bind key";
        string lineMode = $"Mode: {ManagedRtDispatcher.Mode} (ref={ManagedRtDispatcher.RefreshFrames}f q={ManagedRtDispatcher.AnchorQuantumPx}px) | Lights: {DynamicLightCapture.Count} | {exportHint}";

        const float scale = 0.78f;
        const int pad = 8;
        const int graphW = 300;
        const int graphH = 44;

        Vector2 sFps = font.MeasureString(lineFps) * scale;
        Vector2 sFt = font.MeasureString(lineFt) * scale;
        Vector2 sCpu = font.MeasureString(lineCpu) * scale;
        Vector2 sRt = font.MeasureString(lineRt) * scale;
        Vector2 sGpu = font.MeasureString(lineGpu) * scale;
        Vector2 sMode = font.MeasureString(lineMode) * scale;

        float maxTextW = MathF.Max(MathF.Max(sFps.X, sFt.X),
            MathF.Max(MathF.Max(sCpu.X, sRt.X), MathF.Max(sGpu.X, sMode.X)));
        float boxW = MathF.Max(graphW + 4, maxTextW) + pad * 2;
        float lineH = MathF.Max(15f, sFps.Y);
        float boxH = pad * 2 + lineH * 2 + 6 + graphH + 8 + lineH * 4 + 8;

        Vector2 pos = new Vector2(16, 75);
        var boxRect = new Rectangle((int)pos.X - pad, (int)pos.Y - pad, (int)boxW, (int)boxH);
        sb.Draw(pxTex, boxRect, new Color(12, 16, 24, 224));
        // Thin border
        var borderCol = new Color(64, 92, 138, 220);
        sb.Draw(pxTex, new Rectangle(boxRect.X, boxRect.Y, boxRect.Width, 1), borderCol);
        sb.Draw(pxTex, new Rectangle(boxRect.X, boxRect.Bottom - 1, boxRect.Width, 1), borderCol);
        sb.Draw(pxTex, new Rectangle(boxRect.X, boxRect.Y, 1, boxRect.Height), borderCol);
        sb.Draw(pxTex, new Rectangle(boxRect.Right - 1, boxRect.Y, 1, boxRect.Height), borderCol);

        Color fpsColor = fs.Count == 0 ? Color.White
            : fs.Low1Fps < 35f ? new Color(255, 105, 105)
            : fs.Low1Fps < 55f ? new Color(255, 220, 105)
            : new Color(130, 255, 155);
        Color rtColor = rtSt.P99 > 8f || frameRt > 6f ? new Color(255, 110, 110)
            : rtSt.P99 > 4f || frameRt > 3f ? new Color(255, 215, 105)
            : new Color(140, 245, 190);

        float y = pos.Y;
        Utils.DrawBorderString(sb, lineFps, new Vector2(pos.X, y), fpsColor, scale);
        y += lineH + 2;
        Utils.DrawBorderString(sb, lineFt, new Vector2(pos.X, y), new Color(225, 235, 250), scale);
        y += lineH + 4;

        // Frametime + RT-block sparkline graph (newest on right)
        int actualGraphW = Math.Max(graphW, (int)boxW - pad * 2);
        var gRect = new Rectangle((int)pos.X, (int)y, actualGraphW, graphH);
        DrawFrameTimeGraph(sb, font, pxTex, gRect);
        y += graphH + 6;

        Utils.DrawBorderString(sb, lineCpu, new Vector2(pos.X, y), new Color(210, 228, 252), scale);
        y += lineH + 1;
        Utils.DrawBorderString(sb, lineRt, new Vector2(pos.X, y), rtColor, scale);
        y += lineH + 1;
        Utils.DrawBorderString(sb, lineGpu, new Vector2(pos.X, y), new Color(185, 225, 255), scale);
        y += lineH + 1;
        Utils.DrawBorderString(sb, lineMode, new Vector2(pos.X, y), new Color(175, 195, 225), scale);
    }

    private static void DrawFrameTimeGraph(SpriteBatch sb, ReLogic.Graphics.DynamicSpriteFont font, Texture2D pxTex, Rectangle rect)
    {
        sb.Draw(pxTex, rect, new Color(8, 11, 18, 235));

        // Smoothly adapt ceiling so 60/120fps runs stay readable while big spikes still fit
        float targetScale = MathF.Max(22f, _frameStats.P99Ms * 1.35f);
        targetScale = Math.Clamp(targetScale, 22f, 66.7f);
        _graphScaleMs = _graphScaleMs * 0.92f + targetScale * 0.08f;
        float ceiling = _graphScaleMs;

        // Reference guide lines: 8.33ms (120fps), 16.67ms (60fps), 33.33ms (30fps)
        DrawGuideLine(sb, pxTex, rect, 8.33f, ceiling, new Color(60, 140, 120, 110));
        DrawGuideLine(sb, pxTex, rect, 16.67f, ceiling, new Color(210, 185, 70, 130));
        if (ceiling >= 36f)
            DrawGuideLine(sb, pxTex, rect, 33.33f, ceiling, new Color(220, 80, 80, 130));

        int nFt = _frameTimeSeries.Count;
        int nRt = _cpuRtSeries.Count;
        int show = Math.Min(rect.Width - 2, nFt);
        int xRight = rect.Right - 1;
        int yBot = rect.Bottom - 1;
        int innerH = rect.Height - 2;

        for (int i = 0; i < show; i++)
        {
            int idxFromOldest = nFt - 1 - i;
            float ft = _frameTimeSeries.GetChronological(idxFromOldest);
            int barH = Math.Clamp((int)MathF.Round(ft / ceiling * innerH), 1, innerH);
            Color col = ft > 25f ? new Color(255, 85, 85, 230)
                      : ft > 16.7f ? new Color(255, 195, 75, 225)
                      : ft > 10.0f ? new Color(145, 230, 120, 215)
                      : new Color(85, 225, 160, 210);
            int bx = xRight - 1 - i;
            sb.Draw(pxTex, new Rectangle(bx, yBot - barH, 1, barH), col);

            // Overlay this frame's RT-block time in cyan at the bottom of the bar to spot RT-induced spikes
            if (i < nRt)
            {
                float rt = _cpuRtSeries.GetChronological(nRt - 1 - i);
                if (rt > 0.35f)
                {
                    int rtH = Math.Clamp((int)MathF.Round(rt / ceiling * innerH), 1, barH);
                    sb.Draw(pxTex, new Rectangle(bx, yBot - rtH, 1, rtH), new Color(85, 210, 255, 220));
                }
            }
        }

        // Subtle frame + scale legend
        var frameCol = new Color(55, 75, 110, 200);
        sb.Draw(pxTex, new Rectangle(rect.X, rect.Y, rect.Width, 1), frameCol);
        sb.Draw(pxTex, new Rectangle(rect.X, rect.Bottom - 1, rect.Width, 1), frameCol);
        sb.Draw(pxTex, new Rectangle(rect.X, rect.Y, 1, rect.Height), frameCol);
        sb.Draw(pxTex, new Rectangle(rect.Right - 1, rect.Y, 1, rect.Height), frameCol);

        string label = $"0..{ceiling:F0}ms (cyan=RT)";
        Utils.DrawBorderString(sb, label, new Vector2(rect.X + 4, rect.Y + 1), new Color(165, 185, 215, 210), 0.56f);
    }

    private static void DrawGuideLine(SpriteBatch sb, Texture2D pxTex, Rectangle rect, float ms, float ceiling, Color color)
    {
        if (ms >= ceiling) return;
        int y = rect.Bottom - 1 - (int)MathF.Round(ms / ceiling * (rect.Height - 2));
        if (y > rect.Y && y < rect.Bottom - 1)
            sb.Draw(pxTex, new Rectangle(rect.X + 1, y, rect.Width - 2, 1), color);
    }
}
