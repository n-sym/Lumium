using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;

namespace RadianceCascadesTML;

/// <summary>
/// Lazy load-time CPU extractor that bakes pixel-exact R8_UNorm sub-tile emission masks
/// (<c>EmitMaskTex</c>, same dimensions as <c>TextureAssets.Tile[tileType]</c>) for
/// <c>Main.tileLighted</c> tiles.
///
/// Architecture (3-tier hybrid, tuned and verified offline against real Terraria XNB assets):
///   - Tier 1 (Native GlowMask/Extra base suppression): tiles whose base sheet is grayscale or
///     non-glowing pedestal while a separate GlowMask/Extra draws the true emitter pixels
///     (RainbowMoss, RainbowMossBrick, TeleportationPylon).
///   - Tier 2 (Auto Opponent Chroma Alignment + Luminance Gating, v4): analyzes unpainted
///     <c>TextureAssets.Tile[t]</c> per 18x18 tile frame against Terraria's authoritative
///     <c>TileLightScanner</c> emission color <c>E</c> (unpremultiplying XNB alpha first).
///     Because painted tile RTs share the exact same UV layout as the unpainted sheet, painted
///     tiles reuse their unpainted <c>TileType</c>'s mask automatically.
///   - Tier 3 (Explicit Uniform whitelist): tiles that uniformly glow across all opaque pixels
///     (Gemspark blocks, Crystals) skip CPU readback and bind the 1x1 white mask directly.
/// </summary>
internal static class TileEmitMaskCache
{
    private readonly struct CachedMask
    {
        public readonly byte[] Data;
        public readonly int W;
        public readonly int H;

        public CachedMask(byte[] data, int w, int h)
        {
            Data = data;
            W = w;
            H = h;
        }
    }

    private static readonly byte[] ZeroMask1x1 = [0];
    private static readonly Dictionary<int, CachedMask> _byTileType = new(128);
    private static readonly float[] _scratchCa = new float[256];
    private static readonly float[] _scratchCos = new float[256];
    private static readonly float[] _scratchV = new float[256];
    private static readonly float[] _scratchMask = new float[256];
    private static readonly float[] _sortBuf = new float[256];

    internal static int BakedTileCount { get; private set; }

    internal static void Clear()
    {
        _byTileType.Clear();
        BakedTileCount = 0;
    }

    /// <summary>
    /// Provider passed to <see cref="Gpu.LayerGbuffer.SetEmitMaskProvider"/>.
    /// Returns <c>Data == null</c> to bind the default 1x1 white (1.0) mask (for non-emitting tiles,
    /// GlowMask/Flame overlays, uniform emitters, or textures without a resolved tile type).
    /// Returns <c>Cacheable == false</c> only when a modded tile's representative light color has
    /// not yet been observed by <see cref="DynamicLightCapture"/>.
    /// </summary>
    internal static (bool Cacheable, byte[] Data, int W, int H) TryGetMask(IntPtr atlasNative)
    {
        if (!DynamicLightCapture.UseSubTileStaticEmit) return (false, null, 0, 0);
        if (atlasNative == IntPtr.Zero || DrawCaptureSystem.IsGlowMaskNative(atlasNative))
            return (true, null, 0, 0);
        if (!DrawCaptureSystem.TryGetTileType(atlasNative, out int tileType) || tileType < 0)
            return (false, null, 0, 0);
        if ((uint)tileType >= (uint)Main.tileLighted.Length || !Main.tileLighted[tileType])
            return (true, null, 0, 0);

        if (_byTileType.TryGetValue(tileType, out CachedMask cached))
            return (true, cached.Data, cached.W, cached.H);

        // Tier 3: known uniform full-block / full-sprite emitters -> skip CPU GetData, use 1x1 white.
        if (IsUniformEmitterTile(tileType))
        {
            _byTileType[tileType] = default;
            return (true, null, 0, 0);
        }

        // Tier 1: tiles whose base texture cannot separate emitters (pure grayscale or dark pedestal)
        // and whose real glowing pixels are always drawn by a registered GlowMask / Extra pass.
        if (ShouldSuppressBaseForGlowMask(tileType))
        {
            var zero = new CachedMask(ZeroMask1x1, 1, 1);
            _byTileType[tileType] = zero;
            return (true, zero.Data, zero.W, zero.H);
        }

        // Multi-style fixture sheets pack several different emission hues (e.g. every candle colour)
        // into one texture. A single opponent-chroma vector only matches one of those styles and
        // silently drops the rest, and waiting for the representative emit would leave frame 0 at a
        // full-block white mask. Bake them as achromatic luminance/saturation fixtures instead.
        bool multiStyleHue = IsMultiStyleHueSheet(tileType);
        Vector3 emitSrgb;
        if (multiStyleHue)
        {
            emitSrgb = Vector3.One;
        }
        else if (DynamicLightCapture.TryGetRepresentativeEmit(tileType, out Vector3 emitLinear))
        {
            // Prefer live representative emission color from RebuildStatic; fall back to known vanilla
            // sRGB light colors on frame 0 so iconic tiles bake immediately without waiting for pass 2.
            emitSrgb = LinearEmitToSrgbChroma(emitLinear);
        }
        else if (!TryGetVanillaFallbackEmitSrgb(tileType, out emitSrgb))
        {
            return (false, null, 0, 0);
        }

        var tileAssets = TextureAssets.Tile;
        if (tileAssets == null || (uint)tileType >= (uint)tileAssets.Length)
            return (false, null, 0, 0);
        var asset = tileAssets[tileType];
        if (asset == null || !asset.IsLoaded || asset.Value == null)
            return (false, null, 0, 0);

        Texture2D tex = asset.Value;
        int w = tex.Width;
        int h = tex.Height;
        if (w <= 0 || h <= 0 || w * h > 4 * 1024 * 1024)
        {
            _byTileType[tileType] = default;
            return (true, null, 0, 0);
        }

        try
        {
            Color[] pixels = new Color[w * h];
            tex.GetData(pixels);

            byte[] mask = BakeMaskV4(pixels, w, h, emitSrgb, multiStyleHue, out bool allUniform);

            if (allUniform)
            {
                _byTileType[tileType] = default;
                return (true, null, 0, 0);
            }

            var entry = new CachedMask(mask, w, h);
            _byTileType[tileType] = entry;
            BakedTileCount++;
            return (true, entry.Data, entry.W, entry.H);
        }
        catch (Exception ex)
        {
            Logx.Warn($"[emitmask] bake failed for tile {tileType}: {ex.Message}");
            _byTileType[tileType] = default;
            return (true, null, 0, 0);
        }
    }

    private static bool TryGetVanillaFallbackEmitSrgb(int tileType, out Vector3 emitSrgb)
    {
        switch (tileType)
        {
            case TileID.MushroomGrass:
            case TileID.MushroomPlants:
            case TileID.MushroomVines:
            case TileID.MushroomTrees:
                emitSrgb = new Vector3(0.00f, 0.35f, 0.70f); return true;
            case TileID.LavaMoss:
            case TileID.LavaMossBrick:
            case TileID.LavaMossBlock:
                emitSrgb = new Vector3(0.80f, 0.25f, 0.05f); return true;
            case TileID.KryptonMoss:
            case TileID.KryptonMossBrick:
            case TileID.KryptonMossBlock:
                emitSrgb = new Vector3(0.15f, 0.85f, 0.15f); return true;
            case TileID.XenonMoss:
            case TileID.XenonMossBrick:
            case TileID.XenonMossBlock:
                emitSrgb = new Vector3(0.10f, 0.65f, 0.85f); return true;
            case TileID.ArgonMoss:
            case TileID.ArgonMossBrick:
            case TileID.ArgonMossBlock:
                emitSrgb = new Vector3(0.85f, 0.15f, 0.65f); return true;
            case TileID.VioletMoss:
            case TileID.VioletMossBrick:
            case TileID.VioletMossBlock:
                emitSrgb = new Vector3(0.60f, 0.15f, 0.85f); return true;
            case TileID.Hellstone:
            case TileID.HellstoneBrick:
            case TileID.Meteorite:
                emitSrgb = new Vector3(0.55f, 0.25f, 0.10f); return true;
            case TileID.Demonite:
            case TileID.DemoniteBrick:
                emitSrgb = new Vector3(0.15f, 0.10f, 0.35f); return true;
            case TileID.Crimtane:
            case TileID.CrimtaneBrick:
                emitSrgb = new Vector3(0.40f, 0.05f, 0.05f); return true;
            case TileID.Chlorophyte:
                emitSrgb = new Vector3(0.15f, 0.45f, 0.10f); return true;
            case TileID.LunarOre:
            case TileID.LunarBrick:
                emitSrgb = new Vector3(0.20f, 0.60f, 0.50f); return true;
            case TileID.MartianConduitPlating:
                emitSrgb = new Vector3(0.10f, 0.60f, 0.80f); return true;
            case TileID.Torches:
            case TileID.Furnaces:
            case TileID.Hellforge:
            case TileID.Campfire:
                emitSrgb = new Vector3(0.95f, 0.65f, 0.25f); return true;
            default:
                emitSrgb = default; return false;
        }
    }

    private static bool IsUniformEmitterTile(int tileType)
    {
        // Gemspark blocks (262..268 are lit Amethyst..Amber; 255..261 are Off variants) + Crystals (129)
        return (tileType >= 262 && tileType <= 268)
            || tileType == TileID.Crystals
            || tileType == TileID.LivingFire
            || tileType == TileID.LivingCursedFire
            || tileType == TileID.LivingDemonFire
            || tileType == TileID.LivingFrostFire
            || tileType == TileID.LivingIchor
            || tileType == TileID.LivingUltrabrightFire;
    }

    private static bool ShouldSuppressBaseForGlowMask(int tileType)
    {
        // Base suppression is only safe for tiles whose base texture has no real emitter pixels
        // AND whose glowing overlay is guaranteed for 100% of styles. The old blanket
        // Main.tileFlame test silenced 25+ HangingLanterns (42) styles whose flameCount is 0 in
        // TileDrawing.GetTileFlameData, plus the glowing lantern glass / candle cores on
        // 33/34/93/100/... - those styles have no overlay at all, so the base must emit.
        return tileType is TileID.Torches
            or TileID.TeleportationPylon
            or TileID.RainbowMoss
            or TileID.RainbowMossBrick
            or TileID.RainbowMossBlock
            or TileID.FireflyinaBottle
            or TileID.LightningBuginaBottle
            or TileID.LavaflyinaBottle
            or TileID.BrazierSuspended
            or TileID.ShimmerflyinaBottle
            or TileID.GlassKiln;
    }

    /// <summary>
    /// Multi-style fixture/light sheets where different styles on the same texture have distinct
    /// emission hues. A single opponent-chroma vector would only match one style, so these are
    /// baked with an achromatic luminance+saturation prominence mask instead.
    /// </summary>
    private static bool IsMultiStyleHueSheet(int tileType)
    {
        // Numeric IDs keep this list independent of tML's TileID constant naming.
        switch (tileType)
        {
            case 33:  // Candles
            case 34:  // Chandeliers
            case 35:  // Jackolanterns
            case 42:  // HangingLanterns
            case 49:  // WaterCandle
            case 93:  // Lamps
            case 95:  // ChineseLanterns
            case 98:  // SkullLantern
            case 100: // Candelabras
            case 149: // HolidayLights
            case 171: // ChristmasTree
            case 173: // PlatinumCandelabra
            case 174: // PlatinumCandle
            case 215: // Campfire
            case 316: // Blue Jellyfish Bowl
            case 317: // Green Jellyfish Bowl
            case 318: // Pink Jellyfish Bowl
            case 372: // PeaceCandle
            case 405: // Fireplace
            case 429: // WireBulb
            case 548: // Potted Plants 2 (multi-colour pots)
            case 568: // Fairy Jar (blue)
            case 569: // Fairy Jar (green)
            case 570: // Fairy Jar (pink)
            case 572: // Potted Crystal Plants
            case 646: // Shadow Candle
                return true;
            default:
                return false;
        }
    }

    private static Vector3 LinearEmitToSrgbChroma(Vector3 emitLinear)
    {
        float r = MathF.Max(0f, emitLinear.X);
        float g = MathF.Max(0f, emitLinear.Y);
        float b = MathF.Max(0f, emitLinear.Z);
        float peak = MathF.Max(r, MathF.Max(g, b));
        if (peak <= 1e-5f) return Vector3.One;
        float invPeak = 1f / peak;
        return new Vector3(
            MathF.Sqrt(r * invPeak),
            MathF.Sqrt(g * invPeak),
            MathF.Sqrt(b * invPeak));
    }

    /// <summary>
    /// Exact v4 sub-tile emission extractor verified offline against Terraria XNBs:
    /// processes 18x18 tile frames (16x16 active sprite region per cell) using Opponent Chroma
    /// Alignment + Luminance Gating with frame-level uniform detection and 3% fail-safe.
    /// </summary>
    private static byte[] BakeMaskV4(Color[] pixels, int w, int h, Vector3 emit, bool multiStyleFixture,
        out bool allUniform)
    {
        byte[] mask = new byte[w * h];
        float er = emit.X, eg = emit.Y, eb = emit.Z;
        float eMax = MathF.Max(er, MathF.Max(eg, eb));
        float eMin = MathF.Min(er, MathF.Min(eg, eb));
        float eSat = eMax > 1e-4f ? (eMax - eMin) / eMax : 0f;
        bool isColored = eSat > 0.20f;

        float eMean = (er + eg + eb) * (1f / 3f);
        float der = er - eMean, deg = eg - eMean, deb = eb - eMean;
        float dENorm = MathF.Sqrt(der * der + deg * deg + deb * deb) + 1e-6f;

        // Standard Terraria tile sheets use 18px cell stride (16px sprite + 2px padding).
        // Small non-standard textures (< 18px) are treated as a single cell.
        int stride = (w >= 18 && h >= 18) ? 18 : Math.Max(1, Math.Min(16, Math.Min(w, h)));
        int cellSize = stride == 18 ? 16 : stride;

        // Establish a sheet-wide luminance reference so non-flame cells in a multi-tile sprite
        // (e.g., chandelier center hub, lamp stand, furnace chimney) never rescale dim brick/metal
        // pixels up to 1.0 in isolation.
        float sheetMaxVP95 = 0f;
        for (int fy = 0; fy < h; fy += stride)
        {
            int yEnd = Math.Min(h, fy + cellSize);
            for (int fx = 0; fx < w; fx += stride)
            {
                int xEnd = Math.Min(w, fx + cellSize);
                int c = 0;
                for (int y = fy; y < yEnd; y++)
                {
                    int row = y * w;
                    for (int x = fx; x < xEnd; x++)
                    {
                        Color px = pixels[row + x];
                        if (px.A <= 25) continue;
                        float invA = 1f / px.A;
                        float v = MathF.Min(1f, MathF.Max(px.R, MathF.Max(px.G, px.B)) * invA);
                        if (multiStyleFixture)
                        {
                            float mn = MathF.Min(1f, MathF.Min(px.R, MathF.Min(px.G, px.B)) * invA);
                            float s = v > 1e-4f ? (v - mn) / v : 0f;
                            v = MathF.Min(1f, v * (0.90f + 0.18f * s));
                        }
                        _scratchV[c++] = v;
                    }
                }
                if (c >= 8)
                {
                    float p95 = Percentile(_scratchV, c, 0.95f);
                    if (p95 > sheetMaxVP95) sheetMaxVP95 = p95;
                }
            }
        }
        float sheetVFloor = 0.70f * sheetMaxVP95;

        int nonUniformFrames = 0;
        int totalActive = 0;

        for (int fy = 0; fy < h; fy += stride)
        {
            int yEnd = Math.Min(h, fy + cellSize);
            for (int fx = 0; fx < w; fx += stride)
            {
                int xEnd = Math.Min(w, fx + cellSize);
                bool framePartial = BakeFrameCell(
                    pixels, mask, w, fx, fy, xEnd, yEnd,
                    isColored, multiStyleFixture, der, deg, deb, dENorm, sheetVFloor, ref totalActive);
                if (framePartial) nonUniformFrames++;
            }
        }

        // Only promote the whole texture to 1x1 white if every populated cell was truly uniform,
        // or if the entire texture had zero detected emitter pixels (sheet-level fail-safe).
        allUniform = (nonUniformFrames == 0) || (totalActive == 0);
        return mask;
    }

    private static bool BakeFrameCell(
        Color[] pixels, byte[] mask, int w,
        int x0, int y0, int xEnd, int yEnd,
        bool isColored, bool multiStyleFixture, float der, float deg, float deb, float dENorm,
        float sheetVFloor, ref int totalActive)
    {
        int count = 0;
        int matchedCount = 0;

        for (int y = y0; y < yEnd; y++)
        {
            int row = y * w;
            for (int x = x0; x < xEnd; x++)
            {
                Color c = pixels[row + x];
                if (c.A <= 25) continue; // a <= 0.10

                // Unpremultiply XNB premultiplied alpha
                float invA = 1f / c.A;
                float r = MathF.Min(1f, c.R * invA);
                float g = MathF.Min(1f, c.G * invA);
                float b = MathF.Min(1f, c.B * invA);

                float v = MathF.Max(r, MathF.Max(g, b));
                float mn = MathF.Min(r, MathF.Min(g, b));
                float s = v > 1e-4f ? (v - mn) / v : 0f;

                _scratchV[count] = multiStyleFixture
                    ? MathF.Min(1f, v * (0.90f + 0.18f * s))
                    : v;

                if (isColored)
                {
                    float mean = (r + g + b) * (1f / 3f);
                    float dcr = r - mean, dcg = g - mean, dcb = b - mean;
                    float dcNorm = MathF.Sqrt(dcr * dcr + dcg * dcg + dcb * dcb);
                    float cos = (dcr * der + dcg * deg + dcb * deb) / (dcNorm * dENorm + 1e-6f);
                    float ca = MathF.Max(0f, cos) * s;
                    _scratchCos[count] = cos;
                    _scratchCa[count] = ca;
                    if (ca > 0.16f) matchedCount++;
                }

                count++;
            }
        }

        if (count == 0) return false;

        bool forceUniform = false;
        bool uniformEligible = true;
        if (isColored)
        {
            float caP10 = Percentile(_scratchCa, count, 0.10f);
            float caP95 = Percentile(_scratchCa, count, 0.95f);
            float cosP10 = Percentile(_scratchCos, count, 0.10f);
            float vP25 = Percentile(_scratchV, count, 0.25f);
            float vP90 = Percentile(_scratchV, count, 0.90f);
            float vP95 = Percentile(_scratchV, count, 0.95f);
            float vRef = MathF.Max(vP95, sheetVFloor);
            float matchedFrac = (float)matchedCount / count;

            if ((caP10 >= 0.58f && vP25 >= 0.45f)
                || (caP10 >= 0.60f && cosP10 >= 0.95f && vP90 >= 0.90f))
            {
                forceUniform = true;
            }
            else
            {
                float caLo, caHi, vLo, vHi;
                if (matchedFrac >= 0.52f)
                {
                    caLo = MathF.Max(0.18f, 0.58f * caP95);
                    caHi = MathF.Max(caLo + 0.12f, 0.82f * caP95);
                    vLo = MathF.Max(0.24f, 0.45f * vRef);
                    vHi = MathF.Max(vLo + 0.14f, 0.72f * vRef);
                }
                else
                {
                    caLo = 0.16f;
                    caHi = MathF.Max(0.32f, 0.45f * caP95);
                    vLo = MathF.Max(0.22f, 0.40f * vRef);
                    vHi = MathF.Max(vLo + 0.14f, 0.65f * vRef);
                }

                float invCa = 1f / MathF.Max(1e-4f, caHi - caLo);
                float invV = 1f / MathF.Max(1e-4f, vHi - vLo);
                for (int i = 0; i < count; i++)
                {
                    float mc = Math.Clamp((_scratchCa[i] - caLo) * invCa, 0f, 1f);
                    float mv = Math.Clamp((_scratchV[i] - vLo) * invV, 0f, 1f);
                    _scratchMask[i] = mc * mv;
                }
            }
        }
        else
        {
            float vP25 = Percentile(_scratchV, count, 0.25f);
            float vP50 = Percentile(_scratchV, count, 0.50f);
            float vP90 = Percentile(_scratchV, count, 0.90f);
            float vP95 = Percentile(_scratchV, count, 0.95f);
            float vRef = MathF.Max(vP95, sheetVFloor);

            if (multiStyleFixture)
            {
                // Bright glass bulbs / candle flames sit at 0.90..1.0; dull wood, metal brackets,
                // brass chains (often < 40 px in the top cell of a 1x2 lantern), stands and caps
                // must never be promoted to uniform or bleed glow onto hanging chains.
                uniformEligible = count >= 48 && vP50 > 0.88f && (vP90 - vP25) < 0.18f;
                if (uniformEligible)
                {
                    forceUniform = true;
                }
                else
                {
                    float thrLo = MathF.Max(0.58f, 0.72f * vRef);
                    float thrHi = MathF.Max(thrLo + 0.12f, 0.92f * vRef);
                    float invThr = 1f / MathF.Max(1e-4f, thrHi - thrLo);
                    for (int i = 0; i < count; i++)
                        _scratchMask[i] = Math.Clamp((_scratchV[i] - thrLo) * invThr, 0f, 1f);
                }
            }
            else if (vP50 > 0.55f && (vP90 - vP25) < 0.25f)
            {
                forceUniform = true;
            }
            else
            {
                float thrLo = MathF.Max(0.38f, 0.52f * vRef);
                float thrHi = MathF.Max(thrLo + 0.12f, 0.80f * vRef);
                float invThr = 1f / MathF.Max(1e-4f, thrHi - thrLo);
                for (int i = 0; i < count; i++)
                    _scratchMask[i] = Math.Clamp((_scratchV[i] - thrLo) * invThr, 0f, 1f);
            }
        }

        if (!forceUniform)
        {
            int active = 0;
            float sum = 0f;
            for (int i = 0; i < count; i++)
            {
                float m = _scratchMask[i];
                sum += m;
                if (m > 0.25f) active++;
            }
            totalActive += active;
            float activeFrac = (float)active / count;
            float meanMask = sum / count;
            // Only promote genuinely uniform cells (> 82% active bright area).
            // Never flip < 3% cells to uniform here, because multi-tile hubs/stands
            // legitimately contain 0% emitter pixels and must stay dark (mask = 0).
            if (activeFrac > 0.82f && meanMask > 0.72f && uniformEligible)
                forceUniform = true;
        }
        else
        {
            totalActive += count;
        }

        int idx = 0;
        for (int y = y0; y < yEnd; y++)
        {
            int row = y * w;
            for (int x = x0; x < xEnd; x++)
            {
                if (pixels[row + x].A <= 25)
                {
                    mask[row + x] = 0;
                    continue;
                }
                float m = forceUniform ? 1f : _scratchMask[idx];
                mask[row + x] = (byte)Math.Clamp((int)MathF.Round(m * 255f), 0, 255);
                idx++;
            }
        }

        return !forceUniform;
    }

    private static float Percentile(float[] src, int count, float q)
    {
        if (count <= 0) return 0f;
        Array.Copy(src, _sortBuf, count);
        Array.Sort(_sortBuf, 0, count);
        float pos = q * (count - 1);
        int lo = (int)MathF.Floor(pos);
        int hi = Math.Min(count - 1, lo + 1);
        float frac = pos - lo;
        return _sortBuf[lo] + (_sortBuf[hi] - _sortBuf[lo]) * frac;
    }
}
