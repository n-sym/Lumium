using System;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using RadianceCascadesTML.Gpu;

namespace RadianceCascadesTML;

/// <summary>
/// Controls the update cadence and synchronization of Terraria's native RenderTargets
/// (tileTarget, tile2Target, wallTarget, waterTarget, backgroundTarget).
/// </summary>
public enum RtManagementMode : int
{
    Vanilla = 0,    // untouched: vanilla's own renderCount 0..3 ladder, one layer per frame
    FullSync = 1,   // all world layers rendered as ONE atomic pass (shared camera anchor),
                    // throttled to RefreshFrames / AnchorQuantum
    Adaptive = 2,   // FullSync plus "wait for real motion": no pass while the camera is still
                    // (still bounded by refresh+2 frames, because torch/liquid frames animate)
}

/// <summary>
/// Intercepts Terraria's asynchronous RT render triggers and drives them under a unified,
/// synchronized, single-timestamp lifecycle for the Radiance Cascades pipeline.
///
/// WHY THE PASS IS THROTTLED (P1)
///   The whole point of FullSync is ATOMICITY - all five world layers rasterised from one
///   camera anchor, so the merge cannot show the 1..4 frame tearing vanilla's staggered
///   ladder produces. That is a property of *which* renders are grouped, not of *how often*
///   the group runs. Running the group every frame instead of every four multiplied the
///   cost of the most expensive code in the game (TileDrawing.Draw, ~69k sprites on a 1440p
///   screen) by four, for a picture that vanilla itself only refreshes 15 times a second.
///
///   So the pass now runs at most once every <see cref="RefreshFrames"/> frames, and only if
///   the camera actually moved <see cref="AnchorQuantumPx"/> pixels since the previous pass.
///   Animated content (torch frames, liquids, tile framing) must keep refreshing while the
///   player stands still, so the distance test may only DEFER a pass, never cancel it: after
///   RefreshFrames+2 frames the pass runs regardless.
///
/// WHY THE ANCHORS HAVE TO BE RESTORED
///   Vanilla assigns sceneTilePos / sceneWallPos / ... immediately AFTER each Render* call
///   (Main.cs:79369-79383), i.e. outside every hook we have. A suppressed render therefore
///   still makes vanilla believe the RT is fresh at the LIVE camera position, which would
///   slide the stale image with the camera (a few-pixel "sticking" jitter once per pass).
///   The composite reads those fields later, so we put the true render anchor back first:
///     * tile / tile2 / wall  -> consumed inside DoDraw_WallsTilesNPCs, rewritten on entry
///     * water                -> consumed after it returns, rewritten on exit
///     * background           -> consumed BEFORE it is reached, so it cannot be rewritten;
///                               that layer is always rendered (it is the cheap one) and its
///                               anchor therefore stays honest by construction.
/// </summary>
internal static class ManagedRtDispatcher
{
    internal static bool Active { get; set; } = true;
    internal static RtManagementMode Mode { get; set; } = RtManagementMode.Vanilla;

    /// <summary>Minimum number of frames between two world passes (1 = every frame, the old
    /// FullSync behaviour; 4 = vanilla's own cadence).</summary>
    internal static int RefreshFrames = 4;

    /// <summary>Camera travel (in world pixels) that makes a pass worth doing before the
    /// staleness cap is reached. 0 disables the distance gate. 8 keeps the pass at the
    /// cadence floor for normal walking speed (a player moves ~3 px/frame, so 4 frames of
    /// travel is ~12 px) while skipping the pass entirely for sub-quantum drift.</summary>
    internal static int AnchorQuantumPx = 8;

    internal static bool InManagedPass { get; private set; }
    internal static bool FrameExecuted { get; private set; }

    /// <summary>True while one of the four world-layer hooks (tile / tile2 / wall / water) is
    /// running vanilla's layer renderer. It lets the capture timer attribute its cost to the
    /// RT block on the pass-through path as well, without also catching PostDrawTiles' Dynamic
    /// capture (which happens outside the block).</summary>
    internal static bool InWorldLayerHook { get; private set; }

    internal static void EnterWorldLayerHook() => InWorldLayerHook = true;
    internal static void ExitWorldLayerHook() => InWorldLayerHook = false;

    /// <summary>True on the frame the last pass ran (i.e. the RTs hold this frame's image).</summary>
    internal static bool PassRanThisFrame { get; private set; }

    // Fast zero-overhead delegates created via Delegate.CreateDelegate for protected/private Render methods
    private static readonly Action<Main> _callRenderTiles = (Action<Main>)Delegate.CreateDelegate(
        typeof(Action<Main>),
        typeof(Main).GetMethod("RenderTiles", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!);

    private static readonly Action<Main> _callRenderBackground = (Action<Main>)Delegate.CreateDelegate(
        typeof(Action<Main>),
        typeof(Main).GetMethod("RenderBackground", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!);

    private static readonly Action<Main> _callRenderWalls = (Action<Main>)Delegate.CreateDelegate(
        typeof(Action<Main>),
        typeof(Main).GetMethod("RenderWalls", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!);

    private static readonly Action<Main> _callRenderTiles2 = (Action<Main>)Delegate.CreateDelegate(
        typeof(Action<Main>),
        typeof(Main).GetMethod("RenderTiles2", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!);

    // Diagnostics & Statistics
    internal static int TotalDispatches { get; private set; }
    internal static int TotalSkippedFrames { get; private set; }
    internal static int TotalInterceptedCalls { get; private set; }

    /// <summary>Skipped frames in the last completed second (HUD).</summary>
    internal static int SkippedLastSecond { get; private set; }

    /// <summary>World passes executed in the last completed second - the number that has to
    /// come down (60 -> ~15) for the CPU cost of the block to come down.</summary>
    internal static int PassesLastSecond { get; private set; }

    private static int _skipsThisSecond;
    private static int _passesThisSecond;
    private static long _skipSecondMark;

    // --- pass gating state ----------------------------------------------------
    /// <summary>True only when RenderBackground() (which renders BOTH backWaterTarget and
    /// backgroundTarget) has actually executed this frame. Vanilla unconditionally overwrites
    /// Main.sceneBackgroundPos right after every RenderBackground() call site, so
    /// ShouldIntercept(None) may only suppress vanilla's call when this flag is true.</summary>
    private static bool _bgRenderedThisFrame;
    private static Vector2 _appliedAnchor = new(float.NaN, float.NaN);
    private static float _appliedZoom = float.NaN;
    private static int _appliedW = -1, _appliedH = -1;
    private static bool _forcePass = true;

    // --- layer grouping (P2): split the five-layer burst over two frames ------
    // One atomic pass renders all five world layers back to back, which measured at ~11 ms of
    // CPU per pass every ~10 frames - a periodic hitch rather than an average cost. The layers
    // are therefore split into two groups and one group is rendered per pass.
    //
    // WHY THIS IS (ALMOST) FREE VISUALLY
    //   Each layer is composited at ITS OWN Main.sceneXxxPos (Main.cs:81478 for tileTarget),
    //   so a layer rendered one frame later is still placed exactly right - the only thing that
    //   differs is the ANIMATION PHASE of that layer's content. Static world geometry is
    //   pixel-identical. That is also why vanilla can stagger its layers by up to three frames.
    //
    //   The one requirement is that every layer keeps its own anchor, which is what vanilla
    //   does anyway and what MergeGbuffers already expects (it takes a per-layer pixel offset).
    //   Layers that are NOT in this pass's group get their own previous anchor restored, so the
    //   composite keeps placing them correctly instead of snapping them to a newer camera.
    private const int GroupLayers = 4;          // tile, tile2, wall, water (background is vanilla's)
    internal const int LIdxTile = 0, LIdxTile2 = 1, LIdxWall = 2, LIdxWater = 3;

    private static readonly Vector2[] _layerAnchor = new Vector2[GroupLayers];

    /// <summary>
    /// Per-layer stickiness. A STATIC layer (solid tiles, walls) is pure albedo in this mode -
    /// no vertex colour, and the relight is a screen-space pass, so nothing about lighting ever
    /// changes it. Its content can only change when the world is edited under it, so it does not
    /// need the frame cadence at all: it only needs re-rasterising when its own anchor is about
    /// to run out of drift budget.
    ///
    /// VERIFIED BY EXPERIMENT before this was written: with every world render frozen, the
    /// composite stayed pixel-correct out to ~23 tiles (~368 px) of camera travel at
    /// offScreenRange=320, i.e. exactly the drift budget the geometry predicts (RT is
    /// screen + 2*off and is composited at sceneXxxPos - screenPosition, Main.cs:81478).
    /// </summary>
    private static readonly bool[] _staticLayer = { true, false, true, false };

    /// <summary>Which layers a strip repair can save work on: solid tiles (LIdxTile) and,
    /// whenever the WallDrawing.DrawWalls IL range hook installed cleanly, background walls
    /// (LIdxWall). RenderTiles2 (solidLayer=false) clears TileDrawing._specialsCount[0..13] and
    /// _specialTilesCount on entry, so narrowing RenderTiles2 to a strip wipes tree canopies,
    /// hanging lanterns, vines, pylons and trophies outside that strip; Tile2 takes full passes.</summary>
    private static bool IsBandable(int idx)
        => idx == LIdxTile || (idx == LIdxWall && PatchScope.WallRangeHooked);
    private static readonly int[] _framesSinceLayer = new int[GroupLayers];
    private static readonly bool[] _renderedOnce = new bool[GroupLayers];
    private static int _renderMask;
    /// <summary>Layers still awaiting their staggered periodic SafetyFullFrames full pass.</summary>
    private static int _safetyPendingMask;
    /// <summary>Adaptive stationary backoff for Tile2 when consecutive passes at the same anchor
    /// produce bit-identical raster signatures (no animated torches/lanterns in view).</summary>
    private static int _tile2Backoff;

    /// <summary>Layers that this pass re-rasterises in full (<c>_fullMask</c>), and layers that only
    /// need the strips the camera step exposed (<c>_bandMask</c>). Both are produced by
    /// PassWanted; <c>_renderMask</c> is their union.</summary>
    private static int _fullMask;
    private static int _bandMask;
    internal static int FullMask => _fullMask;

    /// <summary>
    /// TICKS between unconditional full passes. This is a SAFETY NET for the damage model, not a
    /// cadence: a full pass and a repaired pass produce the same pixels when the damage model is
    /// complete, so the only thing this bounds is how long a MISS (an appearance change that no
    /// hook saw) can survive on screen. 600 ticks = 10 s at 60 Hz, i.e. 0.1 full passes per
    /// second when nothing else asks for one.
    ///
    /// It is measured in SIMULATION TICKS (see BeginFrame), not draw frames: at 120/144 fps with
    /// HighFPSSupport two or three draws share one GameUpdateCount, and counting draws made every
    /// periodic timer here fire two or three times per tick.
    /// </summary>
    internal static int SafetyFullFrames = 600;
    private static int _framesSinceFull;

    /// <summary>GameUpdateCount the frame counters were last advanced to.</summary>
    private static uint _lastSimTick;
    private static bool _hasSimTick;

    /// <summary>World teardown: the next BeginFrame must treat its tick as the first one, because
    /// GameUpdateCount restarts in a new world and the subtraction would underflow. The recorded
    /// layer anchors belong to the world that just closed, so they are dropped as well; left in
    /// place they were still valid-looking on the first frames of the next world and put its
    /// composite at the old camera.</summary>
    internal static void OnWorldUnloaded()
    {
        _hasSimTick = false;
        MarkDirty();
    }

    private const int AllLayers = (1 << GroupLayers) - 1;

    /// <summary>Every layer this dispatcher can actually schedule. Water is excluded by design
    /// (LiquidRenderer owns a scrolling cache), so "everything was rasterised in full" has to be
    /// tested against this mask - comparing against AllLayers can never be true, which silently
    /// left DirtyTiles' "all dirty" flag set forever and turned every single frame into a full
    /// rebase (observed as patch=[full=7 bands=0 shift=0] with both grids reporting all=3).</summary>
    private const int ActiveLayers = AllLayers & ~(1 << LIdxWater);

    /// <summary>THE anchor every layer is rasterised at. There is exactly one, deliberately:
    /// see the note on ExecuteManagedPass.</summary>
    private static Vector2 _sharedAnchor;
    private static bool _anchorValid;

    /// <summary>Set by PassWanted, consumed by ExecuteManagedPass: this pass must re-anchor and
    /// re-rasterise everything.</summary>
    private static bool _rebase;

    /// <summary>Developer A/B switch for the sticky scheduler, overwritten every frame from
    /// <c>RC_RT_STICKY=1</c> in LightingSystem.OnDoDraw (so the field initialiser only covers the
    /// frames before the first DoDraw). Off restores the old "re-render on a frame cadence"
    /// behaviour; Adaptive mode and the strip patcher imply sticky regardless.</summary>
    internal static bool StickyLayers = true;

    private static Vector2 OffVec => new(Main.offScreenRange, Main.offScreenRange);

    /// <summary>Anything the tile layers draw changed (solid tiles, non-solid tiles, furniture).
    /// Scoped to the DRAWABLE region: an edit in the outer offScreenRange margin cannot be
    /// repainted by this frame's pass, so letting it trigger one would leave the mark set and turn
    /// every frame into a full pass until the camera wanders over it.</summary>
    private static bool TileDirty()
        => PatchScope.DrawableTileRect(out int tx, out int ty, out int tw, out int th)
           && DirtyTiles.AnyTileIn(tx, ty, tw, th);

    private static bool Tile2Dirty()
        => PatchScope.DrawableTileRect(out int tx, out int ty, out int tw, out int th)
           && DirtyTiles.AnyTile2In(tx, ty, tw, th);

    /// <summary>Anything the wall layer draws changed.</summary>
    private static bool WallDirty()
        => PatchScope.DrawableTileRect(out int tx, out int ty, out int tw, out int th)
           && DirtyTiles.AnyWallIn(tx, ty, tw, th);

    // ---- world-edit damage ---------------------------------------------------
    private const int MaxDamage = 12;
    private const int MaxBandDamage = 8;   // leaves room for up to 2 scroll strips inside PatchScope.MaxBands (10)
    private static readonly Rectangle[] _dmgTiles = new Rectangle[MaxDamage];
    private static readonly Rectangle[] _dmgRects = new Rectangle[MaxDamage];
    private static readonly Rectangle[] _dmgWall = new Rectangle[MaxDamage];
    private static int _dmgTileCount, _dmgWallCount;
    private static bool _dmgTileAllInArea, _dmgWallAllInArea;

    /// <summary>How many damage rectangles the pass in flight is repairing (0 on a camera-only
    /// repair). Reported by [stat].</summary>
    internal static int DamageCountThisPass => _dmgTileCount;

    /// <summary>
    /// Snapshot the tile-layer damage for this pass, in TILE space, padded by one tile.
    ///
    /// Padded so that a layer whose anchor is a few pixels older still covers every cell of the
    /// chunk it repaints: the same tile rectangle converts to slightly different texel rectangles
    /// on the two tile layers, and consumption must not clear a chunk that one of them was not
    /// allowed to touch.
    /// </summary>
    private static int CollectDamage()
    {
        _dmgTileCount = 0;
        _dmgWallCount = 0;
        _dmgAreaValid = false;
        // Deliberately NOT gated on PatchScope.Enabled: this collection is what the change marks
        // are consumed against, and consumption has to happen in sticky mode too. Gating it meant
        // that with `Tile strip scroll` off a single edit left its chunk marked forever, which made
        // TileDirty() true on every frame - a full pass per frame that the safety net could not
        // break out of either, because "all tile layers were full" resets its counter each time.
        if (!PatchScope.DrawableTileRect(out int dtx, out int dty, out int dtw, out int dth)) return 0;
        // The same rectangle is the honest consumption bound for a full pass: a full pass covers
        // every drawable cell, so every chunk completely inside it can be cleared (B5). Keeping
        // the bounds means ExecuteManagedPass can consume those marks without re-deriving them.
        _dmgX = dtx; _dmgY = dty; _dmgW = dtw; _dmgH = dth;
        _dmgAreaValid = true;
        _dmgTileCount = Collect(DirtyTiles.CollectTileRects, dtx, dty, dtw, dth, _dmgTiles, out _dmgTileAllInArea);
        _dmgWallCount = Collect(DirtyTiles.CollectWallRects, dtx, dty, dtw, dth, _dmgWall, out _dmgWallAllInArea);
        return _dmgTileCount;
    }

    /// <summary>Drawable tile rectangle of the pass in flight (see CollectDamage).</summary>
    private static int _dmgX, _dmgY, _dmgW, _dmgH;
    private static bool _dmgAreaValid;

    private delegate int CollectFn(int tx, int ty, int tw, int th, Rectangle[] dst, int max);

    /// <summary>
    /// Collect the chunk-aligned rectangles for one grid, dropping any that do not fit entirely
    /// inside the drawable region. Sets <paramref name="allInArea"/> true only when every dirty
    /// chunk inside the drawable area was collected without overflow or edge straddling (so a
    /// dirty-rect band repair is guaranteed to cover 100% of the visible edit damage).
    /// </summary>
    private static int Collect(CollectFn fn, int dtx, int dty, int dtw, int dth, Rectangle[] dst, out bool allInArea)
    {
        var tmp = _collectTmp;
        int n = fn(dtx, dty, dtw, dth, tmp, MaxDamage);
        allInArea = n > 0 && n <= MaxBandDamage;
        var area = new Rectangle(dtx, dty, dtw, dth);
        int keep = 0;
        for (int i = 0; i < n; i++)
        {
            Rectangle r = tmp[i];
            if (r.X < area.X || r.Y < area.Y || r.Right > area.Right || r.Bottom > area.Bottom)
            {
                allInArea = false;
                continue;
            }
            dst[keep++] = Rectangle.Intersect(
                new Rectangle(r.X - 1, r.Y - 1, r.Width + 2, r.Height + 2), area);
        }
        return keep;
    }

    private static readonly Rectangle[] _collectTmp = new Rectangle[MaxDamage];

    /// <summary>Which layers the pass in flight rasterised (read by the [stat] line).</summary>
    internal static int GroupThisPass { get; private set; } = -1;

    /// <summary>The anchor a given layer's render target was last rendered at.</summary>
    internal static Vector2 LayerAnchorOf(int idx)
        => (uint)idx < GroupLayers ? _layerAnchor[idx] : new Vector2(float.NaN, float.NaN);

    /// <summary>Per-layer schedule state for the log: which layers this pass rasterised, how many
    /// frames ago each one last rendered, and how far the camera has drifted from each layer's own
    /// render anchor (the budget the sticky scheme spends).</summary>
    internal static string GroupSummary()
    {
        // mask = which layers this pass rasterised; age = frames since each layer last rendered;
        // anchorAge = how far the camera has drifted away from each layer's own render anchor,
        // which is the budget the sticky scheme spends.
        Vector2 live = LiveAnchor();
        var sb = new System.Text.StringBuilder(64);
        sb.Append("mask=");
        for (int i = GroupLayers - 1; i >= 0; i--) sb.Append((_renderMask >> i) & 1);
        sb.Append(" age=[");
        for (int i = 0; i < GroupLayers; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(_framesSinceLayer[i]);
        }
        sb.Append("] drift=[");
        for (int i = 0; i < GroupLayers; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(float.IsNaN(_layerAnchor[i].X)
                ? "nan"
                : MathF.Round(MathF.Max(MathF.Abs(live.X - _layerAnchor[i].X),
                                        MathF.Abs(live.Y - _layerAnchor[i].Y))).ToString("F0"));
        }
        sb.Append("] lim=").Append(Math.Max(16f, Main.offScreenRange * 0.50f).ToString("F0"));
        return sb.ToString();
    }

    // Cache camera state to detect motionless frames for Adaptive mode
    private static Vector2 _lastCamPos = new Vector2(float.NaN, float.NaN);
    private static float _lastZoom = float.NaN;
    private static int _lastScreenW = -1, _lastScreenH = -1;

    private static float ZoomX()
    {
        float z = Main.GameViewMatrix?.Zoom.X ?? 1f;
        return (z > 0.05f && z < 8f) ? z : 1f;
    }

    /// <summary>
    /// The camera position the layer content is anchored at, minus offScreenRange.
    ///
    /// PROVEN FROM SOURCE, not guessed:
    ///   * Camera.UnscaledPosition  => Main.screenPosition                       (Camera.cs:8-15)
    ///   * Camera.ScaledPosition    => UnscaledPosition + GameViewMatrix.Translation (Camera.cs:26)
    ///   * TileDrawing.Draw passes unscaledPosition + val to DrawSingleTile      (TileDrawing.cs:830)
    ///     and val == (offScreenRange, offScreenRange) when !Main.drawToScreen    (TileDrawing.cs:588)
    ///   * every tile sprite is placed at  tileX*16 - (int)unscaledPosition.X + screenOffset
    ///                                                                     (TileDrawing.cs:1221)
    ///   So the RT pixel at the top-left of the rasterised content is world
    ///       (int)Main.screenPosition - offScreenRange
    ///   which is exactly the value vanilla writes into sceneTilePos right after the render
    ///   (Main.cs:79391). The anchor therefore has to come from screenPosition.
    ///
    ///   An earlier revision used ScaledPosition here on the theory that the content origin was
    ///   ScaledPosition - off. It is not: ScaledPosition differs from UnscaledPosition by the
    ///   constant GameViewMatrix.Translation, so that revision displaced every frozen layer by a
    ///   fixed DIRECTIONAL offset - which is exactly the "walks right and it breaks at once,
    ///   walks left and it lasts a while" asymmetry that was reported.
    /// </summary>
    private static Vector2 LiveAnchor()
        => new Vector2(MathF.Floor(Main.screenPosition.X) - Main.offScreenRange,
                       MathF.Floor(Main.screenPosition.Y) - Main.offScreenRange);

    /// <summary>
    /// Called at the start of Main.DoDraw to reset the per-frame execution state.
    ///
    /// P1 (120 FPS): every periodic counter here advances by the number of SIMULATION TICKS since
    /// the previous draw, not by one. Main.DoDraw runs twice per GameUpdateCount at 120 fps (three
    /// times at 144), and the old unconditional ++ doubled/tripled the effective cadence of the
    /// tile2 / background refresh and of the SafetyFull pass - i.e. it paid the most expensive
    /// code in the game more often for an image that cannot change between two draws of the same
    /// tick. A duplicate-tick draw gets dt == 0, so those timers simply do not advance; the camera
    /// checks below still run, because the camera CAN be interpolated on a sub-frame.
    /// </summary>
    internal static void BeginFrame()
    {
        FrameExecuted = false;
        PassRanThisFrame = false;
        _bgRenderedThisFrame = false;

        uint curTick = Main.GameUpdateCount;
        int dt = !_hasSimTick ? 1 : (int)Math.Clamp((long)curTick - _lastSimTick, 0L, 60L);
        _lastSimTick = curTick;
        _hasSimTick = true;

        _framesSinceFull += dt;
        for (int i = 0; i < GroupLayers; i++) _framesSinceLayer[i] += dt;

        // Main.renderNow is still set here (the renderNow block clears it at Main.cs:79364,
        // i.e. after this point), so it is the one reliable "the game just forced a redraw"
        // signal: camera pans, resolution changes and teleports all set it.
        if (Main.renderNow) _forcePass = true;

        if (Main.screenWidth != _appliedW || Main.screenHeight != _appliedH) _forcePass = true;
        if (!float.IsNaN(_appliedZoom) && Math.Abs(ZoomX() - _appliedZoom) > 1e-4f) _forcePass = true;

        long now = Environment.TickCount64;
        if (_skipSecondMark == 0) _skipSecondMark = now;
        else if (now - _skipSecondMark >= 1000)
        {
            SkippedLastSecond = _skipsThisSecond;
            PassesLastSecond = _passesThisSecond;
            _skipsThisSecond = 0;
            _passesThisSecond = 0;
            _skipSecondMark = now;
        }
    }

    /// <summary>
    /// Called at the end of Main.DoDraw to record frame state.
    /// </summary>
    internal static void EndFrame()
    {
        _lastCamPos = Main.screenPosition;
        _lastZoom = ZoomX();
        _lastScreenW = Main.screenWidth;
        _lastScreenH = Main.screenHeight;
    }

    /// <summary>Renders one layer and records the anchor it was rasterised at (the composite must
    /// place that layer with its OWN anchor, not with the newest one).</summary>
    private static void RenderTimed(int idx, Action render)
    {
        // NO CAMERA SWAPPING. Every attempt to rasterise a layer at an older anchor by faking
        // Main.screenPosition corrupted something downstream: the GI capture reads the camera,
        // Camera.ScaledPosition/ScaledSize derive from it, and LiquidRenderer's scrolling cache
        // keys off it. It is not a private input to the tile loop, so it cannot be faked.
        //
        // A layer is therefore always rasterised at the LIVE camera, and its anchor is recorded
        // as that live anchor - truncated to int, because every sprite position in TileDrawing
        // and WallDrawing uses (int)screenPosition (TileDrawing.cs:1221, WallDrawing.cs:280).
        // Recording the float there left a sub-pixel lie in the anchor.
        Vector2 live = Main.screenPosition;
        Vector2 used = new(MathF.Floor(live.X), MathF.Floor(live.Y));
        used -= OffVec;
        Vector2 prevAnchor = _layerAnchor[idx];
        try { render(); }
        finally
        {
            _layerAnchor[idx] = used;
            _renderedOnce[idx] = true;
            _framesSinceLayer[idx] = 0;
            if (idx == LIdxTile2)
            {
                bool sameAnchor = !float.IsNaN(prevAnchor.X)
                    && prevAnchor.X == used.X && prevAnchor.Y == used.Y;
                if (sameAnchor && LayerGbuffer.LastTile2RasterSame)
                {
                    int baseRefresh = Math.Clamp(RefreshFrames + (Mode == RtManagementMode.Adaptive ? 2 : 0), 2, 10);
                    _tile2Backoff = _tile2Backoff <= 0 ? baseRefresh * 2 : Math.Min(48, _tile2Backoff * 2);
                }
                else
                {
                    _tile2Backoff = 0;
                }
            }
        }
    }

    /// <summary>Anchor the layer's GI companion buffer was captured at (Vector2.Zero = never
    /// captured, in which case there is nothing to bound).</summary>
    private static Vector2 CompanionAnchorOf(int idx) => idx switch
    {
        LIdxTile => DrawCaptureSystem.PushAnchorVec[LayerGbuffer.Tile],
        LIdxTile2 => DrawCaptureSystem.PushAnchorVec[LayerGbuffer.Tile2],
        LIdxWall => DrawCaptureSystem.PushAnchorVec[LayerGbuffer.Wall],
        _ => Vector2.Zero,
    };

    private static RenderTarget2D RtOf(int idx)
    {
        var inst = Main.instance;
        if (inst == null) return null;
        return idx switch
        {
            LIdxTile => inst.tileTarget,
            LIdxTile2 => inst.tile2Target,
            LIdxWall => inst.wallTarget,
            _ => null,
        };
    }

    /// <summary>
    /// Advance one layer's anchor by repairing only the strips the camera step exposed, instead
    /// of re-rasterising the whole target.
    ///
    /// The composite places a layer at ITS OWN anchor, so between passes a lagging anchor is
    /// pixel-correct (the world image is simply the older one). What that cannot survive is the
    /// visible window walking past the edge of the target, which is exactly what happens when the
    /// anchor is finally advanced - hence this path. Falls back to a full pass whenever the
    /// patcher declines (target rebuilt, step larger than the target, scissor unavailable).
    /// </summary>
    private static int GpuLayerOf(int idx) => idx switch
    {
        LIdxTile => LayerGbuffer.Tile,
        LIdxTile2 => LayerGbuffer.Tile2,
        LIdxWall => LayerGbuffer.Wall,
        _ => -1,
    };

    private static void RenderTimedBand(int idx, Action render, Vector2 targetAnchor)
    {
        Vector2 prev = _layerAnchor[idx];
        Vector2 live = LiveAnchor();
        // A NaN anchor means the layer has no recorded render anchor (MarkDirty / RT rebuild).
        // Feeding that into the subtract-round-cast turns into int.MinValue, and the next Math.Abs
        // throws ("negating the minimum value"). Let TryPatch decline and take the full pass.
        int dx = float.IsNaN(prev.X) ? 0 : (int)MathF.Round(prev.X - live.X);
        int dy = float.IsNaN(prev.Y) ? 0 : (int)MathF.Round(prev.Y - live.Y);
        int dn = 0;
        if (idx == LIdxTile && _dmgTileCount > 0 && _dmgTileAllInArea && !DirtyTiles.TileAllDirty)
        {
            int ax = (int)live.X, ay = (int)live.Y;
            for (int k = 0; k < _dmgTileCount && dn < _dmgRects.Length; k++)
            {
                var r = _dmgTiles[k];
                _dmgRects[dn++] = new Rectangle(r.X * 16 - ax, r.Y * 16 - ay, r.Width * 16, r.Height * 16);
            }
        }
        else if (idx == LIdxWall && _dmgWallCount > 0 && _dmgWallAllInArea && !DirtyTiles.WallAllDirty)
        {
            int ax = (int)live.X, ay = (int)live.Y;
            for (int k = 0; k < _dmgWallCount && dn < _dmgRects.Length; k++)
            {
                var r = _dmgWall[k];
                _dmgRects[dn++] = new Rectangle(r.X * 16 - ax, r.Y * 16 - ay, r.Width * 16, r.Height * 16);
            }
        }
        bool done = false;
        try { done = PatchScope.TryPatch(RtOf(idx), GpuLayerOf(idx), dx, dy, _dmgRects, dn, render); }
        catch (Exception e) { Logx.Warn("[patch] layer " + idx + ": " + e.Message); }
        if (!done)
        {
            // Full area. The Clear is NOT suppressed here (PatchScope.Active is false), so
            // vanilla starts from a blank target exactly as it would on any normal pass.
            render();
            PendingFullCover |= 1 << idx;
        }
        else if (dn > 0)
        {
            PendingBandDamageCover |= 1 << idx;
        }
        _layerAnchor[idx] = live;
        _renderedOnce[idx] = true;
        _framesSinceLayer[idx] = 0;
    }

    /// <summary>Layers that fell back to a full-area pass this frame, i.e. already cover every
    /// change unconditionally.</summary>
    internal static int PendingFullCover;
    /// <summary>Layers whose collected world-edit damage rects were repaired via PatchScope.</summary>
    internal static int PendingBandDamageCover;

    /// <summary>
    /// Forces the dispatcher to re-render all world RTs on the next arriving frame.
    /// </summary>
    internal static void MarkDirty()
    {
        _lastCamPos = new Vector2(float.NaN, float.NaN);
        _forcePass = true;
        _anchorValid = false;
        _safetyPendingMask = 0;
        _tile2Backoff = 0;
        for (int i = 0; i < GroupLayers; i++) _layerAnchor[i] = new Vector2(float.NaN, float.NaN);
        GroupThisPass = -1;
        // Only a managed mode has a consumer for the "everything changed" latch. In Vanilla mode
        // vanilla repaints every layer on its own ladder, and nothing ever calls ClearLatch here,
        // so latching was permanent: the first later switch to Adaptive saw all=3 and did a
        // needless full pass on top of the one MarkDirty already forces.
        if (Active && Mode != RtManagementMode.Vanilla) DirtyTiles.MarkAll();
    }

    /// <summary>
    /// Ask for a full pass WITHOUT destroying the recorded layer anchors and WITHOUT latching
    /// every dirty chunk. Used by the camera-off-edge guard: walk-repair (PatchScope strips)
    /// advances each layer's anchor continuously, so a stale <c>Main.sceneTilePos</c> only
    /// signals that this frame must re-rasterise - not that every layer must be re-anchored
    /// from scratch. MarkDirty() would NaN all three anchors and re-mark the whole world,
    /// turning a one-layer catch-up into the 9 ms three-layer spike.
    /// </summary>
    internal static void RequestSoftRebase()
    {
        _forcePass = true;
        GroupThisPass = -1;
    }

    /// <summary>
    /// EXPERIMENT (<c>RC_RT_FREEZE=1</c>, pushed into <see cref="HoldPasses"/> every frame by
    /// LightingSystem.OnDoDraw): render one full pass, then stop rendering the world layers
    /// entirely. The composite keeps placing the frozen render targets at the anchors they were
    /// recorded at.
    ///
    /// This is the one experiment the whole sticky-anchor / dirty-rect design rests on. Each
    /// layer RT is screen + 2*offScreenRange wide and is composited with
    /// Draw(tileTarget, sceneTilePos - screenPosition) (Main.cs:81478), so a camera that drifts
    /// away from the render anchor should be compensated EXACTLY by that offset - the picture
    /// must stay pixel-correct with nothing re-rendered, until the drift exceeds
    /// offScreenRange and the edge of the RT enters the screen.
    ///
    /// If the picture slides, shears, tears or shimmers instead, the assumption is false and a
    /// dirty-rect renderer must not be built on it. Verify by eye; the [stat] line prints the
    /// live drift so the observation can be tied to a number.
    /// </summary>
    private static bool _holdPasses;
    internal static bool HoldPasses
    {
        get => _holdPasses;
        set
        {
            if (_holdPasses == value) return;
            _holdPasses = value;
            // Re-arm on every transition so the experiment always starts from one real pass,
            // and resuming does not leave a stale image behind.
            _holdArmed = false;
            _forcePass = true;
        }
    }

    private static bool _holdArmed;

    /// <summary>Camera travel, in world pixels, since the pass that produced the image on
    /// screen. A dirty-rect renderer would have to keep this inside offScreenRange.</summary>
    internal static Vector2 Drift
        => float.IsNaN(_appliedAnchor.X) ? Vector2.Zero : LiveAnchor() - _appliedAnchor;

    /// <summary>
    /// Put the true render anchors back before the composite reads them, for the layers
    /// whose scene position is consumed inside DoDraw_WallsTilesNPCs
    /// (tileTarget Main.cs:81478, blackTarget :81609, wallTarget :81611, tile2Target :81517).
    /// On a frame where the pass ran this is a no-op: _appliedAnchor IS the live anchor.
    ///
    /// While the dispatcher is inactive (GI off this frame) no layer is intercepted, so
    /// vanilla rendered every target at the live camera and its own scene positions are the
    /// true anchors. They must not be replaced by the last managed ones.
    /// </summary>
    internal static void RestoreWorldAnchors()
    {
        if (!Active || Mode == RtManagementMode.Vanilla) return;
        // Per layer again: the tile layer may sit on an older anchor than the other three, and
        // each layer is composited at its OWN sceneXxxPos, so that is correct as long as the
        // recorded anchor is the one the content was actually rasterised with.
        if (!float.IsNaN(_layerAnchor[LIdxTile].X)) Main.sceneTilePos = _layerAnchor[LIdxTile];
        if (!float.IsNaN(_layerAnchor[LIdxTile2].X)) Main.sceneTile2Pos = _layerAnchor[LIdxTile2];
        if (!float.IsNaN(_layerAnchor[LIdxWall].X)) Main.sceneWallPos = _layerAnchor[LIdxWall];
    }

    /// <summary>
    /// Answer "everything must be rasterised" AND record it in the masks.
    ///
    /// The mask fields are what ExecuteManagedPass and the change-map consumption both read, so a
    /// path that returns "yes, pass" without filling them leaves them holding the PREVIOUS frame's
    /// value. That is how the forced pass after MarkDirty() ended up rendering a stale mask (often
    /// none at all) while still setting _anchorValid, after which the all-dirty flag never got
    /// consumed and every frame re-rasterised everything.
    /// </summary>
    private static bool ForceFullPass()
    {
        _fullMask = ActiveLayers;
        _bandMask = 0;
        _rebase = true;
        _renderMask = ActiveLayers;
        _safetyPendingMask = 0;
        return true;
    }

    /// <summary>Decide which layers this frame must rasterise (and how) and record it in the
    /// masks. Called once per world-layer call; the frame is settled after the first answer.</summary>
    private static bool PassWanted()
    {
        // No `if (!Active) return true;` here: both callers (ShouldIntercept,
        // TryDispatchBeforeWater) already return before reaching this for an inactive dispatcher,
        // so the branch was unreachable - and a "wanted" answer that skips the mask bookkeeping is
        // exactly the stale-mask failure ForceFullPass() documents.
        if (_forcePass || Main.renderNow) return ForceFullPass();
        if (Main.gameMenu || Main.drawToScreen) return ForceFullPass();
        if (float.IsNaN(_appliedAnchor.X)) return ForceFullPass();
        if (HoldPasses && _holdArmed) return false;   // experiment: freeze after the first pass

        int refresh = Math.Clamp(RefreshFrames, 1, 8);
        if (Mode == RtManagementMode.Adaptive) refresh = Math.Clamp(refresh + 2, 2, 10);

        bool forceAll = _forcePass || !_anchorValid;
        Vector2 live = LiveAnchor();
        // 50% of offScreenRange (160 px at off=320, 96 px at off=192): keeps non-bandable layers
        // (walls) well inside the GI margin even at zoom=1.0 / margin=12 so GWall never clamps
        // close to the visible edge during fast movement, while still skipping ~98% of wall draws.
        float driftLimit = Math.Max(16f, Main.offScreenRange * 0.50f);
        float jumpLimit = MathF.Max(driftLimit * 2f, Main.offScreenRange + 128f);
        if (_anchorValid && (MathF.Abs(live.X - _sharedAnchor.X) >= jumpLimit ||
            MathF.Abs(live.Y - _sharedAnchor.Y) >= jumpLimit))
            return ForceFullPass();
        int quantum = Math.Max(1, AnchorQuantumPx);

        // Sticky scheduling is what makes a layer's anchor allowed to lag the camera at all; the
        // patcher needs the same permission, so enabling it implies sticky.
        //
        // Adaptive ("增量绘制") IS sticky by definition, and must be even with the two experimental
        // sub-rows off: otherwise mode 2 with default sub-rows put all three layers in _fullMask
        // on every frame (~9.3 ms, 3x slower than vanilla). Mode 1 (Force Redraw / FullSync) keeps
        // the old meaning - it is only sticky when the user explicitly asks for it.
        bool stickyMode = Mode == RtManagementMode.Adaptive || StickyLayers || PatchScope.Enabled;

        // A REBASE-FORCED full pass re-rasterises everything: something forced it (resize, zoom,
        // teleport, RT rebuild), the safety net came due, or the world changed under the layers.
        // NOTE: world edits force a FULL pass, not a rectangle repair. The GI companion buffer is a
        // second 1:1 surface rebuilt from the captured vertex stream, and a band/rect repair only
        // produces that strip of vertices - so patching the RT alone leaves the albedo (and hence
        // the lighting) behind. "The blocks refreshed but the G-buffer did not follow" is exactly
        // that. Making the companion follow would need the same rect surgery plus an integer texel
        // shift of that surface; until that exists, edits take the honest full pass.
        bool wallDirty = WallDirty();
        bool tileDirty = TileDirty();
        bool tile2Dirty = Tile2Dirty();
        bool forceAllLayers = forceAll || !stickyMode;
        if (stickyMode && !forceAllLayers && _framesSinceFull >= SafetyFullFrames)
        {
            // Spread the 10s safety full-refresh across 3 frames (Tile -> Wall -> Tile2) instead
            // of hitting a single 15ms multi-layer burst.
            _safetyPendingMask = ActiveLayers;
            _framesSinceFull = 0;
        }

        // Pre-probe whether world-edit damage on bandable layers (Tile / Wall) fits cleanly inside
        // PatchScope's dirty-rect budget so routine block mining/placing repairs only the affected
        // 16x16-tile chunks in lockstep with GTile/GWall instead of triggering a full-screen redraw.
        bool canBandTileEdit = false;
        bool canBandWallEdit = false;
        if (PatchScope.Enabled && !forceAllLayers && (tileDirty || wallDirty)
            && PatchScope.DrawableTileRect(out int dtx, out int dty, out int dtw, out int dth))
        {
            if (tileDirty && !DirtyTiles.TileAllDirty)
                canBandTileEdit = Collect(DirtyTiles.CollectTileRects, dtx, dty, dtw, dth, _dmgTiles, out bool allTileIn) > 0 && allTileIn;
            if (wallDirty && PatchScope.WallRangeHooked && !DirtyTiles.WallAllDirty)
                canBandWallEdit = Collect(DirtyTiles.CollectWallRects, dtx, dty, dtw, dth, _dmgWall, out bool allWallIn) > 0 && allWallIn;
        }

        int wantFull = 0;
        int wantBand = 0;
        int urgentMask = 0;
        float urgentLimit = MathF.Max(driftLimit + 32f, Main.offScreenRange * 0.72f);

        for (int i = 0; i < GroupLayers; i++)
        {
            if (i == LIdxWater) continue;    // liquids are always a pass-through layer

            bool layerDirty = i == LIdxWall ? wallDirty : (i == LIdxTile2 ? tile2Dirty : tileDirty);
            bool safetyDue = (_safetyPendingMask & (1 << i)) != 0;
            bool uninitialized = !_renderedOnce[i] || float.IsNaN(_layerAnchor[i].X);
            if (forceAllLayers || uninitialized)
            {
                wantFull |= 1 << i;
                urgentMask |= 1 << i;
                continue;
            }

            Vector2 d = live - _layerAnchor[i];
            float moved = MathF.Max(MathF.Abs(d.X), MathF.Abs(d.Y));
            if (moved >= urgentLimit) urgentMask |= 1 << i;

            if (safetyDue)
            {
                wantFull |= 1 << i;
                continue;
            }

            if (layerDirty)
            {
                bool canBandEdit = (i == LIdxTile && canBandTileEdit) || (i == LIdxWall && canBandWallEdit);
                if (canBandEdit && IsBandable(i))
                {
                    Vector2 ca = CompanionAnchorOf(i);
                    float maxBandMove = MathF.Min(224f, Main.offScreenRange * 0.70f);
                    bool companionSynced = ca != Vector2.Zero
                        && MathF.Abs(MathF.Floor(ca.X) - _layerAnchor[i].X) <= 0.5f
                        && MathF.Abs(MathF.Floor(ca.Y) - _layerAnchor[i].Y) <= 0.5f;
                    if (companionSynced && moved < maxBandMove)
                    {
                        wantBand |= 1 << i;
                        continue;
                    }
                }
                wantFull |= 1 << i;
                continue;
            }

            if (!_staticLayer[i])
            {
                // Stationary Tile2 adaptive backoff: if consecutive passes at the same anchor were
                // bit-identical (no animated torches/lanterns in view), stretch the refresh interval
                // up to 48 ticks while camera stays stationary; reset immediately on movement.
                int effectiveRefresh = refresh;
                if (i == LIdxTile2)
                {
                    if (moved >= quantum) _tile2Backoff = 0;
                    else if (_tile2Backoff > refresh) effectiveRefresh = _tile2Backoff;
                }
                if (_framesSinceLayer[i] >= effectiveRefresh || moved >= driftLimit)
                {
                    wantFull |= 1 << i;
                    continue;
                }
                continue;
            }

            // Solid tiles (and walls when IL_WallDrawing.DrawWalls is hooked): repair the exposed
            // strips in lockstep with the companion G-buffer instead of re-rasterising the layer.
            if (PatchScope.Enabled && IsBandable(i))
            {
                // Strip step: 40% of offScreenRange capped at 128 px (8 tiles at off=320, ~5 tiles
                // at off=192). Keeps anchors tight during fast lerps and preserves off-screen GI margin.
                float stripStep = MathF.Max(quantum, MathF.Min(128f, Main.offScreenRange * 0.40f));
                if (moved < stripStep) continue;

                // PatchScope shifts and scissor-repaints BOTH the vanilla RT and its companion
                // G-buffer in lockstep. Only allow a band repair if the companion is already
                // anchored to this layer's previous anchor (within 1 px) and the single-step jump
                // is moderate; otherwise take a full pass so both surfaces re-sync cleanly.
                Vector2 ca = CompanionAnchorOf(i);
                float maxBandMove = MathF.Min(224f, Main.offScreenRange * 0.70f);
                bool companionSynced = ca != Vector2.Zero
                    && MathF.Abs(MathF.Floor(ca.X) - _layerAnchor[i].X) <= 0.5f
                    && MathF.Abs(MathF.Floor(ca.Y) - _layerAnchor[i].Y) <= 0.5f;
                if (!companionSynced || moved >= maxBandMove)
                {
                    wantFull |= 1 << i;
                    continue;
                }
                wantBand |= 1 << i;
                continue;
            }

            // Fallback when PatchScope is disabled or WallRangeHooked is false.
            if (moved >= driftLimit)
                wantFull |= 1 << i;
        }

        int wantAny = wantFull | wantBand;
        if (wantAny == 0)
        {
            _fullMask = 0;
            _bandMask = 0;
            _rebase = false;
            _renderMask = 0;
            return false;
        }

        if (stickyMode && !forceAllLayers)
        {
            // On renderCount == 2 vanilla is about to execute RenderBackground() (~2-6 ms) on this
            // frame. Defer routine non-urgent/non-dirty managed work by 1 frame so RenderBackground
            // runs on its own frame instead of stacking onto a Tile/Wall pass.
            bool bgFrame = Main.renderCount == 2 && !_bgRenderedThisFrame;
            if (bgFrame && urgentMask == 0 && !tileDirty && !tile2Dirty && !wallDirty)
            {
                _fullMask = 0;
                _bandMask = 0;
                _rebase = false;
                _renderMask = 0;
                return false;
            }

            // Per-frame heavy-layer budget: run at most ONE primary layer per normal frame so
            // Tile + Wall + Tile2 never pile up into a 12-16 ms CPU spike. Every layer composites
            // at its own sceneXxxPos anchor, so a 1-frame stagger is visually seamless.
            int keep = urgentMask;
            const int mTile = 1 << LIdxTile;
            const int mTile2 = 1 << LIdxTile2;
            const int mWall = 1 << LIdxWall;

            if ((wantAny & mTile) != 0)
            {
                keep |= mTile;
                // On a real tile edit, keep Tile2 (and Wall when wallDirty was tripped by a tile
                // revealing a WallDrawing.FullTile-culled wall) paired with Tile so solid,
                // non-solid, and newly exposed walls update atomically without a 1-frame hole.
                if ((tileDirty || tile2Dirty) && (wantAny & mTile2) != 0) keep |= mTile2;
                if (tileDirty && wallDirty && (wantAny & mWall) != 0) keep |= mWall;
            }
            else if ((wantAny & mWall) != 0)
            {
                keep |= mWall;
            }
            else if ((wantAny & mTile2) != 0)
            {
                keep |= mTile2;
            }

            wantFull &= keep;
            wantBand &= keep;
        }

        _fullMask = wantFull;
        _bandMask = wantBand;
        _rebase = forceAllLayers;
        _renderMask = _fullMask | _bandMask;

        // A pass with nothing to rasterise still has to be reported as "no pass", so the
        // dispatcher takes its cheap skip path instead of paying a hook round trip.
        return _renderMask != 0;
    }

    /// <summary>
    /// Evaluates whether an incoming call to RenderTiles/RenderWalls/etc. from vanilla should be
    /// intercepted (returning true) or passed through (returning false).
    /// </summary>
    internal static bool ShouldIntercept(Main self, CaptureLayer layer)
    {
        if (!Active || Mode == RtManagementMode.Vanilla)
            return false;

        // If this invocation originates from inside our own managed pass, allow it through!
        if (InManagedPass)
            return false;

        // Liquids ALWAYS pass through. Not because of the camera - DrawLiquid builds its offset as
        // (offScreenRange) - Main.screenPosition (Main.cs:74175), the same content frame as tiles -
        // but because LiquidRenderer keeps a SCROLLING cache: PrepareDraw(drawArea) is how it
        // learns the camera moved and shifts that cache (Main.cs:74141). Suppressing most of its
        // calls therefore freezes the cache while the camera keeps going, and the layer comes back
        // displaced by exactly the accumulated drift - the "liquid sits a few tiles off while
        // moving" symptom. Letting vanilla drive it restores its own 1-in-4 schedule.
        if (layer == CaptureLayer.Water)
            return false;

        TotalInterceptedCalls++;

        // A pass already ran, or this frame was already settled as a skip. Everything is
        // suppressed in that case EXCEPT the background when it has NOT actually been rendered
        // this frame: RenderBackground() renders BOTH backWaterTarget and backgroundTarget, and
        // vanilla unconditionally assigns Main.sceneBackgroundPos right after it returns
        // (Main.cs:79380/79416/79443), which is consumed BEFORE DoDraw_WallsTilesNPCs
        // (Main.cs:79760/79783). Suppressing RenderBackground() when ExecuteManagedPass did not
        // render the background this pass leaves backWaterTarget at an old camera anchor while
        // sceneBackgroundPos jumps to the live camera, flashing a displaced unlit liquid copy into
        // open sky/air.
        if (FrameExecuted)
        {
            if (layer == CaptureLayer.None)
                return _bgRenderedThisFrame;
            return true;
        }

        if (PassWanted())
        {
            FrameExecuted = true;
            PassRanThisFrame = true;
            long t0 = RcProfiler.Stamp();
            ExecuteManagedPass(self);
            RcProfiler.AddRtFrameTicks(RcProfiler.Stamp() - t0);
            RcProfiler.AddRtPass();
            TotalDispatches++;
            _passesThisSecond++;
            // If RenderBackground() itself triggered this managed pass (e.g. LegacyEngine.Mode != 0
            // on renderCount == 2) and ExecuteManagedPass skipped _callRenderBackground, let vanilla's
            // RenderBackground() run so backWaterTarget matches the sceneBackgroundPos vanilla is
            // about to write.
            return layer != CaptureLayer.None || _bgRenderedThisFrame;
        }

        // Throttled frame, nothing to do: let vanilla render the background itself, and
        // suppress the expensive layers, whose anchors we put back before the composite.
        if (layer == CaptureLayer.None)
            return false;

        FrameExecuted = true;
        TotalSkippedFrames++;
        _skipsThisSecond++;
        return true;
    }

    /// <summary>Record that vanilla's RenderBackground() ran on a pass-through frame so
    /// subsequent managed passes do not re-render the background prematurely and a second
    /// RenderBackground() in the same frame can be suppressed.</summary>
    internal static void NotifyBackgroundRendered()
    {
        _bgRenderedThisFrame = true;
    }

    /// <summary>
    /// On vanilla's <c>renderCount == 1</c> frames (25% of all frames), <c>Main.DoDraw</c> only
    /// invokes <c>RenderWater()</c> unless <c>renderNow</c> is set. Because Water passes through
    /// <see cref="ShouldIntercept"/>, the dispatcher used to have a 1-frame blind spot on those
    /// frames, letting a fast camera (Rod of Discord lerp / dash) overshoot strip/drift budgets.
    /// Evaluating the dispatcher right before <c>RenderWater</c> closes that gap and ensures
    /// <c>LiquidEdgeRenderer</c> always samples an up-to-date <c>tileTarget</c>.
    /// </summary>
    internal static void TryDispatchBeforeWater(Main self)
    {
        if (!Active || Mode == RtManagementMode.Vanilla || InManagedPass || FrameExecuted)
            return;
        if (PassWanted())
        {
            FrameExecuted = true;
            PassRanThisFrame = true;
            long t0 = RcProfiler.Stamp();
            ExecuteManagedPass(self);
            RcProfiler.AddRtFrameTicks(RcProfiler.Stamp() - t0);
            RcProfiler.AddRtPass();
            TotalDispatches++;
            _passesThisSecond++;
        }
        else
        {
            FrameExecuted = true;
            TotalSkippedFrames++;
            _skipsThisSecond++;
        }
    }

    /// <summary>
    /// Executes all world RT rendering passes under a single uniform camera anchor.
    /// </summary>
    internal static void ExecuteManagedPass(Main self)
    {
        InManagedPass = true;
        // Start a fresh capture pass anchor so FrameCamPos is guaranteed to snapshot this pass's
        // live Main.screenPosition (never carried over from an earlier water/dynamic call).
        DrawCaptureSystem.EndPass();
        Vector2 initialScreenPos = Main.screenPosition;
        Vector2 targetAnchor = LiveAnchor();
        // The live anchor this pass actually rasterises at. RenderTimed always renders at the
        // LIVE camera and records that per layer; targetAnchor is later overwritten with the
        // shared (possibly lagging) anchor, so the live value has to be kept separately (B7).
        Vector2 passAnchor = targetAnchor;

        // Consume the one-shot signals: this pass supersedes them.
        bool forceAll = _forcePass;
        _forcePass = false;

        // Advance _sharedAnchor whenever the primary tile layer moves (rebase, band repair, or
        // tile full pass) so jumpLimit and Drift always track the real tile anchor.
        if (_rebase || forceAll || !_anchorValid || _bandMask != 0
            || (_fullMask & (1 << LIdxTile)) != 0 || _fullMask == ActiveLayers)
        {
            _sharedAnchor = targetAnchor;
            _anchorValid = true;
        }
        targetAnchor = _sharedAnchor;

        int mask = _fullMask | _bandMask;
        GroupThisPass = mask;
        PendingFullCover = 0;
        PendingBandDamageCover = 0;
        CollectDamage();
        bool InGroup(int idx) => (mask & (1 << idx)) != 0;
        bool InFull(int idx) => (_fullMask & (1 << idx)) != 0;
        Vector2 pendingAnchor = _sharedAnchor;
        float pendingZoom = ZoomX();
        int pendingW = Main.screenWidth;
        int pendingH = Main.screenHeight;
        bool passSucceeded = false;

        using var totalScope = RcProfiler.Measure(ProfileMetric.Cpu_ManagedRtTotal);
        try
        {
            // 1. Solid Tiles & Black Void Mask
            if (InGroup(LIdxTile))
            {
                if (InFull(LIdxTile)) RenderTimed(LIdxTile,
                    () => { _callRenderTiles(self); Main.sceneTilePos = passAnchor; });
                else RenderTimedBand(LIdxTile,
                    () => { _callRenderTiles(self); Main.sceneTilePos = passAnchor; }, passAnchor);
            }

            // 2. Background (backWaterTarget + backgroundTarget):
            // Only invoke inside ExecuteManagedPass on a forced rebase (teleport, resize, zoom,
            // Main.renderNow). On normal movement/refresh passes, vanilla's renderCount == 2 ladder
            // (plus its >offScreenRange fallback) already runs RenderBackground() on its own
            // dedicated frame via ShouldIntercept(None) pass-through - avoiding stacking 2-6 ms of
            // RenderBackground() on top of a Tile/Wall pass.
            if (forceAll)
            {
                Vector2 bgScreen = Main.screenPosition;
                _callRenderBackground(self);
                // Match vanilla's exact float formula (Main.cs:79380/79416) and DrawLiquid's
                // float drawOffset (offScreenRange - screenPosition) so backWaterTarget stays
                // sub-pixel aligned with waterTarget.
                Main.sceneBackgroundPos = bgScreen - OffVec;
                _bgRenderedThisFrame = true;
                // Restore screenPosition if vanilla's RenderBackground mutated it
                if (Main.screenPosition != initialScreenPos)
                {
                    Main.screenPosition = initialScreenPos;
                }
            }

            // 3. Background Walls - same frame convention as tiles, so it may be re-framed:
            // WallDrawing captures Main.screenPosition ONCE into a local at entry
            // (WallDrawing.cs:172) and positions every sprite as
            // i*16 - (int)screenPosition + offScreenRange (:280), i.e. content origin
            // (int)screenPosition - off. Same as tiles, minus the zoom term.
            if (InGroup(LIdxWall))
            {
                if (InFull(LIdxWall)) RenderTimed(LIdxWall,
                    () => { _callRenderWalls(self); Main.sceneWallPos = passAnchor; });
                else RenderTimedBand(LIdxWall,
                    () => { _callRenderWalls(self); Main.sceneWallPos = passAnchor; }, passAnchor);
            }

            // 4. Non-solid Tiles, Furniture, Torches & Crystals - RenderTiles2 runs the very same
            // TileDrawing.Draw as the solid layer, so it shares the tile frame exactly. It simply
            // needs refreshing more often because its content animates.
            if (InGroup(LIdxTile2))
            {
                if (InFull(LIdxTile2)) RenderTimed(LIdxTile2,
                    () => { _callRenderTiles2(self); Main.sceneTile2Pos = passAnchor; });
                else RenderTimedBand(LIdxTile2,
                    () => { _callRenderTiles2(self); Main.sceneTile2Pos = passAnchor; }, passAnchor);
            }

            // 5. Liquids are NOT rendered here: they are a pass-through layer (ShouldIntercept),
            // because LiquidRenderer's scrolling cache needs every one of vanilla's calls.
            _ = LIdxWater;

            // Consume the change marks only for the layers that were rasterised over their WHOLE
            // drawable area this pass. A band repair covers a strip, not the damage, so it
            // consumes nothing; a mark in the outer margin stays set until the camera brings it
            // in.
            //
            // A full pass covers the whole drawable rectangle, so the honest consumption bound is
            // that rectangle, not the <=12 merged damage rects (B5): chunks that were dirty
            // outside the collected rects used to stay marked, re-triggering a full pass on the
            // very next frame. ClearArea only drops chunks COMPLETELY inside the rectangle, so an
            // edit in the outer margin is still picked up when the camera reaches it.
            int full = _fullMask | PendingFullCover;
            _safetyPendingMask &= ~full;
            if ((full & (1 << LIdxTile)) != 0)
            {
                if (_dmgTileCount > 0) DirtyTiles.ClearTileRects(_dmgTiles, _dmgTileCount);
                if (_dmgAreaValid) DirtyTiles.ClearTileArea(_dmgX, _dmgY, _dmgW, _dmgH);
            }
            else if ((PendingBandDamageCover & (1 << LIdxTile)) != 0 && _dmgTileCount > 0)
            {
                DirtyTiles.ClearTileRects(_dmgTiles, _dmgTileCount);
            }

            if ((full & (1 << LIdxTile2)) != 0 && _dmgAreaValid)
            {
                DirtyTiles.ClearTile2Area(_dmgX, _dmgY, _dmgW, _dmgH);
            }

            if ((full & (1 << LIdxWall)) != 0)
            {
                if (_dmgWallCount > 0) DirtyTiles.ClearWallRects(_dmgWall, _dmgWallCount);
                if (_dmgAreaValid) DirtyTiles.ClearWallArea(_dmgX, _dmgY, _dmgW, _dmgH);
            }
            else if ((PendingBandDamageCover & (1 << LIdxWall)) != 0 && _dmgWallCount > 0)
            {
                DirtyTiles.ClearWallRects(_dmgWall, _dmgWallCount);
            }

            if (full == ActiveLayers)
            {
                _framesSinceFull = 0;
                _sharedAnchor = passAnchor;
                pendingAnchor = passAnchor;
                DirtyTiles.ClearLatch();
            }
            // Deliberately NOT a blanket grid clear (the retired DirtyTiles.ClearAll): a full pass
            // covers each layer's DRAWABLE area, not the whole world, so blanket-clearing would
            // silently drop edits that were made outside it (they would come into view later still
            // showing their old pixels).

            // Commit the applied anchor/viewport only after the pass completes, so an exception
            // mid-pass cannot leave RestoreWorldAnchors positioning unrendered RTs at the new anchor.
            _appliedAnchor = pendingAnchor;
            _appliedZoom = pendingZoom;
            _appliedW = pendingW;
            _appliedH = pendingH;
            passSucceeded = true;
        }
        catch (Exception ex)
        {
            _forcePass = true;
            Logx.Warn($"ManagedRtDispatcher execution failed: {ex}");
        }
        finally
        {
            InManagedPass = false;
            // Arm the freeze experiment only after a pass that actually completed, so a throw
            // mid-pass does not leave the world image frozen at a half-rendered state.
            if (passSucceeded && HoldPasses) _holdArmed = true;
        }
    }
}
