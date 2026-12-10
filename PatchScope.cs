using System;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using RadianceCascadesTML.Gpu;
using Terraria;
using Terraria.GameContent;
using Terraria.GameContent.Drawing;

namespace RadianceCascadesTML;

/// <summary>
/// Rectangular repair of a world layer render target, WITHOUT reimplementing vanilla's layer
/// renderer.
///
/// WHY THIS SHAPE
///   The layer RTs are albedo: with <see cref="VanillaLightStripper"/> active every light query
///   used by the tile/wall draw returns white, so a texel only changes when the tile/wall
///   appearance changes or when the camera anchor moves. That makes the RTs legitimately
///   persistent - and therefore makeable in parts. (The invariants are written up in
///   HANDOFF.md, section 5.)
///
///   The naive way to exploit that is to copy Main.RenderTiles and clear only part of the target.
///   That is rejected: the copy is a second implementation of the most intricate draw path in the
///   game, and every future vanilla/tML change silently invalidates it. Instead vanilla's own body
///   runs, unmodified, once per rectangle, with four knobs applied around it:
///
///     1. GraphicsDevice.Clear is dropped while <see cref="Active"/>, so the RT survives.
///     2. The rasterizer state is swapped for a scissor-enabled twin, so nothing outside the
///        rectangle is written - including the parts vanilla emits outside the tile range
///        (PreDrawTiles' dynamism list, tile entities, trees whose trunk is left of the rect).
///        That also makes vanilla's range overhang (TileDrawing.cs:546-548) irrelevant.
///     3. GetScreenDrawArea is intersected with the rectangle, so the tile loop visits a
///        fraction of the cells.
///     4. The rectangle is erased to transparent first (an opaque-blended quad, not a
///        ClearRenderTargetView), or a removed tile would leave a ghost.
///
///   The result is the identical code at the identical place, just clipped. That is the whole
///   correctness argument, and it is why pixel-equality is cheap to believe here.
/// </summary>
internal static class PatchScope
{
    /// <summary>True while a patch rectangle is being drawn (consumed by the Clear and rasterizer
    /// hooks, TileDrawFastPath, and WallDrawing range IL hook).</summary>
    internal static bool Active { get; private set; }

    /// <summary>GPU layer index currently being band-patched (e.g. LayerGbuffer.Tile or LayerGbuffer.Wall), or -1.</summary>
    internal static int ActiveGpuLayer { get; private set; } = -1;

    /// <summary>True when IL_WallDrawing.DrawWalls succeeded so Wall strip scrolling and full-pass
    /// RT-bound clamping are active. Fail-closed: false keeps Wall on vanilla full passes.</summary>
    internal static bool WallRangeHooked { get; private set; }

    /// <summary>Zero-based index of the band currently being drawn inside <see cref="TryPatch"/>.</summary>
    internal static int BandIndex { get; private set; }

    /// <summary>Scissor rectangle (in layer-RT pixels) of the band currently being drawn.</summary>
    internal static Rectangle CurrentBand { get; private set; }

    /// <summary>Panel switch. Off = every pass is full-area, i.e. the pre-dirty-rect behaviour.
    /// Starts OFF and is driven from the panel every frame (row [37]).</summary>
    internal static bool Enabled = false;

    /// <summary>
    /// Optional native D3D11 fast path for <see cref="RtScroll"/>, wired from LightingSystem when
    /// the GPU host exists: copies only the overlapping box with two CopySubresourceRegion calls
    /// instead of binding two render targets and drawing two full-target SpriteBatch quads.
    /// Returning false falls back to the SpriteBatch path (never a correctness dependency).
    /// </summary>
    internal static Func<RenderTarget2D, int, int, bool> NativeShift;

    /// <summary>
    /// Single-copy ping-pong scroll for vanilla RTs (tileTarget / wallTarget): copies overlap into
    /// a spare RenderTarget2D with 1 CopySubresourceRegion and swaps the Main.instance field,
    /// returning the newly active RenderTarget2D (or null to fall back to RtScroll.Shift).
    /// </summary>
    internal static Func<int, RenderTarget2D, int, int, RenderTarget2D> NativeShiftSwap;

    /// <summary>
    /// Hardware partial-rect clear via D3D11.1 ID3D11DeviceContext1.ClearView on the vanilla RT,
    /// eliminating SpriteBatch.Begin/Draw(MagicPixel)/End + SetRenderTarget churn in Erase().
    /// </summary>
    internal static Func<RenderTarget2D, int, int, int, int, bool> NativeEraseRect;

    /// <summary>
    /// Lockstep GPU shift for the layer's companion G-buffer (LayerGbuffer._layer[gpuLayerIdx]),
    /// wired from LightingSystem. Required for band repairs: if the companion cannot be shifted
    /// with the vanilla RT, TryPatch declines and falls back to a full pass so GTile/GTile2 can
    /// never lag behind tileTarget/tile2Target.
    /// </summary>
    internal static Func<int, int, int, int, int, bool> ShiftCompanion;

    /// <summary>
    /// Extra tiles visited around a rectangle for solid tiles (LIdxTile / solidLayer=true).
    /// Trees/vines/canopies live in RenderTiles2 (solidLayer=false) and PostDrawTiles, which take
    /// full passes; solid blocks are 16x16 with at most 2-3 tiles of overhang (slopes/moss/traps),
    /// so +/-4 tiles is lossless while cutting strip scan area by 47-69% vs the old 12x24 tree pad.
    /// Walls are 32x32 centered on 16x16 cells (+/-8 px = 0.5 tile), so +/-2 tiles is lossless.
    /// </summary>
    internal static int RangePadX = 4;
    internal static int RangePadY = 4;
    internal static int WallPad = 2;

    internal static long BandPasses, BandRects, Failures;

    /// <summary>Clear calls dropped since install. MUST be non-zero once a band pass has run;
    /// a zero here means the detour is not being reached (JIT inlining) and the executor must
    /// stay disabled, because a band repair would blank the entire target.</summary>
    internal static long ClearSuppressed;
    internal static string HookReport { get; private set; } = "none";

    private const int MaxBands = 10;
    private static readonly Rectangle[] _bands = new Rectangle[MaxBands];
    private static int _bandCount;
    private static RenderTarget2D _rt;

    private static Rectangle _dv;
    private static void AddBand(Rectangle r)
    {
        if (_bandCount >= MaxBands) return;
        r = Rectangle.Intersect(r, _dv);
        if (r.Width <= 0 || r.Height <= 0) return;
        _bands[_bandCount++] = r;
    }

    /// <summary>
    /// The world rectangle vanilla's tile loop can actually emit for, mirrored from
    /// TileDrawing.GetScreenDrawArea including the 2-tile widening our own hook adds
    /// (TileDrawFastPath.OnGetScreenDrawArea). Mirrored rather than queried because the strip has
    /// to be known BEFORE the draw runs.
    /// </summary>
    internal const int WorldBorderPad = 4;

    internal static void ClampTileBounds(ref int firstX, ref int firstY, ref int lastX, ref int lastY)
    {
        int maxX = Main.maxTilesX - WorldBorderPad;
        int maxY = Main.maxTilesY - WorldBorderPad;
        firstX = Math.Clamp(firstX, WorldBorderPad, maxX);
        lastX = Math.Clamp(lastX, WorldBorderPad, maxX);
        firstY = Math.Clamp(firstY, WorldBorderPad, maxY);
        lastY = Math.Clamp(lastY, WorldBorderPad, maxY);
    }

    private static void DrawableWorld(out int l, out int r, out int t, out int b)
    {
        float z = Main.GameViewMatrix?.Zoom.X ?? 1f;
        if (z <= 0.05f || z > 8f) z = 1f;
        float tx = Main.screenWidth * 0.5f - Main.screenWidth * 0.5f / z;
        float ty = Main.screenHeight * 0.5f - Main.screenHeight * 0.5f / z;
        float ox = Main.offScreenRange - tx;   // vanilla passes offScreenRange + (Unscaled - Scaled)
        float oy = Main.offScreenRange - ty;
        Vector2 sp = Main.screenPosition;

        int fx = (int)((sp.X - ox) / 16f - 1f) - 2;
        int lx = (int)((sp.X + Main.screenWidth + ox) / 16f) + 2 + 2;
        int fy = (int)((sp.Y - oy) / 16f - 1f) - 2;
        int ly = (int)((sp.Y + Main.screenHeight + oy) / 16f) + 5 + 2;
        // Mirror TileDrawFastPath.OnGetScreenDrawArea's full-RT widening so _dv spans [0..rtW]x[0..rtH]
        // (clipped only at literal world edges) even when zoom > 1.0.
        if (TileDrawFastPath.Active && !Main.drawToScreen)
        {
            var rt = Main.instance?.tileTarget;
            if (rt != null && !rt.IsDisposed && rt.Width > 0 && rt.Height > 0)
            {
                float originX = MathF.Floor(sp.X) - Main.offScreenRange;
                float originY = MathF.Floor(sp.Y) - Main.offScreenRange;
                int rtFx = (int)MathF.Floor(originX / 16f);
                int rtLx = (int)MathF.Ceiling((originX + rt.Width) / 16f);
                int rtFy = (int)MathF.Floor(originY / 16f);
                int rtLy = (int)MathF.Ceiling((originY + rt.Height) / 16f);
                if (rtFx < fx) fx = rtFx;
                if (rtLx > lx) lx = rtLx;
                if (rtFy < fy) fy = rtFy;
                if (rtLy > ly) ly = rtLy;
            }
        }
        ClampTileBounds(ref fx, ref fy, ref lx, ref ly);
        l = fx * 16; r = lx * 16; t = fy * 16; b = ly * 16;
    }

    /// <summary>The drawable rectangle as a tile rect, optionally inset. Used to bound the edit
    /// damage query: a rectangle outside what the loop can emit must not be collected (it could
    /// not be repainted, and clearing its mark would leave the stale pixels forever).</summary>
    internal static bool DrawableTileRect(out int tx, out int ty, out int tw, out int th, int insetTiles = 0)
    {
        tx = ty = tw = th = 0;
        if (Main.maxTilesX <= 0) return false;
        DrawableWorld(out int l, out int r, out int t, out int b);
        int pad = insetTiles * 16;
        tx = Math.Max(0, (l + pad) / 16);
        ty = Math.Max(0, (t + pad) / 16);
        tw = Math.Max(0, (r - pad) / 16 - tx);
        th = Math.Max(0, (b - pad) / 16 - ty);
        return tw > 0 && th > 0;
    }

    /// <summary>Tile range the current rectangle covers, already padded. Read by
    /// TileDrawFastPath.OnGetScreenDrawArea.</summary>
    internal static int Tx0, Ty0, Tx1, Ty1;
    internal static bool RangeValid;

    // ---- installed state ---------------------------------------------------
    private static readonly System.Collections.Generic.List<Hook> _clearHooks = new();
    private static Hook _rasterHook;
    private static RasterizerState _scissorState;
    private static RasterizerState _savedRasterizer;
    private static Rectangle _savedScissor;

    // MonoMod convention: the hook's first parameter carries the ORIGINAL method's signature
    // (target parameters only - no leading delegate), the rest are the target's parameters.
    private delegate void Clear1(Action<GraphicsDevice, Color> orig, GraphicsDevice self, Color color);
    private delegate void Clear2(Action<GraphicsDevice, ClearOptions, Color, float, int> orig,
        GraphicsDevice self, ClearOptions options, Color color, float depth, int stencil);
    private delegate void Clear3(Action<GraphicsDevice, ClearOptions, Vector4, float, int> orig,
        GraphicsDevice self, ClearOptions options, Vector4 color, float depth, int stencil);
    private delegate void RasterSetHook(Action<GraphicsDevice, RasterizerState> orig,
        GraphicsDevice self, RasterizerState value);

    internal static void Install(Action<string> log)
    {
        var bound = new System.Text.StringBuilder();

        // ALL THREE Clear overloads are hooked, and the important one is the 4-argument
        // (ClearOptions, Vector4, float, int) form: FNA's Clear(Color) is 30 IL bytes and
        // Clear(ClearOptions, Color, float, int) is 18, so either can be inlined into
        // Main.RenderTiles by the JIT - and a MonoMod detour cannot see an inlined call. The
        // 92-byte Vector4 form cannot be inlined and is what both of the others end up calling,
        // so suppressing there catches the clear no matter which of the three was inlined.
        HookClear(log, bound, new[] { typeof(Color) });
        HookClear(log, bound, new[] { typeof(ClearOptions), typeof(Color), typeof(float), typeof(int) });
        HookClear(log, bound, new[] { typeof(ClearOptions), typeof(Vector4), typeof(float), typeof(int) });

        try
        {
            PropertyInfo rs = typeof(GraphicsDevice).GetProperty("RasterizerState",
                BindingFlags.Public | BindingFlags.Instance);
            MethodInfo setter = rs?.GetSetMethod(nonPublic: false);
            if (setter != null)
            {
                _scissorState = new RasterizerState
                {
                    // Mirror the state SpriteBatch.Begin()/TileBatch.Begin() push by default, so
                    // the only difference the draw sees is the scissor being on.
                    CullMode = CullMode.CullCounterClockwiseFace,
                    FillMode = FillMode.Solid,
                    MultiSampleAntiAlias = true,
                    ScissorTestEnable = true,
                };
                _rasterHook = new Hook(setter, (RasterSetHook)OnSetRasterizerState);
                bound.Append("RasterizerState ");
            }
            else log?.Invoke("[patch] GraphicsDevice.RasterizerState setter not found - no clipping");
        }
        catch (Exception e) { log?.Invoke("[patch] rasterizer hook failed: " + e.Message); }

        try
        {
            IL_WallDrawing.DrawWalls += OnIlDrawWalls;
            if (WallRangeHooked) bound.Append("WallRangeIL ");
        }
        catch (Exception e)
        {
            WallRangeHooked = false;
            log?.Invoke("[patch] WallDrawing.DrawWalls IL hook failed: " + e.Message);
        }

        HookReport = bound.Length == 0 ? "none" : bound.ToString().TrimEnd();
        log?.Invoke($"[patch] executor: hooks=[{HookReport}]");
    }

    private static void OnIlDrawWalls(ILContext il)
    {
        WallRangeHooked = false;
        var c = new ILCursor(il);

        int locOverdraw = -1;
        int locNum5 = -1, locNum6 = -1, locNum7 = -1, locNum8 = -1, locNum9 = -1, locNum10 = -1;
        int locI = -1, locJ = -1;

        if (!c.TryGotoNext(MoveType.After,
                i => i.MatchCall(typeof(Main), nameof(Main.GetScreenOverdrawOffset)),
                i => i.MatchStloc(out locOverdraw)))
        {
            Logx.Warn("[patch] IL_WallDrawing.DrawWalls: GetScreenOverdrawOffset not found");
            return;
        }

        int insertIndex = c.Index;

        // Outer loop init: i = num5 - num9 + screenOverdrawOffset.X
        if (!c.TryGotoNext(MoveType.After,
                i => i.MatchLdloc(out locNum5),
                i => i.MatchLdloc(out locNum9),
                i => i.MatchSub(),
                i => i.MatchLdloc(locOverdraw),
                i => i.MatchLdfld(typeof(Point), nameof(Point.X)),
                i => i.MatchAdd(),
                i => i.MatchStloc(out locI)))
        {
            Logx.Warn("[patch] IL_WallDrawing.DrawWalls: outer X init pattern not found");
            return;
        }

        // Inner loop init: j = num7 - num10 + screenOverdrawOffset.Y
        if (!c.TryGotoNext(MoveType.After,
                i => i.MatchLdloc(out locNum7),
                i => i.MatchLdloc(out locNum10),
                i => i.MatchSub(),
                i => i.MatchLdloc(locOverdraw),
                i => i.MatchLdfld(typeof(Point), nameof(Point.Y)),
                i => i.MatchAdd(),
                i => i.MatchStloc(out locJ)))
        {
            Logx.Warn("[patch] IL_WallDrawing.DrawWalls: inner Y init pattern not found");
            return;
        }

        // Inner loop bound: j < num8 + num10 - screenOverdrawOffset.Y
        if (!c.TryGotoNext(MoveType.After,
                i => i.MatchLdloc(locJ),
                i => i.MatchLdloc(out locNum8),
                i => i.MatchLdloc(locNum10),
                i => i.MatchAdd(),
                i => i.MatchLdloc(locOverdraw),
                i => i.MatchLdfld(typeof(Point), nameof(Point.Y)),
                i => i.MatchSub()))
        {
            Logx.Warn("[patch] IL_WallDrawing.DrawWalls: inner Y bound pattern not found");
            return;
        }

        // Outer loop bound: i < num6 + num9 - screenOverdrawOffset.X
        if (!c.TryGotoNext(MoveType.After,
                i => i.MatchLdloc(locI),
                i => i.MatchLdloc(out locNum6),
                i => i.MatchLdloc(locNum9),
                i => i.MatchAdd(),
                i => i.MatchLdloc(locOverdraw),
                i => i.MatchLdfld(typeof(Point), nameof(Point.X)),
                i => i.MatchSub()))
        {
            Logx.Warn("[patch] IL_WallDrawing.DrawWalls: outer X bound pattern not found");
            return;
        }

        c.Index = insertIndex;
        c.Emit(OpCodes.Ldloca, locNum5);
        c.Emit(OpCodes.Ldloca, locNum6);
        c.Emit(OpCodes.Ldloca, locNum7);
        c.Emit(OpCodes.Ldloca, locNum8);
        c.Emit(OpCodes.Ldloca, locNum9);
        c.Emit(OpCodes.Ldloca, locNum10);
        c.Emit(OpCodes.Ldloca, locOverdraw);
        c.Emit(OpCodes.Call, typeof(PatchScope).GetMethod(nameof(AdjustWallDrawBounds),
            BindingFlags.Static | BindingFlags.NonPublic)!);
        WallRangeHooked = true;
    }

    private static void AdjustWallDrawBounds(
        ref int num5, ref int num6, ref int num7, ref int num8,
        ref int num9, ref int num10, ref Point overdraw)
    {
        if (Active && RangeValid && ActiveGpuLayer == LayerGbuffer.Wall)
        {
            int fx = Tx0;
            int lx = Tx1 + 1;
            int fy = Ty0;
            int ly = Ty1 + 1;
            ClampTileBounds(ref fx, ref fy, ref lx, ref ly);
            num5 = fx;
            num6 = Math.Max(fx, lx);
            num7 = fy;
            num8 = Math.Max(fy, ly);
            num9 = 0;
            num10 = 0;
            overdraw = Point.Zero;
            return;
        }

        // On full wall passes while GI is active, cover wallTarget's full tile extent (+1 tile
        // margin for 32x32 centered wall sprites). Do NOT intersect with vanilla's zoomed-shrunk
        // range (num5 - num9 + overdraw.X): at zoom > 1.33 or smaller offScreenRange, vanilla
        // shrinks inside wallTarget and leaves an empty perimeter ring in wallTarget & GWall that
        // subsequent PatchScope strip scrolling shifts inward as a missing vertical/horizontal hole.
        // At zoom <= 1.33 this still eliminates ~33% wasted out-of-RT 2x-overdraw draws.
        if (TileDrawFastPath.Active && !Main.drawToScreen)
        {
            var rt = Main.instance?.wallTarget;
            if (rt != null && !rt.IsDisposed && rt.Width > 0 && rt.Height > 0)
            {
                float originX = MathF.Floor(Main.screenPosition.X) - Main.offScreenRange;
                float originY = MathF.Floor(Main.screenPosition.Y) - Main.offScreenRange;
                int fx = (int)MathF.Floor(originX / 16f) - 1;
                int lx = (int)MathF.Ceiling((originX + rt.Width) / 16f) + 2;
                int fy = (int)MathF.Floor(originY / 16f) - 1;
                int ly = (int)MathF.Ceiling((originY + rt.Height) / 16f) + 2;
                ClampTileBounds(ref fx, ref fy, ref lx, ref ly);
                num5 = fx;
                num6 = Math.Max(fx, lx);
                num7 = fy;
                num8 = Math.Max(fy, ly);
                num9 = 0;
                num10 = 0;
                overdraw = Point.Zero;
            }
        }
    }

    private static void HookClear(Action<string> log, System.Text.StringBuilder bound, Type[] sig)
    {
        try
        {
            MethodInfo m = typeof(GraphicsDevice).GetMethod("Clear",
                BindingFlags.Public | BindingFlags.Instance, null, sig, null);
            if (m == null) return;
            Hook h;
            if (sig.Length == 1) h = new Hook(m, (Clear1)OnClear1);
            else if (sig[1] == typeof(Color)) h = new Hook(m, (Clear2)OnClear2);
            else h = new Hook(m, (Clear3)OnClear3);
            _clearHooks.Add(h);
            bound.Append("Clear").Append(sig.Length).Append(' ');
        }
        catch (Exception e) { log?.Invoke("[patch] Clear/" + sig.Length + " hook failed: " + e.Message); }
    }

    internal static void Uninstall()
    {
        RangeValid = false;
        Active = false;
        ActiveGpuLayer = -1;
        Enabled = false;
        WallRangeHooked = false;
        // Mod.Unload runs on tML's loading thread while the main thread may still be rendering
        // (and calling GraphicsDevice.Clear / RasterizerState setter). Queue both the MonoMod
        // detour disposal and the RasterizerState disposal to the main thread.
        var clearHooks = _clearHooks.Count > 0 ? _clearHooks.ToArray() : null;
        _clearHooks.Clear();
        var rasterHook = _rasterHook;
        _rasterHook = null;
        var scissor = _scissorState;
        _scissorState = null;
        Main.QueueMainThreadAction(() =>
        {
            try { IL_WallDrawing.DrawWalls -= OnIlDrawWalls; } catch { }
            if (clearHooks != null)
                for (int i = 0; i < clearHooks.Length; i++)
                    try { clearHooks[i]?.Dispose(); } catch { }
            try { rasterHook?.Dispose(); } catch { }
            try { scissor?.Dispose(); } catch { }
        });
    }

    /// <summary>Vanilla calls Clear(Color.Transparent) on every layer render
    /// (Main.cs:73914, 73946, and the wall/water equivalents). Dropping it is what keeps the
    /// previous content alive; the erase pass below then clears just the rectangles that are
    /// about to be redrawn. <see cref="ClearSuppressed"/> proves in the log that the detour is
    /// actually being hit - an inlined call would leave it at 0 and every band repair would blank
    /// the whole target, which is exactly the "all the tiles disappeared" failure.</summary>
    private static void OnClear1(Action<GraphicsDevice, Color> orig, GraphicsDevice self, Color color)
    {
        if (Active) { ClearSuppressed++; return; }
        orig(self, color);
    }

    private static void OnClear2(Action<GraphicsDevice, ClearOptions, Color, float, int> orig,
        GraphicsDevice self, ClearOptions options, Color color, float depth, int stencil)
    {
        if (Active) { ClearSuppressed++; return; }
        orig(self, options, color, depth, stencil);
    }

    private static void OnClear3(Action<GraphicsDevice, ClearOptions, Vector4, float, int> orig,
        GraphicsDevice self, ClearOptions options, Vector4 color, float depth, int stencil)
    {
        if (Active) { ClearSuppressed++; return; }
        orig(self, options, color, depth, stencil);
    }

    /// <summary>Every batcher pushes its rasterizer state at flush time. Substituting the state
    /// here is what confines the draw to the rectangle; ScissorRectangle is device state and does
    /// not need to be re-set per flush.</summary>
    private static void OnSetRasterizerState(Action<GraphicsDevice, RasterizerState> orig,
        GraphicsDevice self, RasterizerState value)
    {
        if (Active && _scissorState != null)
        {
            if (value != null && value != _scissorState) _savedRasterizer = value;
            orig(self, _scissorState);
            return;
        }
        orig(self, value);
    }

    /// <summary>
    /// Repair one layer: shift its persistent content by the camera step, then redraw only the
    /// strips that the shift exposed.
    ///
    /// <paramref name="dx"/>/<paramref name="dy"/> are the texel displacement applied to the
    /// CONTENT (i.e. -(newAnchor - oldAnchor)). Returns false when the caller should do a full
    /// pass instead: no work, a shift larger than the target, or a band that cannot be expressed.
    /// </summary>
    internal static bool TryPatch(RenderTarget2D rt, int gpuLayerIdx, int dx, int dy,
        Rectangle[] damage, int damageCount, Action render)
    {
        if (!Enabled || !Active0(rt)) return false;
        if (_broken) return false;
        if (!_probed)
        {
            _probed = true;
            if (!ProbeClear())
            {
                _broken = true;
                Logx.Warn("[patch] clear detour unreachable - dirty-rect repair disabled, the `Tile strip scroll` row is a no-op");
                return false;
            }
        }
        if (dx == 0 && dy == 0 && damageCount <= 0) return false;
        int w = rt.Width, h = rt.Height;
        int maxStepX = Math.Min(w / 3, Math.Max(224, Main.offScreenRange));
        int maxStepY = Math.Min(h / 3, Math.Max(224, Main.offScreenRange));
        if (Math.Abs(dx) >= maxStepX || Math.Abs(dy) >= maxStepY) return false;

        // Require lockstep companion G-buffer shifting whenever the layer scrolls: letting vanilla's
        // RT advance while GTile/GTile2 stay behind creates an empty-occluder cliff in MergedG0 that
        // floods BlockLight and TemporalResolve with daylight on fast movement / teleports.
        var shiftCompanion = ShiftCompanion;
        if ((dx != 0 || dy != 0) && (shiftCompanion == null || gpuLayerIdx < 0))
            return false;

        DrawableWorld(out int drwL, out int drwR, out int drwT, out int drwB);
        Vector2 A = new(MathF.Floor(Main.screenPosition.X) - Main.offScreenRange,
                        MathF.Floor(Main.screenPosition.Y) - Main.offScreenRange);
        // 32 px (2 tiles) overlap absorbs 16 px tile-grid quantization jitter between frames so a
        // leading strip never leaves a 1-tile seam against the shifted content.
        const int OverlapPad = 32;

        _dv = Rectangle.Intersect(
            new Rectangle((int)(drwL - A.X), (int)(drwT - A.Y), drwR - drwL, drwB - drwT),
            new Rectangle(0, 0, w, h));
        if (_dv.Width <= 0 || _dv.Height <= 0) return false;

        // Near the literal world edge, walking toward the clamped border shifts old pixels out of
        // _dv where the band would not erase them. Fall back cleanly to a full pass there.
        if ((dx > 0 && _dv.Left > 0) || (dx < 0 && _dv.Right < w)
            || (dy > 0 && _dv.Top > 0) || (dy < 0 && _dv.Bottom < h))
            return false;

        _bandCount = 0;
        int vx = 0, vw = 0;
        if (dx < 0)      // camera moved right: strip at the right edge of _dv
        {
            vw = Math.Min(_dv.Width, -dx + OverlapPad);
            vx = _dv.Right - vw;
            AddBand(new Rectangle(vx, _dv.Top, vw, _dv.Height));
        }
        else if (dx > 0) // camera moved left: strip at the left edge of _dv (starts at _dv.Left, no slit!)
        {
            vx = _dv.Left;
            vw = Math.Min(_dv.Width, dx + OverlapPad);
            AddBand(new Rectangle(vx, _dv.Top, vw, _dv.Height));
        }

        if (dy != 0)
        {
            int bh = Math.Min(_dv.Height, Math.Abs(dy) + OverlapPad);
            int by = dy < 0 ? (_dv.Bottom - bh) : _dv.Top;
            // Disjoint from the vertical strip so the corner is erased and painted exactly once.
            if (dx < 0)
            {
                int hw = vx - _dv.Left;
                if (hw > 0) AddBand(new Rectangle(_dv.Left, by, hw, bh));
            }
            else if (dx > 0)
            {
                int hx = vx + vw;
                int hw = _dv.Right - hx;
                if (hw > 0) AddBand(new Rectangle(hx, by, hw, bh));
            }
            else
            {
                AddBand(new Rectangle(_dv.Left, by, _dv.Width, bh));
            }
        }

        // World-edit damage. Clip each damage rect against the remaining interior not already
        // covered by the scroll strips (which are always edge-aligned to _dv), so a damage rect
        // that merely touches a scroll strip still repairs its interior portion without double-erasing.
        Rectangle inner = _dv;
        if (dx < 0) inner = new Rectangle(inner.X, inner.Y, Math.Max(0, vx - inner.X), inner.Height);
        else if (dx > 0)
        {
            int nx = vx + vw;
            inner = new Rectangle(nx, inner.Y, Math.Max(0, inner.Right - nx), inner.Height);
        }
        if (dy != 0)
        {
            int bh = Math.Min(_dv.Height, Math.Abs(dy) + OverlapPad);
            if (dy < 0) inner = new Rectangle(inner.X, inner.Y, inner.Width, Math.Max(0, inner.Height - bh));
            else inner = new Rectangle(inner.X, inner.Y + bh, inner.Width, Math.Max(0, inner.Height - bh));
        }

        int scrollBandCount = _bandCount;
        for (int i = 0; i < damageCount && _bandCount < MaxBands; i++)
        {
            var r = Rectangle.Intersect(damage[i], inner);
            if (r.Width <= 0 || r.Height <= 0) continue;
            bool overlaps = false;
            for (int j = scrollBandCount; j < _bandCount; j++)
            {
                var b = _bands[j];
                if (r.X < b.X + b.Width && b.X < r.X + r.Width &&
                    r.Y < b.Y + b.Height && b.Y < r.Y + r.Height) { overlaps = true; break; }
            }
            if (!overlaps) _bands[_bandCount++] = r;
        }
        if (_bandCount == 0) return false;

        _rt = rt;
        if (dx != 0 || dy != 0)
        {
            // Shift companion G-buffer FIRST: if it declines (e.g. target not yet created), vanilla's
            // RT hasn't been touched yet and the caller cleanly takes a full pass.
            if (!shiftCompanion(gpuLayerIdx, w, h, dx, dy)) { _rt = null; return false; }
            RenderTarget2D swapped = null;
            var swapShift = NativeShiftSwap;
            if (swapShift != null)
            {
                try { swapped = swapShift(gpuLayerIdx, rt, dx, dy); }
                catch (Exception e)
                {
                    Logx.Warn("[scroll] ping-pong RT swap failed, falling back to RtScroll: " + e.Message);
                    NativeShiftSwap = null;
                }
            }
            if (swapped != null)
            {
                _rt = swapped;
                RtScroll.CountShift();
            }
            else if (!RtScroll.Shift(rt, dx, dy))
            {
                _rt = null;
                Failures++;
                return false;
            }
        }

        var gd = Main.instance?.GraphicsDevice;
        ActiveGpuLayer = gpuLayerIdx;
        int padX = gpuLayerIdx == LayerGbuffer.Wall ? WallPad : RangePadX;
        int padY = gpuLayerIdx == LayerGbuffer.Wall ? WallPad : RangePadY;
        // ClearSuppressed is cumulative for the session, so the only meaningful question is
        // whether it moved during this pass. Every layer render starts with vanilla's own
        // Clear(Color.Transparent) (Main.RenderTiles / RenderWalls), so a band that ran and
        // did not suppress it means the detour was bypassed - compared against zero the
        // check below was true once and for all after the very first probe.
        long clearsBefore = ClearSuppressed;
        bool drewBand = false;
        RenderTarget2D activeRt = _rt;
        try
        {
            for (int i = 0; i < _bandCount; i++)
            {
                BandIndex = i;
                if (!BeginBand(_bands[i], padX, padY)) continue;
                drewBand = true;
                render();
            }
        }
        catch (Exception e)
        {
            Failures++;
            Logx.Warn("[patch] band draw failed: " + e.Message);
            return false;
        }
        finally { EndBand(); _rt = null; }

        // FAIL-SAFE. If vanilla's Clear reached the target, this repair did not "patch" anything:
        // it blanked the whole layer and redrew a strip. That is unrecoverable and very visible,
        // so the executor disables itself and says why instead of degrading the picture further.
        if (drewBand && ClearSuppressed <= clearsBefore)
        {
            if (!_broken) Logx.Warn("[patch] vanilla's Clear is NOT being suppressed (detour not reached - " +
                                    "likely JIT-inlined). Disabling dirty-rect repair; do not use the `Tile strip scroll` row.");
            _broken = true;
            return false;
        }

        if (!_selfTested) { _selfTested = true; SelfTest(activeRt); }

        BandPasses++;
        return true;
    }

    private static bool _broken;
    private static bool _selfTested;
    private static bool _probed;

    /// <summary>
    /// Prove the Clear detour is actually reached BEFORE touching any real target.
    ///
    /// The detour can install successfully and still never fire: FNA's Clear(Color) is 30 IL bytes
    /// and Clear(ClearOptions, Color, float, int) is 18, so the JIT is free to inline either into
    /// Main.RenderTiles - and an inlined call has no call instruction for a detour to patch. If
    /// that happens, a "repair" blanks the whole layer and redraws one strip, which is exactly the
    /// "every tile disappeared, only the lighting is left" failure. So probe on a throwaway 1x1
    /// target first and refuse to patch if the counter does not move.
    /// </summary>
    private static bool ProbeClear()
    {
        var gd = Main.instance?.GraphicsDevice;
        if (gd == null) return false;
        RenderTarget2D tiny = null;
        RenderTargetBinding[] prev = null;
        long before = ClearSuppressed;
        bool wasActive = Active;
        try
        {
            tiny = new RenderTarget2D(gd, 1, 1, false, SurfaceFormat.Color, DepthFormat.None);
            prev = gd.GetRenderTargets();
            gd.SetRenderTarget(tiny);
            Active = true;
            gd.Clear(Color.Transparent);
            Active = wasActive;
            bool ok = ClearSuppressed > before;
            Logx.Info($"[patch] clear probe: detached={ok} (suppressed {ClearSuppressed - before})");
            return ok;
        }
        catch (Exception e)
        {
            Logx.Warn("[patch] clear probe failed: " + e.Message);
            return false;
        }
        finally
        {
            Active = wasActive;
            try
            {
                if (prev != null && prev.Length > 0 && prev[0].RenderTarget is RenderTarget2D p) gd.SetRenderTarget(p);
                else gd.SetRenderTarget(null);
            }
            catch { }
            try { tiny?.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// One-shot proof that the repair actually put pixels into the target. Reads a 2x2 block of
    /// the freshly patched layer under the player and reports its alpha: 0 means the strip was
    /// erased but nothing was drawn into it, which is the other way this can fail silently.
    /// </summary>
    private static void SelfTest(RenderTarget2D rt)
    {
        try
        {
            if (rt == null) return;
            // Measure the strip that was JUST repainted, not the player's texel: the player's
            // centre is usually air, and "alpha 0 there" says nothing. A fraction over the whole
            // strip is the honest question - if the strip is ~all transparent, the erase ran and
            // the draw did not, which is the failure that eats canopy slices.
            var band = _bands[_bandCount - 1];
            int w = band.Width, h = band.Height;
            if (w <= 0 || h <= 0 || w * h > 64 * 1024) return;
            var buf = new Color[w * h];
            rt.GetData(0, band, buf, 0, buf.Length);
            long lit = 0;
            for (int i = 0; i < buf.Length; i++) if (buf[i].A != 0) lit++;
            Logx.Info($"[patch] self-test: band=({band.X},{band.Y},{w},{h}) " +
                      $"filled={(lit * 100.0 / buf.Length):F1}% clearSuppressed={ClearSuppressed} " +
                      $"bands={_bandCount} rt={rt.Width}x{rt.Height}" +
                      $" wantTiles=[{Tx0}..{Tx1}]x[{Ty0}..{Ty1}]" +
                      $" gotTiles=[{TileDrawFastPath.DbgFirstX}..{TileDrawFastPath.DbgLastX}]" +
                      $"x[{TileDrawFastPath.DbgFirstY}..{TileDrawFastPath.DbgLastY}] calls={TileDrawFastPath.DbgCalls}");
        }
        catch (Exception e) { Logx.Warn("[patch] self-test failed: " + e.Message); }
    }

    private static bool Active0(RenderTarget2D rt)
        => rt != null && !rt.IsDisposed && rt.Width > 0 && rt.Height > 0
           && Main.instance?.GraphicsDevice != null && _scissorState != null;

    private static bool BeginBand(Rectangle band, int padX, int padY)
    {
        var gd = Main.instance.GraphicsDevice;
        if (band.Width <= 0 || band.Height <= 0) return false;

        // Tile range of the band, padded, in world tiles. The frame of reference is the LIVE
        // camera, because that is where the tile sprites are about to be emitted
        // (world - screenPosition + off) and because the band is expressed in the NEW anchor's
        // texels. Main.sceneTilePos still holds the layer's OLD anchor at this point (it is
        // restored just before the composite), so it must not be used here.
        float ax = MathF.Floor(Main.screenPosition.X) - Main.offScreenRange;
        float ay = MathF.Floor(Main.screenPosition.Y) - Main.offScreenRange;
        float wx = ax + band.X, wy = ay + band.Y;
        Tx0 = (int)MathF.Floor(wx / 16f) - padX;
        Ty0 = (int)MathF.Floor(wy / 16f) - padY;
        Tx1 = (int)MathF.Ceiling((wx + band.Width) / 16f) + padX;
        Ty1 = (int)MathF.Ceiling((wy + band.Height) / 16f) + padY;
        RangeValid = true;

        if (!Active)
        {
            _savedRasterizer = gd.RasterizerState;
            _savedScissor = gd.ScissorRectangle;
        }
        CurrentBand = band;
        Active = true;
        gd.ScissorRectangle = band;
        Erase(band);
        BandRects++;
        return true;
    }

    private static void EndBand()
    {
        Active = false;
        ActiveGpuLayer = -1;
        BandIndex = 0;
        CurrentBand = Rectangle.Empty;
        RangeValid = false;
        var gd = Main.instance?.GraphicsDevice;
        if (gd != null && _scissorState != null)
        {
            // Restore the rasterizer & scissor state the caller/frame had active (e.g. gravity flip).
            gd.RasterizerState = _savedRasterizer ?? RasterizerState.CullCounterClockwise;
            gd.ScissorRectangle = _savedScissor.Width > 0 && _savedScissor.Height > 0
                ? _savedScissor
                : new Rectangle(0, 0, Math.Max(1, gd.Viewport.Width), Math.Max(1, gd.Viewport.Height));
        }
        _savedRasterizer = null;
    }

    /// <summary>
    /// Blank a rectangle. BlendState.Opaque is source-replaces-destination, so drawing a
    /// (0,0,0,0) quad writes transparent black - a rect clear without touching D3D11 directly.
    /// </summary>
    private static void Erase(Rectangle band)
    {
        var nativeErase = NativeEraseRect;
        if (nativeErase != null)
        {
            try
            {
                if (nativeErase(_rt, band.X, band.Y, band.Width, band.Height))
                    return;
            }
            catch (Exception e)
            {
                Logx.Warn("[patch] native ClearView erase failed, falling back to SpriteBatch: " + e.Message);
                NativeEraseRect = null;
            }
        }

        var gd = Main.instance.GraphicsDevice;
        gd.SetRenderTarget(_rt);
        var sb = Main.spriteBatch;
        bool begun = false;
        try
        {
            sb.Begin(SpriteSortMode.Deferred, BlendState.Opaque, SamplerState.PointClamp,
                DepthStencilState.None, RasterizerState.CullCounterClockwise, null, Matrix.Identity);
            begun = true;
            sb.Draw(TextureAssets.MagicPixel.Value, band, new Color(0, 0, 0, 0));
            sb.End();
            begun = false;
        }
        finally
        {
            // Same contract as RtScroll: never leave the shared batch open, or the band
            // fallback (a full vanilla pass) dies on its first Begin. Normal-path End()
            // stays in try so a flush failure still propagates to TryPatch and falls back.
            if (begun)
            {
                try { sb.End(); }
                catch (Exception e) { Logx.Warn("[patch] erase unwind failed: " + e.Message); }
            }
        }
    }
}

/// <summary>
/// Integer-texel translation of a render target's contents.
///
/// WHY IT IS EXACT: the layer content origin is <c>floor(screenPosition) - offScreenRange</c>
/// (TileDrawing.cs:1221, WallDrawing.cs:280), i.e. always an integer. The fractional part of the
/// camera lives in the composite offset <c>sceneTilePos - screenPosition</c>, not in the pixels.
/// So moving the content by whole texels and moving the composite anchor by the same amount is
/// a bit-for-bit identity, as long as the blit is 1:1 (PointClamp, integer rects).
///
/// FAST PATH: <see cref="PatchScope.NativeShift"/>, wired from LightingSystem, copies only the
/// overlapping box with two ID3D11DeviceContext::CopySubresourceRegion calls on FNA's own
/// immediate context (source box -&gt; scratch(0,0) -&gt; source(dst), so this same target is never
/// read and written at once). It must not be read while bound as a render target; the band
/// executor calls it before any band is drawn, and only the tile layers use it.
///
/// FALLBACK: the SpriteBatch ping-pong below, which binds scratch then rt and draws two 1:1
/// quads (the second one copies back the overlap only). Region outside the shifted overlap is
/// left untouched by both paths; that is exactly the strip the caller erases and repaints, so
/// nothing stale survives.
/// </summary>
internal static class RtScroll
{
    internal static long Shifts, Failures;
    private static RenderTarget2D _scratch;

    internal static void CountShift() => Shifts++;

    internal static bool Shift(RenderTarget2D rt, int dx, int dy)
    {
        var gd = Main.instance?.GraphicsDevice;
        if (gd == null || rt == null || rt.IsDisposed) return false;
        int w = rt.Width, h = rt.Height;

        // Native path: no render-target rebinding, no two full-target quads. A 0-pixel step is a
        // no-op the caller does not need.
        var native = PatchScope.NativeShift;
        if (native != null && (dx != 0 || dy != 0))
        {
            try
            {
                if (native(rt, dx, dy)) { Shifts++; return true; }
            }
            catch (Exception e)
            {
                // Fall back for this shift and all later ones: a failing fast path must never
                // take the frame down with it.
                Logx.Warn("[scroll] native shift unavailable, using SpriteBatch: " + e.Message);
                PatchScope.NativeShift = null;
            }
        }

        var sb = Main.spriteBatch;
        if (sb == null) return false;
        bool begun = false;
        RenderTarget2D prevRt = null;
        try
        {
            // GetRenderTargets() allocates a new binding array on every call; a band repair runs
            // on every camera step, so query the exact length into a cached buffer instead.
            int prevCount = gd.GetRenderTargetsNoAllocEXT(null);
            if (prevCount > 0)
            {
                if (_prevBuf.Length != prevCount) _prevBuf = new RenderTargetBinding[prevCount];
                gd.GetRenderTargetsNoAllocEXT(_prevBuf);
                prevRt = _prevBuf[0].RenderTarget as RenderTarget2D;
                for (int i = 0; i < _prevBuf.Length; i++) _prevBuf[i] = default;
            }

            if (_scratch == null || _scratch.IsDisposed || _scratch.Width != w || _scratch.Height != h)
            {
                _scratch?.Dispose();
                _scratch = new RenderTarget2D(gd, w, h, false, rt.Format, DepthFormat.None);
            }

            // 1. identity copy
            gd.SetRenderTarget(_scratch);
            sb.Begin(SpriteSortMode.Deferred, BlendState.Opaque, SamplerState.PointClamp,
                DepthStencilState.None, RasterizerState.CullCounterClockwise, null, Matrix.Identity);
            begun = true;
            sb.Draw(rt, new Rectangle(0, 0, w, h), Color.White);
            sb.End();
            begun = false;

            // 2. shifted copy-back, overlap only
            int sw = w - Math.Abs(dx), sh = h - Math.Abs(dy);
            if (sw <= 0 || sh <= 0) { Failures++; return false; }
            int srcX = dx > 0 ? 0 : -dx;
            int srcY = dy > 0 ? 0 : -dy;
            int dstX = dx > 0 ? dx : 0;
            int dstY = dy > 0 ? dy : 0;

            gd.SetRenderTarget(rt);
            sb.Begin(SpriteSortMode.Deferred, BlendState.Opaque, SamplerState.PointClamp,
                DepthStencilState.None, RasterizerState.CullCounterClockwise, null, Matrix.Identity);
            begun = true;
            sb.Draw(_scratch, new Rectangle(dstX, dstY, sw, sh), new Rectangle(srcX, srcY, sw, sh), Color.White);
            sb.End();
            begun = false;

            Shifts++;
            return true;
        }
        catch (Exception e)
        {
            Failures++;
            Logx.Warn("[scroll] shift failed: " + e.Message);
            return false;
        }
        finally
        {
            // A throw between Begin and End used to leave Main.spriteBatch open and the
            // scratch/rt target bound. The caller falls back to a full pass immediately,
            // so vanilla's next Begin would throw and take every later batch of the frame
            // with it. End the batch and put the caller's target back unconditionally.
            if (begun)
            {
                try { sb.End(); }
                catch (Exception e) { Logx.Warn("[scroll] batch unwind failed: " + e.Message); }
            }
            try { Restore(gd, prevRt); } catch { }
        }
    }

    /// <summary>Exact-length cache for GetRenderTargetsNoAllocEXT (FNA rejects a wrong length).</summary>
    private static RenderTargetBinding[] _prevBuf = Array.Empty<RenderTargetBinding>();

    private static void Restore(GraphicsDevice gd, RenderTarget2D rt)
    {
        if (rt != null && !rt.IsDisposed) gd.SetRenderTarget(rt);
        else gd.SetRenderTarget(null);
    }

    internal static void Reset()
    {
        // FNA ThreadCheck: RenderTarget2D.Dispose throws on any non-main thread - queue it.
        var scratch = _scratch;
        _scratch = null;
        if (scratch != null)
            Main.QueueMainThreadAction(() => { try { scratch.Dispose(); } catch { } });
    }

    internal static string Report() => $"shift={Shifts} fail={Failures}";
}
