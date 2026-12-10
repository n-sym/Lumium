using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameContent.Drawing;
using Terraria.ID;
using Terraria.ModLoader;

namespace RadianceCascadesTML;

/// <summary>
/// Removes vanilla's 9x-per-tile slice draw, which only exists to interpolate LIGHT.
///
/// WHAT THE COST IS
///   Every solid, non-half-brick tile goes through TileDrawing.DrawSingleTile_SlicedBlock()
///   (TileDrawing.cs:2057), which picks one of three draw plans from the tile's own light
///   (TileDrawing.cs:4126 / :4209 / :4267):
///       bright  -> 3x3 sub-rect slices, 9 x SpriteBatch.Draw  (per-slice vertex colour)
///       medium  -> 2x2 sub-rect slices, 4 x SpriteBatch.Draw
///       dark    -> 1 x SpriteBatch.Draw, whole 16x16, drawData.finalColor
///   The plan exists ONLY to give each slice its own light colour. Our albedo mode forces
///   every light query to pure white (LightingSystem's GetColor / GetColor9Slice / ... hooks),
///   so tileLight is always 255 and ALWAYS exceeds the requirement (30..142) - every solid
///   tile takes the 9-draw plan and nine identical sub-rects are drawn on top of the same
///   16x16. Measured on the target scene: 68,888 SpriteBatch.Draw per tile pass over
///   ~22,500 cells, i.e. ~83% of them are that redundancy - and we then pay for it twice,
///   because TileVertexCapture re-emits one quad per draw.
///
/// WHY FORCING THE CHEAP PLAN IS PIXEL-IDENTICAL (when light is uniform)
///   * geometry: the 9 slices are 4/8/4 in x and y, so they partition the same 16x16 source
///     rect onto the same 16x16 destination, with the same origin (Vector2.Zero), scale 1,
///     rotation 0 and SpriteEffects - no overlap, no gaps, so alpha blending stays exact;
///   * colour: the cheap plan uses drawData.finalColor = GetFinalLight(cache, type,
///     tileLight, tint) (TileDrawing.cs:1223); the slice plan uses
///     GetFinalLight(cache, type, (slice[i] + tileLight) * 0.5, tint). With slice == white
///     and tileLight == white the argument is (1+1)*0.5 == 1, i.e. the same input to the
///     same function -> the same output, bit for bit.
///
/// HOW IT IS FORCED
///   The plan is chosen by comparing tileLight against two private Color fields of
///   TileDrawing. They have exactly two readers in the whole of TileDrawing (both are the
///   comparisons above), so overriding them cannot affect anything else. Vanilla reassigns
///   both at the top of every Draw() (TileDrawing.cs:604-611), and GetScreenDrawArea() is
///   called immediately afterwards (:612, the only call inside Draw), so overriding there
///   is both the earliest and the last word - and simply not overriding restores vanilla
///   behaviour with no state to unwind.
///
/// WHAT COULD STILL DIFFER (the audit)
///   A flipped tile is NOT equivalent: the slice plan flips each sub-rect inside its own
///   4px cell, while the cheap plan flips the whole sprite. GetTileDrawData() sets
///   SpriteEffects.FlipHorizontally for a handful of tile ids (the exact list is whatever
///   the shipping build returns - there is no hardcoded list here any more); the cheap plan
///   is only enabled if NONE of them can reach the sliced path. The same
///   audit also refuses any solid, sliced, frame-important tile, because those are the only
///   ones whose GetTileDrawData can override tileWidth/tileHeight away from 16x16.
///   Fail-closed: if the audit cannot prove it, the fast path stays off.
///
///   NOTE: TileLoader.SetSpriteEffects (a mod hook) can flip ANY tile at draw time and is not
///   visible to the audit. Vanilla's slice plan is already wrong for a flipped block, so this
///   only changes which of two mirrorings is wrong; the case is logged, not silently ignored.
/// </summary>
internal static class TileDrawFastPath
{
    /// <summary>True while the light queries are forced to white, i.e. while the slice plan
    /// degenerates to nine identical draws. Driven from LightingSystem per frame.</summary>
    internal static bool Active;

    /// <summary>Set once the audit has proven the fast path safe for this install.</summary>
    internal static bool AuditPassed { get; private set; }

    /// <summary>True once <see cref="Audit"/> has run (so callers can skip rebuilding the
    /// log delegate every frame).</summary>
    internal static bool Audited => _audited;

    internal static long Overrides { get; private set; }

    private static bool _installed, _audited;
    private static MonoMod.RuntimeDetour.Hook _hook;
    private static MethodInfo _target;
    private static FieldInfo _hqField, _mqField;
    private static readonly Color TooBright = new(255, 255, 255);
    /// <summary>Boxed once: FieldInfo.SetValue boxes the Color struct on every call otherwise.</summary>
    private static readonly object _tooBrightBoxed = TooBright;

    private delegate void GetScreenDrawAreaOrig(TileDrawing self, Vector2 screenPosition, Vector2 offSet,
        out int firstTileX, out int lastTileX, out int firstTileY, out int lastTileY);

    private delegate void GetScreenDrawAreaHook(GetScreenDrawAreaOrig orig, TileDrawing self,
        Vector2 screenPosition, Vector2 offSet,
        out int firstTileX, out int lastTileX, out int firstTileY, out int lastTileY);

    internal static void Install(Action<string> log)
    {
        if (_installed) return;
        _installed = true;
        try
        {
            string mode = Environment.GetEnvironmentVariable("RC_TILE_FASTPATH") ?? "";
            if (mode == "0")
            {
                log?.Invoke("[tile] fast path disabled by RC_TILE_FASTPATH=0");
                return;
            }
            _target = typeof(TileDrawing).GetMethod("GetScreenDrawArea",
                BindingFlags.Instance | BindingFlags.NonPublic, null,
                new[]
                {
                    typeof(Vector2), typeof(Vector2),
                    typeof(int).MakeByRefType(), typeof(int).MakeByRefType(),
                    typeof(int).MakeByRefType(), typeof(int).MakeByRefType(),
                }, null);
            if (_target == null)
            {
                log?.Invoke("[tile] fast path OFF: TileDrawing.GetScreenDrawArea not found");
                return;
            }
            _hqField = typeof(TileDrawing).GetField("_highQualityLightingRequirement",
                BindingFlags.Instance | BindingFlags.NonPublic);
            _mqField = typeof(TileDrawing).GetField("_mediumQualityLightingRequirement",
                BindingFlags.Instance | BindingFlags.NonPublic);
            if (_hqField == null || _mqField == null)
            {
                log?.Invoke("[tile] fast path OFF: lighting requirement fields not found");
                return;
            }
            if (mode == "1")
            {
                // Forced: skip the audit (used to A/B the look by hand).
                AuditPassed = true;
                log?.Invoke("[tile] fast path FORCED by RC_TILE_FASTPATH=1 (audit skipped)");
            }
            _hook = new MonoMod.RuntimeDetour.Hook(_target, new GetScreenDrawAreaHook(OnGetScreenDrawArea));
            HookWindGrid(log);
            log?.Invoke("[tile] hook installed on TileDrawing.GetScreenDrawArea");
        }
        catch (Exception e)
        {
            log?.Invoke("[tile] fast path install failed: " + e.Message);
            AuditPassed = false;
        }
    }

    /// <summary>
    /// True while <c>TileDrawing.EnsureWindGridSize</c> is running. That method calls
    /// GetScreenDrawArea purely to SIZE the wind grid (`_windGrid.SetSize(lastTileX - firstTileX,
    /// ...)`, TileDrawing.cs:8904-8905). Narrowing that call to a repair strip resized the grid to
    /// the strip, and every tree/vine/grass accessor that indexes it by tile position then reads
    /// outside the grid - which shows up as tree canopies and swaying plants vanishing while the
    /// camera moves. The grid must always cover the full drawable area, so this call is exempt
    /// from the narrowing.
    /// </summary>
    internal static bool InWindGridSizing;

    private static MonoMod.RuntimeDetour.Hook _windHook;
    private delegate void WindOrig(Terraria.GameContent.Drawing.TileDrawing self);
    private delegate void WindHook(WindOrig orig, Terraria.GameContent.Drawing.TileDrawing self);

    private static void HookWindGrid(Action<string> log)
    {
        try
        {
            var mi = typeof(Terraria.GameContent.Drawing.TileDrawing).GetMethod("EnsureWindGridSize",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
                | System.Reflection.BindingFlags.Public);
            if (mi == null) { log?.Invoke("[tile] EnsureWindGridSize not found - wind grid may be narrowed"); return; }
            _windHook = new MonoMod.RuntimeDetour.Hook(mi, (WindHook)OnEnsureWindGridSize);
        }
        catch (Exception e) { log?.Invoke("[tile] wind grid hook failed: " + e.Message); }
    }

    private static void OnEnsureWindGridSize(WindOrig orig, Terraria.GameContent.Drawing.TileDrawing self)
    {
        bool was = InWindGridSizing;
        InWindGridSizing = true;
        try { orig(self); }
        finally { InWindGridSizing = was; }
    }

    internal static void Uninstall()
    {
        // Drop the active state before touching the hooks: Unload runs on tML's loading
        // thread while the main thread keeps drawing, and whatever the queued Dispose below
        // does, no draw after this point may take the narrowed path.
        var hook = _hook;
        var windHook = _windHook;
        _hook = null;
        _windHook = null;
        InWindGridSizing = false;
        _installed = false;
        _audited = false;
        AuditPassed = false;
        Active = false;
        Main.QueueMainThreadAction(() =>
        {
            try { windHook?.Dispose(); } catch { }
            try { hook?.Dispose(); } catch { }
        });
    }

    private static void OnGetScreenDrawArea(GetScreenDrawAreaOrig orig, TileDrawing self,
        Vector2 screenPosition, Vector2 offSet,
        out int firstTileX, out int lastTileX, out int firstTileY, out int lastTileY)
    {
        // Called once from inside Draw() right after vanilla computed the requirements
        // (TileDrawing.cs:604-612), and also from Pre/PostDrawTiles where the value is
        // re-derived by the next Draw() - so overriding here is safe and self-healing.
        if (Active && AuditPassed)
        {
            try
            {
                _hqField.SetValue(self, _tooBrightBoxed);
                _mqField.SetValue(self, _tooBrightBoxed);
                Overrides++;
            }
            catch { AuditPassed = false; }
        }
        orig(self, screenPosition, offSet, out firstTileX, out lastTileX, out firstTileY, out lastTileY);

        // Widen the iteration range by two tiles on every side - ONLY while the fast path can
        // actually take effect (Active && AuditPassed, i.e. the light queries are forced white and
        // the audit proved the cheap plan safe). This used to run unconditionally, so a failed or
        // refused audit still changed vanilla's scan range: the extra cells were a visible-margin
        // change to the vanilla renderer on a code path that was supposed to be fail-closed.
        //
        // The range is derived from Camera.ScaledPosition while every sprite position is derived
        // from Camera.UnscaledPosition (TileDrawing.cs:612 vs :587/:1221), and the two differ by
        // GameViewMatrix.Translation - roughly offScreenRange/2 at zoom 1.333. Vanilla absorbs
        // that difference in its own offScreenRange margin; our layer RTs spend most of theirs on
        // camera drift, so the sliver is what leaves a never-redrawn band along one edge.
        // Two extra tiles costs ~8% more scanned cells and removes the inequality entirely.
        if (Active && AuditPassed)
        {
            firstTileX -= 2; firstTileY -= 2;
            lastTileX += 2; lastTileY += 2;
        }

        // Fill the entire world-layer RT / GI domain on full passes. At zoom > 1.0 (e.g. 1.333x
        // at 2560x1494), vanilla passes (offScreenRange - T) to GetScreenDrawArea, leaving a
        // 15..35-tile empty perimeter ring in tileTarget and GTile while MergedG0 and BlockLight
        // still cover the full RT. That empty ring floods BlockLight with fake daylight that
        // reprojects onto the screen during fast camera lerps (e.g. Rod of Discord) and also
        // creates an inner drawable boundary inside the RT. Covering the full RT eliminates both.
        if (Active && !Main.drawToScreen)
        {
            var rt = Main.instance?.tileTarget;
            if (rt != null && !rt.IsDisposed && rt.Width > 0 && rt.Height > 0)
            {
                float originX = MathF.Floor(Main.screenPosition.X) - Main.offScreenRange;
                float originY = MathF.Floor(Main.screenPosition.Y) - Main.offScreenRange;
                int rtFx = (int)MathF.Floor(originX / 16f);
                int rtLx = (int)MathF.Ceiling((originX + rt.Width) / 16f);
                int rtFy = (int)MathF.Floor(originY / 16f);
                int rtLy = (int)MathF.Ceiling((originY + rt.Height) / 16f);
                if (rtFx < firstTileX) firstTileX = rtFx;
                if (rtLx > lastTileX) lastTileX = rtLx;
                if (rtFy < firstTileY) firstTileY = rtFy;
                if (rtLy > lastTileY) lastTileY = rtLy;
            }
        }
        PatchScope.ClampTileBounds(ref firstTileX, ref firstTileY, ref lastTileX, ref lastTileY);

        // Dirty-rect repair: the strip IS the whole job. Everything the loop emits outside it is
        // discarded by the executor's scissor, so the loop only needs to visit the strip's own
        // cells - and the strip's range already carries the sprite reach that a tile draws beyond
        // its own cell (RangePadX / RangePadY: a tree is emitted by its trunk cell and reaches
        // ~22 tiles up), so nothing outside it is needed.
        if (PatchScope.Active && PatchScope.RangeValid
            && PatchScope.ActiveGpuLayer == Gpu.LayerGbuffer.Tile
            && !InWindGridSizing)
        {
            // This used to be a BOUNDING BOX with vanilla's full-screen range
            // (min(first, Tx0) / max(last, Tx1)). It was written to stop vanilla's right edge
            // from cutting off the strip's padding, but a bounding box is not a clip: for a strip
            // at the right edge it spans from vanilla's left edge all the way to the strip, i.e.
            // the whole screen. Measured in client.log: a 2644x22 strip asked for
            // [3070..3260]x[379..429] and got [3070..3260]x[379..517] = 190x138 cells, MORE than
            // a full pass (190x114). "Repair a strip" was costing more than "redraw the layer".
            firstTileX = PatchScope.Tx0; firstTileY = PatchScope.Ty0;
            lastTileX = PatchScope.Tx1; lastTileY = PatchScope.Ty1;

            // Re-clamp. Vanilla clamps inside GetScreenDrawArea, but the strip's range comes from
            // the executor and can reach past the world bounds, where the loop would index
            // Main.tile out of range.
            PatchScope.ClampTileBounds(ref firstTileX, ref firstTileY, ref lastTileX, ref lastTileY);
            if (lastTileX < firstTileX) lastTileX = firstTileX;
            if (lastTileY < firstTileY) lastTileY = firstTileY;
            DbgFirstX = firstTileX; DbgLastX = lastTileX;
            DbgFirstY = firstTileY; DbgLastY = lastTileY;
            DbgCalls++;
        }
    }

    /// <summary>Last narrowed range, for the executor's one-shot self test in the log.</summary>
    internal static int DbgFirstX, DbgLastX, DbgFirstY, DbgLastY, DbgCalls;

    /// <summary>
    /// Prove the fast path safe on the data the game actually has.
    ///
    /// The first version of this audit asked "is this type frame-important?" as a proxy for
    /// "could GetTileDrawData change the draw rect?" and refused on 14 types (ClosedDoor,
    /// Platforms, MetalBars, PlanterBox, TrapdoorClosed, the TeamBlock*Platform family,
    /// RollingCactus, 697/698) - all of which are "solid" only because you can stand on them
    /// and none of which actually changes the rect. So the audit now asks the real question
    /// by calling GetTileDrawData() for every type that can reach the sliced path and
    /// checking its OUTPUT: the cheap plan and the slice plan describe the same draw iff
    /// tileWidth == 16 && tileHeight == 16 && SpriteEffects == None.
    ///
    /// That also removes the version risk of a hardcoded flip-id list: the probe reads
    /// whatever the shipping build does.
    ///
    /// Returns early (without latching) while there is no world - the tile set arrays are
    /// only meaningful with one - so the caller can simply call it every frame until it
    /// latches.
    /// </summary>
    internal static bool Audit(Action<string> log)
    {
        if (_audited) return AuditPassed;
        if (_hqField == null)
        {
            _audited = true;
            AuditPassed = false;
            log?.Invoke("[tile] fast path OFF: lighting requirement fields unavailable");
            return false;
        }
        var renderer = Main.instance?.TilesRenderer;
        if (renderer == null || Main.maxTilesX <= 4 || Main.maxTilesY <= 4)
            return false;                      // no world yet, retry next frame
        _audited = true;

        try
        {
            int count = Math.Max(TileLoader.TileCount, TileID.Count);
            var wrongSize = new List<int>();
            var flipped = new List<int>();
            var threw = new List<int>();
            int sliced = 0;
            Tile probe = Main.tile[0, 0];      // only type-dependent fields are inspected

            for (int t = 0; t < count; t++)
            {
                if (!Solid(t)) continue;
                if (DontSlice(t)) continue;
                sliced++;
                short fx = 0, fy = 0;
                try
                {
                    renderer.GetTileDrawData(0, 0, probe, (ushort)t, ref fx, ref fy,
                        out int tw, out int th, out _, out _, out _, out _,
                        out SpriteEffects effect, out _, out _, out _);
                    if (tw != 16 || th != 16) wrongSize.Add(t);
                    else if (effect != SpriteEffects.None) flipped.Add(t);
                }
                catch { threw.Add(t); }
            }

            AuditPassed = wrongSize.Count == 0 && flipped.Count == 0 && threw.Count == 0;
            log?.Invoke($"[tile] fast path audit: probed {sliced} solid+sliced types; " +
                        $"non16=[{Join(wrongSize)}] flipped=[{Join(flipped)}] threw=[{Join(threw)}] -> " +
                        (AuditPassed
                            ? "ENABLED (vanilla's 9x slice draw will be skipped)"
                            : "REFUSED (staying on vanilla; the lists above are why)"));
            return AuditPassed;
        }
        catch (Exception e)
        {
            AuditPassed = false;
            log?.Invoke("[tile] fast path audit failed, staying off: " + e.Message);
            return false;
        }
    }

    private static string Join(List<int> v) => v.Count == 0 ? "" : string.Join(",", v);

    private static bool In(bool[] a, int i) => a != null && (uint)i < (uint)a.Length;
    private static bool Solid(int t) => In(Main.tileSolid, t) && Main.tileSolid[t];
    private static bool DontSlice(int t)
        => In(TileID.Sets.DontDrawTileSliced, t) && TileID.Sets.DontDrawTileSliced[t];
}
