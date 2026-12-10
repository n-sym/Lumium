using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Graphics.Light;
using Terraria.ID;
using Terraria.ModLoader;

namespace RadianceCascadesTML;

/// <summary>
/// Terraria -> semantic PBR material mapping for EVERY vanilla + modded tile, wall and
/// liquid, built from the game's own static metadata tables (Main.tileSolid,
/// Main.tileBlockLight, Main.tileShine*, TileID.Sets.Platforms, WallID.Sets, ...).
///
/// This replaces the 22-entry sandbox table that used to live in GameWorld.cs. That
/// table was indexed by Terraria's TileID while its contents were the web demo's
/// sandbox blocks: tile 4 is a torch in Terraria but "timber" in the demo, tile 9 is
/// silver ore but "solar torch". Every material-dependent effect (absorption, emit,
/// specular) therefore landed on the wrong tiles - silver ore glowed like a torch
/// while real torches did not.
///
/// Requirement from the refactor plan: no Main.tile[,] scanning. The only per-cell
/// entry point is <see cref="IntrinsicEmission"/>, called once per captured draw with
/// the single (tx, ty) that draw belongs to, memoised per (tile, wall, liquid).
/// </summary>
internal static class PbrMaterialRegistry
{
    // ================================================================ materials
    /// <summary>Semantic material ids written into the G-buffer's green channel.</summary>
    /// <remarks>
    /// Ordered by family so the F1 material grid reads top-to-bottom as "what the world is made of":
    /// 00 air · 01-09 terrain · 10-16 vegetation · 17-20 minerals · 21-26 construction ·
    /// 27-28 light · 29-31 soft blocks · 32-35 liquids · 36-41 background walls · 42 fallback.
    /// Two anchors must not move: id 0 is the "unresolved" sentinel used all over the capture path,
    /// and the last entry is the out-of-range fallback. materials.json stores the *name* per entry,
    /// so renumbering preserves user edits.
    /// </remarks>
    internal enum MatId : byte
    {
        Air = 0,

        // ---- 01-09 terrain & soil --------------------------------------------------
        Dirt, Grass, Mud, Clay, Sand, Snow, Ash, Stone, Ice,

        // ---- 10-16 vegetation ------------------------------------------------------
        Wood, Tree, Leaves, TreeLeaves, Plant, Vine, Moss,

        // ---- 17-20 minerals --------------------------------------------------------
        Ore, Metal, Gem, Crystal,

        // ---- 21-26 construction & fixtures -----------------------------------------
        Brick, Glass, Platform, Furniture, Spike, Web,

        // ---- 27-28 light sources ---------------------------------------------------
        Torch, Lantern,

        // ---- 29-31 soft / translucent blocks ---------------------------------------
        Slime, Cloud, HoneyBlock,

        // ---- 32-35 liquids ---------------------------------------------------------
        Water, Lava, Honey, Shimmer,

        // ---- 36-41 background walls ------------------------------------------------
        WallStone, WallDirt, WallWood, WallGlow, WallMetal, WallGlass,

        // ---- 42 glowing translucent solids -----------------------------------------
        Gemspark,

        // ---- 43 fallback -----------------------------------------------------------
        Unknown,
    }

    private const int MatCount = 256;

    internal enum MatEditKind : byte
    {
        Wall,
        SolidTile,
        Liquid,
        NonSolidTile,
    }

    /// <summary>
    /// 3-bit structural geometry layers stored in TileG0.b bits [6:4].
    /// Orthogonal to CaptureLayer (vanilla draw pass) and MaterialLut (optical behavior).
    /// Must match GBLAYER_* constants in Shaders/GbufferContract.hlsli.
    /// </summary>
    internal enum SurfaceLayer : byte
    {
        Sky = 0,
        Wall = 1,
        NonSolid = 2,
        Solid = 3,
        Liquid = 4,
        TransSolid = 5,
        Actuated = 6,
        Reserved7 = 7,
    }

    /// <summary>Edge rim lighting style exported into MaterialLut Row 2 .g.</summary>
    internal enum RimStyle : byte
    {
        None = 0,
        SolidPbr = 1,
        Foliage = 2,
    }

    internal static bool IsTransSolidMaterial(byte matId)
    {
        if ((MatId)matId is MatId.Glass or MatId.Gemspark or MatId.Cloud or MatId.Ice or MatId.Slime or MatId.HoneyBlock)
            return true;
        return IsCustomMaterial(matId)
            && (_table[matId].Flags & (SemanticMat.FlagOccluder | SemanticMat.FlagWall | SemanticMat.FlagLiquid)) == 0;
    }

    internal static bool CastsPlaneShadow(int id, in SemanticMat m)
    {
        if ((m.Flags & SemanticMat.FlagWall) != 0 || m.Absorption <= 0.03f)
            return false;
        if ((m.Flags & (SemanticMat.FlagOccluder | SemanticMat.FlagLiquid)) != 0)
            return true;
        return m.Absorption >= 0.22f;
    }

    internal static RimStyle GetRimStyle(int id, in SemanticMat m)
    {
        if ((m.Flags & (SemanticMat.FlagWall | SemanticMat.FlagLiquid)) != 0)
            return RimStyle.None;
        if ((MatId)id is MatId.Tree or MatId.Leaves or MatId.TreeLeaves)
            return RimStyle.Foliage;
        if ((MatId)id is MatId.Air or MatId.Glass or MatId.Gemspark or MatId.Cloud
            or MatId.Plant or MatId.Vine or MatId.Platform or MatId.Furniture
            or MatId.Crystal or MatId.Web or MatId.Torch or MatId.Lantern)
            return RimStyle.None;
        if ((m.Flags & SemanticMat.FlagOccluder) != 0
            || (MatId)id is MatId.Ice or MatId.Slime or MatId.HoneyBlock or MatId.Moss
            || (id >= KnownMaterialCount && m.Absorption >= 0.50f))
            return RimStyle.SolidPbr;
        return RimStyle.None;
    }

    internal struct SemanticMat
    {
        public Vector3 Albedo;      // representative colour (acrylic tint / bounce hint)
        public float Roughness;     // 0 = mirror, 1 = lambertian (solid tile rim damping)
        public float Specular;      // 0..1 (legacy serialized field)
        public float Absorption;    // canonical optical depth sigma_t in 1/tile (Nepers per 16x16 world tile)
        public float EmitScale;     // multiplier for captured emission
        public float SkyOpenness;   // 0..1 skylight transmission for background walls
        public float AcrylicTint;   // 0..1 block-light chromatic tint filter strength
        public byte Flags;

        public const byte FlagOccluder = 1;   // blocks plane light (feeds the SDF)
        public const byte FlagEmitter = 2;    // may carry intrinsic emission
        public const byte FlagLiquid = 4;
        public const byte FlagWall = 8;       // background plane: never occludes
    }

    internal static MatEditKind GetEditKind(int id, in SemanticMat mat)
    {
        if ((mat.Flags & SemanticMat.FlagWall) != 0)
            return MatEditKind.Wall;
        if ((mat.Flags & SemanticMat.FlagLiquid) != 0)
            return MatEditKind.Liquid;
        return (MatId)id switch
        {
            MatId.Air or MatId.Tree or MatId.Leaves or MatId.TreeLeaves
                or MatId.Plant or MatId.Vine or MatId.Platform or MatId.Furniture
                or MatId.Web or MatId.Torch or MatId.Lantern
                => MatEditKind.NonSolidTile,
            _ => MatEditKind.SolidTile,
        };
    }

    private static readonly SemanticMat[] _defaults = new SemanticMat[MatCount];
    private static readonly SemanticMat[] _table = new SemanticMat[MatCount];

    private static byte[] _tileToMat = Array.Empty<byte>();
    private static byte[] _wallToMat = Array.Empty<byte>();
    private static bool[] _tileOverridden = Array.Empty<bool>();
    private static bool[] _wallOverridden = Array.Empty<bool>();
    private static readonly bool[] _customUsed = new bool[MatCount];
    private static readonly string[] _customLabels = new string[MatCount];
    private static readonly List<int> _activeMaterialIds = new(64);
    private static readonly Dictionary<string, byte> _tileOverrides = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, byte> _wallOverrides = new(StringComparer.Ordinal);
    private static bool _built;

    internal static bool Built => _built;
    internal static int TileCount => _tileToMat.Length;
    internal static int WallCount => _wallToMat.Length;
    internal static int KnownMaterialCount => (int)MatId.Unknown + 1;
    internal static int OverrideCount => _tileOverrides.Count + _wallOverrides.Count;
    internal static IReadOnlyList<int> ActiveMaterialIds
    {
        get
        {
            if (_activeMaterialIds.Count == 0) RebuildActiveMaterials();
            return _activeMaterialIds;
        }
    }

    internal static bool IsCustomMaterial(int id)
        => id >= KnownMaterialCount && id < MatCount && _customUsed[id];

    private static void RebuildActiveMaterials()
    {
        _activeMaterialIds.Clear();
        for (int i = 0; i < KnownMaterialCount; i++)
            _activeMaterialIds.Add(i);
        for (int i = KnownMaterialCount; i < MatCount; i++)
        {
            if (_customUsed[i]) _activeMaterialIds.Add(i);
        }
    }

    // ================================================================ build
    internal static void Build()
    {
        Array.Clear(_customUsed);
        Array.Clear(_customLabels);
        DefineTable();

        int tiles = Math.Max(TileLoader.TileCount, TileID.Count) + 16;
        _tileToMat = new byte[tiles];
        _tileOverridden = new bool[tiles];
        for (int t = 0; t < tiles; t++) _tileToMat[t] = ClassifyTile(t);

        int walls = Math.Max(WallLoader.WallCount, WallID.Count) + 16;
        _wallToMat = new byte[walls];
        _wallOverridden = new bool[walls];
        for (int w = 0; w < walls; w++) _wallToMat[w] = ClassifyWall(w);

        ApplyOverridesToTables();
        RebuildActiveMaterials();
        _emitCache.Clear();
        _built = true;

        int emitted = 0;
        for (int i = 0; i < tiles; i++) if (_table[_tileToMat[i]].Flags != 0) emitted++;
        Logx.Info($"[rc] pbr: {tiles} tiles / {walls} walls -> {CountMaterials()} semantic materials " +
                  $"({emitted} tiles flagged)");

        // One-line histogram of the tile classification: makes a regression (a whole family
        // falling back to Stone) visible in the log without opening the F6 panel.
        var hist = new int[MatCount];
        for (int i = 0; i < tiles; i++) hist[_tileToMat[i]]++;
        var sb = new StringBuilder();
        for (int i = 1; i < (int)MatId.Unknown; i++)
        {
            if (hist[i] == 0) continue;
            if (sb.Length > 0) sb.Append("  ");
            sb.Append((MatId)i).Append('=').Append(hist[i]);
        }
        Logx.Info("[rc] pbr tile histogram: " + sb);
    }

    internal static void EnsureBuilt() { if (!_built) Build(); }

    private static int CountMaterials()
    {
        // Every enum slot is defined by DefineTable(), including the ones whose optical depth is
        // legitimately zero (Glass/Cloud follow vanilla and do not absorb). Counting only
        // non-zero sigma used to under-report those as "missing".
        int n = KnownMaterialCount;
        for (int i = KnownMaterialCount; i < MatCount; i++)
            if (_table[i].Absorption > 0f || _table[i].Flags != 0 || _table[i].Roughness > 0f) n++;
        return n;
    }

    private static void Set(MatId id, float r, float g, float b, float rough, float spec,
        float absorb, float emit, byte flags, float skyOpen = 0f, float acrylicTint = 0.18f)
    {
        var m = new SemanticMat
        {
            Albedo = new Vector3(r, g, b),
            Roughness = rough,
            Specular = spec,
            Absorption = absorb,
            EmitScale = emit,
            SkyOpenness = skyOpen,
            AcrylicTint = acrylicTint,
            Flags = flags,
        };
        _defaults[(int)id] = m;
        _table[(int)id] = m;
    }

    private static void DefineTable()
    {
        const byte OCC = SemanticMat.FlagOccluder;
        const byte EMI = SemanticMat.FlagEmitter;
        const byte LIQ = SemanticMat.FlagLiquid | SemanticMat.FlagOccluder | SemanticMat.FlagEmitter;
        const byte WAL = SemanticMat.FlagWall;

        // Canonical optical depth sigma_t in [1/tile] (Nepers per 16x16 world tile at uAbsorptionScale = 1.0):
        //   - Ballistic 1-tile transmittance: T_direct = exp(-sigma_t)
        //   - Diffusive 1-tile transmittance: T_diff   = exp(-0.5 * sigma_t) (~55-58% for solid blocks, matching Terraria)
        //            r     g     b    rough spec  abs   emit  flags  sky   tint
        Set(MatId.Air, 0.00f, 0.00f, 0.00f, 0.70f, 0.00f, 0.00f, 1.0f, 0,    1.00f, 0.00f);

        // ---- 01-09 terrain & soil --------------------------------------------------
        Set(MatId.Dirt,  0.44f, 0.30f, 0.20f, 0.85f, 0.08f, 1.15f, 1.0f, OCC, 0.00f, 0.20f);
        Set(MatId.Grass, 0.22f, 0.56f, 0.26f, 0.80f, 0.10f, 1.15f, 1.0f, OCC, 0.00f, 0.20f);
        Set(MatId.Mud,   0.30f, 0.24f, 0.18f, 0.86f, 0.08f, 1.15f, 1.0f, OCC, 0.00f, 0.20f);
        Set(MatId.Clay,  0.62f, 0.35f, 0.28f, 0.84f, 0.09f, 1.15f, 1.0f, OCC, 0.00f, 0.20f);
        Set(MatId.Sand,  0.86f, 0.74f, 0.46f, 0.88f, 0.06f, 1.15f, 1.0f, OCC, 0.00f, 0.20f);
        Set(MatId.Snow,  0.86f, 0.90f, 0.95f, 0.72f, 0.14f, 1.10f, 1.0f, OCC, 0.00f, 0.18f);
        Set(MatId.Ash,   0.30f, 0.28f, 0.26f, 0.86f, 0.06f, 0.95f, 1.0f, OCC, 0.00f, 0.17f);
        Set(MatId.Stone, 0.40f, 0.42f, 0.46f, 0.65f, 0.20f, 1.20f, 1.0f, OCC, 0.00f, 0.22f);
        Set(MatId.Ice,   0.66f, 0.86f, 0.98f, 0.15f, 0.75f, 0.22f, 1.0f, 0,   0.00f, 0.35f);

        // ---- 10-16 vegetation ------------------------------------------------------
        Set(MatId.Wood,       0.55f, 0.36f, 0.21f, 0.70f, 0.14f, 1.10f, 1.0f, OCC, 0.00f, 0.20f);
        Set(MatId.Tree,       0.42f, 0.29f, 0.17f, 0.72f, 0.10f, 0.30f, 1.0f, 0,   0.00f, 0.12f); // tree trunks
        Set(MatId.Leaves,     0.16f, 0.48f, 0.24f, 0.55f, 0.10f, 0.35f, 1.0f, 0,   0.00f, 0.22f); // light passes
        Set(MatId.TreeLeaves, 0.16f, 0.48f, 0.24f, 0.55f, 0.10f, 0.06f, 1.0f, 0,   0.00f, 0.20f); // tree canopies / branches
        Set(MatId.Plant,      0.28f, 0.60f, 0.30f, 0.60f, 0.10f, 0.04f, 1.0f, 0,   0.00f, 0.10f); // grass blades / flowers
        Set(MatId.Vine,       0.20f, 0.52f, 0.26f, 0.55f, 0.10f, 0.18f, 1.0f, 0,   0.00f, 0.14f);
        // Moss overlays a solid stone/brick tile in vanilla (tileSolid[179..] = true), so it must
        // stay opaque: at 0.06 a mossy brick was 20x more transparent than the stone it replaces.
        Set(MatId.Moss,       0.24f, 0.52f, 0.28f, 0.62f, 0.12f, 1.05f, 1.0f, 0,   0.00f, 0.20f);

        // ---- 17-20 minerals --------------------------------------------------------
        Set(MatId.Ore,     0.55f, 0.50f, 0.42f, 0.22f, 0.80f, 1.20f, 1.0f, OCC, 0.00f, 0.22f);
        Set(MatId.Metal,   0.62f, 0.64f, 0.70f, 0.20f, 0.85f, 1.20f, 1.0f, OCC, 0.00f, 0.22f);
        Set(MatId.Gem,     0.60f, 0.55f, 0.85f, 0.18f, 0.90f, 1.10f, 1.0f, OCC, 0.00f, 0.38f);
        Set(MatId.Crystal, 0.70f, 0.85f, 0.98f, 0.10f, 0.95f, 0.24f, 0.8f, EMI, 0.00f, 0.55f);

        // ---- 21-26 construction & fixtures -----------------------------------------
        Set(MatId.Brick,     0.52f, 0.38f, 0.34f, 0.68f, 0.18f, 1.20f, 1.0f, OCC, 0.00f, 0.22f);
        // Vanilla glass does NOT block light (Main.tileBlockLight[Glass] is false and
        // TileLightScanner.LightIsBlocked only consults that table). 0.02 is the shader's
        // SIGMA_MIN_TILE "non-zero extinction floor": a ~2% haze per tile that stays below
        // SIGMA_AIR_OCC_THRESHOLD (0.03), so it never seeds the SDF and never casts a shadow.
        Set(MatId.Glass,     0.75f, 0.90f, 0.98f, 0.15f, 0.75f, 0.02f, 1.0f, 0,   0.00f, 0.55f);
        Set(MatId.Platform,  0.64f, 0.44f, 0.25f, 0.65f, 0.12f, 0.25f, 1.0f, 0,   0.00f, 0.12f); // soft half shadow
        Set(MatId.Furniture, 0.58f, 0.40f, 0.24f, 0.68f, 0.12f, 0.20f, 1.0f, 0,   0.00f, 0.15f);
        Set(MatId.Spike,     0.55f, 0.55f, 0.58f, 0.30f, 0.70f, 0.95f, 1.0f, OCC, 0.00f, 0.18f);
        Set(MatId.Web,       0.80f, 0.80f, 0.80f, 0.70f, 0.10f, 0.12f, 1.0f, 0,   0.00f, 0.06f);

        // ---- 27-28 light sources ---------------------------------------------------
        Set(MatId.Torch,   1.00f, 0.82f, 0.38f, 0.15f, 0.30f, 0.10f, 1.0f, EMI, 0.00f, 0.08f);
        Set(MatId.Lantern, 1.00f, 0.88f, 0.55f, 0.18f, 0.35f, 0.10f, 1.0f, EMI, 0.00f, 0.08f);

        // ---- 29-31 soft / translucent blocks ---------------------------------------
        Set(MatId.Slime,      0.45f, 0.85f, 0.55f, 0.25f, 0.55f, 0.30f, 1.0f, 0, 0.00f, 0.38f);
        // Cloud blocks are solid but vanilla lets light through them (tileBlockLight[189] = false),
        // so they only get the same 0.02 floor: below the occlusion threshold, no shadow, no
        // room darkening from a cloud roof (0.10/tile used to do exactly that).
        Set(MatId.Cloud,      0.92f, 0.94f, 0.98f, 0.70f, 0.05f, 0.02f, 1.0f, 0, 0.00f, 0.08f);
        Set(MatId.HoneyBlock, 0.95f, 0.72f, 0.20f, 0.20f, 0.60f, 0.40f, 1.0f, 0, 0.00f, 0.38f);

        // ---- 32-35 liquids ---------------------------------------------------------
        Set(MatId.Water,   0.14f, 0.52f, 0.88f, 0.08f, 0.85f, 0.055f, 0.15f, LIQ, 0.00f, 0.55f); // ~0.946/tile green decay: preserves blue in RC/BlockLight
        Set(MatId.Lava,    0.98f, 0.36f, 0.06f, 0.35f, 0.25f, 0.60f, 1.00f, LIQ, 0.00f, 0.20f);
        Set(MatId.Honey,   0.92f, 0.66f, 0.16f, 0.15f, 0.60f, 0.45f, 0.25f, LIQ, 0.00f, 0.45f);
        Set(MatId.Shimmer, 0.72f, 0.52f, 0.98f, 0.05f, 0.95f, 0.15f, 1.00f, LIQ, 0.00f, 0.55f);

        // ---- 36-41 background walls ------------------------------------------------
        Set(MatId.WallStone, 0.34f, 0.34f, 0.38f, 0.80f, 0.12f, 0f, 1.0f, WAL,       0.00f, 0.00f);
        Set(MatId.WallDirt,  0.36f, 0.26f, 0.18f, 0.88f, 0.06f, 0f, 1.0f, WAL,       0.00f, 0.00f);
        Set(MatId.WallWood,  0.46f, 0.31f, 0.19f, 0.78f, 0.10f, 0f, 1.0f, WAL,       0.00f, 0.00f);
        Set(MatId.WallGlow,  0.72f, 0.60f, 0.95f, 0.35f, 0.40f, 0f, 1.0f, WAL | EMI, 0.00f, 0.00f);
        Set(MatId.WallMetal, 0.52f, 0.54f, 0.60f, 0.40f, 0.55f, 0f, 1.0f, WAL,       0.00f, 0.00f);
        Set(MatId.WallGlass, 0.85f, 0.95f, 1.00f, 0.12f, 0.85f, 0f, 1.0f, WAL,       0.88f, 0.00f);

        // ---- 42 glowing translucent solids -----------------------------------------
        Set(MatId.Gemspark, 0.85f, 0.90f, 0.98f, 0.12f, 0.85f, 0.02f, 1.0f, EMI, 0.00f, 0.55f);

        // ---- 43 fallback -----------------------------------------------------------
        Set(MatId.Unknown, 0.50f, 0.50f, 0.50f, 0.70f, 0.10f, 1.00f, 1.0f, OCC, 0.00f, 0.18f);

        // Load custom user config if present, or create default config file
        if (!LoadConfig())
        {
            SaveConfig();
        }
    }

    private static bool In<T>(T[] arr, int i) where T : notnull
        => arr != null && (uint)i < (uint)arr.Length;

    /// <summary>
    /// Every vanilla tile family whose material matters is already published by the game as a
    /// static table (<see cref="TileID.Sets"/> and <c>Main.tileBrick / tileCut / tileDungeon</c>).
    /// Those tables are exact, so they are consulted first and the solid/blockLight/shine
    /// heuristic only decides what is left over.
    ///
    /// Order is load-bearing: leaves, ice, moss, ores, beams and boulders are all *solid*, and
    /// most of them block light (tileBlockLight[192] = true for LeafBlock, tileShine2[161] = true
    /// for IceBlock), so the old "solid &amp;&amp; !blockLight" prompt further down could never
    /// reach them. Reading the sets first is what stops them falling into Stone/Glass/Gem.
    /// </summary>
    private static readonly Dictionary<int, byte> ExplicitTileMaterials = BuildIdMap(
    [
        (MatId.Dirt, [TileID.Dirt, TileID.DirtiestBlock]),
        (MatId.Grass, [
            TileID.Grass, TileID.CorruptGrass, TileID.CrimsonGrass, TileID.HallowedGrass,
            TileID.JungleGrass, TileID.MushroomGrass, TileID.GolfGrass, TileID.GolfGrassHallowed,
            TileID.CorruptJungleGrass, TileID.CrimsonJungleGrass, TileID.AshGrass,
        ]),
        (MatId.Mud, [TileID.Mud]),
        (MatId.Clay, [TileID.ClayBlock]),
        (MatId.Sand, [
            TileID.Sand, TileID.Ebonsand, TileID.Crimsand, TileID.Pearlsand,
            TileID.Silt, TileID.SandFallBlock,
        ]),
        (MatId.Snow, [TileID.SnowBlock, TileID.Slush]),
        (MatId.Wood, [
            TileID.WoodBlock, TileID.BorealWood, TileID.PalmWood, TileID.RichMahogany,
            TileID.Ebonwood, TileID.Shadewood, TileID.Pearlwood, TileID.LivingWood,
            TileID.SpookyWood, TileID.DynastyWood, TileID.LivingMahogany,
            TileID.BambooBlock, TileID.LargeBambooBlock, TileID.AshWood,
            TileID.PineTree, TileID.FallenLog, TileID.ChristmasTree,
        ]),
        (MatId.Ash, [TileID.Ash]),
        (MatId.Cloud, [TileID.Cloud, TileID.RainCloud, TileID.SnowCloud, TileID.SnowFallBlock]),
        (MatId.Slime, [TileID.SlimeBlock, TileID.FrozenSlimeBlock, TileID.PinkSlimeBlock]),
        (MatId.HoneyBlock, [TileID.HoneyBlock, TileID.CrispyHoneyBlock]),
        (MatId.Spike, [TileID.Spikes, TileID.WoodenSpikes]),
        (MatId.Web, [TileID.Cobweb]),
        (MatId.Platform, [TileID.PlanterBox]), // vanilla PlanterBox does not block light
        (MatId.Tree, [
            TileID.Trees, TileID.PalmTree, TileID.MushroomTrees,
            TileID.VanityTreeSakura, TileID.VanityTreeYellowWillow, TileID.TreeAsh,
            TileID.TreeTopaz, TileID.TreeAmethyst, TileID.TreeSapphire,
            TileID.TreeEmerald, TileID.TreeRuby, TileID.TreeDiamond, TileID.TreeAmber,
        ]),
        (MatId.Crystal, [
            TileID.Crystals, TileID.Heart, TileID.LifeFruit,
            TileID.ExposedGems, TileID.TeleportationPylon, TileID.CrystalBlock,
        ]),
        (MatId.Lantern, [
            TileID.Chandeliers, TileID.HangingLanterns, TileID.Lamps,
            TileID.ChineseLanterns, TileID.Candelabras, TileID.Candles,
            TileID.PeaceCandle, TileID.ShadowCandle,
            TileID.FireflyinaBottle, TileID.LightningBuginaBottle,
            TileID.LavaflyinaBottle, TileID.SoulBottles, TileID.ShimmerflyinaBottle,
            TileID.Jackolanterns, TileID.WaterCandle, TileID.BrazierSuspended,
        ]),
        (MatId.Metal, [
            TileID.MetalBars, TileID.GrateClosed,
            TileID.GoldBrick, TileID.SilverBrick, TileID.CopperBrick,
            TileID.TinBrick, TileID.TungstenBrick, TileID.PlatinumBrick,
            TileID.IronBrick, TileID.LeadBrick, TileID.CobaltBrick, TileID.MythrilBrick,
            TileID.CopperPlating, TileID.TinPlating,
            TileID.ChlorophyteBrick, TileID.CrimtaneBrick,
            TileID.ShroomitePlating, TileID.MartianConduitPlating,
            TileID.MeteoriteBrick, TileID.LunarBrick,
        ]),
        (MatId.Glass, [
            TileID.Glass, TileID.Grate, TileID.EchoBlock, TileID.Bubble,
            TileID.Confetti, TileID.ConfettiBlack,
            TileID.SillyBalloonPink, TileID.SillyBalloonPurple, TileID.SillyBalloonGreen,
            TileID.GolfHole, TileID.GoldStarryGlassBlock, TileID.BlueStarryGlassBlock,
        ]),
    ]);

    private static readonly Dictionary<int, byte> ExplicitWallMaterials = BuildIdMap(
    [
        (MatId.WallWood, [
            WallID.Wood, WallID.Ebonwood, WallID.Pearlwood,
            WallID.LivingWood, WallID.BorealWood, WallID.PalmWood,
            WallID.Shadewood, WallID.AshWood, WallID.SpookyWood,
            WallID.Planked, WallID.RichMaogany,
            WallID.WhiteDynasty, WallID.BlueDynasty, WallID.LivingWoodUnsafe,
            WallID.BambooBlockWall, WallID.LargeBambooBlockWall,
        ]),
        (MatId.WallMetal, [
            WallID.CopperBrick, WallID.SilverBrick, WallID.GoldBrick, WallID.TinBrick,
            WallID.LeadBrick, WallID.TungstenBrick, WallID.PlatinumBrick, WallID.IronBrick,
        ]),
    ]);

    private static Dictionary<int, byte> BuildIdMap((MatId Mat, int[] Ids)[] groups)
    {
        var map = new Dictionary<int, byte>();
        foreach (var (mat, ids) in groups)
            foreach (int id in ids)
                map[id] = (byte)mat;
        return map;
    }

    private static byte ClassifyTile(int t)
    {
        if (t < 0) return (byte)MatId.Air;

        bool solid = In(Main.tileSolid, t) && Main.tileSolid[t];
        bool lighted = In(Main.tileLighted, t) && Main.tileLighted[t];

        // ============================================================ vanilla sets
        if (In(TileID.Sets.Leaves, t) && TileID.Sets.Leaves[t]) return (byte)MatId.Leaves;   // 192, 384
        if (In(TileID.Sets.IsVine, t) && TileID.Sets.IsVine[t]) return (byte)MatId.Vine;     // 52,62,115,205,382,528,636,638
        if (In(TileID.Sets.IsATreeTrunk, t) && TileID.Sets.IsATreeTrunk[t]) return (byte)MatId.Tree;
        if (In(TileID.Sets.Platforms, t) && TileID.Sets.Platforms[t]) return (byte)MatId.Platform;
        if (In(TileID.Sets.IsBeam, t) && TileID.Sets.IsBeam[t]) return (byte)MatId.Furniture; // beams/columns are NOT solid and do NOT block light
        if (In(TileID.Sets.Boulders, t) && TileID.Sets.Boulders[t]) return (byte)MatId.Stone;

        // Ores before the shine rules: vanilla sets tileShine2 on every ore, so "shine2 -> Gem"
        // used to swallow the whole family and MatId.Ore ended up on a brick instead.
        if (In(TileID.Sets.Ore, t) && TileID.Sets.Ore[t]) return (byte)MatId.Ore;
        if (t is TileID.FossilOre or TileID.LunarOre) return (byte)MatId.Ore;

        if (In(TileID.Sets.Conversion.Ice, t) && TileID.Sets.Conversion.Ice[t]) return (byte)MatId.Ice;
        if (t is TileID.BreakableIce or TileID.MagicalIceBlock) return (byte)MatId.Ice;

        // Moss tiles are solid stone/brick with a moss veneer, so they are opaque. MossBrick is a
        // separate set because the hard-coded 512..628 ranges also caught the Ladybug Cage (538).
        if (In(TileID.Sets.Conversion.Moss, t) && TileID.Sets.Conversion.Moss[t]) return (byte)MatId.Moss;
        if (In(TileID.Sets.Conversion.MossBrick, t) && TileID.Sets.Conversion.MossBrick[t]) return (byte)MatId.Moss;
        if (t is TileID.LavaMossBlock or TileID.ArgonMossBlock or TileID.KryptonMossBlock
            or TileID.XenonMossBlock or TileID.VioletMossBlock or TileID.RainbowMossBlock)
            return (byte)MatId.Moss;

        if (In(TileID.Sets.Conversion.Stone, t) && TileID.Sets.Conversion.Stone[t]) return (byte)MatId.Stone;
        if (t is TileID.InactiveStoneBlock) return (byte)MatId.Stone;
        if (In(TileID.Sets.Conversion.HardenedSand, t) && TileID.Sets.Conversion.HardenedSand[t]) return (byte)MatId.Sand;
        if (In(TileID.Sets.Conversion.Sandstone, t) && TileID.Sets.Conversion.Sandstone[t]) return (byte)MatId.Sand;

        // ============================================================ explicit families
        if (ExplicitTileMaterials.TryGetValue(t, out byte explicitMat))
            return explicitMat;
        if (t is >= 262 and <= 268) // Lit Gemspark blocks (self-emitting, non-light-blocking)
            return (byte)MatId.Gemspark;
        if (t is >= 255 and <= 261) // Off Gemspark blocks
            return (byte)MatId.Glass;

        // ============================================================ fallbacks
        if (!solid)
        {
            if (lighted) return (byte)MatId.Torch;
            if (IsCutPlant(t)) return (byte)MatId.Plant;
            // Decorative foliage that is not "cuttable" (planted flowers, saplings, bamboo)
            // still belongs to the plant family, not to furniture (0.20 vs 0.04 sigma).
            if (IsPlacedFoliage(t)) return (byte)MatId.Plant;
            if (In(Main.tileFrameImportant, t) && Main.tileFrameImportant[t]) return (byte)MatId.Furniture;
            return (byte)MatId.Plant;
        }

        // Main.tileBrick is "solid block that frames like masonry" - stone/grass/sand/wood have
        // already returned above, so what is left here really is bricks and structural blocks.
        if (In(Main.tileBrick, t) && Main.tileBrick[t]) return (byte)MatId.Brick;
        if (In(Main.tileDungeon, t) && Main.tileDungeon[t]) return (byte)MatId.Brick;

        bool shine2 = In(Main.tileShine2, t) && Main.tileShine2[t];
        int shine = In(Main.tileShine, t) ? Main.tileShine[t] : 0;
        if (shine2) return (byte)MatId.Gem;
        if (shine > 0) return (byte)MatId.Ore;
        // Solid emitters keep a solid optical depth: 0.10 is the value for a thin torch sprite,
        // not for a full 16x16 block (Hellstone/Meteorite/blocks are caught by the sets above).
        return (byte)MatId.Stone;
    }

    /// <summary>Main.tileCut marks every "can be cut by a weapon" tile: grass, flowers, herbs,
    /// vines, thorns, lily pads... A few of them are containers/explosives, not foliage.</summary>
    private static bool IsCutPlant(int t)
    {
        if (!In(Main.tileCut, t) || !Main.tileCut[t]) return false;
        return t is not (TileID.Pots or TileID.BeeHive or TileID.Pigronata
            or TileID.TNTBarrel or TileID.Larva);
    }

    /// <summary>Placed foliage that is bought/planted rather than cut: flowers, saplings, bamboo.
    /// They are frame-important decorations, but their material family is still Plant.</summary>
    private static bool IsPlacedFoliage(int t) => t is TileID.DyePlants or TileID.OasisPlants
        or TileID.Bamboo or TileID.GemSaplings
        or TileID.VanityTreeSakuraSaplings or TileID.VanityTreeWillowSaplings
        or TileID.AbigailsFlower;

    internal static bool IsWallLit(int w)
    {
        return (w >= 153 && w <= 156) // Amber, Amethyst, Diamond, Emerald Gemspark (157..163 are Off)
            || (w >= 164 && w <= 166) // Ruby, Sapphire, Topaz Gemspark
            || (w >= 341 && w <= 346) // Moss brick walls (Lava, Argon, Krypton, Xenon, Violet, Rainbow)
            || w is WallID.Lavafall    // 137
            or WallID.DemoniteBrick    // 33
            or WallID.RainbowBrick     // 44
            or WallID.CrimtaneBrick    // 174
            or WallID.ShroomitePlating // 175
            or WallID.MartianConduit   // 176
            or WallID.MeteoriteBrick   // 182
            || (w >= WallID.Count);    // Modded walls
    }

    internal static bool IsStainedGlassWall(int w) => w is
        WallID.PurpleStainedGlass or WallID.YellowStainedGlass or WallID.BlueStainedGlass
        or WallID.GreenStainedGlass or WallID.RedStainedGlass or WallID.RainbowStainedGlass
        or WallID.OrangeStainedGlass;

    private static byte ClassifyWall(int w)
    {
        if (w <= 0) return (byte)MatId.Air;
        // Main.wallLight is vanilla's "wall transmits light" table (fences, cloud, snowfall,
        // confetti, echo, and modded walls). It is NOT the emitter table, so classify it before
        // IsWallLit: that fallback treats every modded wall as a glowing wall and would
        // otherwise swallow modded wallLight walls and keep daylight out of them.
        if ((In(Main.wallLight, w) && Main.wallLight[w]) || w is WallID.Cloud or WallID.SnowFall)
            return (byte)MatId.WallGlass;
        // gemspark / glowing walls emit; they sit in a well known id band
        if (IsWallLit(w)) return (byte)MatId.WallGlow;
        // Glass and transparent walls
        if (w == WallID.Glass || (In(WallID.Sets.Transparent, w) && WallID.Sets.Transparent[w])
            || IsStainedGlassWall(w)
            || w is WallID.GoldStarryGlassWall or WallID.BlueStarryGlassWall)
            return (byte)MatId.WallGlass;
        if (In(WallID.Sets.Conversion.Dirt, w) && WallID.Sets.Conversion.Dirt[w]) return (byte)MatId.WallDirt;
        if (ExplicitWallMaterials.TryGetValue(w, out byte explicitWall))
            return explicitWall;
        return (byte)MatId.WallStone;
    }

    // ================================================================ queries
    internal static int TileMaterial(int type)
    {
        EnsureBuilt();
        return (uint)type < (uint)_tileToMat.Length ? _tileToMat[type] : 0;
    }

    internal static int WallMaterial(int type)
    {
        EnsureBuilt();
        return (uint)type < (uint)_wallToMat.Length ? _wallToMat[type] : 0;
    }

    internal static int LiquidMaterial(int kind) => kind switch
    {
        1 => (int)MatId.Lava,
        2 => (int)MatId.Honey,
        3 => (int)MatId.Shimmer,
        _ => (int)MatId.Water,
    };

    internal static ref readonly SemanticMat Material(int id)
        => ref _table[(uint)id < (uint)MatCount ? id : (int)MatId.Unknown];

    // ================================================================ emission
    private static TileLightScanner _scanner;

    /// <summary>
    /// Collision-free cache key for <see cref="IntrinsicEmission"/>. The old packed long
    /// overflowed once paint/frame bits were folded in: two different painted tiles could map to
    /// the same key and inherit the other's colour (which is how paint silently dropped light).
    /// </summary>
    private readonly record struct EmitCacheKey(
        int TileType, int WallType, sbyte LiquidKind,
        short FrameX, short FrameY, byte TileColor, byte Flags);

    private static readonly Dictionary<EmitCacheKey, Vector3> _emitCache = new(2048);

    /// <summary>
    /// One-frame memo for <see cref="HasTimeVaryingEmission"/> cells.
    ///
    /// Those cells must be re-sampled every frame (mouseTextColor / flame animation), but vanilla's
    /// scanner also rolls <c>Main.rand</c> on every call, so two calls in the SAME frame return
    /// slightly different colours. Two independent consumers sample every visible cell each frame:
    /// the G-buffer capture (per-pixel <c>g0.a = EmissionStrength(scan)</c>) and
    /// <c>DynamicLightCapture.RebuildStatic</c> (the <c>st.a = 1 / EmissionStrength(scan)</c>
    /// strength normalizer). Their quotient <c>subMask = g0.a * |st.a|</c> is the emitter's sub-tile
    /// coverage, so unsynchronised samples make it beat at the world-RT cadence - the periodic
    /// candle/torch/lantern flicker. Memoising per (cell, tile identity) for one game tick makes
    /// both consumers observe the SAME sample, while the animation still advances every tick.
    /// </summary>
    private static readonly Dictionary<(int TX, int TY, EmitCacheKey Key), Vector3> _emitFrameCache = new(512);
    private static uint _emitFrameStamp;

    /// <summary>
    /// Emitters whose light colour / intensity changes with time (rainbow, disco, day/night,
    /// flame animation, mouseTextColor, demonTorch, timeForVisualEffects / hslToRgb): their
    /// scanner output must never be frozen in <see cref="_emitCache"/>, otherwise the colour is
    /// captured at the first frame and stays stale forever.
    /// IDs: 4 Torches, 33 Candles, 34 Chandeliers, 42 HangingLanterns, 44 PinkDungeonBrick,
    /// 61, 70/71/72 mushroom grass/plants/trees, 83/84 glow emitters, 93 Lamps, 100 Candelabras,
    /// 125/126 DiscoBall, 160 RainbowBrick, 173/174 Platinum candelabra/candle, 184 LongMoss,
    /// 190 MushroomBlock, 209, 215 Campfire, 316..318 Jellyfish bowls, 341, 350, 356 Sundial,
    /// 405 Fireplace, 429 WireBulb, 519 Cattail, 528 MushroomVines, 592 BrazierSuspended,
    /// 620 PottedCrystalPlants, 627/628/692 Rainbow moss, 659/667 Shimmer, 663 Moondial.
    /// Walls: 44 RainbowBrick, 137 Lavafall, 346.
    /// </summary>
    private static bool HasTimeVaryingEmission(int tileType, int wallType)
    {
        if (wallType == (int)WallID.RainbowBrick || wallType == (int)WallID.Lavafall || wallType == 346)
            return true;
        return tileType switch
        {
            4 or 33 or 34 or 42 or 44 or 61 or 70 or 71 or 72 or 83 or 84
                or 93 or 100 or 125 or 126 or 160 or 173 or 174 or 184 or 190
                or 209 or 215 or 316 or 317 or 318 or 341 or 350 or 356 or 405 or 429
                or 519 or 528 or 592 or 620 or 627 or 628 or 659 or 663 or 667 or 692 => true,
            _ => false,
        };
    }

    /// <summary>
    /// Intrinsic (self) emission of the cell at (tx, ty), with vanilla's sun/sky term
    /// and the underworld glow EXCLUDED.
    ///
    /// TileLightScanner.GetTileLight is the only public entry and it adds both:
    /// ApplySurfaceLight when y &lt;= Main.worldSurface and ApplyHellLight when
    /// y &gt; Main.UnderworldLayer (TileLightScanner.cs:90-112). Pushing worldSurface
    /// to -1 and UnderworldLayer to +inf for the duration of the call routes it to the
    /// intrinsic ApplyWallLight / ApplyTileLight / ApplyLiquidLight branches, which is
    /// where all of vanilla's (and every mod's) emitter logic lives.
    ///
    /// Memoised per (tile, wall, liquid, frame): the scanner is deterministic apart from a
    /// position-seeded FastRandom jitter and the global mouseTextColor oscillation, so static
    /// emitters are cached forever while time-varying ones are memoised for a single game tick
    /// (see <see cref="_emitFrameCache"/>), which is still far cheaper than a scan per draw.
    /// </summary>
    internal static Vector3 IntrinsicEmission(int tx, int ty, Tile tile)
    {
        int tileType = tile.HasTile ? tile.TileType : -1;
        int wallType = tile.WallType;
        int liquidKind = tile.LiquidAmount > 0 ? tile.LiquidType : -1;
        short frameX = tile.HasTile ? tile.TileFrameX : (short)0;
        short frameY = tile.HasTile ? tile.TileFrameY : (short)0;
        byte tileColor = tile.HasTile ? tile.TileColor : (byte)0;
        byte flags = (byte)((tile.HasTile && tile.IsActuated ? 1 : 0)
                          | (tile.HasTile && tile.IsTileInvisible ? 2 : 0));

        var key = new EmitCacheKey(tileType, wallType, (sbyte)liquidKind, frameX, frameY, tileColor, flags);
        bool cacheable = !HasTimeVaryingEmission(tileType, wallType);
        // Non-cacheable keys are never written to _emitCache (every store below is gated on
        // `cacheable`, and cacheability is a pure function of tileType/wallType, both in the key),
        // so probing it for them can only miss. The per-frame cache is also only touched here:
        // advancing the frame stamp and clearing it on a static miss was pure overhead, while the
        // stamp check still guarantees a stale entry can never be returned.
        if (cacheable)
        {
            if (_emitCache.TryGetValue(key, out Vector3 hit)) return hit;
        }
        else
        {
            uint frameStamp = Main.GameUpdateCount;
            if (frameStamp != _emitFrameStamp)
            {
                _emitFrameStamp = frameStamp;
                _emitFrameCache.Clear();
            }
            if (_emitFrameCache.TryGetValue((tx, ty, key), out Vector3 frameHit)) return frameHit;
        }

        bool tileLit = tileType >= 0 && In(Main.tileLighted, tileType) && Main.tileLighted[tileType];
        bool wallLit = wallType > 0 && IsWallLit(wallType);
        bool liqLit = liquidKind is 1 or 3;
        bool mayEmit = tileLit || wallLit || liqLit;
        if (!mayEmit)
        {
            if (cacheable) _emitCache[key] = Vector3.Zero;
            return Vector3.Zero;
        }

        Vector3 emit = Vector3.Zero;
        bool threw = false;
        _scanner ??= new TileLightScanner();
        // Suppress both ApplySurfaceLight (via black tileColor) and ApplyHellLight (by pushing
        // worldSurface past maxTilesY so GetTileLight takes the surface branch instead of the
        // else-if UnderworldLayer branch). Keeps cached intrinsic emission unpolluted by hell glow.
        double ws = Main.worldSurface;
        Color tc = Main.tileColor;
        Main.worldSurface = Main.maxTilesY + 10.0;
        Main.tileColor = Color.Black;
        try { _scanner.GetTileLight(tx, ty, out emit); }
        catch (Exception e)
        {
            // A scanner throw is transient (a mod's GlobalTile hook, a half-initialised engine,
            // a frame in the middle of a world load). It must NOT be memoised as black emission:
            // one bad call used to write Vector3.Zero into the cache and seal that tile (or that
            // whole (type, frame) key) as a permanent non-emitter for the rest of the session.
            threw = true;
            Logx.WarnThrottled("pbr-emit", $"[rc] intrinsic emission scan failed at ({tx},{ty}): {e.Message}");
        }
        finally
        {
            Main.worldSurface = ws;
            Main.tileColor = tc;
        }

        // Sub-linear photometric compression (Two-World Bridge: Vanilla [0..4] -> Canonical [0..1.35]):
        // Preserves over-unity hierarchy (Normal Torch 1.0 -> 0.82, White Torch 1.4 -> 0.94, Cursed 1.6 -> 0.98)
        // instead of hard-clipping everything >= 1.0 to the same ceiling.
        emit = CompressTrLight(emit);
        // `threw` bypasses the caches for this call only: the next call retries the scan, so a
        // one-off failure can never pin the cell to "no light".
        if (!threw)
        {
            if (cacheable && _emitCache.Count < 32768) _emitCache[key] = emit;
            else if (!cacheable && _emitFrameCache.Count < 4096) _emitFrameCache[(tx, ty, key)] = emit;
        }
        return emit;
    }

    internal static float TrSourceScale { get; private set; } = 1.00f;
    internal static float TrSourceKnee { get; private set; } = 0.50f;
    internal static float TrSourceShoulder { get; private set; } = 0.85f;
    internal static float TrSourceSaturation { get; private set; } = 1.00f;
    internal static float TrSourceMaxPeak => TrSourceKnee + TrSourceShoulder;

    /// <summary>Stage 1 switch: when true (default), applies C1 sub-linear source compression;
    /// when false, uses linear clamped peak [0..TrSourceMaxPeak].</summary>
    internal static bool UseSourceCompression { get; private set; } = true;

    internal static bool SetSourceCompression(bool enabled)
    {
        if (UseSourceCompression == enabled) return false;
        UseSourceCompression = enabled;
        _emitCache.Clear();
        return true;
    }

    internal static bool SetSourceMapping(float scale, float knee, float shoulder, float sat)
    {
        bool changed = false;
        scale = Math.Clamp(scale, 0.05f, 5f);
        knee = Math.Clamp(knee, 0.05f, 3f);
        shoulder = Math.Clamp(shoulder, 0.05f, 5f);
        sat = Math.Clamp(sat, 0f, 3f);

        if (MathF.Abs(TrSourceScale - scale) > 1e-4f) { TrSourceScale = scale; changed = true; }
        if (MathF.Abs(TrSourceKnee - knee) > 1e-4f) { TrSourceKnee = knee; changed = true; }
        if (MathF.Abs(TrSourceShoulder - shoulder) > 1e-4f) { TrSourceShoulder = shoulder; changed = true; }
        if (MathF.Abs(TrSourceSaturation - sat) > 1e-4f) { TrSourceSaturation = sat; changed = true; }

        if (changed)
        {
            _emitCache.Clear();
        }
        return changed;
    }

    /// <summary>C1-continuous sub-linear source compression matching CompressTrSourcePeak in Units.hlsli.</summary>
    internal static float CompressTrSourcePeak(float rawPeak)
    {
        float p = Math.Clamp(rawPeak, 0f, 16f);
        float maxPeak = TrSourceMaxPeak;
        if (!UseSourceCompression) return Math.Min(p, maxPeak);
        float knee = TrSourceKnee;
        if (p <= knee) return p;
        float excess = p - knee;
        float shoulder = Math.Max(0.01f, TrSourceShoulder);
        return knee + shoulder * (excess / (shoulder + excess));
    }

    /// <summary>Hue-preserving sub-linear source compression for Vanilla/Mod RGB light vectors.
    /// Linearizes Vanilla's display-sRGB-authored chromaticity (chroma^2) before GI accumulation
    /// so post-Relight 1/2.2 encoding reproduces saturated blue/cyan/warm emitters without washout.</summary>
    internal static Vector3 CompressTrLight(Vector3 rawRgb)
    {
        float r = Math.Clamp(rawRgb.X, 0f, 16f);
        float g = Math.Clamp(rawRgb.Y, 0f, 16f);
        float b = Math.Clamp(rawRgb.Z, 0f, 16f);

        float peak = MathF.Max(r, MathF.Max(g, b));
        if (peak <= 1e-5f) return Vector3.Zero;

        // Convert sRGB-authored Vanilla light ratios into linear light space while keeping peak energy.
        float invPeak = 1f / peak;
        float nr = r * invPeak, ng = g * invPeak, nb = b * invPeak;
        r = peak * (nr * nr);
        g = peak * (ng * ng);
        b = peak * (nb * nb);

        if (MathF.Abs(TrSourceSaturation - 1.0f) > 0.01f)
        {
            float luma = 0.2126f * r + 0.7152f * g + 0.0722f * b;
            float sat = TrSourceSaturation;
            r = Math.Clamp(luma + (r - luma) * sat, 0f, 16f);
            g = Math.Clamp(luma + (g - luma) * sat, 0f, 16f);
            b = Math.Clamp(luma + (b - luma) * sat, 0f, 16f);
            peak = MathF.Max(r, MathF.Max(g, b));
            if (peak <= 1e-5f) return Vector3.Zero;
        }

        float scale = (CompressTrSourcePeak(peak) / peak) * TrSourceScale;
        return new Vector3(r * scale, g * scale, b * scale);
    }

    /// <summary>Normalized [0..1] G-buffer alpha encoding of compressed intrinsic emission [0..TrSourceMaxPeak].
    /// Decoded in HLSL via DecodeG0Emission(g0.a). Uses max(luma, peak*0.85) so pure blue/purple
    /// torches and crystals are not dimmed by Rec.709's 0.0722 blue weight.</summary>
    internal static float EmissionStrength(Vector3 emit)
    {
        float luma = 0.2126f * emit.X + 0.7152f * emit.Y + 0.0722f * emit.Z;
        float peak = MathF.Max(emit.X, MathF.Max(emit.Y, emit.Z));
        float eff = MathF.Max(luma, peak * 0.85f);
        float maxPeak = Math.Max(0.1f, TrSourceMaxPeak);
        return Math.Clamp(eff / maxPeak, 0f, 1f);
    }

    // ================================================================ gpu lut
    /// <summary>
    /// Fill MaterialLut (256x3 RGBA32F).
    /// Row 0 = (albedo.rgb, roughness),
    /// Row 1 = (emitScale, skyOpenness, acrylicTint, absorption),
    /// Row 2 = (castsShadow 0/1, rimStyle 0..2, 0, 0).
    /// </summary>
    internal static void FillLut(float[] dst)
    {
        EnsureBuilt();
        if (dst == null || dst.Length < MatCount * LutH * 4) return;
        Array.Clear(dst, 0, dst.Length);
        for (int i = 0; i < MatCount; i++)
        {
            ref readonly SemanticMat m = ref _table[i];
            bool isWall = (m.Flags & SemanticMat.FlagWall) != 0;
            int o = i * 4;
            dst[o + 0] = m.Albedo.X;
            dst[o + 1] = m.Albedo.Y;
            dst[o + 2] = m.Albedo.Z;
            dst[o + 3] = m.Roughness;
            int o2 = (MatCount + i) * 4;
            dst[o2 + 0] = Math.Max(0f, m.EmitScale);
            dst[o2 + 1] = isWall ? Math.Clamp(m.SkyOpenness, 0f, 1f) : 0f;
            dst[o2 + 2] = isWall ? 0f : Math.Clamp(m.AcrylicTint, 0f, 1f);
            dst[o2 + 3] = isWall ? 0f : m.Absorption;
            int o3 = (MatCount * 2 + i) * 4;
            dst[o3 + 0] = CastsPlaneShadow(i, in m) ? 1f : 0f;
            dst[o3 + 1] = (float)GetRimStyle(i, in m);
        }
    }

    internal const int LutW = MatCount;
    internal const int LutH = 3;

    // ================================================================ runtime access & serialization
    internal static string ConfigPath => Path.Combine(Main.SavePath ?? ".", "RadianceCascades", "materials.json");

    // materials.json exists but is unreadable and could not be moved aside: refuse to write
    // the defaults over the user's only copy for the rest of the session.
    private static bool _saveSuppressed;

    internal static string GetMaterialName(int id)
    {
        if (id >= 0 && id < KnownMaterialCount)
        {
            return (MatId)id switch
            {
                MatId.Leaves => "Leaves(Tile)",
                MatId.TreeLeaves => "Leaves(Tree)",
                _ => ((MatId)id).ToString(),
            };
        }
        if ((uint)id < (uint)MatCount && !string.IsNullOrEmpty(_customLabels[id]))
            return _customLabels[id];
        return $"Custom_{id}";
    }

    internal static int CreateCustomMaterial(int copyFromId, string label = null)
    {
        EnsureBuilt();
        int slot = -1;
        for (int i = KnownMaterialCount; i < MatCount; i++)
        {
            if (!_customUsed[i]) { slot = i; break; }
        }
        if (slot < 0) return -1;

        SemanticMat tmpl = GetMaterial(copyFromId);
        // Strip liquid flag unless intentionally copying? Actually keeping template flags cleanly matches user choice;
        // custom slots cloned from a built-in act just like that template until edited.
        _customUsed[slot] = true;
        _customLabels[slot] = string.IsNullOrWhiteSpace(label) ? $"Custom_{slot}" : label.Trim();
        _defaults[slot] = tmpl;
        _table[slot] = tmpl;
        RebuildActiveMaterials();
        return slot;
    }

    internal static int DeleteCustomMaterial(int id)
    {
        EnsureBuilt();
        if (!IsCustomMaterial(id)) return 0;

        int removedOverrides = 0;
        List<string> delTiles = null;
        foreach (var kv in _tileOverrides)
        {
            if (kv.Value == id) (delTiles ??= new()).Add(kv.Key);
        }
        if (delTiles != null)
        {
            foreach (string k in delTiles) _tileOverrides.Remove(k);
            removedOverrides += delTiles.Count;
        }

        List<string> delWalls = null;
        foreach (var kv in _wallOverrides)
        {
            if (kv.Value == id) (delWalls ??= new()).Add(kv.Key);
        }
        if (delWalls != null)
        {
            foreach (string k in delWalls) _wallOverrides.Remove(k);
            removedOverrides += delWalls.Count;
        }

        if (removedOverrides > 0)
        {
            for (int t = 0; t < _tileToMat.Length; t++) _tileToMat[t] = ClassifyTile(t);
            for (int w = 0; w < _wallToMat.Length; w++) _wallToMat[w] = ClassifyWall(w);
            ApplyOverridesToTables();
            _emitCache.Clear();
        }

        _customUsed[id] = false;
        _customLabels[id] = null;
        _defaults[id] = default;
        _table[id] = default;
        RebuildActiveMaterials();
        return removedOverrides;
    }

    internal static SemanticMat GetMaterial(int id)
    {
        EnsureBuilt();
        return (uint)id < (uint)MatCount ? _table[id] : _table[(int)MatId.Unknown];
    }

    internal static SemanticMat GetDefaultMaterial(int id)
    {
        EnsureBuilt();
        return (uint)id < (uint)MatCount ? _defaults[id] : _defaults[(int)MatId.Unknown];
    }

    internal static void SetMaterial(int id, in SemanticMat mat)
    {
        EnsureBuilt();
        if ((uint)id < (uint)MatCount)
            _table[id] = mat;
    }

    internal static void ResetMaterial(int id)
    {
        EnsureBuilt();
        if ((uint)id < (uint)MatCount)
            _table[id] = _defaults[id];
    }

    internal static void ResetAllMaterials()
    {
        EnsureBuilt();
        Array.Copy(_defaults, _table, MatCount);
    }

    // Explicit DefaultJsonTypeInfoResolver per session prevents STJ's global
    // TrackedCachingContexts from retaining unloaded ALCs via shared default resolver.
    private static readonly JsonSerializerOptions JsonSaveOpts = new()
    {
        WriteIndented = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    private static readonly JsonSerializerOptions JsonLoadOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    internal static void Unload()
    {
        _built = false;
        _scanner = null;
        _emitCache.Clear();
        _tileOverrides.Clear();
        _wallOverrides.Clear();
        _activeMaterialIds.Clear();
        Array.Clear(_customUsed);
        Array.Clear(_customLabels);
        Array.Clear(_tileToMat);
        Array.Clear(_wallToMat);
        Array.Clear(_tileOverridden);
        Array.Clear(_wallOverridden);
    }

    // ================================================================ per-tile / per-wall overrides
    internal static string GetTileKey(int type)
    {
        if (type < 0) return "";
        var mt = TileLoader.GetTile(type);
        if (mt != null) return mt.FullName;
        if (TileID.Search != null && TileID.Search.TryGetName(type, out string name) && !string.IsNullOrEmpty(name))
            return name;
        return $"Tile_{type}";
    }

    internal static string GetWallKey(int type)
    {
        if (type <= 0) return "";
        var mw = WallLoader.GetWall(type);
        if (mw != null) return mw.FullName;
        if (WallID.Search != null && WallID.Search.TryGetName(type, out string name) && !string.IsNullOrEmpty(name))
            return name;
        return $"Wall_{type}";
    }

    internal static string GetTileDisplayName(int type)
    {
        if (type < 0) return "None";
        string key = GetTileKey(type);
        return key.StartsWith("Terraria/", StringComparison.Ordinal) ? key.Substring(9) : key;
    }

    internal static string GetWallDisplayName(int type)
    {
        if (type <= 0) return "None";
        string key = GetWallKey(type);
        return key.StartsWith("Terraria/", StringComparison.Ordinal) ? key.Substring(9) : key;
    }

    private static bool TryResolveTileKey(string key, out int type)
    {
        type = -1;
        if (string.IsNullOrEmpty(key)) return false;
        if (key.StartsWith("Tile_", StringComparison.Ordinal) && int.TryParse(key.AsSpan(5), out int raw))
        {
            if ((uint)raw < (uint)_tileToMat.Length) { type = raw; return true; }
            return false;
        }
        if (TileID.Search != null && TileID.Search.TryGetId(key, out int id) && (uint)id < (uint)_tileToMat.Length)
        {
            type = id;
            return true;
        }
        if (key.Contains('/') && ModContent.TryFind<ModTile>(key, out var mt) && (uint)mt.Type < (uint)_tileToMat.Length)
        {
            type = mt.Type;
            return true;
        }
        return false;
    }

    private static bool TryResolveWallKey(string key, out int type)
    {
        type = -1;
        if (string.IsNullOrEmpty(key)) return false;
        if (key.StartsWith("Wall_", StringComparison.Ordinal) && int.TryParse(key.AsSpan(5), out int raw))
        {
            if (raw > 0 && (uint)raw < (uint)_wallToMat.Length) { type = raw; return true; }
            return false;
        }
        if (WallID.Search != null && WallID.Search.TryGetId(key, out int id) && id > 0 && (uint)id < (uint)_wallToMat.Length)
        {
            type = id;
            return true;
        }
        if (key.Contains('/') && ModContent.TryFind<ModWall>(key, out var mw) && mw.Type > 0 && (uint)mw.Type < (uint)_wallToMat.Length)
        {
            type = mw.Type;
            return true;
        }
        return false;
    }

    private static bool TryParseMatIdName(string name, out byte matId)
    {
        matId = 0;
        if (string.IsNullOrEmpty(name)) return false;
        if (Enum.TryParse<MatId>(name, true, out var parsed) && (int)parsed < MatCount)
        {
            matId = (byte)parsed;
            return true;
        }
        if (name.StartsWith("Custom_", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(name.AsSpan(7), out int custom) && custom >= 0 && custom < MatCount)
        {
            matId = (byte)custom;
            return true;
        }
        return false;
    }

    private static void ApplyOverridesToTables()
    {
        if (_tileToMat.Length > 0)
        {
            if (_tileOverridden.Length != _tileToMat.Length)
                _tileOverridden = new bool[_tileToMat.Length];
            else
                Array.Clear(_tileOverridden);
            foreach (var kv in _tileOverrides)
            {
                if (TryResolveTileKey(kv.Key, out int t))
                {
                    _tileToMat[t] = kv.Value;
                    _tileOverridden[t] = true;
                }
            }
        }
        if (_wallToMat.Length > 0)
        {
            if (_wallOverridden.Length != _wallToMat.Length)
                _wallOverridden = new bool[_wallToMat.Length];
            else
                Array.Clear(_wallOverridden);
            foreach (var kv in _wallOverrides)
            {
                if (TryResolveWallKey(kv.Key, out int w))
                {
                    _wallToMat[w] = kv.Value;
                    _wallOverridden[w] = true;
                }
            }
        }
    }

    internal static bool IsTileOverridden(int type)
        => (uint)type < (uint)_tileOverridden.Length && _tileOverridden[type];

    internal static bool IsWallOverridden(int type)
        => type > 0 && (uint)type < (uint)_wallOverridden.Length && _wallOverridden[type];

    internal static void SetTileOverride(int type, int matId)
    {
        EnsureBuilt();
        if ((uint)type >= (uint)_tileToMat.Length || (uint)matId >= (uint)MatCount) return;
        string key = GetTileKey(type);
        if (string.IsNullOrEmpty(key)) return;
        _tileOverrides[key] = (byte)matId;
        _tileToMat[type] = (byte)matId;
        if ((uint)type < (uint)_tileOverridden.Length) _tileOverridden[type] = true;
        _emitCache.Clear();
    }

    internal static void ClearTileOverride(int type)
    {
        EnsureBuilt();
        if ((uint)type >= (uint)_tileToMat.Length) return;
        string key = GetTileKey(type);
        if (!string.IsNullOrEmpty(key)) _tileOverrides.Remove(key);
        _tileToMat[type] = ClassifyTile(type);
        if ((uint)type < (uint)_tileOverridden.Length) _tileOverridden[type] = false;
        _emitCache.Clear();
    }

    internal static void SetWallOverride(int type, int matId)
    {
        EnsureBuilt();
        if (type <= 0 || (uint)type >= (uint)_wallToMat.Length || (uint)matId >= (uint)MatCount) return;
        string key = GetWallKey(type);
        if (string.IsNullOrEmpty(key)) return;
        _wallOverrides[key] = (byte)matId;
        _wallToMat[type] = (byte)matId;
        if ((uint)type < (uint)_wallOverridden.Length) _wallOverridden[type] = true;
        _emitCache.Clear();
    }

    internal static void ClearWallOverride(int type)
    {
        EnsureBuilt();
        if (type <= 0 || (uint)type >= (uint)_wallToMat.Length) return;
        string key = GetWallKey(type);
        if (!string.IsNullOrEmpty(key)) _wallOverrides.Remove(key);
        _wallToMat[type] = ClassifyWall(type);
        if ((uint)type < (uint)_wallOverridden.Length) _wallOverridden[type] = false;
        _emitCache.Clear();
    }

    internal static bool SaveConfig(string path = null)
    {
        path ??= ConfigPath;
        if (_saveSuppressed)
        {
            Logx.Warn($"[rc] not saving materials to {path}: the existing file is unreadable and could not be moved aside");
            return false;
        }
        try
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            var file = new MaterialConfigFile();
            for (int i = 0; i < KnownMaterialCount; i++)
            {
                ref readonly SemanticMat m = ref _table[i];
                file.Materials.Add(new MaterialEntryDto
                {
                    Id = i,
                    Name = ((MatId)i).ToString(),
                    AlbedoR = MathF.Round(m.Albedo.X, 3),
                    AlbedoG = MathF.Round(m.Albedo.Y, 3),
                    AlbedoB = MathF.Round(m.Albedo.Z, 3),
                    Roughness = MathF.Round(m.Roughness, 3),
                    Specular = MathF.Round(m.Specular, 3),
                    Absorption = MathF.Round(m.Absorption, 3),
                    EmitScale = MathF.Round(m.EmitScale, 3),
                    SkyOpenness = MathF.Round(m.SkyOpenness, 3),
                    AcrylicTint = MathF.Round(m.AcrylicTint, 3),
                    Flags = m.Flags,
                });
            }

            for (int i = KnownMaterialCount; i < MatCount; i++)
            {
                if (!_customUsed[i]) continue;
                ref readonly SemanticMat m = ref _table[i];
                file.Materials.Add(new MaterialEntryDto
                {
                    Id = i,
                    Name = $"Custom_{i}",
                    Label = string.IsNullOrEmpty(_customLabels[i]) || _customLabels[i] == $"Custom_{i}" ? null : _customLabels[i],
                    AlbedoR = MathF.Round(m.Albedo.X, 3),
                    AlbedoG = MathF.Round(m.Albedo.Y, 3),
                    AlbedoB = MathF.Round(m.Albedo.Z, 3),
                    Roughness = MathF.Round(m.Roughness, 3),
                    Specular = MathF.Round(m.Specular, 3),
                    Absorption = MathF.Round(m.Absorption, 3),
                    EmitScale = MathF.Round(m.EmitScale, 3),
                    SkyOpenness = MathF.Round(m.SkyOpenness, 3),
                    AcrylicTint = MathF.Round(m.AcrylicTint, 3),
                    Flags = m.Flags,
                });
            }

            if (_tileOverrides.Count > 0)
            {
                file.TileOverrides = new Dictionary<string, string>(_tileOverrides.Count, StringComparer.Ordinal);
                foreach (var kv in _tileOverrides)
                    file.TileOverrides[kv.Key] = kv.Value < KnownMaterialCount ? ((MatId)kv.Value).ToString() : $"Custom_{kv.Value}";
            }
            if (_wallOverrides.Count > 0)
            {
                file.WallOverrides = new Dictionary<string, string>(_wallOverrides.Count, StringComparer.Ordinal);
                foreach (var kv in _wallOverrides)
                    file.WallOverrides[kv.Key] = kv.Value < KnownMaterialCount ? ((MatId)kv.Value).ToString() : $"Custom_{kv.Value}";
            }

            string json = JsonSerializer.Serialize(file, JsonSaveOpts);
            AtomicFile.Write(path, json);
            Logx.Info($"[rc] saved {file.Materials.Count} materials to {path}");
            return true;
        }
        catch (Exception ex)
        {
            Logx.Warn($"[rc] failed to save materials to {path}: {ex.Message}");
            return false;
        }
    }

    internal static bool LoadConfig(string path = null)
    {
        path ??= ConfigPath;
        _saveSuppressed = false;
        try
        {
            if (!File.Exists(path)) return false;
            string json = File.ReadAllText(path);
            var file = JsonSerializer.Deserialize<MaterialConfigFile>(json, JsonLoadOpts);

            if (file?.Materials == null || file.Materials.Count == 0 || file.Version < 8)
            {
                // The file EXISTS but carries nothing this build can use (pre-v8 layout, empty
                // material list, or JSON that deserialised to a default object). Build() saves
                // defaults as soon as this returns false, so without a backup that save would
                // silently destroy the user's custom materials - the one copy that cannot be
                // regenerated. Quarantine first; if the move fails, _saveSuppressed keeps the
                // session read-only instead.
                string why = file == null
                    ? "configuration is not a material file"
                    : file.Materials == null || file.Materials.Count == 0
                        ? "configuration contains no materials"
                        : $"configuration version {file.Version} is older than the supported version 8";
                _saveSuppressed = AtomicFile.QuarantineUnreadable(
                    path, "[rc] materials config", new InvalidDataException(why), Logx.Warn);
                return false;
            }

            Array.Clear(_customUsed);
            Array.Clear(_customLabels);
            for (int i = KnownMaterialCount; i < MatCount; i++)
            {
                _defaults[i] = default;
                _table[i] = default;
            }

            foreach (var item in file.Materials)
            {
                // Prefer matching by semantic name so enum additions/reordering preserve user edits
                int id;
                if (!string.IsNullOrEmpty(item.Name) && Enum.TryParse<MatId>(item.Name, true, out var parsed))
                    id = (int)parsed;
                else if (!string.IsNullOrEmpty(item.Name)
                         && item.Name.StartsWith("Custom_", StringComparison.OrdinalIgnoreCase)
                         && int.TryParse(item.Name.AsSpan(7), out int customId)
                         && customId >= KnownMaterialCount && customId < MatCount)
                    id = customId;
                else if (item.Id >= KnownMaterialCount && item.Id < MatCount
                         && !string.IsNullOrEmpty(item.Name)
                         && item.Name.StartsWith("Custom_", StringComparison.OrdinalIgnoreCase))
                    id = item.Id;
                else
                    continue;

                var loaded = new SemanticMat
                {
                    Albedo = new Vector3(item.AlbedoR, item.AlbedoG, item.AlbedoB),
                    Roughness = Math.Clamp(item.Roughness, 0f, 1f),
                    Specular = Math.Clamp(item.Specular, 0f, 1f),
                    Absorption = Math.Max(0f, item.Absorption),
                    EmitScale = Math.Clamp(item.EmitScale, 0f, 3f),
                    SkyOpenness = Math.Clamp(item.SkyOpenness, 0f, 1f),
                    AcrylicTint = Math.Clamp(item.AcrylicTint, 0f, 1f),
                    Flags = item.Flags,
                };
                _table[id] = loaded;
                if (id >= KnownMaterialCount)
                {
                    _customUsed[id] = true;
                    _customLabels[id] = string.IsNullOrWhiteSpace(item.Label) ? $"Custom_{id}" : item.Label.Trim();
                    _defaults[id] = loaded;
                }
            }
            // Migrate legacy v8 default Water.Absorption (0.13) to v9 chromatic-paired default (0.055)
            // without disturbing any custom user edits.
            if (file.Version < 9 && MathF.Abs(_table[(int)MatId.Water].Absorption - 0.13f) < 0.002f)
            {
                _table[(int)MatId.Water].Absorption = _defaults[(int)MatId.Water].Absorption;
            }
            RebuildActiveMaterials();

            _tileOverrides.Clear();
            if (file.TileOverrides != null)
            {
                foreach (var kv in file.TileOverrides)
                {
                    if (!string.IsNullOrEmpty(kv.Key) && TryParseMatIdName(kv.Value, out byte matId))
                        _tileOverrides[kv.Key] = matId;
                }
            }
            _wallOverrides.Clear();
            if (file.WallOverrides != null)
            {
                foreach (var kv in file.WallOverrides)
                {
                    if (!string.IsNullOrEmpty(kv.Key) && TryParseMatIdName(kv.Value, out byte matId))
                        _wallOverrides[kv.Key] = matId;
                }
            }
            if (_built)
            {
                for (int t = 0; t < _tileToMat.Length; t++) _tileToMat[t] = ClassifyTile(t);
                for (int w = 0; w < _wallToMat.Length; w++) _wallToMat[w] = ClassifyWall(w);
                ApplyOverridesToTables();
                _emitCache.Clear();
            }

            Logx.Info($"[rc] loaded {file.Materials.Count} materials from {path} (+{_tileOverrides.Count} tile / +{_wallOverrides.Count} wall overrides)");
            return true;
        }
        catch (Exception ex)
        {
            // Returning false makes the caller save the defaults. That is right for a missing
            // or pre-v8 file, but after a parse failure it used to overwrite the user's only
            // copy, so the unreadable file is moved aside first - or saving stays off.
            _saveSuppressed = AtomicFile.QuarantineUnreadable(path, "[rc] materials config", ex, Logx.Warn);
            return false;
        }
    }

    public sealed class MaterialConfigFile
    {
        public int Version { get; set; } = 9;
        public string Note { get; set; } = "RadianceCascades PBR Semantic Material LUT config (v9: chromatic water absorption default 0.055; entries match by Name). canonical sigma_t in 1/tile. Edited live via the F6 control panel.";
        public List<MaterialEntryDto> Materials { get; set; } = new();
        public Dictionary<string, string> TileOverrides { get; set; }
        public Dictionary<string, string> WallOverrides { get; set; }
    }

    public sealed class MaterialEntryDto
    {
        public int Id { get; set; }
        public string Name { get; set; }
        public string Label { get; set; }
        public float AlbedoR { get; set; }
        public float AlbedoG { get; set; }
        public float AlbedoB { get; set; }
        public float Roughness { get; set; }
        public float Specular { get; set; }
        public float Absorption { get; set; }
        public float EmitScale { get; set; }
        public float SkyOpenness { get; set; }
        public float AcrylicTint { get; set; }
        public byte Flags { get; set; }
    }
}
