using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;
using ReLogic.Content;

namespace RadianceCascadesTML;

/// <summary>Tiny bridge so the static capture code can log through the mod instance.</summary>
internal static class Logx
{
    internal static Action<string> Sink;
    internal static void Info(string s) => Sink?.Invoke(s);
    internal static void Warn(string s) => Sink?.Invoke("[warn] " + s);

    private static readonly Dictionary<string, long> WarnTicks = new();

    /// <summary>Warn once per key per interval, for failure paths on hooks that run every
    /// frame: a plain Warn there writes a line per frame for as long as the fault persists,
    /// which is how they ended up swallowed instead. Main thread only.</summary>
    internal static void WarnThrottled(string key, string s, int intervalMs = 10_000)
    {
        long now = Environment.TickCount64;
        if (WarnTicks.TryGetValue(key, out long last) && now - last < intervalMs) return;
        WarnTicks[key] = now;
        Warn(s);
    }
}

/// <summary>Which vanilla render pass a captured draw belongs to.</summary>
internal enum CaptureLayer : byte
{
    None = 0,
    Wall = 1,       // Main.RenderWalls  -> wallTarget
    Tile2 = 2,      // Main.RenderTiles2 -> tile2Target (non-solid: torches, plants, furniture)
    Tile = 3,       // Main.RenderTiles  -> tileTarget  (solid blocks)
    Water = 4,      // Main.RenderWater  -> waterTarget (liquids, drawn with TileBatch)
    Dynamic = 5,    // TileDrawing.PostDrawTiles(intoRenderTargets:false) -> straight to the screen
    Entity = 6,     // Players, NPCs, projectiles, items, gore drawn to screen
}

/// <summary>
/// Frame-level context for the deferred G-buffer capture: which vanilla pass is running, where
/// its render target sits in the world, and the per-sprite material lookup.
///
/// The geometry itself is NOT reconstructed here any more. Vanilla's own batchers already
/// produce the exact vertices they are about to rasterise - origin, scale, rotation and flip
/// baked in - and <see cref="TileVertexCapture"/> takes them at flush time. Re-deriving a quad
/// from the Draw() arguments lost the rotation, which is how tree canopies ended up standing
/// upright in the G-buffer while the albedo swayed.
///
/// What is still needed on this side is the mapping from a captured pixel to a world cell: the
/// material, shape and intrinsic emission of a sprite are world data, and the quads only carry
/// pixels. That mapping must not be guessed from a live camera read either - see FrameCamPos.
/// </summary>
internal static class DrawCaptureSystem
{
    internal const int LayerCount = 6;   // GPU index: 0 Wall, 1 Tile2, 2 Tile, 3 Water, 4 Dynamic, 5 Entity

    internal static int LayerIndex(CaptureLayer l) => (int)l - 1;

    /// <summary>True while a layer pass is being captured; every batcher flush is gated on it.</summary>
    internal static bool Recording => Enabled && Current != CaptureLayer.None;

    internal static CaptureLayer Current;
    internal static bool Enabled;

    /// <summary>Screen -> GI-domain transform for the Dynamic layer, refreshed each frame.</summary>
    private static Vector2 _dynBase;      // RT pixel that screen unscaled (0,0) maps to
    private static bool _dynEnabled;

    internal static Vector2 DynamicBase => _dynBase;
    internal static bool DynamicEnabled => _dynEnabled;

    /// <summary>Screen -> G-buffer transform for the Entity layer, aligned to Main.sceneTilePos.</summary>
    private static Vector2 _entBase;

    internal static Vector2 EntityBase => _entBase;
    /// <summary>Intrinsic self-emission (0..1) of the NPC or Projectile currently being drawn.</summary>
    internal static float EntitySelfEmit;
    internal static bool InWaterfallPass;

    internal struct TexProps
    {
        public IntPtr Native;
        public bool IsGlowMask;
        public bool IsTreeTop;
        public bool IgnoreEntity;
        public bool IsKnownTile;
        public byte TileMat;
        public bool TileMayEmit;
        public bool TileCanSlope;
        public bool IsKnownWall;
        public byte WallMat;
        public bool WallMayEmit;
        public sbyte WaterfallKind; // -2 weather drop (rain/snow), -1 none, 0 Water, 1 Lava, 2 Honey, 3 Shimmer
    }

    private static readonly Dictionary<Texture2D, IntPtr> _texCache = new(512);
    private static readonly Dictionary<Texture2D, TexProps> _texPropsCache = new(512);
    private static readonly Dictionary<IntPtr, int> _nativeToTile = new(1024);
    private static readonly Dictionary<IntPtr, int> _nativeToWall = new(512);
    private static readonly Dictionary<IntPtr, sbyte> _nativeToWaterfallKind = new(64);
    private static bool[] _tileAssetMapped;
    private static bool[] _wallAssetMapped;
    private static bool[] _waterfallAssetMapped;
    private static bool[] _glowMaskAssetMapped;
    private static bool[] _flameAssetMapped;
    private static bool[] _jellyfishBowlMapped;
    private static uint _specialExtraMask;
    private static FieldInfo _waterfallTexField;
    private static Func<WaterfallManager, Asset<Texture2D>[]> _getWaterfallTextures;
    private static int _assetScanGen = 1;
    private static int _lastAssetScanGen;
    private static readonly HashSet<IntPtr> _glowMasks = new();
    private static readonly HashSet<IntPtr> _treeTops = new();
    private static readonly HashSet<IntPtr> _ignoreEntityTextures = new();
    private static bool _specialRegistered;
    private static FieldInfo _texField;

    internal static void Reset()
    {
        Enabled = false;
        Current = CaptureLayer.None;
        // The Dynamic layer's per-frame transform must not survive a reset: a stale DynAnchor /
        // _dynEnabled made the next world's first Dynamic pushes reproject with the previous
        // world's camera (or claim "enabled" before UpdateDynamicTransform ever ran).
        _dynEnabled = false;
        DynAnchor = default;
        EntitySelfEmit = 0f;
        InWaterfallPass = false;
        _specialRegistered = false;
        _texCache.Clear();
        _texPropsCache.Clear();
        _nativeToTile.Clear();
        _nativeToWall.Clear();
        _nativeToWaterfallKind.Clear();
        _tileAssetMapped = null;
        _wallAssetMapped = null;
        _waterfallAssetMapped = null;
        _glowMaskAssetMapped = null;
        _flameAssetMapped = null;
        _jellyfishBowlMapped = null;
        _specialExtraMask = 0;
        _waterfallTexField = null;
        _getWaterfallTextures = null;
        _lastAssetScanGen = 0;
        _glowMasks.Clear();
        _treeTops.Clear();
        _ignoreEntityTextures.Clear();
        _treeTopScanTick = 0;
        _lastTreeTopScanTotal = -1;
        _lastPaintTileScanTotal = -1;
        _getTexNative = null;
        _texField = null;
        _paintTopsField = null;
        _paintBranchesField = null;
        _paintTilesField = null;
        _getPaintTops = null;
        _getPaintBranches = null;
        _getPaintTiles = null;
        _holderTargetField = null;
        _getHolderTarget = null;
        _tileVarKeyTypeField = null;
        NativeFailures = 0;
        _nativeFailLogged.Clear();
        _nativeLookupWarned = false;
        _scanWarnedTileWall = false;
        _scanWarnedWaterfall = false;
        _scanWarnedGlow = false;
        _scanWarnedPaint = false;
    }

    private static bool _scanWarnedTileWall, _scanWarnedWaterfall, _scanWarnedGlow, _scanWarnedPaint;

    internal static void OnMaterialMappingChanged()
    {
        _texPropsCache.Clear();
        _passGen++;
    }

    internal static void OnDeviceReset()
    {
        _texCache.Clear();
        _texPropsCache.Clear();
        _nativeToTile.Clear();
        _nativeToWall.Clear();
        _nativeToWaterfallKind.Clear();
        _tileAssetMapped = null;
        _wallAssetMapped = null;
        _waterfallAssetMapped = null;
        _glowMaskAssetMapped = null;
        _flameAssetMapped = null;
        _jellyfishBowlMapped = null;
        _specialExtraMask = 0;
        _specialRegistered = false;
        _glowMasks.Clear();
        _treeTops.Clear();
        _ignoreEntityTextures.Clear();
        _treeTopScanTick = 0;
        _lastTreeTopScanTotal = -1;
        _lastPaintTileScanTotal = -1;
    }

    // ---- pass control --------------------------------------------------------
    internal static void BeginFrame()
    {
        if (!_specialRegistered) RegisterSpecialTextures();
        _assetScanGen++;
        RefreshAnchors();
        for (int i = 0; i <= LayerCount; i++) _begun[i] = false;
        Current = CaptureLayer.None;
    }

    private static readonly bool[] _begun = new bool[LayerCount + 1];

    /// <summary>
    /// Open a capture bucket.
    ///
    /// The world layers are re-rendered from a block that runs OUTSIDE Main.DoDraw, and
    /// vanilla may render them more than once per frame, so a "clear once per frame" rule
    /// is wrong: the second render would append a second copy of every sprite, at a possibly
    /// different camera anchor, and the layer G-buffer would contain both. Every non
    /// dynamic layer therefore resets unconditionally - our lifetime is tied to the
    /// vanilla pass, not to the frame.
    ///
    /// The Dynamic layer is the exception: PostDrawTiles is called several times per frame
    /// (once per solidLayer / forRenderTargets combination) and all of those draws belong
    /// to the same screen image, so it resets only the first time in a frame.
    /// </summary>
    internal static bool WasBegun(CaptureLayer layer)
    {
        int li = LayerIndex(layer);
        return (uint)li < (uint)_begun.Length && _begun[li];
    }

    internal static void Begin(CaptureLayer layer)
    {
        if (!Enabled) return;
        // During PatchScope band repairs, world-layer capture stays active: TileDrawing only
        // visits the band's padded tile range, and LightingSystem.PushLayer routes the resulting
        // partial vertex stream to LayerGbuffer.RenderLayerBand (scissor-clipped to CurrentBand)
        // after PatchScope shifts the companion G-buffer in lockstep with vanilla's RT.
        int li = LayerIndex(layer);
        if (li < 0 || li >= LayerCount) return;
        EnsurePassAnchor();
        if (layer == CaptureLayer.Entity && !_begun[li])
            UpdateEntityTransform();
        if (layer is not (CaptureLayer.Dynamic or CaptureLayer.Entity) || !_begun[li])
        {
            _begun[li] = true;
            TileVertexCapture.BeginLayer(li);
        }
        Current = layer;
        RenderCount[li]++;
    }

    /// <summary>How many times each layer's vanilla pass actually ran (a layer can render
    /// once every few frames, and a render that captures 0 sprites is a different bug from a
    /// render that never happened at all).</summary>
    internal static readonly int[] RenderCount = new int[LayerCount + 1];

    /// <summary>Anchor that was live when each layer's companion buffer was rasterised.
    /// The merge must use THIS to place a layer, not the live anchor at merge time: the
    /// buffer is static between two world re-renders while the camera keeps moving, so
    /// using a per-frame anchor slides a static image by a few pixels every frame (fine
    /// vertical comb / shimmer).</summary>
    internal static readonly Vector2[] PushAnchorVec = new Vector2[LayerCount];
    internal static Vector2 DynAnchor;

    internal static void End()
    {
        if (Current != CaptureLayer.None)
        {
            int li = LayerIndex(Current);
            if (li >= 0 && li < LayerCount) PushAnchorVec[li] = CurrentAnchor;
        }
        Current = CaptureLayer.None;
    }

    /// <summary>
    /// One camera snapshot per frame, taken before vanilla starts drawing.
    ///
    /// The whole pipeline is placed relative to this, NOT to Main.sceneTilePos.
    /// Camera.UnscaledPosition is literally `Main.screenPosition` (Camera.cs:8), i.e. a
    /// mutable field, and vanilla mutates it *inside* the world render: RenderBackground()
    /// writes it (Main.cs:73550, 73646, 73699, 73893), and the renderNow block assigns
    /// sceneTilePos / sceneBackgroundPos / sceneWallPos / sceneTile2Pos / sceneWaterPos
    /// from four separate reads of it, so those four "anchors" differ by whatever the
    /// background pass did in between. Mixing them with a live read leaves a per-frame,
    /// camera-dependent offset between the G-buffer and the composite - a few pixels of Y at
    /// the surface, changing when the camera moves.
    /// </summary>
    internal static Vector2 FrameCamPos;

    /// <summary>
    /// True once the anchor for the current capture pass has been taken. A "pass" is one
    /// world render, and everything a pass produces - every layer's companion buffer plus
    /// the merge that consumes them - must be placed with the SAME anchor.
    ///
    /// It is deliberately not reset per frame: vanilla renders the world twice per displayed
    /// frame (the renderNow block, then the normal DoDraw), and re-snapshotting between them
    /// made the four layers record different anchors - the offsets rotated through
    /// 0/4/7/11 px and the merged G-buffer jumped 9..21% per frame. The flag is cleared when
    /// the merge has consumed the pass.
    /// </summary>
    private static bool _passAnchorValid;

    internal static void EndPass() => _passAnchorValid = false;

    private static void EnsurePassAnchor()
    {
        if (_passAnchorValid) return;
        _passAnchorValid = true;
        FrameCamPos = Main.screenPosition;
        RefreshAnchors();
    }

    /// <summary>The primary anchor of our own frame: layer-RT pixel (0,0) is this world pixel.</summary>
    internal static Vector2 CurrentAnchor
        => FrameCamPos - new Vector2(Main.offScreenRange, Main.offScreenRange);

    /// <summary>
    /// Candidate anchors for "layer-RT pixel (0,0) is which world pixel?".
    ///
    /// Vanilla renders the world layers from two different code paths in the same frame
    /// (the renderNow block that re-renders all four layers, and the normal draw), and the
    /// camera state is not identical in both, so a single hard-coded anchor resolved only
    /// the sprites of one of them: the other pass reported ~40k unresolved draws out of 70k,
    /// and every unresolved sprite is an unknown material.
    ///
    /// Instead of guessing, all plausible anchors are tried and the first one that lands on
    /// real map data wins. The sprite's PIXELS do not depend on this at all (they come
    /// straight from vanilla); only the material / emission lookup does.
    /// </summary>
    private static readonly Vector2[] _anchorCandidates = new Vector2[4];
    private static int _anchorCount;

    private static void AddUniqueAnchor(Vector2 cand)
    {
        for (int i = 0; i < _anchorCount; i++)
        {
            float dx = _anchorCandidates[i].X - cand.X;
            float dy = _anchorCandidates[i].Y - cand.Y;
            if (dx * dx + dy * dy < 0.25f) return;
        }
        if (_anchorCount < _anchorCandidates.Length)
            _anchorCandidates[_anchorCount++] = cand;
    }

    internal static void RefreshAnchors()
    {
        Vector2 off = new(Main.offScreenRange, Main.offScreenRange);
        // TileDrawing and WallDrawing position sprites at tile*16 - (int)screenPosition + offScreenRange,
        // so the primary layer-RT origin is floor(FrameCamPos) - off (exact integer texel alignment).
        Vector2 unscaled = new(MathF.Floor(FrameCamPos.X), MathF.Floor(FrameCamPos.Y));
        _anchorCount = 0;
        AddUniqueAnchor(unscaled - off);
        AddUniqueAnchor(Main.sceneTilePos);
        _passGen++;
    }

    /// <summary>
    /// Refresh the world->layer-RT mapping used by the per-frame Dynamic layer.
    ///
    /// In FNA, SpriteBatch.Draw stores unscaled coordinates (worldPos - Main.screenPosition)
    /// into vertexInfo on the CPU. The Main.Transform matrix is only evaluated on the GPU.
    /// Therefore, the CPU vertices are already in 1:1 unzoomed pixel space.
    /// They are mapped into the companion RT frame (origin CurrentAnchor) by:
    /// rtPixel = worldPos - CurrentAnchor = (vertexPos + Main.screenPosition) - CurrentAnchor
    ///         = vertexPos + (Main.screenPosition - CurrentAnchor).
    /// </summary>
    internal static void UpdateDynamicTransform(float zoom)
    {
        EnsurePassAnchor();
        ScanPaintSystemTreeTops();
        _dynEnabled = true;
        // Rasterise Dynamic directly in Main.sceneTilePos space when available so MergeGbuffers
        // does not introduce a +-0.5 px MathF.Round(gi - dynA) offset on rotated foliage tips.
        Vector2 anchor = Main.sceneTilePos != Vector2.Zero ? Main.sceneTilePos : CurrentAnchor;
        DynAnchor = anchor;
        _dynBase = Main.screenPosition - anchor;
    }

    internal static void UpdateEntityTransform()
    {
        EnsurePassAnchor();
        Vector2 anchor = Main.sceneTilePos != Vector2.Zero ? Main.sceneTilePos : CurrentAnchor;
        _entBase = Main.screenPosition - anchor;
    }

    // ---- per-sprite material lookup -----------------------------------------
    // Sprite centres come in runs (the 9 sprites of one sliced tile all land in the same RT
    // cell), so the last resolved cell is cached. The generation counter is part of the key:
    // the anchor changes between passes, and a stale hit would shade a cell with the material
    // of whatever cell used to be there.
    // ---- material-resolution probes (pure-CPU accounting) -------------------
    // ResolveSpriteProps runs once per captured sprite (~22k per managed pass) and, on a cell
    // miss, walks up to 4 anchor candidates, each of which does a ring search of up to 9
    // cells. Which of those is actually being paid is invisible to a stopwatch, so the counts
    // are recorded here (four int increments, nothing else) and printed once a second.
    //   anchors/miss > 1  -> the layer anchors disagree (vanilla staggers layers), so the
    //                        row above is being paid for stale geometry
    //   cells/anchor > 1  -> the ring search is being paid (sprite centres landing in empty
    //                        cells, e.g. tree canopies, tall furniture)
    private static int _probeMisses, _probeAnchors, _probeCells;

    internal static void CountAnchorTry() => _probeAnchors++;
    internal static void CountCellProbe() => _probeCells++;
    internal static void CountResolveMiss() => _probeMisses++;

    internal static string TakeProbeStats()
    {
        int misses = _probeMisses, anchors = _probeAnchors, cells = _probeCells;
        long nativeFail = NativeFailures;
        _probeMisses = _probeAnchors = _probeCells = 0;
        NativeFailures = 0;
        string probe = misses == 0 ? "probe=(no cell misses)" : $"probe={anchors}a/{cells}c per {misses} miss";
        return nativeFail > 0 ? $"{probe} nativeSkip={nativeFail}" : probe;
    }

    private struct CellCacheSlot
    {
        public int Gen, Layer, Tx, Ty;
        public byte Mat, Shape;
        public float Emit;
        public bool Resolved;
    }

    private const int CellCacheMask = 4095;
    private static readonly CellCacheSlot[] _cellCache = new CellCacheSlot[4096];
    private static int _passGen;

    /// <summary>
    /// Resolve texture-level classification once per batch run so the per-sprite loop avoids
    /// repeated HashSet lookups and can short-circuit Main.tile probes on known textures.
    /// </summary>
    internal static TexProps ResolveTexProps(Texture2D tex)
    {
        if (tex == null) return default;
        if (_texPropsCache.TryGetValue(tex, out TexProps cached))
        {
            if (InWaterfallPass && cached.WaterfallKind == -1)
            {
                ScanNewlyLoadedWaterfallAssets();
                if (_nativeToWaterfallKind.TryGetValue(cached.Native, out sbyte lateWfKind))
                {
                    cached.WaterfallKind = lateWfKind;
                    _texPropsCache[tex] = cached;
                }
            }
            return cached;
        }

        IntPtr native = NativeOf(tex);
        if (native == IntPtr.Zero)
        {
            // A texture we cannot resolve is not a sprite we can silently drop: with no SRV
            // bound, LayerGbuffer still draws and increments Draws, but TileQuad discards
            // every texel - an empty G-buffer that every counter calls healthy. Count it.
            NativeFailures++;
            string name = string.IsNullOrEmpty(tex.Name) ? "<unnamed>" : tex.Name;
            if (_nativeFailLogged.Count < 32 && _nativeFailLogged.Add(name))
                Logx.Warn($"[capture] texture '{name}' has no native D3D11 handle - its sprites are skipped");
            return default;
        }

        if (!_nativeToTile.ContainsKey(native) && !_nativeToWall.ContainsKey(native)
            && _lastAssetScanGen != _assetScanGen)
        {
            _lastAssetScanGen = _assetScanGen;
            ScanNewlyLoadedTileWallAssets();
        }
        if (InWaterfallPass && !_nativeToWaterfallKind.ContainsKey(native))
            ScanNewlyLoadedWaterfallAssets();

        sbyte wfKind = _nativeToWaterfallKind.TryGetValue(native, out sbyte mappedWf)
            ? mappedWf
            : ClassifyWaterfallTextureName(tex.Name);

        TexProps tp = new()
        {
            Native = native,
            IsGlowMask = _glowMasks.Contains(native),
            IsTreeTop = _treeTops.Contains(native),
            IgnoreEntity = _ignoreEntityTextures.Contains(native) || IsProceduralMiscTextureName(tex.Name),
            WaterfallKind = wfKind,
        };

        if (_nativeToTile.TryGetValue(native, out int tileType) && tileType >= 0)
        {
            tp.IsKnownTile = true;
            tp.TileMat = (byte)PbrMaterialRegistry.TileMaterial(tileType);
            tp.TileMayEmit = (uint)tileType < (uint)Main.tileLighted.Length && Main.tileLighted[tileType];
            tp.TileCanSlope = ((uint)tileType < (uint)Main.tileSolid.Length && Main.tileSolid[tileType])
                || ((uint)tileType < (uint)TileID.Sets.Platforms.Length && TileID.Sets.Platforms[tileType]);
        }

        if (_nativeToWall.TryGetValue(native, out int wallType) && wallType > 0)
        {
            tp.IsKnownWall = true;
            tp.WallMat = (byte)PbrMaterialRegistry.WallMaterial(wallType);
            tp.WallMayEmit = PbrMaterialRegistry.IsWallLit(wallType);
        }

        if (_texPropsCache.Count > 8192) _texPropsCache.Clear();
        _texPropsCache[tex] = tp;
        return tp;
    }

    internal static bool ShouldSkipCapture(CaptureLayer layer, in TexProps tp)
        => tp.Native == IntPtr.Zero || (layer == CaptureLayer.Entity && tp.IgnoreEntity);

    /// <summary>
    /// Material / shape / emission for the sprite whose centre is <paramref name="rtCenter"/>
    /// in the given layer's RT.
    ///
    /// A miss must never cost us the sprite: the pixels come straight from vanilla, and a
    /// dropped sprite is a hole in the G-buffer, so an unresolved cell falls back to a generic
    /// material for its layer and is counted.
    /// </summary>
    /// <summary>TileG0.b bit 3: Illuminant Coating (IsTileFullbright / IsWallFullbright) renders unlit.</summary>
    private const byte ShapeFullbright = 0x08;

    private static byte PackShapeLayer(byte shape, PbrMaterialRegistry.SurfaceLayer surfLayer)
        => (byte)((shape & 0x0F) | (((int)surfLayer & 0x07) << 4));

    private static PbrMaterialRegistry.SurfaceLayer ResolveSurfaceLayer(CaptureLayer capturePass, byte matId)
        => capturePass switch
        {
            CaptureLayer.Wall => PbrMaterialRegistry.SurfaceLayer.Wall,
            CaptureLayer.Water => PbrMaterialRegistry.SurfaceLayer.Liquid,
            CaptureLayer.Tile => PbrMaterialRegistry.IsTransSolidMaterial(matId)
                ? PbrMaterialRegistry.SurfaceLayer.TransSolid
                : PbrMaterialRegistry.SurfaceLayer.Solid,
            _ => PbrMaterialRegistry.SurfaceLayer.NonSolid,
        };

    internal static void ResolveSpriteProps(CaptureLayer layer, in TexProps tp, float rtCenterX,
        float rtCenterY, float spanX, float spanY, out byte mat, out byte shapeLayer, out float emit, out bool resolved)
    {
        int li = LayerIndex(layer);

        if (layer == CaptureLayer.Entity)
        {
            mat = 0;
            shapeLayer = (byte)((li + 1) << 4);
            emit = tp.IsGlowMask ? 1f : EntitySelfEmit;
            resolved = true;
            return;
        }

        // Foliage and decorations drawn in Dynamic layer (PostDrawTiles):
        // Covers tree canopies, wind-swayed vines/grass, but ALSO ceiling-hanging light fixtures
        // (Chandeliers = 34, HangingLanterns = 42, ChineseLanterns = 95, HeartLantern = 126,
        // StarInBottle = 444, SoulLanterns = 581, Pylons = 597, etc.).
        if (layer == CaptureLayer.Dynamic)
        {
            if (InWaterfallPass)
            {
                if (tp.WaterfallKind == WaterfallWeatherDrop)
                {
                    // RainCloud (Waterfall_11/12) and SnowCloud (Waterfall_22) precipitation are
                    // routed to the behind-solid weather RT (_bgWeatherCapture) by OnWaterfallDrawHook.
                    // Skip here defensively so they never enter GDyn even if drawn by an external pass.
                    mat = 0;
                    shapeLayer = 0;
                    emit = 0f;
                    resolved = false;
                    return;
                }
                // Waterfalls render between Tile2 (trees) and Tile (solid terrain), so placing them
                // in the Dynamic raster pass preserves vanilla's exact occlusion order while emitting
                // SurfaceLayer.Liquid directly into TileG0.
                bool glowWaterfall = tp.WaterfallKind == WaterfallGlow;
                int kind = glowWaterfall ? LiquidID.Water
                    : (tp.WaterfallKind >= 0 ? tp.WaterfallKind : LiquidID.Water);
                mat = (byte)PbrMaterialRegistry.LiquidMaterial(kind);
                shapeLayer = PackShapeLayer(0, PbrMaterialRegistry.SurfaceLayer.Liquid);
                emit = kind == LiquidID.Lava ? 0.85f
                     : (kind == LiquidID.Shimmer ? 0.65f
                     : (glowWaterfall ? 0.45f : 0f));
                resolved = true;
                return;
            }
            shapeLayer = PackShapeLayer(0, PbrMaterialRegistry.SurfaceLayer.NonSolid);
            if (tp.IsGlowMask)
            {
                mat = (byte)PbrMaterialRegistry.MatId.Torch;
                emit = 1f;
                resolved = true;
                return;
            }
            if (tp.IsTreeTop)
            {
                mat = (byte)PbrMaterialRegistry.MatId.TreeLeaves;
                emit = 0f;
                resolved = true;
                return;
            }

            // The texture of every vanilla tile drawn in PostDrawTiles identifies that tile
            // exactly (vines, grass, herbs, chandeliers, pylons, master-trophy bases, ...), so
            // trust it. The old "sprite bigger than 1.5 tiles => tree canopy" guess stays only as
            // the fallback for textures that identify nothing (modded sway foliage, mod tree tops,
            // ModTile.SpecialDraw), where it used to mislabel a MasterTrophyBase as foliage.
            mat = tp.IsKnownTile ? tp.TileMat : (byte)0;
            emit = 0f;

            if (mat == 0 || tp.TileMayEmit)
            {
                if (_anchorCount == 0) RefreshAnchors();
                Vector2 center = new(rtCenterX, rtCenterY);
                bool foundLit = false;
                // Dynamic vertices were placed with DynAnchor (_dynBase = screenPosition - DynAnchor),
                // not _anchorCandidates[0]. Probe that exact mapping first so swinging lanterns,
                // chandeliers and pylons resolve their real cell instead of a camera-shifted one.
                if (_dynEnabled
                    && ResolveCell(layer, DynAnchor + center, out int dynTx, out int dynTy, out Tile dynTile, out _)
                    && dynTile.HasTile
                    && (uint)dynTile.TileType < (uint)Main.tileLighted.Length
                    && Main.tileLighted[dynTile.TileType])
                {
                    if (mat == 0) mat = (byte)PbrMaterialRegistry.TileMaterial(dynTile.TileType);
                    emit = PbrMaterialRegistry.EmissionStrength(PbrMaterialRegistry.IntrinsicEmission(dynTx, dynTy, dynTile));
                    if (dynTile.IsTileFullbright)
                        shapeLayer = PackShapeLayer(ShapeFullbright, PbrMaterialRegistry.SurfaceLayer.NonSolid);
                    foundLit = true;
                }
                if (!foundLit)
                {
                    for (int a = 0; a < _anchorCount; a++)
                    {
                        if (ResolveCell(layer, _anchorCandidates[a] + center, out int tx, out int ty, out Tile tile, out _))
                        {
                            if (tile.HasTile && (uint)tile.TileType < (uint)Main.tileLighted.Length && Main.tileLighted[tile.TileType])
                            {
                                if (mat == 0) mat = (byte)PbrMaterialRegistry.TileMaterial(tile.TileType);
                                emit = PbrMaterialRegistry.EmissionStrength(PbrMaterialRegistry.IntrinsicEmission(tx, ty, tile));
                                if (tile.IsTileFullbright)
                                    shapeLayer = PackShapeLayer(ShapeFullbright, PbrMaterialRegistry.SurfaceLayer.NonSolid);
                                break;
                            }
                        }
                    }
                }
            }

            // Tree canopies (80x80 or 114x98) and branches (40x40) have span > 24px, or are in _treeTops.
            // Small sprites (grass blades 16x16, vines) are plant foliage.
            if (mat == 0)
                mat = (spanX > 24f || spanY > 24f)
                    ? (byte)PbrMaterialRegistry.MatId.TreeLeaves
                    : (byte)PbrMaterialRegistry.MatId.Plant;

            resolved = true;
            return;
        }

        // Fast paths when the batch texture uniquely identifies a non-emitting wall or unsloped
        // non-solid tile (e.g. tree trunks, furniture, plants): zero per-sprite Main.tile reads,
        // except one anchor-0 probe so Illuminant Coating / actuated blocks are never dropped.
        if (layer == CaptureLayer.Wall && tp.IsKnownWall && !tp.WallMayEmit)
        {
            byte wallShape = 0;
            if (_anchorCount == 0) RefreshAnchors();
            Vector2 wallAnchor = _anchorCandidates[0];
            int wallTx = (int)MathF.Floor((wallAnchor.X + rtCenterX) * (1f / 16f));
            int wallTy = (int)MathF.Floor((wallAnchor.Y + rtCenterY) * (1f / 16f));
            if (InWorld(wallTx, wallTy) && Main.tile[wallTx, wallTy].IsWallFullbright)
                wallShape |= ShapeFullbright;
            mat = tp.WallMat;
            shapeLayer = PackShapeLayer(wallShape, PbrMaterialRegistry.SurfaceLayer.Wall);
            emit = tp.IsGlowMask ? 1f : 0f;
            resolved = mat != 0;
            return;
        }

        if (layer == CaptureLayer.Tile2 && tp.IsKnownTile && !tp.TileMayEmit && !tp.TileCanSlope)
        {
            byte tile2Shape = 0;
            PbrMaterialRegistry.SurfaceLayer tile2Layer = PbrMaterialRegistry.SurfaceLayer.NonSolid;
            if (_anchorCount == 0) RefreshAnchors();
            Vector2 tile2Anchor = _anchorCandidates[0];
            int tile2X = (int)MathF.Floor((tile2Anchor.X + rtCenterX) * (1f / 16f));
            int tile2Y = (int)MathF.Floor((tile2Anchor.Y + rtCenterY) * (1f / 16f));
            if (InWorld(tile2X, tile2Y))
            {
                Tile tile2 = Main.tile[tile2X, tile2Y];
                if (tile2.HasTile)
                {
                    if (tile2.IsActuated || tile2.TileType == TileID.InactiveStoneBlock)
                        tile2Layer = PbrMaterialRegistry.SurfaceLayer.Actuated;
                    if (tile2.IsTileFullbright) tile2Shape |= ShapeFullbright;
                }
            }
            mat = tp.IsTreeTop ? (byte)PbrMaterialRegistry.MatId.TreeLeaves : tp.TileMat;
            shapeLayer = PackShapeLayer(tile2Shape, tile2Layer);
            emit = tp.IsGlowMask ? 1f : 0f;
            resolved = mat != 0;
            return;
        }

        // Solid tiles (CaptureLayer.Tile). TileDrawFastPath collapses vanilla's 9-slice draw into
        // ONE quad per cell, so the 4096-slot cell cache was written on every solid tile sprite and
        // essentially never read back. A known, non-emitting tile texture also pins every output of
        // the slow path for the cell it is drawn in:
        //   * mat: the slow path prefers (tp.IsKnownTile && !tp.TileMayEmit) over TileMaterial of
        //     the resolved tile, so it is tp.TileMat whether the cell holds this texture's type or
        //     not (a shared texture is mapped to -1 and never becomes IsKnownTile).
        //   * shape / surface layer: read from the SAME cell the direct probe resolves.
        //   * emit: the slow path takes tileMayEmit from the resolved TILE, not from tp, so it is
        //     reproduced below for the (unlikely) cell that holds a different, light-emitting type.
        // The probe below is the slow path's `ok0` test verbatim. When it fails (sprite centre on an
        // empty/overhang cell) we deliberately fall through: the ring search and anchor retry are
        // what resolve those, and they must keep running.
        if (layer == CaptureLayer.Tile && tp.IsKnownTile && !tp.TileMayEmit)
        {
            if (_anchorCount == 0) RefreshAnchors();
            Vector2 tileAnchor = _anchorCandidates[0];
            int solidX = (int)MathF.Floor((tileAnchor.X + rtCenterX) * (1f / 16f));
            int solidY = (int)MathF.Floor((tileAnchor.Y + rtCenterY) * (1f / 16f));
            if (InWorld(solidX, solidY))
            {
                Tile t0 = Main.tile[solidX, solidY];
                if (t0.HasTile && (uint)t0.TileType < (uint)Main.tileSolid.Length && Main.tileSolid[t0.TileType])
                {
                    byte solidMat = tp.TileMat;
                    float solidEmit = 0f;
                    if (solidMat != 0
                        && (uint)t0.TileType < (uint)Main.tileLighted.Length && Main.tileLighted[t0.TileType])
                    {
                        solidEmit = PbrMaterialRegistry.EmissionStrength(
                            PbrMaterialRegistry.IntrinsicEmission(solidX, solidY, t0));
                    }

                    byte solidShape = 0;
                    PbrMaterialRegistry.SurfaceLayer solidLayer =
                        ResolveSurfaceLayer(CaptureLayer.Tile, solidMat);
                    bool actuated = false;
                    if (t0.IsActuated || t0.TileType == TileID.InactiveStoneBlock)
                    {
                        // Actuated / inactive blocks move but never block plane light.
                        solidLayer = PbrMaterialRegistry.SurfaceLayer.Actuated;
                        actuated = true;
                    }
                    else if (t0.IsHalfBlock) solidShape = 1;
                    else if (t0.Slope != 0) solidShape = (byte)(1 + (int)t0.Slope);
                    if (t0.IsTileFullbright) solidShape |= ShapeFullbright;

                    byte solidShapeLayer = PackShapeLayer(solidShape, solidLayer);
                    // Same sealed-wall bit the cache-miss path appends for actuated solids.
                    if (actuated && t0.WallType != WallID.None
                        && PbrMaterialRegistry.WallMaterial(t0.WallType) != (int)PbrMaterialRegistry.MatId.WallGlass)
                    {
                        solidShapeLayer |= 0x80;
                    }

                    mat = solidMat;
                    shapeLayer = solidShapeLayer;
                    emit = solidEmit;
                    resolved = solidMat != 0;
                    if (tp.IsGlowMask) { emit = 1f; resolved = true; }
                    else if (tp.IsTreeTop) { mat = (byte)PbrMaterialRegistry.MatId.TreeLeaves; resolved = true; }
                    return;
                }
            }
        }

        if (_anchorCount == 0) RefreshAnchors();
        Vector2 anchor0 = _anchorCandidates[0];

        int tileX = (int)MathF.Floor((anchor0.X + rtCenterX) * (1f / 16f));
        int tileY = (int)MathF.Floor((anchor0.Y + rtCenterY) * (1f / 16f));
        int slotIdx = ((tileX * 73856093) ^ (tileY * 19349663) ^ li) & CellCacheMask;
        ref CellCacheSlot slot = ref _cellCache[slotIdx];

        if (slot.Gen == _passGen && slot.Layer == li && slot.Tx == tileX && slot.Ty == tileY)
        {
            mat = slot.Mat;
            shapeLayer = slot.Shape;
            emit = slot.Emit;
            resolved = slot.Resolved;
        }
        else
        {
            CountResolveMiss();

            bool found = false;
            int hitTx = tileX, hitTy = tileY;
            int hitRing = 0;
            Tile tile = default;
            if (InWorld(tileX, tileY))
            {
                CountAnchorTry();
                CountCellProbe();
                Tile t0 = Main.tile[tileX, tileY];
                bool ok0 = layer switch
                {
                    CaptureLayer.Wall => t0.WallType != WallID.None,
                    CaptureLayer.Water => t0.LiquidAmount > 0,
                    CaptureLayer.Tile => t0.HasTile && (uint)t0.TileType < (uint)Main.tileSolid.Length && Main.tileSolid[t0.TileType],
                    _ => t0.HasTile,
                };
                if (ok0)
                {
                    found = true;
                    tile = t0;
                }
            }
            if (!found)
            {
                Vector2 center = new(rtCenterX, rtCenterY);
                for (int a = 0; a < _anchorCount && !found; a++)
                {
                    CountAnchorTry();
                    found = ResolveCell(layer, _anchorCandidates[a] + center, out hitTx, out hitTy, out tile, out hitRing, skipRing0: a == 0);
                }
            }

            mat = 0;
            emit = 0f;
            byte shape = 0;
            PbrMaterialRegistry.SurfaceLayer surfLayer = PbrMaterialRegistry.SurfaceLayer.Solid;
            bool actuatedSurface = false;
            if (found)
            {
                if (layer == CaptureLayer.Wall)
                {
                    mat = (byte)PbrMaterialRegistry.WallMaterial(tile.WallType);
                    if (mat == (byte)PbrMaterialRegistry.MatId.WallGlow && hitRing <= 1)
                        emit = PbrMaterialRegistry.EmissionStrength(
                            PbrMaterialRegistry.IntrinsicEmission(hitTx, hitTy, tile));
                    if (tile.IsWallFullbright) shape |= ShapeFullbright;
                }
                else if (layer == CaptureLayer.Water)
                {
                    mat = (byte)PbrMaterialRegistry.LiquidMaterial(tile.LiquidAmount > 0 ? tile.LiquidType : 0);
                    if (mat is (byte)PbrMaterialRegistry.MatId.Lava or (byte)PbrMaterialRegistry.MatId.Shimmer)
                        emit = PbrMaterialRegistry.EmissionStrength(
                            PbrMaterialRegistry.IntrinsicEmission(hitTx, hitTy, tile));
                }
                else if (tile.HasTile)
                {
                    mat = (tp.IsKnownTile && !tp.TileMayEmit) ? tp.TileMat : (byte)PbrMaterialRegistry.TileMaterial(tile.TileType);
                    bool tileMayEmit = (uint)tile.TileType < (uint)Main.tileLighted.Length && Main.tileLighted[tile.TileType];
                    if (mat != 0 && hitRing <= 1 && tileMayEmit)
                        emit = PbrMaterialRegistry.EmissionStrength(
                            PbrMaterialRegistry.IntrinsicEmission(hitTx, hitTy, tile));
                }

                surfLayer = ResolveSurfaceLayer(layer, mat);
                if (layer is CaptureLayer.Tile or CaptureLayer.Tile2 && tile.HasTile)
                {
                    if (tile.IsActuated || tile.TileType == TileID.InactiveStoneBlock)
                    {
                        // Actuated / inactive blocks move but never block plane light.
                        surfLayer = PbrMaterialRegistry.SurfaceLayer.Actuated;
                        actuatedSurface = true;
                    }
                    else if (tile.IsHalfBlock) shape = 1;
                    else if (tile.Slope != 0) shape = (byte)(1 + (int)tile.Slope);

                    if (tile.IsTileFullbright) shape |= ShapeFullbright;
                }
            }

            resolved = found && mat != 0;
            if (!resolved)
            {
                mat = layer switch
                {
                    CaptureLayer.Wall => tp.IsKnownWall ? tp.WallMat : (byte)PbrMaterialRegistry.MatId.WallStone,
                    CaptureLayer.Water => (byte)PbrMaterialRegistry.MatId.Water,
                    CaptureLayer.Dynamic => (byte)PbrMaterialRegistry.MatId.TreeLeaves,
                    _ => tp.IsKnownTile ? tp.TileMat : (byte)PbrMaterialRegistry.MatId.Stone,
                };
                emit = 0f;
            }
            shapeLayer = PackShapeLayer(shape, actuatedSurface ? surfLayer : ResolveSurfaceLayer(layer, mat));
            // Vanilla WallDrawing skips walls behind FullTile() even when actuated, so GWall is
            // absent under actuated solids; preserve bit 7 (GB_WALL_BIT) when an opaque wall sits
            // behind the actuated block so skylight does not leak through sealed statue/indoor walls.
            if (actuatedSurface && tile.WallType != WallID.None
                && PbrMaterialRegistry.WallMaterial(tile.WallType) != (int)PbrMaterialRegistry.MatId.WallGlass)
            {
                shapeLayer |= 0x80;
            }

            slot.Gen = _passGen;
            slot.Layer = li;
            slot.Tx = tileX;
            slot.Ty = tileY;
            slot.Mat = mat;
            slot.Shape = shapeLayer;
            slot.Emit = emit;
            slot.Resolved = resolved;
        }

        // Texture-driven overrides, using pre-resolved TexProps instead of per-sprite HashSets.
        if (tp.IsGlowMask) { emit = 1f; resolved = true; }
        else if (tp.IsTreeTop) { mat = (byte)PbrMaterialRegistry.MatId.TreeLeaves; resolved = true; }
    }

    /// <summary>
    /// The sprite's pixels are in a layer RT whose pixel (0,0) is the anchor, so
    /// world = layerPos + (Main.Camera.UnscaledPosition - offScreenRange). Main.sceneTilePos
    /// cannot be used here: vanilla assigns it only AFTER RenderTiles returns
    /// (Main.cs:79369-79383), so inside the capture hook it still holds the previous frame's
    /// anchor and every material lookup would be shifted by the camera delta.
    /// </summary>
    private static bool ResolveCell(CaptureLayer layer, Vector2 world, out int tx, out int ty, out Tile tile, out int hitRing, bool skipRing0 = false)
    {
        tx = (int)MathF.Floor(world.X / 16f);
        ty = (int)MathF.Floor(world.Y / 16f);
        tile = default;
        hitRing = 0;
        int startRing = skipRing0 ? 1 : 0;
        for (int ring = startRing; ring < 2; ring++)
        {
            for (int dy = -ring; dy <= ring; dy++)
            {
                for (int dx = -ring; dx <= ring; dx++)
                {
                    if (ring > 0 && Math.Abs(dx) != ring && Math.Abs(dy) != ring) continue;
                    int x = tx + dx, y = ty + dy;
                    if (!InWorld(x, y)) continue;
                    CountCellProbe();
                    Tile t = Main.tile[x, y];
                    bool ok = layer switch
                    {
                        CaptureLayer.Wall => t.WallType != WallID.None,
                        CaptureLayer.Water => t.LiquidAmount > 0,
                        CaptureLayer.Tile => t.HasTile && (uint)t.TileType < (uint)Main.tileSolid.Length && Main.tileSolid[t.TileType],
                        _ => t.HasTile,
                    };
                    if (!ok) continue;
                    tx = x; ty = y; tile = t; hitRing = ring;
                    return true;
                }
            }
        }
        return false;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static bool InWorld(int x, int y)
        => x > 0 && y > 0 && x < Main.maxTilesX - 1 && y < Main.maxTilesY - 1;

    // ---- texture handles -----------------------------------------------------
    /// <summary>FNA texture -> native D3D11 resource, memoised per frame. The reflection
    /// into FNA's private Texture.texture field is the single most expensive part of the
    /// capture (one reflective field read + one P/Invoke per texture), so it is cached.</summary>
    private static Func<Texture, IntPtr> _getTexNative;

    internal static long NativeFailures;
    private static readonly HashSet<string> _nativeFailLogged = new(StringComparer.Ordinal);
    private static bool _nativeLookupWarned;

    internal static IntPtr NativeOf(Texture2D tex)
    {
        if (tex == null) return IntPtr.Zero;
        if (_texCache.TryGetValue(tex, out IntPtr cached) && cached != IntPtr.Zero) return cached;
        IntPtr native = IntPtr.Zero;
        try
        {
            if (_texField == null)
            {
                _texField = typeof(Texture).GetField("texture",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                    ?? typeof(Texture2D).GetField("texture",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (_texField != null)
                {
                    var dm = new DynamicMethod("GetTexNative", typeof(IntPtr), new[] { typeof(Texture) },
                        typeof(DrawCaptureSystem).Module, skipVisibility: true);
                    ILGenerator il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    if (_texField.DeclaringType != typeof(Texture))
                        il.Emit(OpCodes.Castclass, _texField.DeclaringType!);
                    il.Emit(OpCodes.Ldfld, _texField);
                    il.Emit(OpCodes.Ret);
                    _getTexNative = (Func<Texture, IntPtr>)dm.CreateDelegate(typeof(Func<Texture, IntPtr>));
                }
                else if (!_nativeLookupWarned)
                {
                    _nativeLookupWarned = true;
                    Logx.Warn("[capture] FNA Texture.texture field not found - sprite capture would be empty");
                }
            }
            if (_getTexNative != null)
            {
                IntPtr fna = _getTexNative(tex);
                if (fna != IntPtr.Zero)
                    native = Fna3dInterop.GetNativeD3D11Resource(fna);
            }
        }
        catch (Exception e)
        {
            native = IntPtr.Zero;
            if (!_nativeLookupWarned)
            {
                _nativeLookupWarned = true;
                Logx.Warn("[capture] native texture lookup failed: " + e);
            }
        }
        if (native != IntPtr.Zero)
            _texCache[tex] = native;
        if (_texCache.Count > 8192) _texCache.Clear();
        return native;
    }

    /// <summary>Peek at a texture's native handle without recording anything (used to
    /// identify GlowMask / tree atlases from the texture collection itself).</summary>
    internal static IntPtr PeekNative(Texture2D tex) => tex == null ? IntPtr.Zero : NativeOf(tex);

    internal static void RegisterGlowMask(Texture2D tex) { IntPtr p = PeekNative(tex); if (p != IntPtr.Zero && _glowMasks.Add(p)) _texPropsCache.Clear(); }
    internal static void RegisterTreeTop(Texture2D tex) { IntPtr p = PeekNative(tex); if (p != IntPtr.Zero && _treeTops.Add(p)) _texPropsCache.Clear(); }
    internal static void RegisterIgnoreEntityTexture(Texture2D tex) { IntPtr p = PeekNative(tex); if (p != IntPtr.Zero && _ignoreEntityTextures.Add(p)) _texPropsCache.Clear(); }

    private const sbyte WaterfallWeatherDrop = -2;
    /// <summary>Rainbow (style 2) and Gemspark (styles 15..21) waterfalls glow without being a liquid kind.</summary>
    private const sbyte WaterfallGlow = 4;

    private static readonly (string Suffix, sbyte Kind)[] WaterfallSuffixes =
    [
        ("Waterfall_1",  (sbyte)LiquidID.Lava),
        ("Waterfall_2",  WaterfallGlow),
        ("Waterfall_11", WaterfallWeatherDrop),
        ("Waterfall_12", WaterfallWeatherDrop),
        ("Waterfall_14", (sbyte)LiquidID.Honey),
        ("Waterfall_15", WaterfallGlow),
        ("Waterfall_16", WaterfallGlow),
        ("Waterfall_17", WaterfallGlow),
        ("Waterfall_18", WaterfallGlow),
        ("Waterfall_19", WaterfallGlow),
        ("Waterfall_20", WaterfallGlow),
        ("Waterfall_21", WaterfallGlow),
        ("Waterfall_22", WaterfallWeatherDrop),
        ("Waterfall_25", (sbyte)LiquidID.Shimmer),
    ];

    private static sbyte ClassifyWaterfallTextureName(string name)
    {
        if (string.IsNullOrEmpty(name)) return -1;
        foreach (var (suffix, kind) in WaterfallSuffixes)
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return kind;
        return name.IndexOf("Waterfall_", StringComparison.OrdinalIgnoreCase) >= 0
            ? (sbyte)LiquidID.Water
            : (sbyte)-1;
    }

    private static readonly string[] ProceduralMiscTexturePaths =
    [
        "Images/Misc/Perlin",
        "Images/Misc/noise",
        "Images/Misc/Ripples",
    ];

    private static bool IsProceduralMiscTextureName(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        string normalized = name.Replace('\\', '/');
        foreach (string path in ProceduralMiscTexturePaths)
        {
            string suffix = path.Substring("Images/".Length);
            if (normalized.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static bool TryGetTileType(IntPtr native, out int tileType)
    {
        if (native != IntPtr.Zero && _nativeToTile.TryGetValue(native, out tileType) && tileType >= 0)
            return true;
        tileType = -1;
        return false;
    }

    internal static bool IsGlowMaskNative(IntPtr native)
        => native != IntPtr.Zero && _glowMasks.Contains(native);

    private static void RegisterUniqueNative(Dictionary<IntPtr, int> map, IntPtr nat, int id)
    {
        if (nat == IntPtr.Zero) return;
        if (map.TryGetValue(nat, out int existing))
        {
            if (existing != id) map[nat] = -1; // ambiguous shared texture
        }
        else
        {
            map[nat] = id;
        }
    }

    internal static void ScanNewlyLoadedTileWallAssets()
    {
        try
        {
            Texture2D magic = TextureAssets.MagicPixel?.IsLoaded == true ? TextureAssets.MagicPixel.Value : null;

            var tileAssets = TextureAssets.Tile;
            if (tileAssets != null)
            {
                if (_tileAssetMapped == null || _tileAssetMapped.Length != tileAssets.Length)
                    _tileAssetMapped = new bool[tileAssets.Length];
                for (int i = 0; i < tileAssets.Length; i++)
                {
                    if (_tileAssetMapped[i]) continue;
                    var a = tileAssets[i];
                    if (a == null || !a.IsLoaded) continue;
                    var t = a.Value;
                    if (t == null) continue;
                    _tileAssetMapped[i] = true;
                    if (ReferenceEquals(t, magic)) continue;
                    RegisterUniqueNative(_nativeToTile, NativeOf(t), i);
                }
            }

            var wallAssets = TextureAssets.Wall;
            if (wallAssets != null)
            {
                if (_wallAssetMapped == null || _wallAssetMapped.Length != wallAssets.Length)
                    _wallAssetMapped = new bool[wallAssets.Length];
                for (int i = 1; i < wallAssets.Length; i++)
                {
                    if (_wallAssetMapped[i]) continue;
                    var a = wallAssets[i];
                    if (a == null || !a.IsLoaded) continue;
                    var t = a.Value;
                    if (t == null) continue;
                    _wallAssetMapped[i] = true;
                    if (ReferenceEquals(t, magic)) continue;
                    RegisterUniqueNative(_nativeToWall, NativeOf(t), i);
                }
            }
        }
        catch (Exception e)
        {
            if (!_scanWarnedTileWall)
            {
                _scanWarnedTileWall = true;
                Logx.Warn("[capture] tile/wall asset scan failed: " + e.Message);
            }
        }
        ScanNewlyLoadedWaterfallAssets();
        ScanNewlyLoadedGlowMaskAssets();
    }

    private static sbyte ClassifyWaterfallIndex(int index, string assetName)
    {
        switch (index)
        {
            case 1: return (sbyte)LiquidID.Lava;
            case 2: return WaterfallGlow;
            case 14: return (sbyte)LiquidID.Honey;
            case 25: return (sbyte)LiquidID.Shimmer;
            case 11:
            case 12:
            case 22:
                return WaterfallWeatherDrop;
        }
        if (index is >= 15 and <= 21) return WaterfallGlow;
        if (index >= 26)
        {
            sbyte byName = ClassifyWaterfallTextureName(assetName);
            if (byName != -1) return byName;
        }
        return (sbyte)LiquidID.Water;
    }

    internal static void ScanNewlyLoadedWaterfallAssets()
    {
        try
        {
            var wm = Main.instance?.waterfallManager;
            if (wm == null) return;
            if (_waterfallTexField == null)
            {
                _waterfallTexField = typeof(WaterfallManager).GetField("waterfallTexture",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (_waterfallTexField != null)
                {
                    var dm = new DynamicMethod("GetWaterfallTextures", typeof(Asset<Texture2D>[]),
                        new[] { typeof(WaterfallManager) }, typeof(DrawCaptureSystem).Module, skipVisibility: true);
                    ILGenerator il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, _waterfallTexField);
                    il.Emit(OpCodes.Ret);
                    _getWaterfallTextures = (Func<WaterfallManager, Asset<Texture2D>[]>)dm.CreateDelegate(
                        typeof(Func<WaterfallManager, Asset<Texture2D>[]>));
                }
            }
            var wfAssets = _getWaterfallTextures?.Invoke(wm);
            if (wfAssets == null) return;

            if (_waterfallAssetMapped == null || _waterfallAssetMapped.Length != wfAssets.Length)
                _waterfallAssetMapped = new bool[wfAssets.Length];

            bool added = false;
            for (int i = 0; i < wfAssets.Length; i++)
            {
                if (_waterfallAssetMapped[i]) continue;
                var a = wfAssets[i];
                if (a == null || !a.IsLoaded) continue;
                var t = a.Value;
                if (t == null) continue;
                _waterfallAssetMapped[i] = true;
                IntPtr nat = NativeOf(t);
                if (nat == IntPtr.Zero) continue;
                _nativeToWaterfallKind[nat] = ClassifyWaterfallIndex(i, a.Name);
                added = true;
            }
            if (added)
                _texPropsCache.Clear();
        }
        catch (Exception e)
        {
            if (!_scanWarnedWaterfall)
            {
                _scanWarnedWaterfall = true;
                Logx.Warn("[capture] waterfall asset scan failed: " + e.Message);
            }
        }
    }

    internal static int ScanNewlyLoadedGlowMaskAssets()
    {
        int n = 0;
        try
        {
            Texture2D magic = TextureAssets.MagicPixel?.IsLoaded == true ? TextureAssets.MagicPixel.Value : null;

            var glow = TextureAssets.GlowMask;
            if (glow != null)
            {
                if (_glowMaskAssetMapped == null || _glowMaskAssetMapped.Length != glow.Length)
                    _glowMaskAssetMapped = new bool[glow.Length];
                for (int i = 0; i < glow.Length; i++)
                {
                    if (_glowMaskAssetMapped[i]) continue;
                    var a = glow[i];
                    if (a == null || !a.IsLoaded) continue;
                    var t = a.Value;
                    if (t == null) continue;
                    _glowMaskAssetMapped[i] = true;
                    if (ReferenceEquals(t, magic)) continue;
                    RegisterGlowMask(t);
                    n++;
                }
            }

            var flames = TextureAssets.Flames;
            if (flames != null)
            {
                if (_flameAssetMapped == null || _flameAssetMapped.Length != flames.Length)
                    _flameAssetMapped = new bool[flames.Length];
                for (int i = 0; i < flames.Length; i++)
                {
                    if (_flameAssetMapped[i]) continue;
                    var a = flames[i];
                    if (a == null || !a.IsLoaded) continue;
                    var t = a.Value;
                    if (t == null) continue;
                    _flameAssetMapped[i] = true;
                    if (ReferenceEquals(t, magic)) continue;
                    RegisterGlowMask(t);
                    n++;
                }
            }

            if ((_specialExtraMask & 1) == 0)
            {
                var a = TextureAssets.FireflyJar;
                if (a != null && a.IsLoaded && a.Value != null)
                {
                    _specialExtraMask |= 1;
                    if (!ReferenceEquals(a.Value, magic)) { RegisterGlowMask(a.Value); n++; }
                }
            }
            if ((_specialExtraMask & 2) == 0)
            {
                var a = TextureAssets.LightningbugJar;
                if (a != null && a.IsLoaded && a.Value != null)
                {
                    _specialExtraMask |= 2;
                    if (!ReferenceEquals(a.Value, magic)) { RegisterGlowMask(a.Value); n++; }
                }
            }
            // Glowing Snail Cage (286): its glow is a separate overlay, not a GlowMask/Flame entry.
            if ((_specialExtraMask & 32) == 0)
            {
                object snailObj = TextureAssets.GlowSnail;
                if (snailObj is Asset<Texture2D> snail
                    && snail.IsLoaded && snail.Value != null)
                {
                    _specialExtraMask |= 32;
                    if (!ReferenceEquals(snail.Value, magic)) { RegisterGlowMask(snail.Value); n++; }
                }
                else if (snailObj is Asset<Texture2D>[] snails)
                {
                    for (int i = 0; i < snails.Length; i++)
                    {
                        var a = snails[i];
                        if (a == null || !a.IsLoaded) continue;
                        var t = a.Value;
                        if (t == null) continue;
                        _specialExtraMask |= 32;
                        if (ReferenceEquals(t, magic)) continue;
                        RegisterGlowMask(t);
                        n++;
                    }
                }
            }

            // Jellyfish Bowls (316/317/318) keep one shared glow overlay per style.
            object bowlObj = TextureAssets.JellyfishBowl;
            if (bowlObj is Asset<Texture2D>[] bowls)
            {
                if (_jellyfishBowlMapped == null || _jellyfishBowlMapped.Length != bowls.Length)
                    _jellyfishBowlMapped = new bool[bowls.Length];
                for (int i = 0; i < bowls.Length; i++)
                {
                    if (_jellyfishBowlMapped[i]) continue;
                    var a = bowls[i];
                    if (a == null || !a.IsLoaded) continue;
                    var t = a.Value;
                    if (t == null) continue;
                    _jellyfishBowlMapped[i] = true;
                    if (ReferenceEquals(t, magic)) continue;
                    RegisterGlowMask(t);
                    n++;
                }
            }
            else if ((_specialExtraMask & 64) == 0 && bowlObj is Asset<Texture2D> bowl
                     && bowl.IsLoaded && bowl.Value != null)
            {
                _specialExtraMask |= 64;
                if (!ReferenceEquals(bowl.Value, magic)) { RegisterGlowMask(bowl.Value); n++; }
            }

            // Holiday Lights (149): four coloured bulb overlays.
            if ((_specialExtraMask & 128) == 0)
            {
                object xmasObj = TextureAssets.XmasLight;
                bool any = false;
                if (xmasObj is Asset<Texture2D>[] xmas)
                {
                    for (int i = 0; i < xmas.Length; i++)
                    {
                        var a = xmas[i];
                        if (a == null || !a.IsLoaded) continue;
                        var t = a.Value;
                        if (t == null) continue;
                        any = true;
                        if (ReferenceEquals(t, magic)) continue;
                        RegisterGlowMask(t);
                        n++;
                    }
                }
                else if (xmasObj is Asset<Texture2D> single
                         && single.IsLoaded && single.Value != null)
                {
                    any = true;
                    if (!ReferenceEquals(single.Value, magic)) { RegisterGlowMask(single.Value); n++; }
                }
                if (any) _specialExtraMask |= 128;
            }

            // Lihzahrd Altar (237) draws its sun disc as a separate additive overlay.
            if ((_specialExtraMask & 256) == 0)
            {
                object sunObj = TextureAssets.SunAltar;
                bool any = false;
                if (sunObj is Asset<Texture2D> sun && sun.IsLoaded && sun.Value != null)
                {
                    any = true;
                    if (!ReferenceEquals(sun.Value, magic)) { RegisterGlowMask(sun.Value); n++; }
                }
                else if (sunObj is Asset<Texture2D>[] suns)
                {
                    for (int i = 0; i < suns.Length; i++)
                    {
                        var a = suns[i];
                        if (a == null || !a.IsLoaded) continue;
                        var t = a.Value;
                        if (t == null) continue;
                        any = true;
                        if (ReferenceEquals(t, magic)) continue;
                        RegisterGlowMask(t);
                        n++;
                    }
                }
                if (any) _specialExtraMask |= 256;
            }

            // Special animated / floating light sources stored in TextureAssets.Extra:
            // Extra[181] = Teleportation Pylons crystal, Extra[202] = Prismatic Lacewing jar, Extra[260] = Shimmer/Aether lantern
            var extra = TextureAssets.Extra;
            if (extra != null)
            {
                if ((_specialExtraMask & 4) == 0 && 181 < extra.Length)
                {
                    var a = extra[181];
                    if (a != null && a.IsLoaded && a.Value != null)
                    {
                        _specialExtraMask |= 4;
                        if (!ReferenceEquals(a.Value, magic)) { RegisterGlowMask(a.Value); n++; }
                    }
                }
                if ((_specialExtraMask & 8) == 0 && 202 < extra.Length)
                {
                    var a = extra[202];
                    if (a != null && a.IsLoaded && a.Value != null)
                    {
                        _specialExtraMask |= 8;
                        if (!ReferenceEquals(a.Value, magic)) { RegisterGlowMask(a.Value); n++; }
                    }
                }
                if ((_specialExtraMask & 16) == 0 && 260 < extra.Length)
                {
                    var a = extra[260];
                    if (a != null && a.IsLoaded && a.Value != null)
                    {
                        _specialExtraMask |= 16;
                        if (!ReferenceEquals(a.Value, magic)) { RegisterGlowMask(a.Value); n++; }
                    }
                }
                // Extra[198] = Master Trophy Base additive glow.
                if ((_specialExtraMask & 512) == 0 && 198 < extra.Length)
                {
                    var a = extra[198];
                    if (a != null && a.IsLoaded && a.Value != null)
                    {
                        _specialExtraMask |= 512;
                        if (!ReferenceEquals(a.Value, magic)) { RegisterGlowMask(a.Value); n++; }
                    }
                }
            }
        }
        catch (Exception e)
        {
            if (!_scanWarnedGlow)
            {
                _scanWarnedGlow = true;
                Logx.Warn("[capture] glow-mask asset scan failed: " + e.Message);
            }
        }
        return n;
    }

    /// <summary>Walk the sprite collections that need special treatment. Called once when
    /// the world is up: the arrays are Asset&lt;Texture2D&gt;[] and only valid then.</summary>
    internal static void RegisterSpecialTextures()
    {
        int n = 0;
        bool ok = false;
        try
        {
            n = ScanNewlyLoadedGlowMaskAssets();
            var tops = TextureAssets.TreeTop;
            if (tops != null)
                for (int i = 0; i < tops.Length; i++)
                {
                    try { var t = tops[i]?.Value; if (t != null) RegisterTreeTop(t); } catch { }
                }
            var branches = TextureAssets.TreeBranch;
            if (branches != null)
                for (int i = 0; i < branches.Length; i++)
                {
                    try { var t = branches[i]?.Value; if (t != null) RegisterTreeTop(t); } catch { }
                }
            // Procedural noise / ripple textures used only as pixel-shader inputs (e.g. Celestial Pillar
            // ForceField shields draw a 600x600 Perlin quad whose raw alpha is 1.0 everywhere).
            if (Main.Assets != null)
            {
                foreach (string path in ProceduralMiscTexturePaths)
                {
                    try
                    {
                        var asset = Main.Assets.Request<Texture2D>(path, AssetRequestMode.ImmediateLoad);
                        if (asset?.Value != null) RegisterIgnoreEntityTexture(asset.Value);
                    }
                    catch { }
                }
            }
            ok = true;
        }
        catch (Exception e) { Logx.Warn("special texture scan: " + e.Message); }
        if (ok) _specialRegistered = true;
        ScanNewlyLoadedTileWallAssets();
        ScanPaintSystemTreeTops();
        _texPropsCache.Clear();
        Logx.Info($"[rc] special textures: {n} glow masks, {_treeTops.Count} tree atlases, {_nativeToTile.Count} tile / {_nativeToWall.Count} wall textures");
    }

    private static FieldInfo _paintTopsField;
    private static FieldInfo _paintBranchesField;
    private static FieldInfo _paintTilesField;
    private static Func<object, System.Collections.IDictionary> _getPaintTops;
    private static Func<object, System.Collections.IDictionary> _getPaintBranches;
    private static Func<object, System.Collections.IDictionary> _getPaintTiles;
    private static FieldInfo _holderTargetField;
    private static Func<object, Texture2D> _getHolderTarget;
    private static FieldInfo _tileVarKeyTypeField;
    private static int _treeTopScanTick;
    private static int _lastTreeTopScanTotal = -1;
    private static int _lastPaintTileScanTotal = -1;

    private static Func<object, T> CompileObjFieldGetter<T>(FieldInfo fi) where T : class
    {
        if (fi == null) return null;
        var dm = new DynamicMethod("Get_" + fi.Name, typeof(T), new[] { typeof(object) },
            typeof(DrawCaptureSystem).Module, skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        if (fi.DeclaringType != typeof(object))
            il.Emit(OpCodes.Castclass, fi.DeclaringType!);
        il.Emit(OpCodes.Ldfld, fi);
        if (fi.FieldType != typeof(T))
            il.Emit(OpCodes.Castclass, typeof(T));
        il.Emit(OpCodes.Ret);
        return (Func<object, T>)dm.CreateDelegate(typeof(Func<object, T>));
    }

    internal static void ScanPaintSystemTreeTops()
    {
        try
        {
            var ps = Main.instance?.TilePaintSystem;
            if (ps == null) return;
            if (_paintTopsField == null)
            {
                var t = ps.GetType();
                _paintTopsField = t.GetField("_treeTopRenders", BindingFlags.Instance | BindingFlags.NonPublic);
                _paintBranchesField = t.GetField("_treeBranchRenders", BindingFlags.Instance | BindingFlags.NonPublic);
                _paintTilesField = t.GetField("_tilesRenders", BindingFlags.Instance | BindingFlags.NonPublic);
                _getPaintTops = CompileObjFieldGetter<System.Collections.IDictionary>(_paintTopsField);
                _getPaintBranches = CompileObjFieldGetter<System.Collections.IDictionary>(_paintBranchesField);
                _getPaintTiles = CompileObjFieldGetter<System.Collections.IDictionary>(_paintTilesField);
            }

            var tops = _getPaintTops?.Invoke(ps);
            var branches = _getPaintBranches?.Invoke(ps);
            var tiles = _getPaintTiles?.Invoke(ps);
            int totalCount = (tops?.Count ?? 0) + (branches?.Count ?? 0);
            int tileCount = tiles?.Count ?? 0;
            _treeTopScanTick++;
            bool periodic = (_treeTopScanTick % 120) == 0;
            if (totalCount == _lastTreeTopScanTotal && tileCount == _lastPaintTileScanTotal && !periodic)
                return;
            _lastTreeTopScanTotal = totalCount;
            _lastPaintTileScanTotal = tileCount;

            bool added = false;
            if (tiles != null && tileCount > 0)
            {
                foreach (DictionaryEntry entry in tiles)
                {
                    object val = entry.Value;
                    object key = entry.Key;
                    if (val == null || key == null) continue;
                    if (_holderTargetField == null)
                    {
                        _holderTargetField = val.GetType().GetField("Target", BindingFlags.Instance | BindingFlags.Public);
                        _getHolderTarget = CompileObjFieldGetter<Texture2D>(_holderTargetField);
                    }
                    if (_tileVarKeyTypeField == null)
                        _tileVarKeyTypeField = key.GetType().GetField("TileType", BindingFlags.Instance | BindingFlags.Public);
                    Texture2D tex = _getHolderTarget?.Invoke(val);
                    if (tex != null && _tileVarKeyTypeField != null)
                    {
                        IntPtr nat = NativeOf(tex);
                        if (nat != IntPtr.Zero && !_nativeToTile.ContainsKey(nat))
                        {
                            int tileType = Convert.ToInt32(_tileVarKeyTypeField.GetValue(key));
                            if (tileType >= 0)
                            {
                                RegisterUniqueNative(_nativeToTile, nat, tileType);
                                added = true;
                            }
                        }
                    }
                }
            }
            if (tops != null)
            {
                foreach (object val in tops.Values)
                {
                    if (val == null) continue;
                    if (_holderTargetField == null)
                    {
                        _holderTargetField = val.GetType().GetField("Target", BindingFlags.Instance | BindingFlags.Public);
                        _getHolderTarget = CompileObjFieldGetter<Texture2D>(_holderTargetField);
                    }
                    Texture2D tex = _getHolderTarget?.Invoke(val);
                    if (tex != null)
                    {
                        IntPtr nat = NativeOf(tex);
                        if (nat != IntPtr.Zero && _treeTops.Add(nat)) added = true;
                    }
                }
            }
            if (branches != null)
            {
                foreach (object val in branches.Values)
                {
                    if (val == null) continue;
                    if (_holderTargetField == null)
                    {
                        _holderTargetField = val.GetType().GetField("Target", BindingFlags.Instance | BindingFlags.Public);
                        _getHolderTarget = CompileObjFieldGetter<Texture2D>(_holderTargetField);
                    }
                    Texture2D tex = _getHolderTarget?.Invoke(val);
                    if (tex != null)
                    {
                        IntPtr nat = NativeOf(tex);
                        if (nat != IntPtr.Zero && _treeTops.Add(nat)) added = true;
                    }
                }
            }
            if (added) _texPropsCache.Clear();
        }
        catch (Exception e)
        {
            if (!_scanWarnedPaint)
            {
                _scanWarnedPaint = true;
                Logx.Warn("[capture] paint-system asset scan failed: " + e.Message);
            }
        }
    }
}
