using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using Terraria.Graphics;
using RadianceCascadesTML.Gpu;

namespace RadianceCascadesTML;

/// <summary>
/// Vertex collector for the deferred G-buffer: instead of re-modelling every Draw call, this
/// takes the vertices the game's own batchers already produced.
///
/// WHY THE BATCH FLUSH AND NOT Draw() OR End()
///   * the batch arrays are only complete at flush time - the flush is what uploads them, and
///     the sprite count is reset afterwards;
///   * TileBatch.MAX_VERTICES is 8192 (TileBatch.cs:81) and SpriteBatch flushes per texture
///     chunk, so a single world pass flushes many times; hooking End() would miss almost every
///     vertex, which is exactly how the earlier revisions produced a sparse G-buffer.
///
/// WHY NO PARAMETERS GET RE-MODELLED
///   Both batchers bake origin, scale, rotation and flip into the vertex positions themselves
///   (TileBatch.QueueSprite, SpriteBatch.GenerateVertexInfo). Reconstructing a quad from the
///   Draw() arguments threw the rotation away, and tree canopies are drawn rotated
///   (rotation = windCycle * 0.08, TileDrawing.cs:9607): the G-buffer geometry stood upright
///   while the albedo swayed. Here the sway is simply already in the vertices.
///
/// POSITION SPACE
///   Vertices are pre-transform. The four layer RT passes begin with a parameterless
///   spriteBatch.Begin()/tileBatch.Begin() = identity (Main.cs:73915 / 73947 / 75056,
///   WallDrawing.cs:280), so their positions are already that target's pixels. The Dynamic
///   pass (TileDrawing.PostDrawTiles) draws through Main.Transform, but in FNA
///   vertexInfo stores raw unscaled coordinates (worldPos - Main.screenPosition); they are
///   mapped into the companion RT frame with DrawCaptureSystem.DynamicBase.
///
/// WHERE THE THREE HOOKS COME FROM
///   Terrain, furniture, trees and the like go through SpriteBatch; walls (WallDrawing.cs:280)
///   and liquids (LiquidRenderer.cs:802) go through TileBatch. SpriteBatch has two flush
///   shapes: Deferred keeps the pending sprites in <c>vertexInfo</c>/<c>textureInfo</c> until
///   FlushBatch (so the vertices must be read BEFORE the original, which resets the count),
///   while Immediate generates one sprite and calls DrawPrimitives per Draw (so there is
///   nothing to read at FlushBatch and the single sprite is taken in DrawPrimitives).
///   PostDrawTiles uses Deferred for the world and Immediate for hat racks / display dolls.
///
/// WHAT IS DROPPED
///   Position.Z (layer depth, unused) and the per-corner vertex colour (vanilla's own light
///   tint; keeping it would multiply the lighting in twice - Lighting is stripped to White).
/// </summary>
internal static class TileVertexCapture
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private const int Layers = DrawCaptureSystem.LayerCount;

    /// <summary>pos.xy, uv.xy, material, (shape | layer &lt;&lt; 4), emissive, pad.</summary>
    private const int FloatsPerVertex = 8;

    /// <summary>Four corners become two triangles: no index buffer on our side.</summary>
    private const int VertsPerSprite = 6;

    /// <summary>Bytes of one SpriteBatch vertex: Vector3 + packed Color + Vector2.</summary>
    private const int SpriteVertexBytes = 24;
    private const int SpriteSpriteBytes = SpriteVertexBytes * 4;

    /// <summary>FNV-1a basis/prime for the per-layer content signatures (same constants the
    /// old HashLayerQuads pass used).</summary>
    internal const ulong SigSeed = 14695981039346656037UL;
    internal const ulong SigPrime = 1099511628211UL;

    private static readonly string[] Names = ["wall", "tile2", "tile", "water", "dyn", "ent"];

    private sealed class Bucket
    {
        /// <summary>Vertex arena. NATIVE, not a float[]: the write loop stores 48 floats per
        /// sprite, and every managed array store carries a bounds check the JIT cannot remove
        /// here (the cursor lives behind a `ref int` that may alias). Native also guarantees
        /// the 64-byte base alignment that makes each 32-byte vertex Vector4-aligned, which is
        /// what lets WriteVertex collapse eight float stores into two 16-byte stores.</summary>
        public IntPtr Verts;
        public int CapacityFloats;
        public int VertexCount;

        // Vertex runs, one per texture: RenderLayer() draws RunVerts[i] vertices at a running
        // offset, so a run must be contiguous with the vertices it describes.
        // RunMode: 0 = normal, 1 = water mask erase (Props.w = -1), 2 = additive entity glow
        // (Props.w = -2, rendered with BlendOperation.Max), 3 = additive world emit overlay
        // (Props.w = -3, rendered with ColorWriteEnable.Alpha + BlendOperation.Add).
        public IntPtr[] RunTex = new IntPtr[64];
        public int[] RunVerts = new int[64];
        public byte[] RunMode = new byte[64];
        public int Runs;

        public int Sprites;          // this pass
        public int TotalSprites;     // monotonic, for the per-second delta log
        public int Unresolved;       // this pass: no material resolved, generic fallback used
        public int UnsupportedSort;  // this pass: flushed in a sort mode whose vertices are not ready
        public int Flushes;
        public int Groups;
        public float MinX = float.MaxValue, MinY = float.MaxValue;
        public float MaxX = float.MinValue, MaxY = float.MinValue;

        public int LastSprites, LastVerts, LastRuns;

        // P0: content signatures are folded per quad while the values are still in registers (see
        // EmitQuad). They are finalised with the vertex count in TryGetStream, so RenderLayer no
        // longer walks the whole arena itself.
        public ulong GeoSig, EmitSig;

        /// <summary>P1: signature of EVERYTHING the layer's RGBA raster depends on, deliberately
        /// separate from GeoSig/EmitSig so the GI amortisation "stillness" semantics above are
        /// untouched. GeoSig folds only (x0, y0, mat, shapeLayer) because that is all the light
        /// field cares about; it therefore CANNOT tell two animation frames of a torch - or a
        /// player's swinging sword - apart, since those change only the source rect (u0, v0) at
        /// the same (x0, y0). LayerGbuffer uses THIS one to skip a raster that is already
        /// bit-identical, so it has to fold the exact corners and UVs as well.</summary>
        public ulong RasterSig;
        /// <summary>True when this pass emitted a water/shimmer surface that can caustic
        /// (Water layer: any water/shimmer quad; Dynamic: GBLAYER_LIQUID = 4). Read by
        /// LayerGbuffer instead of re-scanning the stream for mat 32/35.</summary>
        public bool HasCausticLiquid;

        public void ClearPass()
        {
            VertexCount = 0;
            Runs = 0;
            Sprites = 0;
            Unresolved = 0;
            UnsupportedSort = 0;
            Flushes = 0;
            Groups = 0;
            GeoSig = SigSeed;
            EmitSig = SigSeed;
            RasterSig = SigSeed;
            HasCausticLiquid = false;
            MinX = MinY = float.MaxValue;
            MaxX = MaxY = float.MinValue;
        }
    }

    private static readonly Bucket[] _b = NewBuckets();

    private static Bucket[] NewBuckets()
    {
        var b = new Bucket[Layers];
        for (int i = 0; i < b.Length; i++) b[i] = new Bucket();
        return b;
    }

    // ---- hooks ---------------------------------------------------------------
    private static bool _installed;
    private static Hook _tileFlushHook, _spriteFlushHook, _drawPrimitivesHook, _spriteDrawBufferHook;

    private delegate void TileFlushOrig(TileBatch self);
    private delegate void TileFlushDelegate(TileFlushOrig orig, TileBatch self);

    private delegate void SpriteFlushOrig(SpriteBatch self);
    private delegate void SpriteFlushDelegate(SpriteFlushOrig orig, SpriteBatch self);

    private delegate void DrawPrimOrig(SpriteBatch self, Texture texture, int baseSprite, int batchSize);
    private delegate void DrawPrimDelegate(DrawPrimOrig orig, SpriteBatch self, Texture texture,
        int baseSprite, int batchSize);

    private delegate void SdbUploadOrig(Terraria.DataStructures.SpriteDrawBuffer self);
    private delegate void SdbUploadDelegate(SdbUploadOrig orig, Terraria.DataStructures.SpriteDrawBuffer self);

    internal static void Install()
    {
        if (_installed) return;
        _installed = true;
        try
        {
            TrackBounds = (Environment.GetEnvironmentVariable("RC_VC_BBOX") ?? "") == "1";
            ResolveTileBatch();

            var tf = typeof(TileBatch).GetMethod("FlushRemainingBatch", Any);
            if (tf != null) _tileFlushHook = new Hook(tf, (TileFlushDelegate)OnTileFlush);
            else Logx.Warn("[vc] TileBatch.FlushRemainingBatch not found - walls and liquids would be " +
                "missing from the G-buffer. Flush methods: " + MethodNames(typeof(TileBatch), "Flush"));

            var sf = typeof(SpriteBatch).GetMethod("FlushBatch", Any);
            if (sf != null) _spriteFlushHook = new Hook(sf, (SpriteFlushDelegate)OnSpriteFlush);
            else Logx.Warn("[vc] SpriteBatch.FlushBatch not found - tiles and dynamic content would be " +
                "missing from the G-buffer. Flush methods: " + MethodNames(typeof(SpriteBatch), "Flush"));

            var dp = typeof(SpriteBatch).GetMethod("DrawPrimitives", Any,
                new[] { typeof(Texture), typeof(int), typeof(int) });
            if (dp != null)
            {
                _drawPrimitivesHook = new Hook(dp, (DrawPrimDelegate)OnDrawPrimitives);
                ResolveSpriteBatch();
            }
            else
            {
                Logx.Warn("[vc] SpriteBatch.DrawPrimitives(Texture,int,int) not found - Immediate-mode " +
                    "draws (hat racks, display dolls) would be missing. Candidates: " +
                    string.Join(",", typeof(SpriteBatch).GetMethods(Any)
                        .Where(m => m.Name.Contains("DrawPrimitive")).Select(m => m.Name)));
            }

            var sdb = typeof(Terraria.DataStructures.SpriteDrawBuffer).GetMethod("UploadAndBind", Any);
            if (sdb != null && ResolveSpriteDrawBuffer())
                _spriteDrawBufferHook = new Hook(sdb, (SdbUploadDelegate)OnSpriteDrawBufferUpload);
            else
                Logx.Warn("[vc] SpriteDrawBuffer.UploadAndBind or fields not found - player layers would be missing from Entity G-buffer");
        }
        catch (Exception e) { Logx.Warn("[vc] install failed: " + e); }
    }

    private static string MethodNames(Type t, string contains)
        => string.Join(",", t.GetMethods(Any).Where(m => m.Name.Contains(contains))
            .Select(m => m.Name).Distinct());

    /// <summary>
    /// Mod.Unload runs on tML's loading thread while the main thread keeps rendering. The
    /// hooks are what hand the arenas and the pinned vertexInfo view to the capture, so a
    /// flush in flight there would write into memory this method had just freed. Detach on
    /// the main thread therefore, and release the pin / arenas only after the hooks are
    /// gone. Until the queued action runs a flush finds the capture inactive
    /// (<see cref="DrawCaptureSystem.Recording"/> is false after DrawCaptureSystem.Reset).
    /// </summary>
    internal static void Uninstall()
    {
        _installed = false;
        var tileFlush = _tileFlushHook; _tileFlushHook = null;
        var spriteFlush = _spriteFlushHook; _spriteFlushHook = null;
        var drawPrimitives = _drawPrimitivesHook; _drawPrimitivesHook = null;
        var spriteDrawBuffer = _spriteDrawBufferHook; _spriteDrawBufferHook = null;
        Terraria.Main.QueueMainThreadAction(() =>
        {
            try { tileFlush?.Dispose(); } catch { }
            try { spriteFlush?.Dispose(); } catch { }
            try { drawPrimitives?.Dispose(); } catch { }
            try { spriteDrawBuffer?.Dispose(); } catch { }
            ReleasePin();
            ReleaseArenas();
        });
    }

    private static void OnTileFlush(TileFlushOrig orig, TileBatch self)
    {
        TileFlushes++;
        if (ManagedRtDispatcher.InWorldLayerHook) WorldTileFlushes++;
        // AFTER the original: it registers the still-pending run into the group's BatchDraws,
        // which is where that run's texture lives. The group is not reset until the caller has
        // uploaded it, so the vertex array and the run list are both complete here.
        orig(self);
        if (!DrawCaptureSystem.Recording) return;
        long t0 = RcProfiler.Stamp();          // P0: our share of the layer pass
        try { CollectTileBatch(self); }
        catch (Exception e) { WarnOnce("tile", "[vc] tile batch: " + e); }
        finally { RcProfiler.AddCaptureTicks(RcProfiler.Stamp() - t0); }
    }

    private static void OnSpriteFlush(SpriteFlushOrig orig, SpriteBatch self)
    {
        SpriteFlushes++;
        if (ManagedRtDispatcher.InWorldLayerHook) WorldSpriteFlushes++;
        // BEFORE the original: it resets numSprites, and for Deferred the vertices only exist
        // once the pending sprites are in vertexInfo - which PushSprite already did.
        if (DrawCaptureSystem.Recording)
        {
            long t0 = RcProfiler.Stamp();      // P0: this is the 68k-sprite path
            try { CollectSprites(self); }
            catch (Exception e) { WarnOnce("sprite", "[vc] sprite batch: " + e); }
            finally { RcProfiler.AddCaptureTicks(RcProfiler.Stamp() - t0); }
        }
        orig(self);
    }

    private static void OnDrawPrimitives(DrawPrimOrig orig, SpriteBatch self, Texture texture,
        int baseSprite, int batchSize)
    {
        ImmediateDraws++;
        if (ManagedRtDispatcher.InWorldLayerHook) WorldImmediateDraws++;
        // Immediate mode bypasses vertexInfo accumulation: Draw() generates one sprite, uploads
        // it and lands here. That is the only place it can be taken from.
        if (DrawCaptureSystem.Recording && ResolveSpriteBatch() && _getSbSortMode(self) == 1)
        {
            long t0 = RcProfiler.Stamp();
            try { CollectImmediate(self, texture as Texture2D); }
            catch (Exception e) { WarnOnce("immediate", "[vc] immediate sprite: " + e); }
            finally { RcProfiler.AddCaptureTicks(RcProfiler.Stamp() - t0); }
        }
        orig(self, texture, baseSprite, batchSize);
    }

    private static void OnSpriteDrawBufferUpload(SdbUploadOrig orig, Terraria.DataStructures.SpriteDrawBuffer self)
    {
        if (DrawCaptureSystem.Recording && DrawCaptureSystem.Current == CaptureLayer.Entity)
        {
            long t0 = RcProfiler.Stamp();
            try { CollectSpriteDrawBuffer(self); }
            catch (Exception e) { WarnOnce("sdb", "[vc] sprite draw buffer: " + e); }
            finally { RcProfiler.AddCaptureTicks(RcProfiler.Stamp() - t0); }
        }
        orig(self);
    }

    private static readonly HashSet<string> _warned = new();

    private static void WarnOnce(string key, string msg)
    {
        if (_warned.Add(key)) Logx.Warn(msg);
    }

    // ---- reflection & IL-compiled accessors (zero boxing) -------------------
    private delegate void ReadBatchDrawFn(Array draws, int index, out Texture2D tex, out int idx, out int cnt);

    private static bool _tbResolved;
    private static FieldInfo _groupsF, _lastF, _arrF, _spriteCountF, _drawCountF, _drawsF;
    private static FieldInfo _eTexF, _eIdxF, _eCntF;
    private static Type _groupType;

    private static Func<TileBatch, object> _getTbGroups;
    private static Func<TileBatch, int> _getTbLast;
    private static Func<object, VertexPositionColorTexture[]> _getGrpArr;
    private static Func<object, Array> _getGrpDraws;
    private static Func<object, int> _getGrpSpriteCnt;
    private static Func<object, int> _getGrpDrawCnt;
    private static ReadBatchDrawFn _readBatchDraw;

    private static Func<TInst, TField> CompileFieldGetter<TInst, TField>(FieldInfo fi, Type expectedInst = null)
    {
        var dm = new DynamicMethod("Get_" + fi.Name, typeof(TField), new[] { typeof(TInst) },
            typeof(TileVertexCapture).Module, skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        if (expectedInst != null && expectedInst != typeof(TInst))
            il.Emit(OpCodes.Castclass, expectedInst);
        il.Emit(OpCodes.Ldfld, fi);
        il.Emit(OpCodes.Ret);
        return (Func<TInst, TField>)dm.CreateDelegate(typeof(Func<TInst, TField>));
    }

    private static ReadBatchDrawFn CompileReadBatchDraw(Type arrayType, Type elemType, FieldInfo fTex, FieldInfo fIdx, FieldInfo fCnt)
    {
        var dm = new DynamicMethod("ReadBatchDraw", typeof(void),
            new[] { typeof(Array), typeof(int), typeof(Texture2D).MakeByRefType(), typeof(int).MakeByRefType(), typeof(int).MakeByRefType() },
            typeof(TileVertexCapture).Module, skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        LocalBuilder loc = il.DeclareLocal(elemType);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, arrayType);
        il.Emit(OpCodes.Ldarg_1);
        if (elemType.IsValueType)
            il.Emit(OpCodes.Ldelem, elemType);
        else
            il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Stloc, loc);

        void EmitLoadElem()
        {
            if (elemType.IsValueType) il.Emit(OpCodes.Ldloca_S, loc);
            else il.Emit(OpCodes.Ldloc, loc);
        }

        // out Texture2D tex
        il.Emit(OpCodes.Ldarg_2);
        EmitLoadElem();
        il.Emit(OpCodes.Ldfld, fTex);
        il.Emit(OpCodes.Stind_Ref);

        // out int idx
        il.Emit(OpCodes.Ldarg_3);
        if (fIdx != null) { EmitLoadElem(); il.Emit(OpCodes.Ldfld, fIdx); }
        else il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stind_I4);

        // out int cnt
        il.Emit(OpCodes.Ldarg_S, (byte)4);
        if (fCnt != null) { EmitLoadElem(); il.Emit(OpCodes.Ldfld, fCnt); }
        else il.Emit(OpCodes.Ldc_I4_M1);
        il.Emit(OpCodes.Stind_I4);

        il.Emit(OpCodes.Ret);
        return (ReadBatchDrawFn)dm.CreateDelegate(typeof(ReadBatchDrawFn));
    }

    private static void ResolveTileBatch()
    {
        if (_tbResolved) return;
        _tbResolved = true;

        var t = typeof(TileBatch);
        _groupsF = t.GetField("_batchDrawGroups", Any) ?? t.GetField("batchDrawGroups", Any);
        _lastF = t.GetField("_lastBatchDrawGroupIndex", Any);

        Type groupType = _groupsF?.FieldType;
        if (groupType != null && groupType.IsGenericType) groupType = groupType.GetGenericArguments()[0];
        else if (groupType != null && groupType.IsArray) groupType = groupType.GetElementType();
        if (groupType == null)
        {
            Logx.Warn("[vc] TileBatch._batchDrawGroups not found; fields: " +
                string.Join(",", t.GetFields(Any).Select(f => f.Name)));
            return;
        }
        _groupType = groupType;

        // Found by TYPE, not by name: the decompiled source marks VertexArray public while the
        // shipped assembly does not, and a silent name miss is indistinguishable from the route
        // not existing at all.
        _arrF = groupType.GetFields(Any)
            .FirstOrDefault(f => f.FieldType == typeof(VertexPositionColorTexture[]));
        _spriteCountF = groupType.GetField("SpriteCount", Any);
        _drawCountF = groupType.GetField("BatchDrawCount", Any);

        // The per-texture run list: an array whose element type carries a Texture2D.
        foreach (var f in groupType.GetFields(Any))
        {
            if (!f.FieldType.IsArray) continue;
            Type et = f.FieldType.GetElementType();
            FieldInfo tex = et?.GetField("Texture", Any);
            if (tex == null || tex.FieldType != typeof(Texture2D)) continue;
            _drawsF = f;
            _eTexF = tex;
            _eIdxF = et.GetField("Index", Any);
            _eCntF = et.GetField("Count", Any);
            break;
        }

        if (_groupsF != null) _getTbGroups = CompileFieldGetter<TileBatch, object>(_groupsF);
        if (_lastF != null) _getTbLast = CompileFieldGetter<TileBatch, int>(_lastF);
        if (_arrF != null) _getGrpArr = CompileFieldGetter<object, VertexPositionColorTexture[]>(_arrF, groupType);
        if (_drawsF != null) _getGrpDraws = CompileFieldGetter<object, Array>(_drawsF, groupType);
        if (_spriteCountF != null) _getGrpSpriteCnt = CompileFieldGetter<object, int>(_spriteCountF, groupType);
        if (_drawCountF != null) _getGrpDrawCnt = CompileFieldGetter<object, int>(_drawCountF, groupType);
        if (_drawsF != null && _eTexF != null)
            _readBatchDraw = CompileReadBatchDraw(_drawsF.FieldType, _drawsF.FieldType.GetElementType()!, _eTexF, _eIdxF, _eCntF);

        Logx.Info($"[vc] tilebatch group={groupType.Name} verts={_arrF?.Name ?? "MISSING"} " +
            $"draws={_drawsF?.Name ?? "MISSING"}(tex={_eTexF != null},idx={_eIdxF != null},n={_eCntF != null}) " +
            $"sprites={_spriteCountF?.Name ?? "missing"} drawCount={_drawCountF?.Name ?? "missing"} " +
            $"last={_lastF != null}");
    }

    private static bool _sbResolved, _sbOk;
    private static FieldInfo _sbVertexInfo, _sbTextureInfo, _sbNumSprites, _sbSortMode, _sbBeginCalled, _sbBlendState;
    private static Func<SpriteBatch, Array> _getSbVertices;
    private static Func<SpriteBatch, Texture2D[]> _getSbTextures;
    private static Func<SpriteBatch, int> _getSbNumSprites;
    private static Func<SpriteBatch, int> _getSbSortMode;
    private static Func<SpriteBatch, bool> _getSbBeginCalled;
    private static Func<SpriteBatch, BlendState> _getSbBlendState;

    private static bool ResolveSpriteBatch()
    {
        if (_sbResolved) return _sbOk;
        _sbResolved = true;
        try
        {
            var t = typeof(SpriteBatch);
            _sbVertexInfo = t.GetField("vertexInfo", Any);
            _sbTextureInfo = t.GetField("textureInfo", Any);
            _sbNumSprites = t.GetField("numSprites", Any);
            _sbSortMode = t.GetField("sortMode", Any);
            _sbBeginCalled = t.GetField("beginCalled", Any);
            _sbBlendState = t.GetField("blendState", Any);

            _sbOk = _sbVertexInfo != null && _sbTextureInfo != null
                 && _sbNumSprites != null && _sbSortMode != null;
            if (_sbOk)
            {
                _getSbVertices = CompileFieldGetter<SpriteBatch, Array>(_sbVertexInfo);
                _getSbTextures = CompileFieldGetter<SpriteBatch, Texture2D[]>(_sbTextureInfo);
                _getSbNumSprites = CompileFieldGetter<SpriteBatch, int>(_sbNumSprites);
                _getSbSortMode = CompileFieldGetter<SpriteBatch, int>(_sbSortMode);
                if (_sbBeginCalled != null)
                    _getSbBeginCalled = CompileFieldGetter<SpriteBatch, bool>(_sbBeginCalled);
                if (_sbBlendState != null && _sbBlendState.FieldType == typeof(BlendState))
                    _getSbBlendState = CompileFieldGetter<SpriteBatch, BlendState>(_sbBlendState);
            }

            Logx.Info($"[vc] spritebatch vertexInfo={_sbVertexInfo?.FieldType.Name ?? "MISSING"} " +
                $"textureInfo={_sbTextureInfo?.FieldType.Name ?? "MISSING"} " +
                $"numSprites={_sbNumSprites != null} sortMode={_sbSortMode != null}");
            if (!_sbOk)
                Logx.Warn("[vc] SpriteBatch fields missing; fields: " +
                    string.Join(",", t.GetFields(Any).Select(f => f.Name)));
        }
        catch (Exception e)
        {
            Logx.Warn("[vc] spritebatch resolve: " + e);
            _sbOk = false;
        }
        return _sbOk;
    }

    // ---- pass control --------------------------------------------------------
    /// <summary>
    /// A layer's vanilla pass may run more than once per frame, at a possibly different camera
    /// anchor. Vanilla does too (it re-rasterises the matching RT), so the previous copy is
    /// dropped: only the render that the albedo RT also came from may reach the G-buffer.
    /// </summary>
    internal static void BeginLayer(int li)
    {
        if ((uint)li >= Layers) return;
        _b[li].ClearPass();
    }

    /// <summary>Layer index of the pass being captured, or -1.</summary>
    private static int CaptureIndex()
    {
        int li = DrawCaptureSystem.LayerIndex(DrawCaptureSystem.Current);
        return li < 0 || li >= Layers ? -1 : li;
    }

    // ---- TileBatch (walls, liquids) -----------------------------------------
    private static void CollectTileBatch(TileBatch self)
    {
        if (!_tbResolved) ResolveTileBatch();
        if (_getGrpArr == null || _getTbGroups == null || _getGrpDraws == null || _readBatchDraw == null) return;

        int li = CaptureIndex();
        if (li < 0) return;
        object groupsObj = _getTbGroups(self);
        if (groupsObj is not IEnumerable groups) return;

        CaptureLayer layer = CaptureLayerOf(li);
        Bucket bk = _b[li];
        bk.Flushes++;

        int last = _getTbLast != null ? _getTbLast(self) : int.MaxValue;
        int gi = -1;

        if (groupsObj is IList groupList)
        {
            int listCount = groupList.Count;
            int limit = Math.Min(last, listCount - 1);
            for (int gIdx = 0; gIdx <= limit; gIdx++)
                CollectTileBatchGroup(li, layer, bk, groupList[gIdx]);
        }
        else
        {
            foreach (object g in groups)
            {
                gi++;
                if (gi > last) break;
                CollectTileBatchGroup(li, layer, bk, g);
            }
        }
    }

    private static void CollectTileBatchGroup(int li, CaptureLayer layer, Bucket bk, object g)
    {
        if (g == null) return;
        var arr = _getGrpArr(g);
        var draws = _getGrpDraws(g);
        if (arr == null || draws == null) return;

        int sprites = _getGrpSpriteCnt != null ? _getGrpSpriteCnt(g) : 0;
        int drawCount = _getGrpDrawCnt != null ? _getGrpDrawCnt(g) : draws.Length;
        if (sprites <= 0) return;
        if (drawCount > draws.Length) drawCount = draws.Length;
        if (drawCount <= 0)
        {
            WarnOnce("tb-nodraw", "[vc] TileBatch group has vertices but no run list");
            return;
        }
        bk.Groups++;

        for (int j = 0; j < drawCount; j++)
        {
            _readBatchDraw(draws, j, out Texture2D tex, out int idx, out int cnt);
            if (cnt < 0) cnt = sprites;
            if (idx < 0 || idx >= sprites || cnt <= 0) continue;
            if (idx + cnt > sprites) cnt = sprites - idx;

            DrawCaptureSystem.TexProps tp = DrawCaptureSystem.ResolveTexProps(tex);
            if (DrawCaptureSystem.ShouldSkipCapture(layer, in tp))
                continue;
            IntPtr native = tp.Native;

            for (int s = idx; s < idx + cnt; s++)
            {
                int b = s * 4;
                if (b + 3 >= arr.Length) break;
                VertexPositionColorTexture v0 = arr[b], v1 = arr[b + 1];
                VertexPositionColorTexture v2 = arr[b + 2], v3 = arr[b + 3];
                EmitQuad(li, layer, native, in tp,
                    v0.Position.X, v0.Position.Y, v0.TextureCoordinate.X, v0.TextureCoordinate.Y,
                    v1.Position.X, v1.Position.Y, v1.TextureCoordinate.X, v1.TextureCoordinate.Y,
                    v2.Position.X, v2.Position.Y, v2.TextureCoordinate.X, v2.TextureCoordinate.Y,
                    v3.Position.X, v3.Position.Y, v3.TextureCoordinate.X, v3.TextureCoordinate.Y);
            }
        }
    }

    // ---- SpriteBatch, Deferred (tiles, furniture, trees, grass, vines) ------
    private static void CollectSprites(SpriteBatch self)
    {
        if (!ResolveSpriteBatch()) return;

        int n = _getSbNumSprites(self);
        if (n <= 0) return;

        int li = CaptureIndex();
        if (li < 0) return;

        int mode = _getSbSortMode(self);
        if (mode != 0)
        {
            // Deferred keeps the vertices; the sorted modes only build them inside FlushBatch,
            // so at this point the array is stale. Count it loudly rather than emit garbage.
            _b[li].UnsupportedSort += n;
            WarnOnce("sort" + mode, $"[vc] SpriteBatch flushed in sort mode {mode} while capturing " +
                "a world layer; those sprites are NOT in the G-buffer");
            return;
        }

        Texture2D[] texs = _getSbTextures(self);
        Array arr = _getSbVertices(self);
        if (texs == null || arr == null) return;
        if (n > texs.Length) n = texs.Length;

        if (!PinVertexInfo(arr, out IntPtr pinned)) return;

        CaptureLayer layer = CaptureLayerOf(li);
        bool isEntity = layer == CaptureLayer.Entity;
        BlendState bs = _getSbBlendState != null ? _getSbBlendState(self) : null;
        bool isAdditiveBlend = bs != null && bs.ColorDestinationBlend == Blend.One;
        // Additive entity glows (destination blend One) are captured instead of dropped, and are
        // later rasterised with BlendOperation.Max so overlapping glows cannot accumulate to white.
        bool isAdditiveEntity = isEntity && isAdditiveBlend;
        // LiquidEdgeRenderer.DrawTileMask uses MaskingBlendState (Blend.Zero source) to erase
        // water behind solid tiles: capture those quads as mask-erase runs so GWater matches waterTarget.
        bool isWaterMask = layer == CaptureLayer.Water && bs != null && bs.ColorSourceBlend == Blend.Zero;
        bool isAdditiveWorld = !isEntity && !isWaterMask && isAdditiveBlend;
        byte runMode = isWaterMask ? (byte)1 : (isAdditiveEntity ? (byte)2 : (byte)0);
        _b[li].Flushes++;
        unsafe
        {
            float* p = (float*)pinned;
            uint* up = (uint*)pinned;
            Texture2D lastTex = null;
            DrawCaptureSystem.TexProps lastTp = default;
            for (int i = 0; i < n; i++)
            {
                Texture2D t = texs[i];
                if (!ReferenceEquals(t, lastTex))
                {
                    lastTex = t;
                    lastTp = DrawCaptureSystem.ResolveTexProps(t);
                }
                if (DrawCaptureSystem.ShouldSkipCapture(layer, in lastTp))
                    continue;
                int o = i * (SpriteSpriteBytes / 4);
                byte vertexStrength = 255;
                byte quadRunMode = runMode;
                if (isEntity)
                {
                    if (!PassesEntityColorThreshold(up[o + 3], up[o + 9], up[o + 15], up[o + 21],
                        lastTp.IsGlowMask, DrawCaptureSystem.EntitySelfEmit > 0f, isAdditiveEntity, out vertexStrength))
                        continue;
                }
                else if (!isWaterMask && !ClassifyWorldVertex(up[o + 3], up[o + 9], up[o + 15], up[o + 21],
                    isAdditiveWorld, out vertexStrength, out quadRunMode))
                {
                    continue;
                }
                EmitQuad(li, layer, lastTp.Native, in lastTp,
                    p[o + 0], p[o + 1], p[o + 4], p[o + 5],
                    p[o + 6], p[o + 7], p[o + 10], p[o + 11],
                    p[o + 12], p[o + 13], p[o + 16], p[o + 17],
                    p[o + 18], p[o + 19], p[o + 22], p[o + 23],
                    vertexStrength, quadRunMode);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool PassesEntityColorThreshold(uint c0, uint c1, uint c2, uint c3,
        bool isGlowMask, bool hasSelfEmit, bool isAdditiveEntity, out byte strength)
    {
        int aMax = Math.Max(Math.Max((int)(c0 >> 24), (int)(c1 >> 24)), Math.Max((int)(c2 >> 24), (int)(c3 >> 24)));
        int rgbMax = Math.Max((int)(c0 & 0xFF), Math.Max((int)((c0 >> 8) & 0xFF), (int)((c0 >> 16) & 0xFF)));
        if (isAdditiveEntity)
        {
            strength = (byte)(rgbMax > 0 ? rgbMax : aMax);
            return Math.Max(aMax, rgbMax) >= 24;
        }
        strength = (byte)Math.Max(aMax, rgbMax);

        int minAlpha = hasSelfEmit ? 16 : 64;
        if (aMax >= minAlpha)
            return true;
        if (!isGlowMask)
            return false;
        // Premultiplied-additive GlowMasks (e.g. Color(255,255,255,0) * fade on Milkyway Weaver)
        // encode glow strength in RGB with A == 0. Keep bright GlowMasks while skipping faint ~64 ghosts.
        return rgbMax >= 72;
    }

    /// <summary>
    /// Separates world sprites by hardware premultiplied opacity and additive intensity:
    /// - Opaque surfaces (<c>A &gt;= 64</c>, non-additive) and bright standalone additive emitters
    ///   (<c>RGB &gt;= 120</c>) write full G-buffer channels (<c>runMode = 0</c>), so floating additive
    ///   sprites (e.g. SunOrb, jar/moss glows, modded additive orbs) keep working even in empty air.
    /// - Faint translucent/additive overlays (<c>A &lt; 64</c> or <c>BlendState.Additive</c>, with
    ///   <c>RGB &lt; 120</c>) are routed to <c>runMode = 3</c> (<c>ColorWriteEnable.Alpha</c> +
    ///   <c>BlendOperation.Add</c>), so stacked multi-pass flames accumulate onto their base tile
    ///   while faint radial bloom halos (pylons, relics, lacewing jars, void lenses, gelatin
    ///   crystals) never fabricate coverage over empty sky/wall pixels.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ClassifyWorldVertex(uint c0, uint c1, uint c2, uint c3,
        bool isAdditiveWorld, out byte strength, out byte runMode)
    {
        // Fast path: nearly all world sprites are opaque (A == 255) and non-additive.
        if (!isAdditiveWorld && (c0 >> 24) >= 64)
        {
            strength = 255;
            runMode = 0;
            return true;
        }
        if (!isAdditiveWorld)
        {
            int aMax = Math.Max(Math.Max((int)(c0 >> 24), (int)(c1 >> 24)), Math.Max((int)(c2 >> 24), (int)(c3 >> 24)));
            if (aMax >= 64)
            {
                strength = 255;
                runMode = 0;
                return true;
            }
        }
        int rgbMax = Math.Max((int)(c0 & 0xFF), Math.Max((int)((c0 >> 8) & 0xFF), (int)((c0 >> 16) & 0xFF)));
        if (rgbMax == 0)
        {
            strength = 0;
            runMode = 3;
            return false;
        }
        strength = (byte)rgbMax;
        runMode = rgbMax >= 120 ? (byte)0 : (byte)3;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAdditiveBlend(SpriteBatch self)
    {
        BlendState bs = _getSbBlendState != null ? _getSbBlendState(self) : null;
        return bs != null && bs.ColorDestinationBlend == Blend.One;
    }

    // ---- SpriteBatch, Immediate (hat racks, display dolls) ------------------
    private static void CollectImmediate(SpriteBatch self, Texture2D texture)
    {
        if (texture == null) return;
        int li = CaptureIndex();
        if (li < 0) return;

        CaptureLayer layer = CaptureLayerOf(li);
        bool isEntity = layer == CaptureLayer.Entity;
        bool isAdditiveBlend = IsAdditiveBlend(self);
        bool isAdditiveEntity = isEntity && isAdditiveBlend;
        bool isAdditiveWorld = !isEntity && isAdditiveBlend;

        Array arr = _getSbVertices(self);
        if (arr == null || arr.Length < 1) return;
        if (!PinVertexInfo(arr, out IntPtr pinned)) return;

        DrawCaptureSystem.TexProps tp = DrawCaptureSystem.ResolveTexProps(texture);
        if (DrawCaptureSystem.ShouldSkipCapture(layer, in tp)) return;
        unsafe
        {
            float* p = (float*)pinned;
            uint* up = (uint*)pinned;
            byte vertexStrength = 255;
            byte quadRunMode = isAdditiveEntity ? (byte)2 : (byte)0;
            if (isEntity)
            {
                if (!PassesEntityColorThreshold(up[3], up[9], up[15], up[21],
                    tp.IsGlowMask, DrawCaptureSystem.EntitySelfEmit > 0f, isAdditiveEntity, out vertexStrength))
                    return;
            }
            else if (!ClassifyWorldVertex(up[3], up[9], up[15], up[21], isAdditiveWorld, out vertexStrength, out quadRunMode))
            {
                return;
            }
            EmitQuad(li, layer, tp.Native, in tp,
                p[0], p[1], p[4], p[5],
                p[6], p[7], p[10], p[11],
                p[12], p[13], p[16], p[17],
                p[18], p[19], p[22], p[23],
                vertexStrength, quadRunMode);
        }
    }

    // ---- SpriteDrawBuffer (player layers via LegacyPlayerRenderer) ----------
    private static bool _sdbResolved, _sdbOk;
    private static Func<Terraria.DataStructures.SpriteDrawBuffer, VertexPositionColorTexture[]> _getSdbVertices;
    private static Func<Terraria.DataStructures.SpriteDrawBuffer, Texture[]> _getSdbTextures;
    private static Func<Terraria.DataStructures.SpriteDrawBuffer, int> _getSdbVertexCount;

    private static bool ResolveSpriteDrawBuffer()
    {
        if (_sdbResolved) return _sdbOk;
        _sdbResolved = true;
        try
        {
            var t = typeof(Terraria.DataStructures.SpriteDrawBuffer);
            FieldInfo fVerts = t.GetField("vertices", Any);
            FieldInfo fTexs = t.GetField("textures", Any);
            FieldInfo fCount = t.GetField("vertexCount", Any);
            _sdbOk = fVerts != null && fTexs != null && fCount != null;
            if (_sdbOk)
            {
                _getSdbVertices = CompileFieldGetter<Terraria.DataStructures.SpriteDrawBuffer, VertexPositionColorTexture[]>(fVerts);
                _getSdbTextures = CompileFieldGetter<Terraria.DataStructures.SpriteDrawBuffer, Texture[]>(fTexs);
                _getSdbVertexCount = CompileFieldGetter<Terraria.DataStructures.SpriteDrawBuffer, int>(fCount);
            }
            Logx.Info($"[vc] SpriteDrawBuffer ok={_sdbOk} verts={fVerts != null} texs={fTexs != null} count={fCount != null}");
        }
        catch (Exception e)
        {
            Logx.Warn("[vc] SpriteDrawBuffer resolve: " + e);
            _sdbOk = false;
        }
        return _sdbOk;
    }

    private static void CollectSpriteDrawBuffer(Terraria.DataStructures.SpriteDrawBuffer self)
    {
        if (!ResolveSpriteDrawBuffer()) return;
        int vcount = _getSdbVertexCount(self);
        if (vcount < 4) return;
        int li = CaptureIndex();
        if (li < 0) return;

        VertexPositionColorTexture[] verts = _getSdbVertices(self);
        Texture[] texs = _getSdbTextures(self);
        if (verts == null || texs == null) return;

        int n = Math.Min(vcount >> 2, Math.Min(verts.Length >> 2, texs.Length));
        if (n <= 0) return;

        _b[li].Flushes++;
        Texture2D lastTex = null;
        DrawCaptureSystem.TexProps lastTp = default;
        for (int i = 0; i < n; i++)
        {
            if (texs[i] is not Texture2D t) continue;
            if (!ReferenceEquals(t, lastTex))
            {
                lastTex = t;
                lastTp = DrawCaptureSystem.ResolveTexProps(t);
            }
            if (lastTp.Native == IntPtr.Zero || DrawCaptureSystem.ShouldSkipCapture(CaptureLayer.Entity, in lastTp)) continue;

            int b = i << 2;
            var v0 = verts[b];
            var v1 = verts[b + 1];
            var v2 = verts[b + 2];
            var v3 = verts[b + 3];
            if (v0.Color.A < 64 && v1.Color.A < 64 && v2.Color.A < 64 && v3.Color.A < 64)
                continue;

            EmitQuad(li, CaptureLayer.Entity, lastTp.Native, in lastTp,
                v0.Position.X, v0.Position.Y, v0.TextureCoordinate.X, v0.TextureCoordinate.Y,
                v1.Position.X, v1.Position.Y, v1.TextureCoordinate.X, v1.TextureCoordinate.Y,
                v2.Position.X, v2.Position.Y, v2.TextureCoordinate.X, v2.TextureCoordinate.Y,
                v3.Position.X, v3.Position.Y, v3.TextureCoordinate.X, v3.TextureCoordinate.Y);
        }
    }

    /// <summary>Flush an already-open deferred SpriteBatch while the current CaptureLayer is active,
    /// then reopen it in Main's world transform state (used when DoDraw shares one Begin across
    /// CachedNPCs -> Items -> Rain -> Gore).</summary>
    internal static void FlushIfPending(SpriteBatch sb)
    {
        if (sb == null || !ResolveSpriteBatch()) return;
        if (_getSbBeginCalled != null && !_getSbBeginCalled(sb)) return;
        if (_getSbNumSprites(sb) <= 0 || _getSbSortMode(sb) != 0) return;
        sb.End();
        sb.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, Terraria.Main.DefaultSamplerState,
            DepthStencilState.None, Terraria.Main.Rasterizer, null, Terraria.Main.Transform);
    }

    // ---- pinned view of SpriteBatch.vertexInfo ------------------------------
    // One GCHandle.Alloc/Free pair per batch flush was a measurable slice of the capture:
    // a managed pass flushes the deferred SpriteBatch ~1.8k times (one per texture run), and
    // pinning and unpinning a multi-megabyte array that often is pure overhead - the array
    // does not change between flushes. So the handle is cached on the array instance and only
    // rebuilt when SpriteBatch replaces the array (it grows it when a batch overflows).
    private static GCHandle _pinHandle;
    private static Array _pinArray;
    private static IntPtr _pinPtr;

    private static bool PinVertexInfo(Array arr, out IntPtr ptr)
    {
        if (ReferenceEquals(arr, _pinArray) && _pinPtr != IntPtr.Zero)
        {
            ptr = _pinPtr;
            return true;
        }
        ReleasePin();
        try { _pinHandle = GCHandle.Alloc(arr, GCHandleType.Pinned); }
        catch (Exception e)
        {
            WarnOnce("pin", "[vc] pin vertexInfo: " + e.Message);
            ptr = IntPtr.Zero;
            return false;
        }
        _pinArray = arr;
        _pinPtr = _pinHandle.AddrOfPinnedObject();
        ptr = _pinPtr;
        return true;
    }

    private static void ReleasePin()
    {
        if (_pinHandle.IsAllocated) _pinHandle.Free();
        _pinHandle = default;
        _pinArray = null;
        _pinPtr = IntPtr.Zero;
    }

    // ---- one sprite ----------------------------------------------------------
    private static CaptureLayer CaptureLayerOf(int li)
        => li >= 0 && li < Layers ? (CaptureLayer)(li + 1) : CaptureLayer.None;

    private static void EmitQuad(int li, CaptureLayer layer, IntPtr native, in DrawCaptureSystem.TexProps tp,
        float x0, float y0, float u0, float v0,
        float x1, float y1, float u1, float v1,
        float x2, float y2, float u2, float v2,
        float x3, float y3, float u3, float v3,
        byte vertexStrength = 255, byte runMode = 0)
    {
        Bucket bk = _b[li];

        // The Dynamic pass draws through Main.Transform; however, in FNA, SpriteBatch.Draw
        // stores unscaled world-relative vertices (worldPos - Main.screenPosition) into
        // vertexInfo, and the zoom transform is only applied on the GPU vertex shader.
        // Therefore, vertices are already 1:1 unscaled pixels. DynamicBase shifts them
        // into the companion RT frame (relative to CurrentAnchor).
        float spanX = 0f, spanY = 0f;
        if (layer == CaptureLayer.Dynamic)
        {
            Microsoft.Xna.Framework.Vector2 o = DrawCaptureSystem.DynamicBase;
            x0 = o.X + x0; y0 = o.Y + y0;
            x1 = o.X + x1; y1 = o.Y + y1;
            x2 = o.X + x2; y2 = o.Y + y2;
            x3 = o.X + x3; y3 = o.Y + y3;
            spanX = Math.Max(Math.Max(x0, x1), Math.Max(x2, x3)) - Math.Min(Math.Min(x0, x1), Math.Min(x2, x3));
            spanY = Math.Max(Math.Max(y0, y1), Math.Max(y2, y3)) - Math.Min(Math.Min(y0, y1), Math.Min(y2, y3));
        }
        else if (layer == CaptureLayer.Entity)
        {
            Microsoft.Xna.Framework.Vector2 o = DrawCaptureSystem.EntityBase;
            x0 = o.X + x0; y0 = o.Y + y0;
            x1 = o.X + x1; y1 = o.Y + y1;
            x2 = o.X + x2; y2 = o.Y + y2;
            x3 = o.X + x3; y3 = o.Y + y3;
        }

        byte mat = 0, shapeLayer = 0;
        float emit = 0f;
        float propsW = -1f;
        if (runMode == 2)
        {
            // Additive entity glow: bypass ResolveSpriteProps entirely. Props.w = -2 tells
            // TileQuad.hlsl to return the emissive glow without alpha-testing, and the G-buffer
            // draw uses BlendOperation.Max so stacked glows keep their peak instead of summing white.
            propsW = -2f;
            mat = 0;
            shapeLayer = (byte)((li + 1) << 4);
            emit = Math.Clamp(vertexStrength / 255f, 0f, 1f);
        }
        else if (runMode == 0 || runMode == 3)
        {
            float cx = (x0 + x1 + x2 + x3) * 0.25f;
            float cy = (y0 + y1 + y2 + y3) * 0.25f;

            DrawCaptureSystem.ResolveSpriteProps(layer, in tp, cx, cy, spanX, spanY,
                out mat, out shapeLayer, out emit, out bool resolved);
            if (!resolved) bk.Unresolved++;
            if (runMode == 3)
            {
                emit *= vertexStrength / 255f;
                if (emit <= 0.004f) return;
                propsW = -3f;
            }
            else
            {
                if (layer == CaptureLayer.Entity && tp.IsGlowMask && vertexStrength < 255)
                    emit = Math.Max(DrawCaptureSystem.EntitySelfEmit, vertexStrength / 255f);
                else if (layer != CaptureLayer.Entity && vertexStrength < 255)
                    emit *= vertexStrength / 255f;
                propsW = 0f;
            }
        }
        // runMode == 1 keeps propsW = -1f (water mask erase).

        // Caustic-liquid presence, folded here instead of re-scanning the stream in RenderLayer.
        // mat and shapeLayer are already exact 0..255 bytes (TileQuad.hlsl divides Props.xy by 255
        // at rasterisation); comparing directly fixes the legacy *255f scale bug that kept
        // HasCausticLiquid false on every water/shimmer scene.
        if (runMode == 0
            && (mat == (byte)PbrMaterialRegistry.MatId.Water
                || mat == (byte)PbrMaterialRegistry.MatId.Shimmer))
        {
            if (layer == CaptureLayer.Water
                || (layer == CaptureLayer.Dynamic
                    && ((shapeLayer >> 4) & 7) == (int)PbrMaterialRegistry.SurfaceLayer.Liquid))
            {
                bk.HasCausticLiquid = true;
            }
        }

        // Content & raster signatures: keep the per-quad hot path minimal (2 imul64 total).
        // GeoSig folds (x0, y0, mat, shapeLayer) into 1 multiply; RasterSig folds asymmetric UVs
        // + opposite corner (x2, y2) into 1 multiply and mixes GeoSig/EmitSig at TryGetStream,
        // catching animation frames, flips, rotations, and resizes without re-hashing x0/y0/props.
        unchecked
        {
            uint qx = (uint)(int)x0;
            uint qy = (uint)(int)y0;
            ulong gword = ((ulong)qx << 32) | qy;
            if (runMode != 3)
                bk.GeoSig = (bk.GeoSig ^ gword ^ ((ulong)mat << 8) ^ ((ulong)shapeLayer << 24)) * SigPrime;
            if (emit != 0f)
            {
                uint qe = (uint)(int)(emit * 64f);
                if (qe != 0u)
                    bk.EmitSig = (bk.EmitSig ^ gword ^ ((ulong)qe << 17)) * SigPrime;
            }
            ulong rword = Pack2(u0, v0) ^ (Pack2(u2, v2) >> 1) ^ (Pack2(x2, y2) << 1);
            bk.RasterSig = (bk.RasterSig ^ rword) * SigPrime;
        }

        if (bk.Runs == 0 || bk.RunTex[bk.Runs - 1] != native || bk.RunMode[bk.Runs - 1] != runMode)
        {
            // P1: the texture handle and the blend mode are part of the raster result exactly as
            // much as the vertices are - the same quad drawn from a different atlas samples
            // different pixels - so they join the raster signature at every run boundary.
            bk.RasterSig = (bk.RasterSig ^ (ulong)native.ToInt64() ^ ((ulong)runMode << 56)) * SigPrime;
            if (bk.Runs == bk.RunTex.Length)
            {
                Array.Resize(ref bk.RunTex, bk.Runs * 2);
                Array.Resize(ref bk.RunVerts, bk.Runs * 2);
                Array.Resize(ref bk.RunMode, bk.Runs * 2);
            }
            bk.RunTex[bk.Runs] = native;
            bk.RunVerts[bk.Runs] = 0;
            bk.RunMode[bk.Runs] = runMode;
            bk.Runs++;
        }

        EnsureSpace(bk);

        // Two 16-byte stores per vertex instead of eight float stores, and no bounds check:
        // the arena is native and 64-byte aligned, every vertex is exactly 32 bytes, so every
        // vertex start is 32-byte aligned and these Vector4 writes are naturally aligned.
        // The property dword is constant for the whole sprite, so it is built once.
        unsafe
        {
            float* d = (float*)bk.Verts;
            int w = bk.VertexCount * FloatsPerVertex;
            var props = new System.Numerics.Vector4(mat, shapeLayer, emit, propsW);
            WriteVertex(d, w, x0, y0, u0, v0, props);
            WriteVertex(d, w + 8, x1, y1, u1, v1, props);
            WriteVertex(d, w + 16, x3, y3, u3, v3, props);
            WriteVertex(d, w + 24, x0, y0, u0, v0, props);
            WriteVertex(d, w + 32, x3, y3, u3, v3, props);
            WriteVertex(d, w + 40, x2, y2, u2, v2, props);
        }

        bk.VertexCount += VertsPerSprite;
        bk.RunVerts[bk.Runs - 1] += VertsPerSprite;
        bk.Sprites++;
        bk.TotalSprites++;

        if (!TrackBounds) return;
        if (x0 < bk.MinX) bk.MinX = x0;
        if (x1 < bk.MinX) bk.MinX = x1;
        if (x2 < bk.MinX) bk.MinX = x2;
        if (x3 < bk.MinX) bk.MinX = x3;
        if (x0 > bk.MaxX) bk.MaxX = x0;
        if (x1 > bk.MaxX) bk.MaxX = x1;
        if (x2 > bk.MaxX) bk.MaxX = x2;
        if (x3 > bk.MaxX) bk.MaxX = x3;
        if (y0 < bk.MinY) bk.MinY = y0;
        if (y1 < bk.MinY) bk.MinY = y1;
        if (y2 < bk.MinY) bk.MinY = y2;
        if (y3 < bk.MinY) bk.MinY = y3;
        if (y0 > bk.MaxY) bk.MaxY = y0;
        if (y1 > bk.MaxY) bk.MaxY = y1;
        if (y2 > bk.MaxY) bk.MaxY = y2;
        if (y3 > bk.MaxY) bk.MaxY = y3;
    }

    /// <summary>Store one 32-byte vertex: (pos.xy, uv.xy) followed by the per-sprite property
    /// dword. The original corner order (TL, TR, BL, BR) is preserved exactly - the batchers
    /// emit a "Z", not a ring, so the triangulation has to go across the TR/BR edge
    /// (0,1,2)+(0,2,3) is NOT the same quad and leaves the lower-right half unpainted.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void WriteVertex(float* d, int offset, float x, float y, float u, float v,
        System.Numerics.Vector4 props)
    {
        *(System.Numerics.Vector4*)(d + offset) = new System.Numerics.Vector4(x, y, u, v);
        *(System.Numerics.Vector4*)(d + offset + 4) = props;
    }

    /// <summary>Two floats' exact bit patterns in one word - the per-quad raster hash primitive.
    /// Bit patterns, not quantised values: the UV animation frames of a sprite differ by less
    /// than one int, so rounding them here would make every frame of a torch look identical.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Pack2(float a, float b)
        => ((ulong)BitConverter.SingleToUInt32Bits(a) << 32) | BitConverter.SingleToUInt32Bits(b);

    private static void EnsureSpace(Bucket bk)
    {
        int need = (bk.VertexCount + VertsPerSprite) * FloatsPerVertex;
        if (bk.CapacityFloats >= need) return;
        int want = Math.Max(need, Math.Max(bk.CapacityFloats * 2, 4096 * FloatsPerVertex));
        unsafe
        {
            void* grown = NativeMemory.AlignedAlloc((nuint)want * 4, 64);
            if (grown == null) throw new OutOfMemoryException($"[vc] vertex arena {want * 4} B");
            if (bk.Verts != IntPtr.Zero)
            {
                Buffer.MemoryCopy((void*)bk.Verts, grown,
                    (long)want * 4, (long)bk.VertexCount * FloatsPerVertex * 4);
                NativeMemory.AlignedFree((void*)bk.Verts);
            }
            bk.Verts = (IntPtr)grown;
        }
        bk.CapacityFloats = want;
    }

    // ---- stream for the rasteriser -----------------------------------------
    internal static bool TryGetStream(int li, out IntPtr[] textures, out int[] counts, out int texCount,
        out IntPtr verts, out int vertexCount, out ulong geoSig, out ulong emitSig, out ulong rasterSig,
        out bool hasCaustic)
    {
        textures = null; counts = null; texCount = 0; verts = IntPtr.Zero; vertexCount = 0;
        geoSig = 0UL; emitSig = 0UL; rasterSig = 0UL; hasCaustic = false;
        if ((uint)li >= Layers) return false;

        Bucket bk = _b[li];
        bk.LastSprites = bk.Sprites;
        bk.LastVerts = bk.VertexCount;
        bk.LastRuns = bk.Runs;

        if (bk.VertexCount <= 0 || bk.Runs <= 0) return false;
        textures = bk.RunTex;
        counts = bk.RunVerts;
        texCount = bk.Runs;
        verts = bk.Verts;
        vertexCount = bk.VertexCount;
        // Finalise with the vertex count (the old pass seeded the hash with it). With no emitting
        // quad this still yields (seed ^ count) * prime, exactly the value HashLayerQuads produced.
        uint n = (uint)bk.VertexCount;
        geoSig = (bk.GeoSig ^ n) * SigPrime;
        emitSig = (bk.EmitSig ^ n) * SigPrime;
        rasterSig = (bk.RasterSig ^ geoSig ^ emitSig ^ n) * SigPrime;
        hasCaustic = bk.HasCausticLiquid;
        return true;
    }

    /// <summary>Return every layer's native vertex arena. Called from Unload: without this the
    /// arenas (a few MB each) would outlive the mod that owns them.</summary>
    private static void ReleaseArenas()
    {
        for (int i = 0; i < Layers; i++)
        {
            Bucket b = _b[i];
            if (b.Verts != IntPtr.Zero) { unsafe { NativeMemory.AlignedFree((void*)b.Verts); } }
            b.Verts = IntPtr.Zero;
            b.CapacityFloats = 0;
            b.VertexCount = 0;
        }
    }

    // ---- diagnostics ---------------------------------------------------------
    internal static int TotalSprites
    {
        get { int n = 0; for (int i = 0; i < Layers; i++) n += _b[i].TotalSprites; return n; }
    }

    /// <summary>One line per layer: flushes, groups, sprites, vertex runs, unresolved sprites,
    /// bbox. This is the only place that separates "vanilla never drew it" from "we lost it".</summary>
    internal static string Report()
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < Layers; i++)
        {
            Bucket b = _b[i];
            if (b.Flushes == 0 && b.Sprites == 0) continue;
            if (sb.Length > 0) sb.Append(' ');
            sb.Append($"L{i}:f{b.Flushes}/g{b.Groups}/s{b.Sprites}/r{b.Runs}/u{b.Unresolved}");
            if (TrackBounds && b.Sprites > 0) sb.Append($"@({b.MinX:F0},{b.MinY:F0})..({b.MaxX:F0},{b.MaxY:F0})");
            if (b.UnsupportedSort > 0) sb.Append($"/SORT{b.UnsupportedSort}");
        }
        return sb.Length == 0 ? "none" : sb.ToString();
    }

    internal static string PushSummary()
    {
        string r = "";
        for (int i = 0; i < Layers; i++)
            r += $"{Names[i]}:s{_b[i].LastSprites}/v{_b[i].LastVerts}/r{_b[i].LastRuns} ";
        return r.TrimEnd();
    }

    internal static string Summary()
    {
        string r = "";
        for (int i = 0; i < Layers; i++) r += $"{Names[i]}={_b[i].TotalSprites} ";
        return r.TrimEnd();
    }

    /// <summary>Per-sprite bounding box of everything captured. ONLY the diagnostic log uses
    /// it, and it costs 16 comparisons plus up to 8 field updates per sprite - in the hottest
    /// loop in the mod (measured 68 ns/sprite overall, ~22k sprites per managed pass). It is
    /// therefore off by default; RC_VC_BBOX=1 turns it back on when a dump needs the bbox.</summary>
    // ---- draw-call accounting -------------------------------------------------
    // A world-layer pass costs two very different things and they are measured in different units:
    // building vertices (per SPRITE) and submitting them (per TEXTURE RUN = one draw call). The
    // counters below separate them, because "the tile loop is expensive" is only actionable once
    // it is known which half is left after the earlier optimisations.
    internal static long TileFlushes, SpriteFlushes, ImmediateDraws, WorldTileFlushes, WorldSpriteFlushes,
        WorldImmediateDraws;

    private static long _dcMark, _dcTile, _dcSprite, _dcImm, _dcGb, _dcSprites, _dcImmW;
    private static string _dcLast = "dc=[sampling]";

    private static double Rate(double delta, double seconds) => seconds > 0.05 ? delta / seconds : 0;

    /// <summary>Per-second draw-call rates, self-timed so the caller may print it once a second.
    ///   tile/s  TileBatch flushes      (the tile layers: one per texture run group)
    ///   spr/s   SpriteBatch flushes    (walls, everything else Terraria draws per frame)
    ///   imm/s   Immediate-mode sprites (one draw call each, bypassing the batcher)
    ///   gb/s    our G-buffer replay    (LayerGbuffer: one Draw per texture run, per layer pass)
    ///   spt/fl  sprites captured per captured flush - the batching efficiency
    /// </summary>
    internal static string DrawCallReport()
    {
        long now = Environment.TickCount64;
        if (_dcMark == 0)
        {
            _dcMark = now;
            _dcGb = LayerGbuffer.Draws;
            _dcSprites = TotalSprites;
            return _dcLast;
        }
        if (now - _dcMark < 1000) return _dcLast;

        double s = (now - _dcMark) / 1000.0;
        long dTile = TileFlushes - _dcTile, dSpr = SpriteFlushes - _dcSprite;
        long dSprites = TotalSprites - _dcSprites;
        double perFlush = dSprites / (double)Math.Max(1, dTile + dSpr);

        _dcLast = $"dc=[tile={Rate(dTile, s):F0}/s spr={Rate(dSpr, s):F0}/s" +
                  $" imm={Rate(ImmediateDraws - _dcImm, s):F0}/s gb={Rate(LayerGbuffer.Draws - _dcGb, s):F0}/s" +
                  $" world={Rate(WorldTileFlushes + WorldSpriteFlushes, s):F0}/s" +
                  $" immw={Rate(WorldImmediateDraws - _dcImmW, s):F0}/s spt/flush={perFlush:F0}]";

        _dcMark = now;
        _dcTile = TileFlushes; _dcSprite = SpriteFlushes; _dcImm = ImmediateDraws;
        _dcGb = LayerGbuffer.Draws; _dcSprites = TotalSprites; _dcImmW = WorldImmediateDraws;
        return _dcLast;
    }

    internal static bool TrackBounds;
    private static readonly int[] _snapSprites = new int[Layers];
    private static readonly int[] _snapPasses = new int[Layers];

    /// <summary>Sprites captured per layer since the previous call, plus how many times each
    /// layer's vanilla pass actually ran. The per-frame counters were useless for diagnosis:
    /// the world layers re-render on some frames only, and a once-a-second sample always lands
    /// on the same frame phase.</summary>
    internal static string DeltaSummary()
    {
        string r = "";
        for (int i = 0; i < Layers; i++)
        {
            int d = _b[i].TotalSprites - _snapSprites[i];
            _snapSprites[i] = _b[i].TotalSprites;
            int passes = DrawCaptureSystem.RenderCount[i] - _snapPasses[i];
            _snapPasses[i] = DrawCaptureSystem.RenderCount[i];
            if (d != 0 || passes != 0) r += $"{Names[i]}={d}/{passes}p ";
        }
        return r.Length == 0 ? "(no layer re-rendered)" : r.TrimEnd();
    }
}
