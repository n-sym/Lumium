using System;
using System.Reflection;
using Microsoft.Xna.Framework;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ID;

namespace RadianceCascadesTML;

/// <summary>
/// Answers one question cheaply: "which parts of the world changed since the last time a layer was
/// rasterised?" - split by LAYER CLASS, because a wall edit must not force the tile layers to
/// re-rasterise and vice versa.
///
/// WHY THIS EXISTS
///   In albedo mode the layer RTs hold no light (every light query is forced white), so the only
///   things that can invalidate a tile texel are a world edit, content that animates on its own,
///   and the camera anchor. This class is the first of the three.
///
/// WHY HOOKS AND NOT POLLING
///   Terraria writes tiles through a struct indexer (Main.tile[x,y] = ...), so there is no single
///   setter to observe, and polling the tile array every frame means copying a 24-byte struct per
///   cell. Appearance changes, however, are centralised: place, kill, slope, actuate, hammer and
///   liquid merge all end in WorldGen.SquareTileFrame / SquareWallFrame / TileFrame. Painting is
///   the one appearance change that does NOT re-frame (it only flips tile.color), so
///   WorldGen.paintTile / paintWall are hooked as well.
///
/// GRANULARITY
///   32x32-tile chunks (5 bits). The world is at most 8400x2400 tiles, so one grid is ~20 KB and
///   the two together fit in cache. That is a deliberate middle ground between WorldSections'
///   200x150 tiles (one edit would dirty more than a screen) and per-cell flags (20 M entries,
///   and rect merging would become the expensive part).
///
/// CONTRACT
///   Every query is a SUPERSET of the true change set: marks are chunk-aligned and padded by a
///   5x5-tile neighbourhood, because framing one cell rewrites its neighbours' frames too. A miss
///   is what would produce an artefact, an over-mark only costs a slightly larger rectangle.
/// </summary>
internal static class DirtyTiles
{
    private const int Shift = 4;                 // 16 tiles per chunk (4x finer dirty rects than 32t)
    private const int Chunk = 1 << Shift;
    private const int MarkRadius = 2;            // frame NxN neighbourhood as dirty

    /// <summary>One change grid. Two of them exist: one for the tile layers, one for the wall
    /// layer, so an edit can be consumed by the layer it actually affects.</summary>
    private sealed class Grid
    {
        internal int W, H;
        internal bool[] Flags;
        internal bool All;
        internal long Marks;

        internal void Ensure()
        {
            int w = Terraria.Main.maxTilesX, h = Terraria.Main.maxTilesY;
            if (w <= 0 || h <= 0) return;
            int needW = (w >> DirtyTiles.Shift) + 1;
            int needH = (h >> DirtyTiles.Shift) + 1;
            if (Flags != null && W == needW && H == needH) return;
            // (Re)build: a changed grid size means a new world - marks from the old one
            // must not survive it, even if the size happens to match again.
            W = needW;
            H = needH;
            Flags = new bool[W * H];
            All = false;
            Marks = 0;
        }

        internal void Mark(int tx, int ty)
        {
            Ensure();
            if (Flags == null) return;
            int cx0 = (tx - MarkRadius) >> DirtyTiles.Shift, cx1 = (tx + MarkRadius) >> DirtyTiles.Shift;
            int cy0 = (ty - MarkRadius) >> DirtyTiles.Shift, cy1 = (ty + MarkRadius) >> DirtyTiles.Shift;
            bool touched = false;
            for (int cy = cy0; cy <= cy1; cy++)
            {
                if ((uint)cy >= (uint)H) continue;
                int row = cy * W;
                for (int cx = cx0; cx <= cx1; cx++)
                {
                    if ((uint)cx >= (uint)W) continue;
                    Flags[row + cx] = true;
                    touched = true;
                }
            }
            if (!touched) return;
            Marks++;
        }

        internal void MarkAll()
        {
            Ensure();
            if (Flags == null) return;
            Array.Clear(Flags, 0, Flags.Length);
            All = true;
            Marks++;
        }

        /// <summary>World transition: free the grid entirely so the next world's Ensure()
        /// allocates at the new dimensions instead of reusing this one.</summary>
        internal void ResetWorld()
        {
            Flags = null;
            All = false;
            Marks = 0;
        }

        internal bool AnyIn(int tx, int ty, int tw, int th)
        {
            if (All) return true;
            Ensure();
            if (Flags == null) return false;
            int cx0 = Math.Max(0, tx >> DirtyTiles.Shift), cy0 = Math.Max(0, ty >> DirtyTiles.Shift);
            int cx1 = Math.Min(W - 1, (tx + tw - 1) >> DirtyTiles.Shift);
            int cy1 = Math.Min(H - 1, (ty + th - 1) >> DirtyTiles.Shift);
            for (int cy = cy0; cy <= cy1; cy++)
            {
                int row = cy * W;
                for (int cx = cx0; cx <= cx1; cx++)
                    if (Flags[row + cx]) return true;
            }
            return false;
        }

        /// <summary>Merge the dirty chunks inside a tile rect into at most <paramref name="max"/>
        /// chunk-aligned rectangles (a superset, never a subset). One rect per horizontal run.</summary>
        internal int Collect(int tx, int ty, int tw, int th, Rectangle[] dst, int max)
        {
            if (dst == null || max <= 0) return 0;
            if (All)
            {
                dst[0] = new Rectangle(tx, ty, tw, th);
                return 1;
            }
            Ensure();
            if (Flags == null) return 0;

            int cx0 = Math.Max(0, tx >> DirtyTiles.Shift), cy0 = Math.Max(0, ty >> DirtyTiles.Shift);
            int cx1 = Math.Min(W - 1, (tx + tw - 1) >> DirtyTiles.Shift);
            int cy1 = Math.Min(H - 1, (ty + th - 1) >> DirtyTiles.Shift);
            int n = 0;
            for (int cy = cy0; cy <= cy1; cy++)
            {
                int row = cy * W;
                int runStart = -1;
                for (int cx = cx0; cx <= cx1; cx++)
                {
                    bool d = Flags[row + cx];
                    if (d) { if (runStart < 0) runStart = cx; continue; }
                    if (runStart < 0) continue;
                    if (n < max) dst[n++] = new Rectangle(runStart << DirtyTiles.Shift, cy << DirtyTiles.Shift,
                        (cx - runStart) << DirtyTiles.Shift, Chunk);
                    runStart = -1;
                    if (n >= max) return n;
                }
                if (runStart >= 0 && n < max)
                    dst[n++] = new Rectangle(runStart << DirtyTiles.Shift, cy << DirtyTiles.Shift,
                        (cx1 + 1 - runStart) << DirtyTiles.Shift, Chunk);
                if (n >= max) return n;
            }
            return n;
        }

        /// <summary>Consume exactly the chunks a Collect() call returned.</summary>
        internal void ClearRects(Rectangle[] rects, int count)
        {
            Ensure();
            if (Flags == null) return;
            if (All) { All = false; return; }
            for (int i = 0; i < count; i++)
            {
                var r = rects[i];
                int cx0 = Math.Max(0, r.X >> DirtyTiles.Shift), cy0 = Math.Max(0, r.Y >> DirtyTiles.Shift);
                int cx1 = Math.Min(W - 1, (r.X + r.Width - 1) >> DirtyTiles.Shift);
                int cy1 = Math.Min(H - 1, (r.Y + r.Height - 1) >> DirtyTiles.Shift);
                for (int cy = cy0; cy <= cy1; cy++)
                {
                    int row = cy * W;
                    for (int cx = cx0; cx <= cx1; cx++) Flags[row + cx] = false;
                }
            }
        }

        /// <summary>
        /// Consume every chunk intersecting the drawable tile rectangle <c>[tx, tx+tw) x [ty, ty+th)</c>
        /// that a full pass just repainted (the exact same chunk range <see cref="AnyIn"/> queries),
        /// and drop the all-changed latch.
        ///
        /// Straddling border chunks MUST be cleared too: leaving a straddling chunk set makes
        /// <see cref="AnyIn"/> return true on the very next frame and locks the dispatcher into a
        /// full-redraw loop (<c>skipped=0</c>). Any part of a straddling chunk beyond the drawable
        /// rectangle lies outside the RT's painted region anyway and is always freshly painted by
        /// strip/full repair if the camera ever walks into it.
        /// </summary>
        internal void ClearArea(int tx, int ty, int tw, int th)
        {
            All = false;
            Ensure();
            if (Flags == null || tw <= 0 || th <= 0) return;
            int cx0 = Math.Max(0, tx >> DirtyTiles.Shift), cy0 = Math.Max(0, ty >> DirtyTiles.Shift);
            int cx1 = Math.Min(W - 1, (tx + tw - 1) >> DirtyTiles.Shift);
            int cy1 = Math.Min(H - 1, (ty + th - 1) >> DirtyTiles.Shift);
            for (int cy = cy0; cy <= cy1; cy++)
            {
                int row = cy * W;
                for (int cx = cx0; cx <= cx1; cx++)
                    Flags[row + cx] = false;
            }
        }
    }

    private static readonly Grid _tile = new();
    private static readonly Grid _tile2 = new();
    private static readonly Grid _wall = new();

    internal static long Marks => _tile.Marks + _tile2.Marks + _wall.Marks;
    internal static bool TileAllDirty => _tile.All;
    internal static bool WallAllDirty => _wall.All;

    // ---- hooks -----------------------------------------------------------
    private static bool _installed;
    private static readonly Hook[] _hooks = new Hook[8];
    internal static string HookReport { get; private set; } = "none";

    private delegate void SquareOrig(int i, int j, bool resetFrame);
    private delegate void SquareHook(SquareOrig orig, int i, int j, bool resetFrame);
    private delegate void TileFrameOrig(int i, int j, bool resetFrame, bool noBreak);
    private delegate void TileFrameHook(TileFrameOrig orig, int i, int j, bool resetFrame, bool noBreak);
    // paintTile / paintWall return bool and take a `broadCast` flag, not the movePlayer flag the
    // call sites pass through - the signature has to match exactly or MonoMod refuses the hook.
    private delegate bool PaintOrig(int i, int j, byte color, bool broadCast);
    private delegate bool PaintHook(PaintOrig orig, int i, int j, byte color, bool broadCast);

    private const BindingFlags Any = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    internal static void Install(Action<string> log)
    {
        if (_installed) return;
        _installed = true;
        var bound = new System.Text.StringBuilder();

        HookThree(log, bound, "SquareTileFrame", (m) => new Hook(m, (SquareHook)OnSquareTile), 0);
        HookThree(log, bound, "SquareWallFrame", (m) => new Hook(m, (SquareHook)OnSquareWall), 1);

        try
        {
            MethodInfo tf = typeof(WorldGen).GetMethod("TileFrame", Any, null,
                new[] { typeof(int), typeof(int), typeof(bool), typeof(bool) }, null);
            if (tf != null) { _hooks[2] = new Hook(tf, (TileFrameHook)OnTileFrame); bound.Append("TileFrame "); }
        }
        catch (Exception e) { log?.Invoke("[dirty] TileFrame hook failed: " + e.Message); }

        // Painting does not re-frame, so it needs its own observation point.
        try
        {
            MethodInfo pt = typeof(WorldGen).GetMethod("paintTile", Any);
            if (pt != null) { _hooks[3] = new Hook(pt, (PaintHook)OnPaintTile); bound.Append("paintTile "); }
            else log?.Invoke("[dirty] paintTile not found - painted tiles would stay stale");
        }
        catch (Exception e) { log?.Invoke("[dirty] paintTile hook failed: " + e.Message); }

        try
        {
            MethodInfo pw = typeof(WorldGen).GetMethod("paintWall", Any);
            if (pw != null) { _hooks[4] = new Hook(pw, (PaintHook)OnPaintWall); bound.Append("paintWall "); }
        }
        catch (Exception e) { log?.Invoke("[dirty] paintWall hook failed: " + e.Message); }

        // WorldGen.SectionTileFrame -> Reframe calls Framing.WallFrame directly (bypassing
        // SquareWallFrame), as do bulk world-edit mods and multiplayer section syncs.
        try
        {
            MethodInfo wf = typeof(Framing).GetMethod("WallFrame", Any, null,
                new[] { typeof(int), typeof(int), typeof(bool) }, null);
            if (wf != null) { _hooks[5] = new Hook(wf, (SquareHook)OnWallFrame); bound.Append("WallFrame "); }
        }
        catch (Exception e) { log?.Invoke("[dirty] WallFrame hook failed: " + e.Message); }

        // Echo / Illuminant coatings do not re-frame, and Echo coating on a solid block flips
        // WallDrawing.FullTile(i, j) so the wall behind it must be redrawn too.
        try
        {
            MethodInfo pct = typeof(WorldGen).GetMethod("paintCoatTile", Any);
            if (pct != null) { _hooks[6] = new Hook(pct, (PaintHook)OnPaintCoatTile); bound.Append("paintCoatTile "); }
        }
        catch (Exception e) { log?.Invoke("[dirty] paintCoatTile hook failed: " + e.Message); }

        try
        {
            MethodInfo pcw = typeof(WorldGen).GetMethod("paintCoatWall", Any);
            if (pcw != null) { _hooks[7] = new Hook(pcw, (PaintHook)OnPaintCoatWall); bound.Append("paintCoatWall "); }
        }
        catch (Exception e) { log?.Invoke("[dirty] paintCoatWall hook failed: " + e.Message); }

        HookReport = bound.Length == 0 ? "none" : bound.ToString().TrimEnd();
        log?.Invoke($"[dirty] change tracker: hooks=[{HookReport}] chunk={Chunk}t");
    }

    private static void HookThree(Action<string> log, System.Text.StringBuilder bound, string name,
        Func<MethodInfo, Hook> make, int slot)
    {
        try
        {
            MethodInfo m = typeof(WorldGen).GetMethod(name, Any, null,
                new[] { typeof(int), typeof(int), typeof(bool) }, null);
            if (m == null) return;
            _hooks[slot] = make(m);
            bound.Append(name).Append(' ');
        }
        catch (Exception e) { log?.Invoke($"[dirty] {name} hook failed: " + e.Message); }
    }

    internal static void Uninstall()
    {
        // Dispose on the MAIN thread: Unload runs on tML's loading thread while the game keeps
        // calling WorldGen, and MonoMod's detour removal is not safe against a call in flight.
        // Every other module queues its Dispose this way; doing it inline here was the odd one out.
        var hooks = new Hook[_hooks.Length];
        Array.Copy(_hooks, hooks, _hooks.Length);
        for (int i = 0; i < _hooks.Length; i++) _hooks[i] = null;
        _installed = false;
        _tile.Flags = null; _tile2.Flags = null; _wall.Flags = null;
        _tile.All = _tile2.All = _wall.All = false;
        Main.QueueMainThreadAction(() =>
        {
            for (int i = 0; i < hooks.Length; i++)
            {
                try { hooks[i]?.Dispose(); } catch { }
            }
        });
    }

    /// <summary>World transition: drop the change grids so the next world rebuilds them at
    /// its own size. Ensure() used to keep the first world's grid forever, so on a larger
    /// world every mark past its bounds was silently dropped by Mark's clamps.</summary>
    internal static void OnWorldUnloaded()
    {
        _tile.ResetWorld();
        _tile2.ResetWorld();
        _wall.ResetWorld();
    }

    // ---- mark ------------------------------------------------------------
    /// <summary>
    /// WallDrawing.DrawWalls() skips drawing any wall behind a solid interior block via
    /// WallDrawing.FullTile(i, j) (which also inspects left/right neighbors' blockType and
    /// framing). Whenever a solid tile is broken, sloped, actuated, or Echo-coated, FullTile
    /// can flip true -> false for that cell or an adjacent cell, exposing a wall that was
    /// never rasterised into wallTarget or GWall. Marking _wall when any wall exists in the
    /// 3x3 neighborhood closes that stale-hole gap with zero cost on unwalled surface tiles.
    /// </summary>
    private static bool HasWallNear(int i, int j)
    {
        if (WorldGen.gen) return false;
        int maxX = Main.maxTilesX, maxY = Main.maxTilesY;
        if (maxX <= 0 || maxY <= 0) return false;
        int x0 = Math.Max(0, i - 1), x1 = Math.Min(maxX - 1, i + 1);
        int y0 = Math.Max(0, j - 1), y1 = Math.Min(maxY - 1, j + 1);
        for (int x = x0; x <= x1; x++)
        {
            for (int y = y0; y <= y1; y++)
            {
                if (Main.tile[x, y].WallType != WallID.None)
                    return true;
            }
        }
        return false;
    }

    private static void OnSquareTile(SquareOrig orig, int i, int j, bool resetFrame)
    {
        _tile.Mark(i, j);
        _tile2.Mark(i, j);
        if (HasWallNear(i, j)) _wall.Mark(i, j);
        orig(i, j, resetFrame);
    }

    private static void OnSquareWall(SquareOrig orig, int i, int j, bool resetFrame)
    {
        _wall.Mark(i, j);
        orig(i, j, resetFrame);
    }

    private static void OnWallFrame(SquareOrig orig, int i, int j, bool resetFrame)
    {
        _wall.Mark(i, j);
        orig(i, j, resetFrame);
    }

    private static void OnTileFrame(TileFrameOrig orig, int i, int j, bool resetFrame, bool noBreak)
    {
        _tile.Mark(i, j);
        _tile2.Mark(i, j);
        if (HasWallNear(i, j)) _wall.Mark(i, j);
        orig(i, j, resetFrame, noBreak);
    }

    private static bool OnPaintTile(PaintOrig orig, int i, int j, byte color, bool broadCast)
    {
        _tile.Mark(i, j);
        _tile2.Mark(i, j);
        return orig(i, j, color, broadCast);
    }

    private static bool OnPaintWall(PaintOrig orig, int i, int j, byte color, bool broadCast)
    {
        _wall.Mark(i, j);
        return orig(i, j, color, broadCast);
    }

    private static bool OnPaintCoatTile(PaintOrig orig, int i, int j, byte coating, bool broadCast)
    {
        _tile.Mark(i, j);
        _tile2.Mark(i, j);
        if (HasWallNear(i, j)) _wall.Mark(i, j);
        return orig(i, j, coating, broadCast);
    }

    private static bool OnPaintCoatWall(PaintOrig orig, int i, int j, byte coating, bool broadCast)
    {
        _wall.Mark(i, j);
        return orig(i, j, coating, broadCast);
    }

    /// <summary>Everything must be considered changed (resize, teleport, GI reinit).</summary>
    internal static void MarkAll()
    {
        _tile.MarkAll();
        _tile2.MarkAll();
        _wall.MarkAll();
    }

    internal static void ClearLatch()
    {
        _tile.All = false;
        _tile2.All = false;
        _wall.All = false;
    }

    // ---- query -----------------------------------------------------------
    /// <summary>Solid tile-layer damage inside a tile rect.</summary>
    internal static bool AnyTileIn(int tx, int ty, int tw, int th) => _tile.AnyIn(tx, ty, tw, th);

    /// <summary>Non-solid tile-layer (Tile2) damage inside a tile rect.</summary>
    internal static bool AnyTile2In(int tx, int ty, int tw, int th) => _tile2.AnyIn(tx, ty, tw, th);

    /// <summary>Wall-layer damage inside a tile rect.</summary>
    internal static bool AnyWallIn(int tx, int ty, int tw, int th) => _wall.AnyIn(tx, ty, tw, th);

    internal static int CollectTileRects(int tx, int ty, int tw, int th, Rectangle[] dst, int max)
        => _tile.Collect(tx, ty, tw, th, dst, max);

    internal static int CollectWallRects(int tx, int ty, int tw, int th, Rectangle[] dst, int max)
        => _wall.Collect(tx, ty, tw, th, dst, max);

    /// <summary>Consume the solid-tile damage a repair pass just covered.</summary>
    internal static void ClearTileRects(Rectangle[] rects, int count) => _tile.ClearRects(rects, count);

    /// <summary>Consume the wall damage a repair pass just covered.</summary>
    internal static void ClearWallRects(Rectangle[] rects, int count) => _wall.ClearRects(rects, count);

    /// <summary>A full solid-tile pass covered this drawable tile rectangle.</summary>
    internal static void ClearTileArea(int tx, int ty, int tw, int th) => _tile.ClearArea(tx, ty, tw, th);

    /// <summary>A full non-solid tile (Tile2) pass covered this drawable tile rectangle.</summary>
    internal static void ClearTile2Area(int tx, int ty, int tw, int th) => _tile2.ClearArea(tx, ty, tw, th);

    /// <summary>A full wall pass covered this drawable tile rectangle.</summary>
    internal static void ClearWallArea(int tx, int ty, int tw, int th) => _wall.ClearArea(tx, ty, tw, th);

    // ---- diagnostics -----------------------------------------------------
    private static readonly Rectangle[] _reportRects = new Rectangle[32];

    internal static string Report(int tx, int ty, int tw, int th)
    {
        int t = Count(_tile, tx, ty, tw, th, out int tTotal);
        int w = Count(_wall, tx, ty, tw, th, out int wTotal);
        int ra = t > 0 ? _tile.Collect(tx, ty, tw, th, _reportRects, _reportRects.Length) : 0;
        int rb = w > 0 ? _wall.Collect(tx, ty, tw, th, _reportRects, _reportRects.Length) : 0;
        return $"dirty=[tile {t}/{tTotal} wall {w}/{wTotal} rects={ra}/{rb} marks={Marks}" +
               $" all={(int)((_tile.All ? 1 : 0) | (_wall.All ? 2 : 0))} hooks={HookReport}]";
    }

    private static int Count(Grid g, int tx, int ty, int tw, int th, out int total)
    {
        total = 0;
        if (g.All) { total = 1; return 1; }
        g.Ensure();
        if (g.Flags == null) return 0;
        int dirty = 0;
        int cx0 = Math.Max(0, tx >> Shift), cy0 = Math.Max(0, ty >> Shift);
        int cx1 = Math.Min(g.W - 1, (tx + tw - 1) >> Shift);
        int cy1 = Math.Min(g.H - 1, (ty + th - 1) >> Shift);
        for (int cy = cy0; cy <= cy1; cy++)
            for (int cx = cx0; cx <= cx1; cx++)
            {
                total++;
                if (g.Flags[cy * g.W + cx]) dirty++;
            }
        return dirty;
    }
}
