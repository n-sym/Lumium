using System;

namespace RadianceCascadesTML.Gpu;

// ============================================================================
// GI viewport + cascade hierarchy — 1:1 with src/game/giConfig.ts
// ============================================================================
public sealed record GiViewportSpec
{
    public string RangeId = "auto";
    public float ScreenOverflow;
    public int TilesX, TilesY;
    public int PrecisionScale;             // 1,2,3,4,5,7,8 (px^2 per block)
    public int PixelsSquaredPerBlock;
    public int FboWidth, FboHeight;
    public float[] WorldRect = [0, 0, GiConfig.MaxWorldTilesW, GiConfig.MaxWorldTilesH]; // minX, minY, widthTiles, heightTiles
    public int[] JfaSteps = [];
}

public sealed record CascadeLevelRange
{
    public int CascadeId;
    public int EffShift;
    public float TMin, TMax, SegLen;
    public float Directions;
}

public sealed record CascadeHierarchySpec
{
    public int CascadeCount;
    public int MaxAtlasShift;
    public float BaseInterval;
    public float CascadeGrowth;
    public float TotalReachPx;
    public float MaxDirections;
    public CascadeLevelRange[] Levels = [];
}

public record GiFeatures
{
    public bool RcAirGi = true;
    public bool TemporalResolve = true;
    public bool BlockLight = true;
    public bool SssScatter = true;
    public bool Bloom = true;
    public bool SunSkyLight = true;
    public bool GodRays = true;
    public bool PbrSpecular = true;
    public bool AcrylicAbsorption = true;
    public bool BlockExtinction = true;
    public bool DiffuseBounce = true;
    /// <summary>Cascade merge fix mode (the `Cascade merge fix` row):
    /// 0 = Off, 1 = Bilinear 4x, 2 = Interlaced 1x, 3 = Nearest 1x, 4 = TileClamp 1x.</summary>
    public int MergeFixMode = 0;
    public bool BilinearFix => MergeFixMode > 0;
    /// <summary>
    /// A/B switch for the solid-interior integrator in RcCascade.hlsl (the `Opaque solid cutoff` row).
    ///
    /// solid texels are a MEDIUM here, not a wall, so a ray that enters one keeps losing
    /// energy as it travels - and the stepwise integrator spends 6 steps in stone, ~21 in
    /// water and up to the 35-step cap in thin/partial media to produce that number.
    ///
    /// true  (B): one Beer-Lambert exp() over the whole remaining interval, then stop.
    ///            Same total attenuation, O(1) instead of O(steps). Measured on the
    ///            ablation "cap the march at 2 steps": 3.97 -> 2.02 ms of the RC block.
    /// false (A): stepwise, the original behaviour, kept so the two can be compared live.
    /// </summary>
    public bool SolidAnalytic = true;
    /// <summary>
    /// How many taps the Z-slab sky window takes per unoccluded segment (RcCascade,
    /// G_RcSolid.y). 3 = the shipped 3-point quadrature (25% / 55% / 85%), which is what
    /// makes enclosed courtyards and wall holes read smoothly; 1 = a single tap at 55%
    /// (segments shorter than 1 GI px automatically clamp to 1 tap).
    ///
    /// Taps read from the GI-resolution R16_Float SkyWinTex (built in JfaLdsTailSdf),
    /// rather than the full-resolution merged G-buffer.
    /// </summary>
    public int SkyTaps = 3;
    /// <summary>
    /// Multiplier on the per-cascade march cap (RcCascade, G_RcSolid.w). 1.0 = the shipped
    /// curve `min(56, 10 + c*5)`; 0.5 halves it.
    ///
    /// This is the only knob that measured, and the numbers say why: the far cascades
    /// (effMaxSteps 30 and 35) run the cap to completion because their segment (up to 107
    /// GI px) is longer than `cap * step`, so they are ALREADY truncated - raising the step
    /// floor only makes the same 35 iterations cover more distance and changes nothing but
    /// the picture. Truncating them further is therefore cheap in the only currency that
    /// matters here (the loop count), which is exactly what the "cap = 2" ablation proved
    /// when it took the RC block from 3.97 to 2.02 ms.
    /// </summary>
    public float MarchCapScale = 1f;
    /// <summary>
    /// Characteristic Z-slab escape depth of the diffuse sky dome, in TILES (RcCascade,
    /// G_SkyEscape.x). The 2.5D sky window treats "can this ray see the sky" as a CDF
    /// W(t) = 1 - exp(-t / D), i.e. the sky share of a probe decays exponentially with the
    /// unoccluded air distance behind it, because the world is a slab of finite thickness.
    ///
    /// 2.8 is the shipped value. SMALLER D means W(t) climbs faster with distance, i.e. sky
    /// light penetrates NARROW courtyards further in from the opening (tighter, brighter corner
    /// AO); LARGER D means only wide openings light up, and the gradient is softer. It is not a
    /// brightness dial - the telescope keeps the per-ray total at 1.0, so D only decides where
    /// along the ray that sky arrives. Measured 2.8 -> 8.0 (with D_sun 12 -> 30): lit pixel share
    /// 81.0% -> 90.6%, mean frame luma -4.9%, on the same build and scene.
    /// </summary>
    public float SkyEscapeDepth = 2.8f;
    /// <summary>
    /// Same for the directional sun beam, in TILES (G_SkyEscape.y). 12.0 = shipped: a ray
    /// pointing at the sun has to travel 10~15 tiles of wall-free air to clear the foreground
    /// layer, which is what keeps the crisp beam shadow under an overhang while the diffuse
    /// component is already filling the area. Smaller = softer, shorter shadows.
    /// </summary>
    public float SunEscapeDepth = 12f;
    /// <summary>
    /// Skylight transmission of the window sample: multiplies the averaged open-sky visibility
    /// (G_SkyEscape.z, 0..1). Capped at 1.0 on purpose - the telescoping sum of the escape
    /// weights is exactly 1.0 for an unobstructed ray, so a gain above 1 would over-expose open
    /// sky. Raise the global sky intensity instead if the whole scene needs more.
    /// </summary>
    public float SkyWindowGain = 1f;
    public float MultiLightKnee = 1.15f;
    public float MultiLightShoulder = 1.05f;
    public float WindowLightGain = 1.00f;
    public bool DirtySkipJfa = false; // skip JFA seed/steps when NOTHING visual changed (geometry+player+rect)
    public bool ConeEmit = true;      // Plan C+D v2: pure-occluder JFA + tangential EmitMip cone-matched RC march
    public bool Classic4xCascades = false; // Sannikov 4x full-diagonal cascade growth + smooth bilinear SDF stepping
    public bool EmitterSelfSat = true;     // Stage 3a: Kirchhoff ray self-saturation on multi-tile tile emitters
    public bool MultiLightSoftCap = true;  // Stage 3b: Cascade 0 SoftCompressField for multi-torch rooms
    public bool ConservativeFusion = true; // Stage 4: Partition-of-Unity fusion of Cascade0 + BlockLight + Scatter
    public bool CoreSelfGlowLerp = true;   // Stage 5: Emissive-diffuse mutual exclusion lerp on sprite cores
    public bool SubpixelEmitFilter = true; // Bandlimited flux-conserving sub-pixel emit prefilter + Catmull-Rom Cascade0 readout
    public bool AdaptiveBilinear4x = true; // Option A2: 2-pass stream-compacted indirect Adaptive Bilinear 4x (c1+)
    public bool AdaptiveConeStep = true;   // Scale ConeEmit air-emitter march step with cascade level & cone width (clamped by occDist)
    public bool Barycentric3x = true;      // Nearest-3 exact barycentric reprojection (drops 1/16 farthest diagonal probe, -25% rays)
    public bool SdfTubeClearance = true;   // Pass1 exact SDF ray-tube clearance (zero-heuristic open-air 1-ray merge)
    public int RefRaymarchSpp = 0;         // Transient non-RC brute-force stratified raymarch reference (0=Off, 64/256/512/1024 spp)
    /// <summary>Adaptive cascade multi-frame amortization:
    /// 0 = Off,
    /// 1 = Near Full-Rate + Far K-Frame Split,
    /// 2 = Adaptive Full (also amortizes Near/c0 + downstream passes when stationary).</summary>
    public int CascadeAmortMode = 0;
    /// <summary>Fraction of usable leading-edge GI margin (LightMargin - drift - guard) allowed
    /// per K-frame full refresh cycle before falling back to full cascades.</summary>
    public float CascadeAmortMarginBudget = 0.50f;
    /// <summary>Number of near cascades kept at full rate in Mode 1 (default 1 = c0).</summary>
    public int CascadeAmortNearLevels = 1;
    /// <summary>Far cascade refresh period:
    /// 0 = Auto (target ~30 Hz far refresh: 2f @ 60fps, 3f @ 90fps, 4f @ 120+fps),
    /// 2 = 2 Frames, 3 = 3 Frames, 4 = 4 Frames.</summary>
    public int CascadeAmortPeriod = 0;
    /// <summary>Amortize auxiliary passes on the same K-frame phase clock:
    /// 0 = Off, 1 = Balanced, 2 = Max (120fps).</summary>
    public int AmortAuxPasses = 0;
}

public static class GiConfig
{
    public const int MaxWorldTilesW = 384;
    public const int MaxWorldTilesH = 256;
    public const int MaxGiFboDim = 2048;
    public const int MinCascadeCount = 3;
    public const int MaxCascadeCount = 20;
    /// <summary>Maximum number of far-cascade refresh buckets (one texture + phase slot each).</summary>
    public const int MaxAmortBuckets = 4;
    public static readonly int[] CascadeCountPresets = [4, 6, 8, 12, 16, 20];
    public static readonly int[] OrderedPrecisionScales = [1, 2, 3, 4, 5, 7, 8];

    private static int Gcd(int a, int b)
    {
        while (b != 0) { int t = b; b = a % b; a = t; }
        return Math.Max(1, a);
    }

    /// <summary>
    /// Jointly solves for optimal non-power-of-two (giW, giH), (TilesX, TilesY),
    /// CascadeCount, and MaxAtlasShift so that every cascade level divides giW and giH
    /// with ZERO remainder while hugging the visible screen + light decay margin.
    /// </summary>
    public static (int TilesX, int TilesY, int GiW, int GiH, int CascadeCount, int MaxAtlasShift)
        SolveOptimalRcGridAndCascades(
            int screenWidthPx, int screenHeightPx, float zoom,
            int precisionScale, float baseIntervalParam = 1.0f,
            int lightMarginTiles = 28, int maxWorldW = 384, int maxWorldH = 256,
            int lightMarginTilesY = -1, int mergeFixMode = 0, bool classic4x = false)
    {
        float safeZoom = Math.Clamp(zoom, 0.5f, 4.0f);
        int p = Math.Clamp(precisionScale, 1, 8);

        // 1. Visible screen tiles + off-screen light decay margin (28 tiles per side by default).
        // The two axes take separate margins because the camera translation is not isotropic:
        // T = (W - W/zoom)/2 differs between X and Y, and T is exactly how much of the margin
        // the composite anchor eats on the left/top edge (see LightingSystem.ApplyGridAndTargets).
        int visTilesX = (int)MathF.Ceiling(screenWidthPx / (16f * safeZoom));
        int visTilesY = (int)MathF.Ceiling(screenHeightPx / (16f * safeZoom));

        int marginY = lightMarginTilesY >= 0 ? lightMarginTilesY : lightMarginTiles;
        int minTilesX = Math.Clamp(visTilesX + lightMarginTiles * 2, 64, maxWorldW);
        int minTilesY = Math.Clamp(visTilesY + marginY * 2, 48, maxWorldH);

        int estGiW = minTilesX * p;
        int estGiH = minTilesY * p;

        // 2. Heuristic CascadeCount from effective light reach.
        // Classic4x mode matches Sannikov's canonical ~4x geometric interval growth with a compact
        // GI-pixel base interval (~1.25 px) so ANY point reaches the entire GI diagonal in 5-6 levels,
        // keeping angular ray gap nearly constant while halving spatial probe parallax every level.
        bool needsForwardBase = mergeFixMode is 1 or 2 or 3;
        float baseInterval = classic4x
            ? Math.Max(needsForwardBase ? 2.0f : 1.0f, 1.25f * baseIntervalParam)
            : Math.Max(1.0f, baseIntervalParam * (0.45f + 0.55f * p));
        float diagPx = MathF.Sqrt(estGiW * estGiW + estGiH * estGiH);
        float targetReachPx = classic4x
            ? (diagPx * 1.05f)
            : Math.Min(diagPx * 1.05f, 112f * p);

        float idealGrowth = classic4x ? 4.0f : ((mergeFixMode == 1) ? 2.55f : 2.25f);
        int maxOptCascades = classic4x ? 6 : ((mergeFixMode == 1) ? 7 : 8);
        int optCascades = (int)MathF.Ceiling(
            MathF.Log(1f + (idealGrowth - 1f) * (targetReachPx / baseInterval)) / MathF.Log(idealGrowth));
        optCascades = Math.Clamp(optCascades, 5, maxOptCascades);

        // 3. MaxAtlasShift S_max: cap at 5 (2^5 = 32 directional grid = 4096 rays)
        // and ensure top-level probe grid has at least 6x4 probes.
        int maxShiftByDim = 0;
        while (maxShiftByDim < 5 &&
               (estGiW >> (maxShiftByDim + 1)) >= 6 &&
               (estGiH >> (maxShiftByDim + 1)) >= 4)
        {
            maxShiftByDim++;
        }
        int maxAtlasShift = Math.Min(optCascades - 1, maxShiftByDim);

        // 4. Exact divisibility quantum: giW and giH must be multiples of 2^maxAtlasShift
        int giQuantum = 1 << maxAtlasShift;                  // e.g. 16 or 32
        int tileQuantum = giQuantum / Gcd(p, giQuantum);     // tile step so Tiles * p % giQuantum == 0

        int alignedTilesX = ((minTilesX + tileQuantum - 1) / tileQuantum) * tileQuantum;
        int alignedTilesY = ((minTilesY + tileQuantum - 1) / tileQuantum) * tileQuantum;

        // Clamp to maximum allocated world buffer AND MaxGiFboDim without breaking tileQuantum divisibility
        int maxTilesByFbo = Math.Max(tileQuantum * 4, MaxGiFboDim / p);
        int effMaxW = Math.Min(maxWorldW, maxTilesByFbo);
        int effMaxH = Math.Min(maxWorldH, maxTilesByFbo);
        int maxAlignedW = (effMaxW / tileQuantum) * tileQuantum;
        int maxAlignedH = (effMaxH / tileQuantum) * tileQuantum;
        alignedTilesX = Math.Min(alignedTilesX, Math.Max(tileQuantum * 4, maxAlignedW));
        alignedTilesY = Math.Min(alignedTilesY, Math.Max(tileQuantum * 4, maxAlignedH));

        int finalGiW = alignedTilesX * p;
        int finalGiH = alignedTilesY * p;

        return (alignedTilesX, alignedTilesY, finalGiW, finalGiH, optCascades, maxAtlasShift);
    }

    // Thread-static: the per-thread scalar key below must never be paired with a spec computed
    // on another thread, or a cache hit returns a hierarchy built for a different grid.
    [ThreadStatic]
    private static CascadeHierarchySpec _cachedHierarchy;
    [ThreadStatic]
    private static int _chW, _chH, _chCount, _chPrec, _chShift, _chMergeFix;
    [ThreadStatic]
    private static float _chInterval;
    [ThreadStatic]
    private static bool _chClassic4x;

    public static CascadeHierarchySpec ComputeCascadeHierarchySpec(
        int fboWidth, int fboHeight, int cascadeCount, float intervalLength, int precisionScale,
        int maxAtlasShiftOverride = -1, bool classic4x = false, int mergeFixMode = 0)
    {
        if (_cachedHierarchy != null &&
            _chW == fboWidth && _chH == fboHeight && _chCount == cascadeCount &&
            _chInterval == intervalLength && _chPrec == precisionScale && _chShift == maxAtlasShiftOverride &&
            _chClassic4x == classic4x && _chMergeFix == mergeFixMode)
        {
            return _cachedHierarchy;
        }

        int clampedCount = Math.Clamp((int)MathF.Round(cascadeCount), MinCascadeCount, MaxCascadeCount);

        int maxAtlasShift = maxAtlasShiftOverride >= 0 ? maxAtlasShiftOverride : 0;
        if (maxAtlasShiftOverride < 0)
        {
            while (maxAtlasShift < 8 &&
                   MathF.Floor(fboWidth / (float)(1 << (maxAtlasShift + 1))) >= 4 &&
                   MathF.Floor(fboHeight / (float)(1 << (maxAtlasShift + 1))) >= 2) {
                maxAtlasShift++;
            }
        }

        bool needsForwardBase = mergeFixMode is 1 or 2 or 3;
        float baseInterval = classic4x
            ? Math.Max(needsForwardBase ? 2.0f : 1.0f, 1.25f * intervalLength)
            : Math.Max(1.0f, intervalLength * (0.45f + 0.55f * precisionScale));
        float diagPx = MathF.Sqrt(fboWidth * fboWidth + fboHeight * fboHeight);
        float targetDiagonal = classic4x
            ? (diagPx * 1.05f)
            : Math.Min(diagPx * 1.05f, 112f * precisionScale);

        float lo = 1.12f, hi = classic4x ? 4.25f : 3.85f;
        for (int iter = 0; iter < 18; iter++) {
            float mid = 0.5f * (lo + hi);
            float reach = baseInterval * ((MathF.Pow(mid, clampedCount) - 1.0f) / (mid - 1.0f));
            if (reach < targetDiagonal) lo = mid; else hi = mid;
        }
        float cascadeGrowth = (float)Math.Round(0.5f * (lo + hi), 4);

        var levels = new CascadeLevelRange[clampedCount];
        float runningT = 0;
        for (int c = 0; c < clampedCount; c++) {
            int effShift = Math.Min(c, maxAtlasShift);
            float segLen = baseInterval * MathF.Pow(cascadeGrowth, c);
            levels[c] = new CascadeLevelRange
            {
                CascadeId = c,
                EffShift = effShift,
                TMin = runningT,
                TMax = runningT + segLen,
                SegLen = segLen,
                Directions = 4f * MathF.Pow(4, effShift),
            };
            runningT += segLen;
        }

        int topEffShift = Math.Min(clampedCount - 1, maxAtlasShift);
        var spec = new CascadeHierarchySpec
        {
            CascadeCount = clampedCount,
            MaxAtlasShift = maxAtlasShift,
            BaseInterval = baseInterval,
            CascadeGrowth = cascadeGrowth,
            TotalReachPx = runningT,
            MaxDirections = 4f * MathF.Pow(4, topEffShift),
            Levels = levels,
        };
        _chW = fboWidth; _chH = fboHeight; _chCount = cascadeCount;
        _chInterval = intervalLength; _chPrec = precisionScale; _chShift = maxAtlasShiftOverride;
        _chClassic4x = classic4x; _chMergeFix = mergeFixMode;
        _cachedHierarchy = spec;
        return spec;
    }

    /// <summary>
    /// Resolves the automatic far-refresh period (K) from the smoothed frame rate.
    /// Hysteresis bands keep K from chattering when the FPS hovers on a boundary:
    ///   2 -> 3 at >= 78 fps, 3 -> 2 at <= 68 fps,
    ///   3 -> 4 at >= 108 fps, 4 -> 3 at <= 96 fps,
    ///   2 -> 4 directly at >= 108 fps, 4 -> 2 directly at <= 68 fps.
    /// </summary>
    public static int ResolveAutoAmortPeriod(float emaFps, int prevAutoK)
    {
        int k = (prevAutoK < 2 || prevAutoK > MaxAmortBuckets)
            ? (emaFps >= 105f ? 4 : (emaFps >= 75f ? 3 : 2))
            : prevAutoK;

        if (k <= 2)
        {
            if (emaFps >= 108f) k = 4;
            else if (emaFps >= 78f) k = 3;
        }
        else if (k == 3)
        {
            if (emaFps >= 108f) k = 4;
            else if (emaFps <= 68f) k = 2;
        }
        else
        {
            if (emaFps <= 68f) k = 2;
            else if (emaFps <= 96f) k = 3;
        }
        return Math.Clamp(k, 2, MaxAmortBuckets);
    }

    /// <summary>
    /// Per-cascade air-march step in GI pixels. THE single source of truth shared by the
    /// renderer (StepCb.S_LevelPre.y, consumed by the ConeEmit MarchField path) and the
    /// amortization cost model below, so the two can never drift again (the cost model used
    /// to assume 0.65 px at c0 while the renderer shipped 0.55 px).
    /// The legacy SDF-emitter path does not consume S_LevelPre.y and marches at 0.75 px,
    /// so that is what it returns here.
    /// </summary>
    public static float CascadeStepPx(int cascadeIndex, bool coneEmit)
    {
        if (!coneEmit) return 0.75f;
        return cascadeIndex switch
        {
            <= 0 => 0.55f,
            1 => 1.15f,
            2 => 1.85f,
            3 => 2.80f,
            4 => 3.80f,
            _ => 4.50f
        };
    }

    /// <summary>
    /// Chooses a K-way cost-balanced split of the far cascades for multi-frame amortization:
    ///   Near = [nearCount - 1 .. 0] runs every frame (60 Hz local response), and the far range
    ///   [top .. nearCount] is partitioned into <paramref name="requestedK"/> contiguous,
    ///   non-empty buckets ordered top-down. Bucket 0 starts at top, bucket b starts at
    ///   bucketLo[b - 1] - 1, and the last bucket ends at nearCount.
    ///
    /// The objective is the exact MINIMAX makespan over buckets (minimise the slowest bucket),
    /// with ties broken by the smallest sum of squared deviations from totalFar / effectiveK.
    /// With at most 19 far cascades and 4 buckets this runs in well under a microsecond with
    /// stackalloc-only DP and zero heap allocations. Real GPU per-level timings are used when
    /// every level has a usable measurement; otherwise the analytic step/ray model is used.
    /// Returns effectiveK (0 when the hierarchy is too small).
    /// </summary>
    public static int SolveAmortizationBuckets(
        CascadeHierarchySpec hierarchy, GiFeatures feat, ReadOnlySpan<float> measuredMs,
        int requestedK, ReadOnlySpan<int> prevBucketLo, int prevK,
        out int nearCount, Span<int> bucketHi, Span<int> bucketLo)
    {
        int count = hierarchy.CascadeCount;
        int top = count - 1;
        if (count < 3)
        {
            nearCount = Math.Max(1, count);
            return 0;
        }

        nearCount = Math.Clamp(feat.CascadeAmortNearLevels, 1, Math.Max(1, count - 2));
        int farCount = count - nearCount;
        int effectiveK = Math.Clamp(requestedK, 2, Math.Min(MaxAmortBuckets, farCount));
        if (bucketHi.Length < effectiveK || bucketLo.Length < effectiveK)
        {
            bucketHi.Clear();
            bucketLo.Clear();
            return 0;
        }

        bool useMeasured = measuredMs.Length >= count;
        if (useMeasured)
        {
            for (int c = 0; c < count; c++)
            {
                if (measuredMs[c] <= 0.005f || float.IsNaN(measuredMs[c]) || float.IsInfinity(measuredMs[c]))
                {
                    useMeasured = false;
                    break;
                }
            }
        }

        Span<float> w = stackalloc float[MaxCascadeCount];
        float capScale = Math.Clamp(feat.MarchCapScale, 0.1f, 1f);
        for (int c = 0; c < count; c++)
        {
            if (useMeasured)
            {
                w[c] = measuredMs[c];
                continue;
            }

            float baseCap = c switch { 0 => 12f, 1 => 20f, 2 => 36f, 3 => 56f, 4 => 72f, _ => 80f };
            float cap = MathF.Min(80f, MathF.Max(1f, MathF.Round(baseCap * capScale)));
            float estStepPx = CascadeStepPx(c, feat.ConeEmit);
            float segSteps = MathF.Min(cap, hierarchy.Levels[c].SegLen / estStepPx);
            bool subdivides = c < top && hierarchy.Levels[c + 1].EffShift > hierarchy.Levels[c].EffShift;
            float rayMult = 4f;
            if (subdivides && feat.MergeFixMode == 1)
                rayMult = (feat.AdaptiveBilinear4x && c >= 1) ? 5.5f : (feat.Barycentric3x ? 12f : 16f);
            else if (!subdivides || feat.MergeFixMode == 0)
                rayMult = (c == 0) ? 8f : 4f;

            w[c] = MathF.Max(0.1f, segSteps * rayMult);
        }

        // Far cascades in execution order: index 0 = top, index farCount-1 = nearCount.
        Span<double> prefix = stackalloc double[MaxCascadeCount + 1];
        prefix[0] = 0.0;
        for (int j = 0; j < farCount; j++)
            prefix[j + 1] = prefix[j] + w[top - j];
        double totalFar = prefix[farCount];

        const int MaxK = MaxAmortBuckets + 1;
        const int Stride = MaxCascadeCount + 1;
        Span<double> dpMax = stackalloc double[MaxK * Stride];
        Span<byte> choiceMax = stackalloc byte[MaxK * Stride];
        for (int i = 0; i < dpMax.Length; i++) dpMax[i] = double.PositiveInfinity;
        for (int i = 0; i < choiceMax.Length; i++) choiceMax[i] = 0;
        dpMax[0] = 0.0;

        for (int k = 1; k <= effectiveK; k++)
        {
            for (int i = k; i <= farCount; i++)
            {
                double best = double.PositiveInfinity;
                int bestJ = k - 1;
                for (int j = k - 1; j < i; j++)
                {
                    double prev = dpMax[(k - 1) * Stride + j];
                    if (double.IsPositiveInfinity(prev)) continue;
                    double bucketSum = prefix[i] - prefix[j];
                    double makespan = Math.Max(prev, bucketSum);
                    if (makespan < best)
                    {
                        best = makespan;
                        bestJ = j;
                    }
                }
                dpMax[k * Stride + i] = best;
                choiceMax[k * Stride + i] = (byte)bestJ;
            }
        }

        double bestMaxCost = dpMax[effectiveK * Stride + farCount];
        double avg = totalFar / effectiveK;

        // Second pass: among all partitions whose makespan is <= bestMaxCost, minimise the sum
        // of squared deviations from avg. This is the exact tie-break, not a per-prefix one.
        Span<double> dpSq = stackalloc double[MaxK * Stride];
        Span<byte> choiceSq = stackalloc byte[MaxK * Stride];
        for (int i = 0; i < dpSq.Length; i++) dpSq[i] = double.PositiveInfinity;
        for (int i = 0; i < choiceSq.Length; i++) choiceSq[i] = 0;
        dpSq[0] = 0.0;
        for (int k = 1; k <= effectiveK; k++)
        {
            for (int i = k; i <= farCount; i++)
            {
                double best = double.PositiveInfinity;
                int bestJ = k - 1;
                for (int j = k - 1; j < i; j++)
                {
                    double prev = dpSq[(k - 1) * Stride + j];
                    if (double.IsPositiveInfinity(prev)) continue;
                    double bucketSum = prefix[i] - prefix[j];
                    if (bucketSum > bestMaxCost * (1.0 + 1e-9) + 1e-9) continue;
                    double d = bucketSum - avg;
                    double cand = prev + d * d;
                    if (cand < best)
                    {
                        best = cand;
                        bestJ = j;
                    }
                }
                dpSq[k * Stride + i] = best;
                choiceSq[k * Stride + i] = (byte)bestJ;
            }
        }

        // Reconstruct from the last bucket down; arr[j..i-1] maps to cascades [top-j .. top-i+1].
        int cur = farCount;
        bool reconstructed = !double.IsPositiveInfinity(dpSq[effectiveK * Stride + farCount]);
        if (!reconstructed)
        {
            // Defensive fallback: minimax DP above always has a partition, so this cannot
            // normally happen; use the makespan choices if the squared tie-break was starved.
            for (int k = effectiveK; k >= 1; k--)
            {
                int j = choiceMax[k * Stride + cur];
                bucketHi[k - 1] = top - j;
                bucketLo[k - 1] = top - cur + 1;
                cur = j;
            }
        }
        else
        {
            for (int k = effectiveK; k >= 1; k--)
            {
                int j = choiceSq[k * Stride + cur];
                bucketHi[k - 1] = top - j;
                bucketLo[k - 1] = top - cur + 1;
                cur = j;
            }
        }

        // Hysteresis: keep the previous partition when its cost is within 15% of the new best.
        // This stops live GPU timings from flipping the split around a tie every frame.
        if (prevK == effectiveK && prevBucketLo.Length >= effectiveK && IsValidBucketPartition(
                prevBucketLo, effectiveK, top, nearCount))
        {
            double prevMaxCost = 0.0;
            for (int b = 0; b < effectiveK; b++)
            {
                int hi = b == 0 ? top : prevBucketLo[b - 1] - 1;
                int lo = prevBucketLo[b];
                double sum = 0.0;
                for (int c = hi; c >= lo; c--) sum += w[c];
                if (sum > prevMaxCost) prevMaxCost = sum;
            }
            if (!(bestMaxCost < prevMaxCost * 0.85))
            {
                for (int b = 0; b < effectiveK; b++)
                {
                    bucketLo[b] = prevBucketLo[b];
                    bucketHi[b] = b == 0 ? top : prevBucketLo[b - 1] - 1;
                }
            }
        }

        return effectiveK;
    }

    private static bool IsValidBucketPartition(ReadOnlySpan<int> bucketLo, int k, int top, int nearCount)
    {
        if (k < 2 || bucketLo.Length < k) return false;
        if (bucketLo[k - 1] != nearCount) return false;
        int hi = top;
        for (int b = 0; b < k; b++)
        {
            int lo = bucketLo[b];
            if (b > 0) hi = bucketLo[b - 1] - 1;
            if (lo < nearCount || lo > hi) return false;
        }
        return true;
    }
}
