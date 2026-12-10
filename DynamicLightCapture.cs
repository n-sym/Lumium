using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.Xna.Framework;
using RadianceCascadesTML.Gpu;
using RadianceCascadesTML.Sky;
using Terraria;
using Terraria.ID;

namespace RadianceCascadesTML;

/// <summary>
/// Deferred dynamic light collector for <see cref="Lighting.AddLight"/>.
///
/// Every dynamic light in vanilla Terraria and tModLoader mods - projectiles (including
/// Zenith / FinalFractal), dust, ParticleOrchestrator particles, player equipment, glowing
/// NPCs, dropped items, and custom mod lights - funnels through the 5 static overloads of
/// <see cref="Lighting.AddLight"/>.
///
/// Instead of mutating a CPU tile grid immediately, each call records a lightweight entry
/// during Update (and Draw), and all entries are batch-rasterised once per frame into the
/// GPU DynamicLight render target (<c>giW x giH</c>, <c>R16G16B16A16_Float</c>, hardware
/// <c>BlendOperation.Max</c>).
/// </summary>
internal static class DynamicLightCapture
{
    private const int MaxLights = 16384;
    private const int FloatsPerVertex = 8; // pos.xy, uv.xy, r, g, b, mode(1.0)
    private const int VertsPerLight = 6;
    private static bool _capWarned;

    // Tiny zero-GC tile peak grid for the O(1) EntitySelfEmit fallback. Covers up to a
    // 3328x2304 screen (208x144 tiles) plus a 16-tile margin around Main.screenPosition.
    private const int PeakGridW = 208, PeakGridH = 144;
    private static readonly float[] _dynPeakGrid = new float[PeakGridW * PeakGridH];
    private static int _dynPeakOriginX, _dynPeakOriginY;
    private static bool _dynPeakValid;

    private struct LightEntry
    {
        public float WorldX;
        public float WorldY;
        public float R;
        public float G;
        public float B;
        public int TileX;
        public int TileY;
        public byte IsTileSnapped; // 0 = continuous Vector2, 1 = integer (i, j) tile overload
    }

    private const int TileDynPad = 2; // 2-tile border (outermost ring stays 0 so LinearClamp never smears)
    private static readonly LightEntry[] _entries = new LightEntry[MaxLights];
    private static float[] _verts = new float[1024 * VertsPerLight * FloatsPerVertex];
    private static float[] _tileDynFloat4 = Array.Empty<float>();
    private static ushort[] _tileDynHalf4 = Array.Empty<ushort>();
    private static int[] _tileDynDirtyIdx = new int[256];
    private static int _tileDynDirtyCount;
    private static int _tileDynW, _tileDynH;
    private static bool _tileDynHasGpuData;
    private static int _tileDynPrevMinX, _tileDynPrevMinY, _tileDynPrevMaxX, _tileDynPrevMaxY;

    internal static ushort[] TileDynData => _tileDynHalf4;
    internal static int TileDynW => _tileDynW;
    internal static int TileDynH => _tileDynH;
    internal static bool TileDynHasUpload { get; private set; }
    internal static int TileDynUploadMinX { get; private set; }
    internal static int TileDynUploadMinY { get; private set; }
    internal static int TileDynUploadMaxX { get; private set; }
    internal static int TileDynUploadMaxY { get; private set; }
    internal static ulong TileDynHash { get; private set; }
    internal static bool TileDynActive { get; private set; }
    internal static int LastTileDynCells { get; private set; }

    private static readonly object _sync = new();
    private static int _count;
    private static int _updateCount;
    private static bool _installed;

    /// <summary>Number of dynamic lights captured in the current draw snapshot.</summary>
    internal static int Count => Volatile.Read(ref _count);

    /// <summary>True when the GI pipeline is active and collecting dynamic lights.</summary>
    internal static bool Enabled;

    /// <summary>Prevents double-recording when a Vector2 overload forwards to (int i, int j).</summary>
    [ThreadStatic]
    private static bool _inVec2Overload;

    internal static int LastSubmittedLights { get; private set; }

    internal static void Install()
    {
        if (_installed) return;
        _installed = true;

        On_Lighting.AddLight_Vector2_Vector3 += OnAddLightVec2Vec3;
        On_Lighting.AddLight_Vector2_float_float_float += OnAddLightVec2Rgb;
        On_Lighting.AddLight_Vector2_int += OnAddLightVec2Torch;
        On_Lighting.AddLight_int_int_int_float += OnAddLightTileTorch;
        On_Lighting.AddLight_int_int_float_float_float += OnAddLightTileRgb;
    }

    internal static void Uninstall()
    {
        if (!_installed) return;
        _installed = false;

        On_Lighting.AddLight_Vector2_Vector3 -= OnAddLightVec2Vec3;
        On_Lighting.AddLight_Vector2_float_float_float -= OnAddLightVec2Rgb;
        On_Lighting.AddLight_Vector2_int -= OnAddLightVec2Torch;
        On_Lighting.AddLight_int_int_int_float -= OnAddLightTileTorch;
        On_Lighting.AddLight_int_int_float_float_float -= OnAddLightTileRgb;

        Enabled = false;
        _count = 0;
        _updateCount = 0;
        _dynPeakValid = false;
    }

    /// <summary>Called at the start of a simulation tick (PreUpdateEntities).</summary>
    internal static void BeginUpdate()
    {
        lock (_sync)
        {
            _updateCount = 0;
            Volatile.Write(ref _count, 0);
        }
    }

    /// <summary>Called at the end of a simulation tick (PostUpdateEverything).</summary>
    internal static void EndUpdate()
    {
        lock (_sync)
        {
            // Reserve a quarter of the buffer for draw-phase AddLight emitters (projectiles,
            // dust, equipment) so a busy update tick can never starve the current frame.
            _updateCount = Math.Clamp(_count, 0, (MaxLights * 3) / 4);

            // Rebuild the tiny capped tile peak grid used by EntitySelfEmit. 29,952 floats is
            // 117 KB, i.e. well under 0.01 ms once per 60 Hz tick.
            Array.Clear(_dynPeakGrid, 0, _dynPeakGrid.Length);
            _dynPeakOriginX = (int)MathF.Floor(Main.screenPosition.X / 16f) - 16;
            _dynPeakOriginY = (int)MathF.Floor(Main.screenPosition.Y / 16f) - 16;
            for (int i = 0; i < _updateCount; i++)
            {
                ref readonly LightEntry e = ref _entries[i];
                int gx = (int)MathF.Floor(e.WorldX / 16f) - _dynPeakOriginX;
                int gy = (int)MathF.Floor(e.WorldY / 16f) - _dynPeakOriginY;
                if ((uint)gx >= PeakGridW || (uint)gy >= PeakGridH) continue;
                float peak = MathF.Max(e.R, MathF.Max(e.G, e.B));
                int idx = gy * PeakGridW + gx;
                if (peak > _dynPeakGrid[idx]) _dynPeakGrid[idx] = peak;
            }
            _dynPeakValid = _updateCount > 0;
        }
    }

    /// <summary>
    /// O(1) peak dynamic-light intensity in the 3x3 tile neighbourhood of a world position,
    /// used as a fallback self-emission hint for NPCs/projectiles whose GetAlpha is black.
    /// </summary>
    internal static float PeakAtWorld(float worldX, float worldY)
    {
        if (!_dynPeakValid) return 0f;
        int gx = (int)MathF.Floor(worldX * (1f / 16f)) - _dynPeakOriginX;
        int gy = (int)MathF.Floor(worldY * (1f / 16f)) - _dynPeakOriginY;
        if ((uint)gx >= PeakGridW || (uint)gy >= PeakGridH) return 0f;
        return _dynPeakGrid[gy * PeakGridW + gx];
    }

    internal static float PeakNearWorld(float worldX, float worldY)
    {
        if (!_dynPeakValid) return 0f;
        int gx = (int)MathF.Floor(worldX * (1f / 16f)) - _dynPeakOriginX;
        int gy = (int)MathF.Floor(worldY * (1f / 16f)) - _dynPeakOriginY;
        if ((uint)gx >= PeakGridW || (uint)gy >= PeakGridH) return 0f;
        float best = 0f;
        int y0 = Math.Max(0, gy - 1), y1 = Math.Min(PeakGridH - 1, gy + 1);
        int x0 = Math.Max(0, gx - 1), x1 = Math.Min(PeakGridW - 1, gx + 1);
        for (int y = y0; y <= y1; y++)
        {
            int row = y * PeakGridW;
            for (int x = x0; x <= x1; x++)
            {
                float v = _dynPeakGrid[row + x];
                if (v > best) best = v;
            }
        }
        return best;
    }

    /// <summary>Called at the start of Main.DoDraw. Retains all lights recorded during the most
    /// recent Update tick (so 144 Hz interpolated draw frames and paused frames never
    /// lose entity lights) while resetting any draw-phase lights from the previous frame.
    /// </summary>
    internal static void BeginDraw()
    {
        lock (_sync)
        {
            Volatile.Write(ref _count, _updateCount);
        }
    }

    private static void Record(float worldX, float worldY, float r, float g, float b,
        bool isTileSnapped = false, int tileX = 0, int tileY = 0)
    {
        if (!Enabled || Main.gameMenu || Main.dedServ) return;
#if RC_DEV_TOOLS
        if (LightStressTest.SuppressOtherLights) return;
#endif
        if (r <= 0.004f && g <= 0.004f && b <= 0.004f) return;
        if (!float.IsFinite(worldX) || !float.IsFinite(worldY)) return;

        // Sub-linear photometric compression (Two-World Bridge): maps unbounded Vanilla/Mod
        // AddLight calls (0.2 .. 3.0+) into canonical compressed intensity [0 .. 1.35].
        Vector3 compressed = PbrMaterialRegistry.CompressTrLight(new Vector3(r, g, b));

        // Write all fields before publishing the incremented count so concurrent readers
        // never observe a partially-written entry, and resets cannot race with writers.
        lock (_sync)
        {
            int idx = _count;
            if ((uint)idx >= MaxLights)
            {
                if (!_capWarned)
                {
                    _capWarned = true;
                    Logx.Warn("[rc] DynamicLightCapture hit MaxLights cap");
                }
                return;
            }
            ref LightEntry e = ref _entries[idx];
            e.WorldX = worldX;
            e.WorldY = worldY;
            e.R = compressed.X;
            e.G = compressed.Y;
            e.B = compressed.Z;
            e.TileX = tileX;
            e.TileY = tileY;
            e.IsTileSnapped = isTileSnapped ? (byte)1 : (byte)0;
            Volatile.Write(ref _count, idx + 1);
        }
    }

    private static void OnAddLightVec2Vec3(On_Lighting.orig_AddLight_Vector2_Vector3 orig,
        Vector2 position, Vector3 rgb)
    {
        Record(position.X, position.Y, rgb.X, rgb.Y, rgb.Z);
        bool prev = _inVec2Overload;
        _inVec2Overload = true;
        try { orig(position, rgb); }
        finally { _inVec2Overload = prev; }
    }

    private static void OnAddLightVec2Rgb(On_Lighting.orig_AddLight_Vector2_float_float_float orig,
        Vector2 position, float r, float g, float b)
    {
        Record(position.X, position.Y, r, g, b);
        bool prev = _inVec2Overload;
        _inVec2Overload = true;
        try { orig(position, r, g, b); }
        finally { _inVec2Overload = prev; }
    }

    private static void OnAddLightVec2Torch(On_Lighting.orig_AddLight_Vector2_int orig,
        Vector2 position, int torchID)
    {
        TorchID.TorchColor(torchID, out float r, out float g, out float b);
        Record(position.X, position.Y, r, g, b);
        bool prev = _inVec2Overload;
        _inVec2Overload = true;
        try { orig(position, torchID); }
        finally { _inVec2Overload = prev; }
    }

    private static void OnAddLightTileTorch(On_Lighting.orig_AddLight_int_int_int_float orig,
        int i, int j, int torchID, float lightAmount)
    {
        if (!_inVec2Overload)
        {
            TorchID.TorchColor(torchID, out float r, out float g, out float b);
            Record((i + 0.5f) * 16f, (j + 0.5f) * 16f, r * lightAmount, g * lightAmount, b * lightAmount,
                isTileSnapped: true, tileX: i, tileY: j);
        }
        orig(i, j, torchID, lightAmount);
    }

    private static void OnAddLightTileRgb(On_Lighting.orig_AddLight_int_int_float_float_float orig,
        int i, int j, float r, float g, float b)
    {
        if (!_inVec2Overload)
        {
            Record((i + 0.5f) * 16f, (j + 0.5f) * 16f, r, g, b,
                isTileSnapped: true, tileX: i, tileY: j);
        }
        orig(i, j, r, g, b);
    }

    /// <summary>
    /// Converts all visible recorded lights (dynamic AddLight entities + static tile/wall/liquid emitters)
    /// for this frame into GI-space quad vertices ready for single-draw hardware rasterisation into <c>DynamicLightTex</c>.
    /// </summary>
    internal static int BuildVertices(
        float anchorWorldX, float anchorWorldY,
        int tilesX, int tilesY, int giW, int giH,
        out float[] verts)
    {
        using var _ = RcProfiler.Measure(ProfileMetric.Cpu_DynLights);
        if (!Enabled || tilesX <= 0 || tilesY <= 0 || giW <= 0 || giH <= 0)
        {
            LastSubmittedLights = 0;
            LastDynamicLights = 0;
            LastTileDynCells = 0;
            TileDynHasUpload = false;
            TileDynActive = false;
            TileDynHash = 0;
            verts = _verts;
            return 0;
        }

        int dynTotal = Math.Min(Volatile.Read(ref _count), MaxLights);

        float precX = (float)giW / tilesX;
        float precY = (float)giH / tilesY;
        float margin = 3.0f;

        // Align minTileX/Y using floored anchor to match SpikeGpu.cs's BlockLight world grid 1:1.
        float alignedAnchorX = MathF.Floor(anchorWorldX);
        float alignedAnchorY = MathF.Floor(anchorWorldY);
        float anchorTilesX = anchorWorldX / 16f;
        float anchorTilesY = anchorWorldY / 16f;
        int minTileX = (int)MathF.Floor(alignedAnchorX / 16f);
        int minTileY = (int)MathF.Floor(alignedAnchorY / 16f);
        float fracX = anchorTilesX - minTileX;
        float fracY = anchorTilesY - minTileY;

        int gridW = tilesX + TileDynPad * 2;
        int gridH = tilesY + TileDynPad * 2;
        EnsureTileDynBuffer(gridW, gridH);

        // Clear only the previous frame's active cells in O(prev active cells).
        for (int k = 0; k < _tileDynDirtyCount; k++)
        {
            int o = _tileDynDirtyIdx[k] * 4;
            _tileDynFloat4[o + 0] = 0f;
            _tileDynFloat4[o + 1] = 0f;
            _tileDynFloat4[o + 2] = 0f;
            _tileDynFloat4[o + 3] = 0f;
            _tileDynHalf4[o + 0] = 0;
            _tileDynHalf4[o + 1] = 0;
            _tileDynHalf4[o + 2] = 0;
            _tileDynHalf4[o + 3] = 0;
        }
        _tileDynDirtyCount = 0;

        int currMinX = int.MaxValue, currMinY = int.MaxValue;
        int currMaxX = -1, currMaxY = -1;

        float[] dst = _verts;
        int vFloats = 0;
        int submitted = 0;
        int vec2Submitted = 0;

        // 1. Dynamic AddLight entities:
        //    - Continuous Vector2 overloads keep exact sub-pixel radial quads.
        //    - Integer (int i, int j) overloads (93% of vanilla Dust + mod tile-grid lights)
        //      accumulate via per-tile max into TileDynLightTex and reconstruct on GPU with
        //      strictly energy-conserving 4-tap Quadratic B-Spline (B2, L1) — zero egg-crate dots.
        for (int i = 0; i < dynTotal; i++)
        {
            ref readonly LightEntry e = ref _entries[i];
            float peak = MathF.Max(e.R, MathF.Max(e.G, e.B));
            if (peak <= 0.004f) continue;

            if (e.IsTileSnapped != 0)
            {
                int gx = e.TileX - minTileX + TileDynPad;
                int gy = (tilesY - 1 - (e.TileY - minTileY)) + TileDynPad;
                // Keep outermost 1-tile ring strictly 0 so LinearClamp never smears border lights.
                if (gx < 1 || gx > gridW - 2 || gy < 1 || gy > gridH - 2)
                    continue;

                int cellIdx = gy * gridW + gx;
                int o = cellIdx * 4;
                if (_tileDynFloat4[o + 3] <= 0f)
                {
                    if (_tileDynDirtyCount == _tileDynDirtyIdx.Length)
                        Array.Resize(ref _tileDynDirtyIdx, _tileDynDirtyIdx.Length * 2);
                    _tileDynDirtyIdx[_tileDynDirtyCount++] = cellIdx;
                    _tileDynFloat4[o + 0] = e.R;
                    _tileDynFloat4[o + 1] = e.G;
                    _tileDynFloat4[o + 2] = e.B;
                    _tileDynFloat4[o + 3] = 1.0f;
                    if (gx < currMinX) currMinX = gx;
                    if (gx > currMaxX) currMaxX = gx;
                    if (gy < currMinY) currMinY = gy;
                    if (gy > currMaxY) currMaxY = gy;
                }
                else
                {
                    if (e.R > _tileDynFloat4[o + 0]) _tileDynFloat4[o + 0] = e.R;
                    if (e.G > _tileDynFloat4[o + 1]) _tileDynFloat4[o + 1] = e.G;
                    if (e.B > _tileDynFloat4[o + 2]) _tileDynFloat4[o + 2] = e.B;
                }
                continue;
            }

            float tileX = (e.WorldX - anchorWorldX) / 16f;
            float tileY = tilesY - (e.WorldY - anchorWorldY) / 16f;

            if (tileX < -margin || tileX > tilesX + margin ||
                tileY < -margin || tileY > tilesY + margin)
            {
                continue;
            }

            // Smooth radial footprint in tiles (0.85 .. 1.95 tiles radius -> 1.7 .. 3.9 GI texels at prec=2).
            // When SubpixelEmitFilter is active at coarse precision (prec=1), enforce a minimum GI radius
            // (>= 1.55 GI px) with area flux conservation so 0.5-texel crossings never lose 62% energy.
            float radTiles = Math.Clamp(0.85f + 0.65f * MathF.Sqrt(peak), 0.85f, 1.95f);
            float fluxScale = 1f;
            if (MinGiRadius > 0.01f)
            {
                float minRadTiles = MinGiRadius / MathF.Max(1f, precX);
                if (minRadTiles > radTiles)
                {
                    fluxScale = (radTiles * radTiles) / (minRadTiles * minRadTiles);
                    radTiles = minRadTiles;
                }
            }
            float cx = tileX * precX;
            float cy = tileY * precY;
            float rx = radTiles * precX;
            float ry = radTiles * precY;

            float x0 = cx - rx, y0 = cy - ry;
            float x1 = cx + rx, y1 = cy + ry;
            float er = e.R * fluxScale;
            float eg = e.G * fluxScale;
            float eb = e.B * fluxScale;

            EnsureCapacity(ref dst, vFloats + VertsPerLight * FloatsPerVertex);

            // Triangle 1: (x0,y0), (x1,y0), (x1,y1)
            WriteVertex(dst, ref vFloats, x0, y0, -1f, -1f, er, eg, eb);
            WriteVertex(dst, ref vFloats, x1, y0,  1f, -1f, er, eg, eb);
            WriteVertex(dst, ref vFloats, x1, y1,  1f,  1f, er, eg, eb);

            // Triangle 2: (x0,y0), (x1,y1), (x0,y1)
            WriteVertex(dst, ref vFloats, x0, y0, -1f, -1f, er, eg, eb);
            WriteVertex(dst, ref vFloats, x1, y1,  1f,  1f, er, eg, eb);
            WriteVertex(dst, ref vFloats, x0, y1, -1f,  1f, er, eg, eb);

            submitted++;
            vec2Submitted++;
        }

        // Pack active tile-snapped lights into FP16 upload buffer and append 1 B2-spline quad.
        LastTileDynCells = _tileDynDirtyCount;
        if (_tileDynDirtyCount > 0)
        {
            ulong hashAcc = 0UL;
            const ushort halfOne = 0x3C00; // (Half)1.0f
            for (int k = 0; k < _tileDynDirtyCount; k++)
            {
                int cellIdx = _tileDynDirtyIdx[k];
                int o = cellIdx * 4;
                float r = _tileDynFloat4[o + 0];
                float g = _tileDynFloat4[o + 1];
                float b = _tileDynFloat4[o + 2];
                _tileDynHalf4[o + 0] = BitConverter.HalfToUInt16Bits((Half)r);
                _tileDynHalf4[o + 1] = BitConverter.HalfToUInt16Bits((Half)g);
                _tileDynHalf4[o + 2] = BitConverter.HalfToUInt16Bits((Half)b);
                _tileDynHalf4[o + 3] = halfOne;

                // Order-independent quantized cell hash so DirtySkipJfa stays stable even if
                // dust indices shuffle without changing the rasterised light field.
                ulong ch = (ulong)(uint)cellIdx * 0x9E3779B97F4A7C15UL;
                ch ^= (ulong)(uint)Math.Clamp((int)MathF.Round(r * 16f), 0, 1024) * 0xBF58476D1CE4E5B9UL;
                ch ^= (ulong)(uint)Math.Clamp((int)MathF.Round(g * 16f), 0, 1024) * 0x94D049BB133111EBUL;
                ch ^= (ulong)(uint)Math.Clamp((int)MathF.Round(b * 16f), 0, 1024) * 0xD6E8FEB86659FD93UL;
                ch ^= ch >> 31;
                hashAcc += ch;
            }
            TileDynHash = hashAcc ^ ((ulong)(uint)_tileDynDirtyCount * 0x9E3779B97F4A7C15UL);

            TileDynUploadMinX = _tileDynHasGpuData ? Math.Min(_tileDynPrevMinX, currMinX) : currMinX;
            TileDynUploadMinY = _tileDynHasGpuData ? Math.Min(_tileDynPrevMinY, currMinY) : currMinY;
            TileDynUploadMaxX = _tileDynHasGpuData ? Math.Max(_tileDynPrevMaxX, currMaxX) : currMaxX;
            TileDynUploadMaxY = _tileDynHasGpuData ? Math.Max(_tileDynPrevMaxY, currMaxY) : currMaxY;
            TileDynHasUpload = true;
            _tileDynPrevMinX = currMinX;
            _tileDynPrevMinY = currMinY;
            _tileDynPrevMaxX = currMaxX;
            _tileDynPrevMaxY = currMaxY;
            _tileDynHasGpuData = true;

            // B2 support around cell (gx, gy) spans [gx - 1.0, gx + 2.0] in texel coords.
            float bx0 = Math.Clamp((currMinX - 1.0f - TileDynPad - fracX) * precX, 0f, giW);
            float bx1 = Math.Clamp((currMaxX + 2.0f - TileDynPad - fracX) * precX, 0f, giW);
            float by0 = Math.Clamp((currMinY - 1.0f - TileDynPad + fracY) * precY, 0f, giH);
            float by1 = Math.Clamp((currMaxY + 2.0f - TileDynPad + fracY) * precY, 0f, giH);
            if (bx1 > bx0 && by1 > by0)
            {
                float u0 = bx0 / precX + TileDynPad + fracX;
                float u1 = bx1 / precX + TileDynPad + fracX;
                float v0 = by0 / precY + TileDynPad - fracY;
                float v1 = by1 / precY + TileDynPad - fracY;
                float invGW = 1f / gridW;
                float invGH = 1f / gridH;
                EnsureCapacity(ref dst, vFloats + VertsPerLight * FloatsPerVertex);
                WriteVertex(dst, ref vFloats, bx0, by0, u0, v0, invGW, invGH, 0f, 4.0f);
                WriteVertex(dst, ref vFloats, bx1, by0, u1, v0, invGW, invGH, 0f, 4.0f);
                WriteVertex(dst, ref vFloats, bx1, by1, u1, v1, invGW, invGH, 0f, 4.0f);
                WriteVertex(dst, ref vFloats, bx0, by0, u0, v0, invGW, invGH, 0f, 4.0f);
                WriteVertex(dst, ref vFloats, bx1, by1, u1, v1, invGW, invGH, 0f, 4.0f);
                WriteVertex(dst, ref vFloats, bx0, by1, u0, v1, invGW, invGH, 0f, 4.0f);
                submitted++;
                TileDynActive = true;
            }
            else
            {
                TileDynActive = false;
            }
        }
        else
        {
            TileDynHasUpload = false;
            TileDynActive = false;
            TileDynHash = 0UL;
        }

        // 2. Visible static tile / wall / liquid emitters on screen
        //
        // These are pure world data: the emitter set only changes when the world image
        // changes, and between two world re-renders the anchor that maps them into GI space
        // does not move either (ManagedRtDispatcher restores it). So the 22,528-cell
        // Main.tile[] scan is rebuilt on the SAME cadence as the tile RT instead of on every
        // frame - which is also exactly what keeps the GI consistent with the world image it
        // is lighting: neither is ever fresher than the other.
        //
        // `PassRanThisFrame` only exists in the managed modes; in Vanilla RT mode every layer
        // call is passed through, so it is permanently false and this grid used to freeze
        // forever against a live DrawCaptureSystem re-capture. LayerGbuffer.Tile2Passes is the
        // pass-through-safe signal: the Tile2 layer carries every non-solid sprite emitter
        // (torch / candle / lantern / furniture), so rebuilding on its pass samples st.a in the
        // same frame as the g0.a it gates.
        long tile2Passes = LayerGbuffer.Tile2Passes;
        long dirtyMarks = DirtyTiles.Marks;
        long waterChanges = LayerGbuffer.WaterChanges;
        bool showInvisible = Main.ShouldShowInvisibleWalls();
        bool useSubTile = UseSubTileStaticEmit;
#if RC_DEV_TOOLS
        bool singleLight = LightStressTest.SingleLightMode;
#endif

        bool needFullStatic = _staticDirty
            || tilesX != _staticTilesX || tilesY != _staticTilesY
            || giW != _staticGiW || giH != _staticGiH
            || minTileX != _staticAnchorTX || minTileY != _staticAnchorTY
            || dirtyMarks != _staticDirtyMarks
            || waterChanges != _staticWaterChanges
            || showInvisible != _staticShowInvisible
            || useSubTile != _staticUseSubTile
#if RC_DEV_TOOLS
            || singleLight != _staticSingleLight
#endif
            ;

        if (needFullStatic)
        {
            _staticTile2Passes = tile2Passes;
            _staticDirtyMarks = dirtyMarks;
            _staticWaterChanges = waterChanges;
            _staticShowInvisible = showInvisible;
            _staticUseSubTile = useSubTile;
#if RC_DEV_TOOLS
            _staticSingleLight = singleLight;
#endif
            RebuildStatic(minTileX, minTileY, tilesX, tilesY, giW, giH);
        }
        else if (tile2Passes != _staticTile2Passes || ManagedRtDispatcher.PassRanThisFrame)
        {
            _staticTile2Passes = tile2Passes;
            if (_staticHasFallbackLit)
            {
                RebuildStatic(minTileX, minTileY, tilesX, tilesY, giW, giH);
            }
            else if (_staticLitCellCount > 0)
            {
                RefreshStaticLitCells();
            }
        }
        LastDynamicLights = vec2Submitted + _tileDynDirtyCount;

        const float staticRadTiles = StaticRadTiles;
        float srx = staticRadTiles * precX;
        float sry = staticRadTiles * precY;

        for (int i = 0; i < _emitterCount; i++)
        {
            ref readonly Emitter em = ref _emitters[i];
            float cx = ((em.TX + 0.5f) - anchorTilesX) * precX;
            float cy = (tilesY - ((em.TY + em.CenterOffsetY) - anchorTilesY)) * precY;
            AppendQuad(ref dst, ref vFloats, cx, cy, srx, sry * em.ScaleY,
                em.R, em.G, em.B, em.PropsW);
            submitted++;
        }

        float winGain = WindowLightGain;
        if (winGain > 0.001f && _windowCount > 0)
        {
            float hours = SkyTime.Hours24();
            var sol = SkyTakeover.SampleSolar(hours);

            float skyBaseR = MathF.Max(0f, sol.SunColor[0] * 0.105f + sol.SkyHorizon[0] * 0.080f) * winGain;
            float skyBaseG = MathF.Max(0f, sol.SunColor[1] * 0.105f + sol.SkyHorizon[1] * 0.080f) * winGain;
            float skyBaseB = MathF.Max(0f, sol.SunColor[2] * 0.105f + sol.SkyHorizon[2] * 0.080f) * winGain;

            if (MathF.Max(skyBaseR, MathF.Max(skyBaseG, skyBaseB)) > 0.004f)
            {
                float wrx = WindowRadTiles * precX;
                float wry = WindowRadTiles * precY;
                float discoR = 0.50f + 0.50f * (Main.DiscoR / 255f);
                float discoG = 0.50f + 0.50f * (Main.DiscoG / 255f);
                float discoB = 0.50f + 0.50f * (Main.DiscoB / 255f);

                for (int i = 0; i < _windowCount; i++)
                {
                    ref readonly WindowCell w = ref _windows[i];
                    float tR = w.IsRainbow ? discoR : w.TintR;
                    float tG = w.IsRainbow ? discoG : w.TintG;
                    float tB = w.IsRainbow ? discoB : w.TintB;

                    float r = skyBaseR * tR * w.Factor;
                    float g = skyBaseG * tG * w.Factor;
                    float b = skyBaseB * tB * w.Factor;
                    if (MathF.Max(r, MathF.Max(g, b)) <= 0.004f) continue;

                    float cx = ((w.TX + 0.5f) - anchorTilesX) * precX;
                    float cy = (tilesY - ((w.TY + 0.5f) - anchorTilesY)) * precY;
                    AppendQuad(ref dst, ref vFloats, cx, cy, wrx, wry,
                        r, g, b, WindowPlateauPropsW);
                    submitted++;
                }
            }
        }

        LastSubmittedLights = submitted;
        verts = dst;
        return submitted * VertsPerLight;
    }

    private const float StaticRadTiles = 1.20f;
    private const float StaticPlateauPropsW = 1.0f + 0.5f / StaticRadTiles;
    private const float WindowRadTiles = 1.55f;
    private const float WindowPlateauPropsW = 1.0f + 0.5f / WindowRadTiles;

    /// <summary>Gain for CPU-detected framed glass window ambient lights (0 = disabled).</summary>
    internal static float WindowLightGain = 1.00f;

    /// <summary>One emitting world cell, cached in WORLD TILE coordinates so the same cache
    /// survives camera movement (only its GI-space position depends on the anchor).</summary>
    private struct Emitter
    {
        public int TX, TY;
        public float R, G, B;
        public float CenterOffsetY;
        public float ScaleY;
        public float PropsW;
    }

    private struct WindowCell
    {
        public int TX, TY;
        public float TintR, TintG, TintB;
        public float Factor;
        public bool IsRainbow;
    }

    /// <summary>When true (default; RC_SUBTILE_EMIT=0 disables for A/B comparison), static tile/wall/liquid
    /// emitters write authoritative TileLightScanner RGB into the tiny world-aligned StaticEmitColorTex grid
    /// and are masked at 16x16 px/tile via MergedG0.a instead of rasterising 2.4x2.4-tile blobs into DynamicLightTex.</summary>
    internal static bool UseSubTileStaticEmit = (Environment.GetEnvironmentVariable("RC_SUBTILE_EMIT") ?? "1") != "0";

    /// <summary>Minimum GI-texel kernel radius for DynamicLight radial emitters (0 = disabled, >0 = flux-conserving clamp at prec=1).</summary>
    internal static float MinGiRadius = 1.55f;

    private static Emitter[] _emitters = new Emitter[256];
    private static int _emitterCount;
    private static ushort[] _staticEmitHalf4 = Array.Empty<ushort>();
    private static ushort[] _staticEmitDhHalf = Array.Empty<ushort>();
    private static byte[] _staticEmitAreaKind = Array.Empty<byte>();
    private static int[] _staticAreaVisit = Array.Empty<int>();
    private static int[] _staticAreaQueue = Array.Empty<int>();
    private static int _staticAreaVisitGen;
    private static int _staticEmitW, _staticEmitH;
    private static int _staticEmitVersion;
    private static Vector3[] _tileRepEmit = Array.Empty<Vector3>();
    private static float[] _tileRepEmitPeak = Array.Empty<float>();
    private static WindowCell[] _windows = new WindowCell[256];
    private static int _windowCount;
    private static int[] _winGrid = Array.Empty<int>();
    private static int[] _winVisited = new int[256];
    private static int[] _winEdgeDist = new int[256];
    private static int[] _compQueue = new int[256];
    private static int[] _edgeQueue = new int[256];
    private static int _winVisitGen;
    private struct StaticLitCell
    {
        public int TX;
        public int TY;
        public int HalfOffset;
        public float EmitScale;
        public byte Flags; // bit 0: tileLit, bit 1: wallLit, bit 2: liqLit
    }

    private static StaticLitCell[] _staticLitCells = new StaticLitCell[256];
    private static int _staticLitCellCount;
    private static bool _staticHasFallbackLit;
    private static bool _staticDirty = true;
    private static long _staticTile2Passes = long.MinValue;
    private static long _staticDirtyMarks = long.MinValue;
    private static long _staticWaterChanges = long.MinValue;
    private static bool _staticShowInvisible;
    private static bool _staticUseSubTile = true;
#if RC_DEV_TOOLS
    private static bool _staticSingleLight;
#endif
    private static int _staticTilesX = -1, _staticTilesY = -1, _staticGiW = -1, _staticGiH = -1;
    private static int _staticAnchorTX = int.MinValue, _staticAnchorTY = int.MinValue;

    /// <summary>Dynamic AddLight quads, static emitters, and framed windows submitted/detected.</summary>
    internal static int LastDynamicLights { get; private set; }
    internal static int LastStaticGridEmitters { get; private set; }
    internal static bool HasStaticLitWalls { get; private set; }
    internal static int LastStaticEmitters => _emitterCount + LastStaticGridEmitters;
    internal static ushort[] StaticEmitData => _staticEmitHalf4;
    internal static ushort[] StaticEmitDhData => _staticEmitDhHalf;
    internal static int StaticEmitW => _staticEmitW;
    internal static int StaticEmitH => _staticEmitH;
    internal static int StaticEmitVersion => _staticEmitVersion;

    /// <summary>True when the next BuildVertices must re-scan the world's static emitters. Read by
    /// the duplicate-tick GI reuse guard: a pending scan means the light field about to be reused
    /// is NOT the one this frame would compute, even though StaticEmitVersion has not bumped yet
    /// (it only moves when the scan actually runs).</summary>
    internal static bool StaticDirty => _staticDirty;

    internal static bool TryGetRepresentativeEmit(int tileType, out Vector3 rawEmit)
    {
        if ((uint)tileType < (uint)_tileRepEmitPeak.Length && _tileRepEmitPeak[tileType] > 0.004f)
        {
            rawEmit = _tileRepEmit[tileType];
            return true;
        }
        rawEmit = Vector3.Zero;
        return false;
    }

    private static void RecordRepresentativeTileEmit(int tileType, Vector3 rawEmit)
    {
        if (tileType < 0) return;
        if (tileType >= _tileRepEmit.Length)
        {
            int cap = Math.Max(tileType + 64, Math.Max(1024, _tileRepEmit.Length * 2));
            Array.Resize(ref _tileRepEmit, cap);
            Array.Resize(ref _tileRepEmitPeak, cap);
        }
        float peak = MathF.Max(rawEmit.X, MathF.Max(rawEmit.Y, rawEmit.Z));
        if (peak > _tileRepEmitPeak[tileType])
        {
            _tileRepEmitPeak[tileType] = peak;
            _tileRepEmit[tileType] = rawEmit;
        }
    }

    /// <summary>Force the next BuildVertices to re-scan the world for emitters.</summary>
    internal static void MarkStaticDirty() => _staticDirty = true;

    private static void EnsureTileDynBuffer(int gridW, int gridH)
    {
        if (_tileDynW == gridW && _tileDynH == gridH && _tileDynFloat4.Length >= gridW * gridH * 4)
            return;
        int need = gridW * gridH * 4;
        if (_tileDynFloat4.Length < need)
        {
            _tileDynFloat4 = new float[need];
            _tileDynHalf4 = new ushort[need];
        }
        else
        {
            Array.Clear(_tileDynFloat4, 0, need);
            Array.Clear(_tileDynHalf4, 0, need);
        }
        _tileDynW = gridW;
        _tileDynH = gridH;
        _tileDynDirtyCount = 0;
        if (_tileDynW > 0 && _tileDynH > 0)
        {
            _tileDynPrevMinX = 0;
            _tileDynPrevMinY = 0;
            _tileDynPrevMaxX = _tileDynW - 1;
            _tileDynPrevMaxY = _tileDynH - 1;
            _tileDynHasGpuData = true;
        }
        else
        {
            _tileDynHasGpuData = false;
        }
    }

    /// <summary>World transition: drop emitters/windows from the previous world immediately.</summary>
    internal static void ResetWorld()
    {
        _count = 0;
        _updateCount = 0;
        _capWarned = false;
        _dynPeakValid = false;
        _emitterCount = 0;
        LastStaticGridEmitters = 0;
        HasStaticLitWalls = false;
        if (_staticEmitHalf4.Length > 0) Array.Clear(_staticEmitHalf4);
        if (_staticEmitDhHalf.Length > 0) Array.Fill(_staticEmitDhHalf, BitConverter.HalfToUInt16Bits((Half)1f));
        if (_tileDynFloat4.Length > 0) Array.Clear(_tileDynFloat4);
        if (_tileDynHalf4.Length > 0) Array.Clear(_tileDynHalf4);
        _tileDynDirtyCount = 0;
        if (_tileDynW > 0 && _tileDynH > 0)
        {
            _tileDynPrevMinX = 0;
            _tileDynPrevMinY = 0;
            _tileDynPrevMaxX = _tileDynW - 1;
            _tileDynPrevMaxY = _tileDynH - 1;
            _tileDynHasGpuData = true;
        }
        else
        {
            _tileDynHasGpuData = false;
        }
        TileDynHasUpload = false;
        TileDynActive = false;
        TileDynHash = 0UL;
        LastTileDynCells = 0;
        _staticEmitVersion++;
        _windowCount = 0;
        _staticAnchorTX = int.MinValue;
        _staticAnchorTY = int.MinValue;
        _staticDirtyMarks = long.MinValue;
        _staticWaterChanges = long.MinValue;
        _staticLitCellCount = 0;
        _staticHasFallbackLit = false;
        _staticDirty = true;
        LastSubmittedLights = 0;
        LastDynamicLights = 0;
    }

    /// <summary>Full scan of the world cells covered by the GI domain. Runs once per world
    /// re-render, not once per frame.</summary>
    private static void RebuildStatic(int minTileX, int minTileY, int tilesX, int tilesY,
        int giW, int giH)
    {
        _staticTilesX = tilesX; _staticTilesY = tilesY;
        _staticGiW = giW; _staticGiH = giH;
        _staticAnchorTX = minTileX; _staticAnchorTY = minTileY;
        _staticDirty = false;
        _emitterCount = 0;
        _staticLitCellCount = 0;
        _staticHasFallbackLit = false;
        LastStaticGridEmitters = 0;
        HasStaticLitWalls = false;
        _windowCount = 0;

        int bw = tilesX + 1;
        int bh = tilesY + 1;
        int cellCount = bw * bh;
        int needHalfs = cellCount * 4;
        if (_staticEmitHalf4.Length < needHalfs)
            _staticEmitHalf4 = new ushort[needHalfs];
        Array.Clear(_staticEmitHalf4, 0, needHalfs);
        ushort oneHalf = BitConverter.HalfToUInt16Bits((Half)1f);
        if (_staticEmitDhHalf.Length < cellCount)
            _staticEmitDhHalf = new ushort[cellCount];
        Array.Fill(_staticEmitDhHalf, oneHalf, 0, cellCount);
        if (_staticEmitAreaKind.Length < cellCount)
            _staticEmitAreaKind = new byte[cellCount];
        Array.Clear(_staticEmitAreaKind, 0, cellCount);
        _staticEmitW = bw;
        _staticEmitH = bh;
        bool hasAreaEmitters = false;

#if RC_DEV_TOOLS
        if (LightStressTest.SingleLightMode)
            return;
#endif

        if (Main.maxTilesX <= 0 || Main.maxTilesY <= 0)
        {
            _staticEmitVersion++;
            return;
        }

        int startX = Math.Clamp(minTileX - 1, 0, Main.maxTilesX - 1);
        int endX   = Math.Clamp(minTileX + tilesX + 1, 0, Main.maxTilesX - 1);
        int startY = Math.Clamp(minTileY - 1, 0, Main.maxTilesY - 1);
        int endY   = Math.Clamp(minTileY + tilesY + 1, 0, Main.maxTilesY - 1);

        double worldSurf = Main.worldSurface;
        int worldSurfTile = (int)worldSurf;
        bool showInvisible = Main.ShouldShowInvisibleWalls();
        bool useSubTileGrid = UseSubTileStaticEmit;
        int gridW = endX - startX + 1;
        int gridH = endY - startY + 1;
        int gridLen = gridW * gridH;
        if (_winGrid.Length < gridLen)
            _winGrid = new int[gridLen];
        Array.Fill(_winGrid, -1, 0, gridLen);

        for (int ty = startY; ty <= endY; ty++)
        {
            float surfaceFade = worldSurf > 0.0
                ? (ty <= worldSurfTile ? 1f : 0f)
                : 1f;

            for (int tx = startX; tx <= endX; tx++)
            {
                Tile tile = Main.tile[tx, ty];

                // Detect surface/transition glass & stained-glass walls framed by building walls or roofs.
                if (surfaceFade > 0.001f
                    && tile.WallType != WallID.None
                    && IsGlassWindowWall(tile.WallType)
                    && !(tile.LiquidAmount >= 240 && tile.LiquidType == LiquidID.Lava)
                    && !IsOpaqueSolidTile(tile))
                {
                    float enclosure = ComputeWindowEnclosure(tx, ty);
                    if (enclosure > 0.01f)
                    {
                        GetWindowTint(tile.WallType, out float tr, out float tg, out float tb, out bool isRainbow);
                        if (_windowCount == _windows.Length)
                        {
                            int newCap = _windows.Length * 2;
                            Array.Resize(ref _windows, newCap);
                            Array.Resize(ref _winVisited, newCap);
                            Array.Resize(ref _winEdgeDist, newCap);
                            Array.Resize(ref _compQueue, newCap);
                            Array.Resize(ref _edgeQueue, newCap);
                        }
                        int wIdx = _windowCount++;
                        _windows[wIdx] = new WindowCell
                        {
                            TX = tx,
                            TY = ty,
                            TintR = tr,
                            TintG = tg,
                            TintB = tb,
                            Factor = enclosure * surfaceFade,
                            IsRainbow = isRainbow,
                        };
                        _winGrid[(ty - startY) * gridW + (tx - startX)] = wIdx;
                    }
                }

                bool tileLit = tile.HasTile && (uint)tile.TileType < (uint)Main.tileLighted.Length && Main.tileLighted[tile.TileType];
                bool wallLit = tile.WallType != WallID.None && PbrMaterialRegistry.IsWallLit(tile.WallType);
                bool liqLit = tile.LiquidAmount > 0 && tile.LiquidType is LiquidID.Lava or LiquidID.Shimmer;
                if (!tileLit && !wallLit && !liqLit) continue;

                int emitMatId = tileLit ? PbrMaterialRegistry.TileMaterial(tile.TileType)
                    : liqLit ? PbrMaterialRegistry.LiquidMaterial(tile.LiquidType)
                    : PbrMaterialRegistry.WallMaterial(tile.WallType);
                float emitScale = Math.Max(0f, PbrMaterialRegistry.Material(emitMatId).EmitScale);

                Vector3 rawEmit = emitScale > 0.001f ? PbrMaterialRegistry.IntrinsicEmission(tx, ty, tile) : Vector3.Zero;
                if (tileLit && emitScale > 0.001f) RecordRepresentativeTileEmit(tile.TileType, rawEmit);
                Vector3 emit = rawEmit * emitScale;
                float peak = MathF.Max(emit.X, MathF.Max(emit.Y, emit.Z));

                // Echo-coated invisible tiles/walls draw no pixels in MergedG0, so they fall back
                // to DynamicLightTex point quads; all visible static emitters populate the tiny
                // world-aligned StaticEmitColorTex grid so MergedG0.a gates them at sub-tile precision.
                bool echoInvisible = !showInvisible
                    && ((tileLit && tile.IsTileInvisible)
                        || (!tileLit && !liqLit && wallLit && tile.IsWallInvisible));

                if (useSubTileGrid && !echoInvisible)
                {
                    int bx = tx - minTileX;
                    int by = tilesY - (ty - minTileY);
                    if ((uint)bx < (uint)bw && (uint)by < (uint)bh)
                    {
                        int o = (by * bw + bx) * 4;
                        if (_staticLitCellCount == _staticLitCells.Length)
                            Array.Resize(ref _staticLitCells, _staticLitCells.Length * 2);
                        _staticLitCells[_staticLitCellCount++] = new StaticLitCell
                        {
                            TX = tx,
                            TY = ty,
                            HalfOffset = o,
                            EmitScale = emitScale,
                            Flags = (byte)((tileLit ? 1 : 0) | (wallLit ? 2 : 0) | (liqLit ? 4 : 0)),
                        };
                        if (emitScale <= 0.001f || peak <= 0.004f)
                        {
                            // Keep non-zero positive alpha so LoadStaticEmitWithFallback does not
                            // steal a 3x3 neighbor's emitter color onto a dimmed/disabled cell.
                            _staticEmitHalf4[o + 0] = 0;
                            _staticEmitHalf4[o + 1] = 0;
                            _staticEmitHalf4[o + 2] = 0;
                            _staticEmitHalf4[o + 3] = BitConverter.HalfToUInt16Bits((Half)1f);
                        }
                        else
                        {
                            float rawStr = MathF.Max(0.02f, PbrMaterialRegistry.EmissionStrength(rawEmit));
                            // Negative alpha = full-cell occluded wall emitter: the foreground tile
                            // paints over the glowing wall in MergedG0 (g0.a == 0), but the wall must
                            // still backlight the tile in BlockLight and RC.
                            bool occludedWallEmit = wallLit && !tileLit && !liqLit && tile.HasTile;
                            float invStr = 1f / rawStr;
                            _staticEmitHalf4[o + 0] = BitConverter.HalfToUInt16Bits((Half)emit.X);
                            _staticEmitHalf4[o + 1] = BitConverter.HalfToUInt16Bits((Half)emit.Y);
                            _staticEmitHalf4[o + 2] = BitConverter.HalfToUInt16Bits((Half)emit.Z);
                            _staticEmitHalf4[o + 3] = BitConverter.HalfToUInt16Bits((Half)(occludedWallEmit ? -invStr : invStr));
                            if (wallLit) HasStaticLitWalls = true;
                            int cellIdx = by * bw + bx;
                            byte areaKind = 0;
                            bool isTransOrActuatedSolid = tileLit
                                && (PbrMaterialRegistry.IsTransSolidMaterial((byte)emitMatId)
                                    || (tile.IsActuated
                                        && (uint)tile.TileType < (uint)Main.tileSolid.Length
                                        && Main.tileSolid[tile.TileType]));
                            if (isTransOrActuatedSolid) areaKind |= 1;
                            if (wallLit) areaKind |= 2;
                            if (wallLit && !tileLit && !liqLit) areaKind |= 4;
                            if (areaKind != 0)
                            {
                                _staticEmitAreaKind[cellIdx] = areaKind;
                                hasAreaEmitters = true;
                            }
                            LastStaticGridEmitters++;
                        }
                    }
                    continue;
                }

                _staticHasFallbackLit = true;
                if (emitScale <= 0.001f || peak <= 0.004f) continue;

                if (_emitterCount == _emitters.Length)
                    Array.Resize(ref _emitters, _emitters.Length * 2);

                // Contiguous full-cell emitters (liquids, glowing walls, solid glowing blocks) use a
                // flat-top plateau profile so adjacent tiles merge at k = 1.0 under BlendOperation.Max
                // instead of producing a 1x1 egg-crate grid. Point emitters (torches, lanterns, etc.)
                // stay pure radial (Props.w = 1.0).
                bool solidBlock = tile.HasTile
                    && (uint)tile.TileType < (uint)Main.tileSolid.Length && Main.tileSolid[tile.TileType]
                    && ((uint)tile.TileType >= (uint)Main.tileSolidTop.Length || !Main.tileSolidTop[tile.TileType]);
                bool solidTileLit = tileLit && solidBlock;
                bool nonSolidTileLit = tileLit && !solidBlock;
                bool isPlateau = (liqLit || wallLit || solidTileLit) && !nonSolidTileLit;

                float centerOffsetY = 0.5f;
                float scaleY = 1.0f;
                if (isPlateau && liqLit && !wallLit && !solidTileLit && tile.LiquidAmount < 255)
                {
                    scaleY = Math.Clamp(tile.LiquidAmount / 255f, 0.35f, 1.0f);
                    centerOffsetY = 1.0f - 0.5f * scaleY;
                }

                _emitters[_emitterCount++] = new Emitter
                {
                    TX = tx,
                    TY = ty,
                    R = emit.X,
                    G = emit.Y,
                    B = emit.Z,
                    CenterOffsetY = centerOffsetY,
                    ScaleY = scaleY,
                    PropsW = isPlateau ? StaticPlateauPropsW : 1.0f,
                };
            }
        }

        if (hasAreaEmitters)
            ComputeStaticEmitHydraulicDiameters(bw, bh);

        _staticEmitVersion++;

        if (_windowCount > 0)
            NormalizeWindowAreaFlux(startX, startY, gridW, gridH);
    }

    /// <summary>
    /// Computes the exact 2D Crofton hydraulic diameter D_h = 4*Area / Perimeter for each connected
    /// component of non-occluding plane emitters (translucent/actuated solid blocks and glowing
    /// background walls). In 2D volumetric GI, interior mean chord length scales linearly with D_h:
    /// normalizing emission density by 1/D_h keeps 1x1 blocks, 1x20 thin bridges, 1x2 chandeliers,
    /// and 30x20 fake-sky rooms photometrically consistent without starving small emitters or blowing
    /// out large rooms. Clipped GI-domain borders are treated as mirror boundaries (not exposed
    /// perimeter) so large rooms never shift brightness while scrolling across the screen edge.
    /// </summary>
    private static void ComputeStaticEmitHydraulicDiameters(int bw, int bh)
    {
        int cellCount = bw * bh;
        if (_staticAreaVisit.Length < cellCount)
            _staticAreaVisit = new int[cellCount];
        if (_staticAreaQueue.Length < cellCount)
            _staticAreaQueue = new int[cellCount];

        // Pass 1: Translucent / actuated solid plane emitters (bit 0) -> write to bit 0 cells.
        FillComponentHydraulicDiameter(bw, bh, matchMask: 1, writeMask: 1);
        // Pass 2: Glowing background wall emitters (bit 1 connectivity, bit 2 primary wall cells).
        // Using bit 1 for connectivity ensures torches placed over a large glowing wall never split
        // the wall into artificially small pieces.
        FillComponentHydraulicDiameter(bw, bh, matchMask: 2, writeMask: 4);
    }

    private static void FillComponentHydraulicDiameter(int bw, int bh, byte matchMask, byte writeMask)
    {
        int cellCount = bw * bh;
        int gen = ++_staticAreaVisitGen;
        if (gen == 0)
        {
            Array.Clear(_staticAreaVisit, 0, _staticAreaVisit.Length);
            gen = ++_staticAreaVisitGen;
        }

        for (int start = 0; start < cellCount; start++)
        {
            if ((_staticEmitAreaKind[start] & matchMask) == 0 || _staticAreaVisit[start] == gen)
                continue;

            int head = 0, tail = 0;
            _staticAreaVisit[start] = gen;
            _staticAreaQueue[tail++] = start;
            int perimeter = 0;

            while (head < tail)
            {
                int cur = _staticAreaQueue[head++];
                int cy = cur / bw;
                int cx = cur - cy * bw;

                // 4-connected neighbors; out-of-domain edges do not add perimeter (mirror boundary).
                if (cx > 0)
                {
                    int nb = cur - 1;
                    if ((_staticEmitAreaKind[nb] & matchMask) != 0)
                    {
                        if (_staticAreaVisit[nb] != gen) { _staticAreaVisit[nb] = gen; _staticAreaQueue[tail++] = nb; }
                    }
                    else perimeter++;
                }
                if (cx + 1 < bw)
                {
                    int nb = cur + 1;
                    if ((_staticEmitAreaKind[nb] & matchMask) != 0)
                    {
                        if (_staticAreaVisit[nb] != gen) { _staticAreaVisit[nb] = gen; _staticAreaQueue[tail++] = nb; }
                    }
                    else perimeter++;
                }
                if (cy > 0)
                {
                    int nb = cur - bw;
                    if ((_staticEmitAreaKind[nb] & matchMask) != 0)
                    {
                        if (_staticAreaVisit[nb] != gen) { _staticAreaVisit[nb] = gen; _staticAreaQueue[tail++] = nb; }
                    }
                    else perimeter++;
                }
                if (cy + 1 < bh)
                {
                    int nb = cur + bw;
                    if ((_staticEmitAreaKind[nb] & matchMask) != 0)
                    {
                        if (_staticAreaVisit[nb] != gen) { _staticAreaVisit[nb] = gen; _staticAreaQueue[tail++] = nb; }
                    }
                    else perimeter++;
                }
            }

            float dh = perimeter > 0
                ? MathF.Max(1.0f, (4.0f * tail) / perimeter)
                : MathF.Max(1.0f, MathF.Sqrt(tail));
            dh = MathF.Min(dh, 64.0f);
            ushort dhHalf = BitConverter.HalfToUInt16Bits((Half)dh);

            for (int k = 0; k < tail; k++)
            {
                int idx = _staticAreaQueue[k];
                if ((_staticEmitAreaKind[idx] & writeMask) != 0)
                    _staticEmitDhHalf[idx] = dhHalf;
            }
        }
    }

    /// <summary>
    /// Fast in-place refresh of the known lit cells on periodic Tile2 redraws when camera anchor,
    /// dirty tile/wall marks, water signatures, and settings are all unchanged. Updates flickering
    /// torches, rainbow emitters, and wire-toggled fixtures in sync with Tile2's tick-memoized
    /// <c>g0.a</c> without re-scanning ~22k empty/opaque cells or rebuilding glass window enclosures.
    /// </summary>
    private static void RefreshStaticLitCells()
    {
        if (Main.maxTilesX <= 0 || Main.maxTilesY <= 0) return;

        ushort oneHalf = BitConverter.HalfToUInt16Bits((Half)1f);
        bool anyChanged = false;
        int gridCount = 0;
        bool hasLitWalls = false;

        for (int i = 0; i < _staticLitCellCount; i++)
        {
            ref readonly StaticLitCell c = ref _staticLitCells[i];
            int tx = c.TX, ty = c.TY;
            if ((uint)tx >= (uint)Main.maxTilesX || (uint)ty >= (uint)Main.maxTilesY) continue;

            Tile tile = Main.tile[tx, ty];
            bool tileLit = (c.Flags & 1) != 0 && tile.HasTile;
            bool wallLit = (c.Flags & 2) != 0 && tile.WallType != WallID.None;
            bool liqLit = (c.Flags & 4) != 0 && tile.LiquidAmount > 0;
            float emitScale = c.EmitScale;

            Vector3 rawEmit = emitScale > 0.001f ? PbrMaterialRegistry.IntrinsicEmission(tx, ty, tile) : Vector3.Zero;
            if (tileLit && emitScale > 0.001f) RecordRepresentativeTileEmit(tile.TileType, rawEmit);
            Vector3 emit = rawEmit * emitScale;
            float peak = MathF.Max(emit.X, MathF.Max(emit.Y, emit.Z));

            ushort h0, h1, h2, h3;
            if (emitScale <= 0.001f || peak <= 0.004f)
            {
                h0 = 0;
                h1 = 0;
                h2 = 0;
                h3 = oneHalf;
            }
            else
            {
                float rawStr = MathF.Max(0.02f, PbrMaterialRegistry.EmissionStrength(rawEmit));
                bool occludedWallEmit = wallLit && !tileLit && !liqLit && tile.HasTile;
                float invStr = 1f / rawStr;
                h0 = BitConverter.HalfToUInt16Bits((Half)emit.X);
                h1 = BitConverter.HalfToUInt16Bits((Half)emit.Y);
                h2 = BitConverter.HalfToUInt16Bits((Half)emit.Z);
                h3 = BitConverter.HalfToUInt16Bits((Half)(occludedWallEmit ? -invStr : invStr));
                if (wallLit) hasLitWalls = true;
                gridCount++;
            }

            int o = c.HalfOffset;
            if (_staticEmitHalf4[o + 0] != h0 || _staticEmitHalf4[o + 1] != h1
                || _staticEmitHalf4[o + 2] != h2 || _staticEmitHalf4[o + 3] != h3)
            {
                _staticEmitHalf4[o + 0] = h0;
                _staticEmitHalf4[o + 1] = h1;
                _staticEmitHalf4[o + 2] = h2;
                _staticEmitHalf4[o + 3] = h3;
                anyChanged = true;
            }
        }

        LastStaticGridEmitters = gridCount;
        HasStaticLitWalls = hasLitWalls;
        if (anyChanged) _staticEmitVersion++;
    }

    private static readonly (int dx, int dy)[] _windowEnclosureProbes =
    {
        (-1, 0), (1, 0), (0, -1), (0, 1),
        (-3, 0), (3, 0), (0, -3), (0, 3),
        (-5, 0), (5, 0), (0, -5), (0, 5),
        (-2, -2), (2, -2), (-2, 2), (2, 2),
    };

    private static bool IsGlassWindowWall(int wallType)
    {
        if (wallType <= 0) return false;
        if (wallType is WallID.GoldStarryGlassWall or WallID.BlueStarryGlassWall) return false;
        if (wallType == WallID.Glass || PbrMaterialRegistry.IsStainedGlassWall(wallType)) return true;
        return (uint)wallType < (uint)WallID.Sets.Transparent.Length && WallID.Sets.Transparent[wallType];
    }

    private static bool IsOpaqueSolidTile(Tile tile)
    {
        return tile.HasTile && !tile.IsActuated
            && (uint)tile.TileType < (uint)Main.tileSolid.Length && Main.tileSolid[tile.TileType]
            && ((uint)tile.TileType >= (uint)Main.tileSolidTop.Length || !Main.tileSolidTop[tile.TileType])
            && ((uint)tile.TileType >= (uint)Main.tileBlockLight.Length || Main.tileBlockLight[tile.TileType]);
    }

    /// <summary>
    /// Scores whether a glass wall tile is framed inside a building/room rather than standing
    /// outdoors in the open field. Counts opaque walls anywhere around and solid blocks on the
    /// sides or roof above (never ground dirt underneath).
    /// </summary>
    private static float ComputeWindowEnclosure(int tx, int ty)
    {
        int hits = 0;
        for (int i = 0; i < _windowEnclosureProbes.Length; i++)
        {
            var (dx, dy) = _windowEnclosureProbes[i];
            int nx = tx + dx;
            int ny = ty + dy;
            if ((uint)nx >= (uint)Main.maxTilesX || (uint)ny >= (uint)Main.maxTilesY) continue;

            Tile nb = Main.tile[nx, ny];
            if (nb.WallType != WallID.None && !IsGlassWindowWall(nb.WallType))
            {
                hits++;
                continue;
            }
            if (dy <= 0 && IsOpaqueSolidTile(nb))
            {
                hits++;
            }
        }
        return Math.Clamp((hits - 1) / 5f, 0f, 1f);
    }

    private static readonly Dictionary<int, (float R, float G, float B)> StainedGlassTints = new()
    {
        [WallID.PurpleStainedGlass] = (0.90f, 0.24f, 0.90f),
        [WallID.YellowStainedGlass] = (0.92f, 0.88f, 0.18f),
        [WallID.BlueStainedGlass]   = (0.22f, 0.32f, 0.96f),
        [WallID.GreenStainedGlass]  = (0.20f, 0.92f, 0.24f),
        [WallID.RedStainedGlass]    = (0.96f, 0.22f, 0.22f),
        [WallID.OrangeStainedGlass] = (0.96f, 0.52f, 0.10f),
    };

    private static void GetWindowTint(int wallType, out float r, out float g, out float b, out bool isRainbow)
    {
        isRainbow = wallType == WallID.RainbowStainedGlass;
        if (StainedGlassTints.TryGetValue(wallType, out var tint))
            (r, g, b) = tint;
        else
            (r, g, b) = (0.94f, 0.97f, 1.00f);
    }

    /// <summary>
    /// Normalises each connected window pane by sqrt(area) and inward distance from the window
    /// frame so small 2x2 windows stay crisp while huge multi-tile glass walls never blow out.
    /// </summary>
    private static void NormalizeWindowAreaFlux(int startX, int startY, int gridW, int gridH)
    {
        int gen = ++_winVisitGen;
        if (gen == 0)
        {
            Array.Clear(_winVisited, 0, _winVisited.Length);
            gen = ++_winVisitGen;
        }

        for (int i = 0; i < _windowCount; i++)
        {
            if (_winVisited[i] == gen) continue;

            int compHead = 0, compTail = 0;
            int edgeHead = 0, edgeTail = 0;

            _winVisited[i] = gen;
            _winEdgeDist[i] = 0;
            _compQueue[compTail++] = i;

            while (compHead < compTail)
            {
                int cur = _compQueue[compHead++];
                int gx = _windows[cur].TX - startX;
                int gy = _windows[cur].TY - startY;
                bool onFrameEdge = false;

                for (int dir = 0; dir < 4; dir++)
                {
                    int nx = gx + (dir == 0 ? -1 : dir == 1 ? 1 : 0);
                    int ny = gy + (dir == 2 ? -1 : dir == 3 ? 1 : 0);
                    if ((uint)nx >= (uint)gridW || (uint)ny >= (uint)gridH)
                    {
                        onFrameEdge = true;
                        continue;
                    }
                    int nIdx = _winGrid[ny * gridW + nx];
                    if (nIdx < 0)
                    {
                        onFrameEdge = true;
                        continue;
                    }
                    if (_winVisited[nIdx] != gen)
                    {
                        _winVisited[nIdx] = gen;
                        _winEdgeDist[nIdx] = 0;
                        _compQueue[compTail++] = nIdx;
                    }
                }

                if (onFrameEdge)
                {
                    _winEdgeDist[cur] = 1;
                    _edgeQueue[edgeTail++] = cur;
                }
            }

            while (edgeHead < edgeTail)
            {
                int cur = _edgeQueue[edgeHead++];
                int nextDist = _winEdgeDist[cur] + 1;
                int gx = _windows[cur].TX - startX;
                int gy = _windows[cur].TY - startY;

                for (int dir = 0; dir < 4; dir++)
                {
                    int nx = gx + (dir == 0 ? -1 : dir == 1 ? 1 : 0);
                    int ny = gy + (dir == 2 ? -1 : dir == 3 ? 1 : 0);
                    if ((uint)nx >= (uint)gridW || (uint)ny >= (uint)gridH) continue;
                    int nIdx = _winGrid[ny * gridW + nx];
                    if (nIdx >= 0 && _winEdgeDist[nIdx] == 0)
                    {
                        _winEdgeDist[nIdx] = nextDist;
                        _edgeQueue[edgeTail++] = nIdx;
                    }
                }
            }

            float eqRadius = MathF.Sqrt(compTail);
            float areaNorm = 1.0f / (1.0f + 0.18f * MathF.Max(0f, eqRadius - 2.5f));
            for (int k = 0; k < compTail; k++)
            {
                int wIdx = _compQueue[k];
                int dEdge = Math.Max(1, _winEdgeDist[wIdx]);
                float edgeBoost = 0.65f + 0.35f * MathF.Exp(-(dEdge - 1) * 0.65f);
                _windows[wIdx].Factor *= areaNorm * edgeBoost;
            }
        }
    }

    private static void AppendQuad(ref float[] dst, ref int vFloats,
        float cx, float cy, float rx, float ry, float r, float g, float b, float propsW)
    {
        float x0 = cx - rx, y0 = cy - ry;
        float x1 = cx + rx, y1 = cy + ry;
        EnsureCapacity(ref dst, vFloats + VertsPerLight * FloatsPerVertex);
        WriteVertex(dst, ref vFloats, x0, y0, -1f, -1f, r, g, b, propsW);
        WriteVertex(dst, ref vFloats, x1, y0,  1f, -1f, r, g, b, propsW);
        WriteVertex(dst, ref vFloats, x1, y1,  1f,  1f, r, g, b, propsW);
        WriteVertex(dst, ref vFloats, x0, y0, -1f, -1f, r, g, b, propsW);
        WriteVertex(dst, ref vFloats, x1, y1,  1f,  1f, r, g, b, propsW);
        WriteVertex(dst, ref vFloats, x0, y1, -1f,  1f, r, g, b, propsW);
    }

    private static void EnsureCapacity(ref float[] dst, int neededFloats)
    {
        if (dst.Length < neededFloats)
        {
            int newCap = Math.Max(dst.Length * 2, neededFloats);
            Array.Resize(ref _verts, newCap);
            dst = _verts;
        }
    }

    private static void WriteVertex(float[] dst, ref int idx,
        float x, float y, float u, float v, float r, float g, float b, float propsW = 1.0f)
    {
        dst[idx + 0] = x;
        dst[idx + 1] = y;
        dst[idx + 2] = u;
        dst[idx + 3] = v;
        dst[idx + 4] = r;
        dst[idx + 5] = g;
        dst[idx + 6] = b;
        dst[idx + 7] = propsW; // Props.w: 1.0 = radial, >1.0 = plateau p = w - 1.0 in TileQuad.hlsl
        idx += FloatsPerVertex;
    }
}
