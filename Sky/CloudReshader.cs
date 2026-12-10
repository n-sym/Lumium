using System;
using System.Collections.Generic;
using System.Reflection;
using log4net;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using RadianceCascadesTML.Gpu;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.ModLoader;

namespace RadianceCascadesTML.Sky;

/// <summary>
/// Intercepts <c>Main.DrawSurfaceBG</c>'s three vanilla cloud loops (far / mid / near depth bands
/// separated by parallax mountain layers) and replaces each visible sprite with a dynamically
/// shaded slice from a shared <c>CloudAtlas</c> via <c>CloudBake.hlsl</c> + <c>CloudReshade.hlsl</c>.
///
/// Vanilla cloud movement, scale layers, rotation, sprite flipping, <c>ModCloud</c> hooks,
/// and exact 3-layer mountain occlusion are preserved unchanged.
/// </summary>
internal static class CloudReshader
{
    private const int MaxClouds = 200;
    private const int BgCloudSlots = 2;
    private const int MaxPending = MaxClouds + BgCloudSlots;
    private const int AtlasWidth = 4096;
    private const int AtlasPad = 2;

    private struct PendingCloud
    {
        public int Index;
        public bool IsOvercast;
        public IntPtr NativeTex;
        public int W, H;
        public int DstX, DstY;
        public float CenterX, CenterY;
        public float Scale, AerialWeight, Rotation, FlipX, DepthTier;
    }

    private static readonly FieldInfo NativeTexField =
        typeof(Texture).GetField("texture", BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly FieldInfo ScreenOffField =
        typeof(Main).GetField("screenOff", BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly FieldInfo ScAdjField =
        typeof(Main).GetField("scAdj", BindingFlags.NonPublic | BindingFlags.Instance);

    private static readonly PendingCloud[] _pending = new PendingCloud[MaxPending];
    private static readonly Rectangle[] _slices = new Rectangle[MaxClouds];
    private static readonly bool[] _hasSlice = new bool[MaxClouds];
    private static readonly Rectangle[] _bgSlices = new Rectangle[BgCloudSlots];
    private static readonly bool[] _hasBgSlice = new bool[BgCloudSlots];
    private static readonly float[] _frameF = new float[32];

    private static Action<int, Color, float> _origDrawCloud;
    private static ILog _log;
    private static bool _installed;
    private static bool _ilOk;
    private static int _bgPatched;
    private static bool _preparedThisFrame;
    private static bool _errorLogged;
    private static bool _fallbackWarned;

    private static IntPtr _fna3dDevice;
    private static IntPtr _sysTex;
    private static IntPtr _sysRes;
    private static Texture2D _atlasTex;
    /// <summary>Per-cloud-texture native FNA3D handle cache - the reflection lookup used to
    /// run once per visible cloud per frame (up to ~200/frame); the handle never changes.</summary>
    private static readonly System.Collections.Generic.Dictionary<Texture2D, IntPtr> _nativeFnaPtr = new();

    public static void Install(ILog log)
    {
        if (_installed) return;
        _installed = true;
        _log = log;
        _ilOk = false;
        _bgPatched = 0;
        _origDrawCloud = null;
        try
        {
            IL_Main.DrawSurfaceBG += IL_DrawSurfaceBG;
            On_Main.DrawSurfaceBG += Hook_DrawSurfaceBG;
            _log?.Info($"[clouds] reshader hooks installed (il={_ilOk} bg={_bgPatched}/{BgCloudSlots})");
        }
        catch (Exception e)
        {
            _log?.Warn("[clouds] install failed: " + e.Message);
        }
    }

    public static void OnDeviceReset()
    {
        _nativeFnaPtr.Clear();
        try { _atlasTex?.Dispose(); } catch { }
        _atlasTex = null;
        _sysTex = IntPtr.Zero;
        _sysRes = IntPtr.Zero;
        _fna3dDevice = IntPtr.Zero;
    }

    public static void Uninstall()
    {
        if (!_installed) return;
        _installed = false;
        try { On_Main.DrawSurfaceBG -= Hook_DrawSurfaceBG; } catch { }
        try { IL_Main.DrawSurfaceBG -= IL_DrawSurfaceBG; } catch { }
        Array.Clear(_hasSlice);
        Array.Clear(_hasBgSlice);
        _origDrawCloud = null;
        _nativeFnaPtr.Clear();
        // FNA ThreadCheck: Texture2D.Dispose throws on any non-main thread, and Uninstall
        // runs on tML's loading thread during unload - queue the disposal instead.
        var atlas = _atlasTex;
        _atlasTex = null;
        if (atlas != null)
            Main.QueueMainThreadAction(() => { try { atlas.Dispose(); } catch { } });
        _sysTex = IntPtr.Zero;
        _sysRes = IntPtr.Zero;
        _fna3dDevice = IntPtr.Zero;
        _log = null;
    }

    private static void IL_DrawSurfaceBG(ILContext il)
    {
        // Collect every DrawCloud call first, patch only after the whole set validates. The old
        // version rewrote instructions as it scanned and accepted any positive count, so a
        // shifted vanilla method could leave one of the three bands reshaded, another vanilla,
        // and the IL stack in whatever state the partial rewrite produced.
        var sites = new List<Instruction>();
        for (int i = 0; i < il.Instrs.Count; i++)
        {
            Instruction instr = il.Instrs[i];
            if (instr.MatchCall(out MethodReference mr)
                && mr.DeclaringType?.FullName == "Terraria.Main"
                && mr.Name.Contains("DrawCloud"))
            {
                sites.Add(instr);
            }
        }

        bool signaturesOk = true;
        string badSignature = null;
        foreach (var site in sites)
        {
            var mr = (MethodReference)site.Operand;
            if (!IsDrawCloudSignature(mr))
            {
                signaturesOk = false;
                badSignature = $"{mr.DeclaringType?.Name}.{mr.Name}({string.Join(", ", mr.Parameters)})";
                break;
            }
        }

        if (sites.Count != 3 || !signaturesOk)
        {
            // Fail closed: CloudReshade stays completely off (the DrawCloud calls are left
            // untouched, so vanilla draws all three bands) instead of half-replacing them.
            _origDrawCloud = null;
            _ilOk = false;
            _log?.Warn(signaturesOk
                ? $"[clouds] IL_DrawSurfaceBG found {sites.Count} DrawCloud call sites (expected 3); CloudReshade disabled"
                : $"[clouds] IL_DrawSurfaceBG DrawCloud signature is not (int, Color, float): {badSignature}; CloudReshade disabled");
            return;
        }

        var first = (MethodReference)sites[0].Operand;
        MethodInfo mi = typeof(Main).GetMethod(first.Name,
            BindingFlags.Static | BindingFlags.NonPublic, null,
            new[] { typeof(int), typeof(Color), typeof(float) }, null);
        _origDrawCloud = mi == null
            ? null
            : (Action<int, Color, float>)Delegate.CreateDelegate(typeof(Action<int, Color, float>), mi);

        if (_origDrawCloud == null)
        {
            _ilOk = false;
            _log?.Warn("[clouds] DrawCloud(int, Color, float) not found on Terraria.Main; CloudReshade disabled");
            return;
        }

        int patched = 0;
        var c = new ILCursor(il);
        foreach (var site in sites)
        {
            c.Index = 0;
            if (!c.TryGotoNext(MoveType.Before, i => ReferenceEquals(i, site))) continue;
            c.Remove();
            c.EmitDelegate<Action<int, Color, float>>(DrawCloudHook);
            patched++;
        }
        _ilOk = patched == 3 && _origDrawCloud != null;
        if (!_ilOk)
        {
            _log?.Warn($"[clouds] IL_DrawSurfaceBG patched {patched}/3 DrawCloud call sites; CloudReshade disabled");
            return;
        }

        int bgPatched = 0;
        for (int slot = 0; slot < BgCloudSlots; slot++)
        {
            c.Index = 0;
            int s = slot;
            if (c.TryGotoNext(MoveType.After,
                    i => i.MatchLdsfld(typeof(Main), "cloudBG"),
                    i => i.MatchLdcI4(s),
                    i => i.MatchLdelemI4(),
                    i => i.MatchLdelemRef(),
                    i => i.MatchCallvirt(out MethodReference m) && m.Name == "get_Value")
                && c.TryGotoNext(MoveType.Before, i =>
                    i.MatchCallvirt(out MethodReference dm)
                    && dm.DeclaringType?.FullName == "Microsoft.Xna.Framework.Graphics.SpriteBatch"
                    && dm.Name == "Draw"))
            {
                c.Remove();
                c.Emit(OpCodes.Ldc_I4, s);
                c.EmitDelegate<Action<SpriteBatch, Texture2D, Vector2, Rectangle?, Color,
                    float, Vector2, float, SpriteEffects, float, int>>(DrawCloudBgHook);
                bgPatched++;
            }
        }
        _bgPatched = bgPatched;
        if (bgPatched != BgCloudSlots)
            _log?.Warn($"[clouds] IL_DrawSurfaceBG patched {bgPatched} cloudBG sites (expected {BgCloudSlots})");
    }

    /// <summary>The delegate the hook emits only matches <c>(int cloudIndex, Color color,
    /// float yOffset)</c>. Anything else would either fail the delegate bind or silently
    /// reinterpret the arguments, so it is rejected before any instruction is rewritten.</summary>
    private static bool IsDrawCloudSignature(MethodReference mr)
    {
        var ps = mr.Parameters;
        return ps.Count == 3
            && ps[0].ParameterType.FullName == "System.Int32"
            && ps[1].ParameterType.FullName == "Microsoft.Xna.Framework.Color"
            && ps[2].ParameterType.FullName == "System.Single";
    }

    private static void Hook_DrawSurfaceBG(On_Main.orig_DrawSurfaceBG orig, Main self)
    {
        bool prepared = false;
        try
        {
            prepared = TryPrepareCloudAtlas(self);
            _preparedThisFrame = prepared;
            orig(self);
        }
        finally
        {
            _preparedThisFrame = false;
            if (prepared)
            {
                Array.Clear(_hasSlice);
                Array.Clear(_hasBgSlice);
            }
        }
    }

    private static bool TryPrepareCloudAtlas(Main self)
    {
        if (!_ilOk || !SkyTakeover.Active || !SkyTakeover.HasState) return false;
        if (!SkySettings.CloudReshadeEnabled || SkySettings.CloudReshadeStrength <= 0.002f) return false;
        if (Main.mapFullscreen) return false;
        if (!Main.gameMenu && Main.screenPosition.Y >= Main.worldSurface * 16.0 + 16.0) return false;

        var gpu = LightingSystem.Instance?.Gpu;
        if (gpu == null || NativeTexField == null) return false;

        int sw = Main.screenWidth;
        int sh = Main.screenHeight;
        if (sw <= 0 || sh <= 0) return false;

        // Compute the same parallax vertical baseline DrawSurfaceBG uses so forward scattering
        // and height-gradient aerial perspective match each cloud's actual screen position.
        int baseNum = Main.gameMenu ? 0 : (WorldGen.drunkWorldGen ? -180 : 30);
        float ws = Main.worldSurface <= 0.0 ? 1f : (float)Main.worldSurface;
        float num3 = Main.screenPosition.Y + (float)(sh / 2) - 600f;
        float screenOff = ScreenOffField != null ? (float)ScreenOffField.GetValue(self)! : 0f;
        float scAdj = ScAdjField != null ? (float)ScAdjField.GetValue(self)! : 0f;
        double num4 = (0f - num3 + screenOff / 2f) / (ws * 16f);
        float cTopApprox = (float)(int)(num4 * 1100.0 + 750.0) + (int)scAdj + (Main.gameMenu ? 180 : 0) + baseNum - 50f;
        float farBaseY = (float)(int)(num4 * 750.0 + 830.0) + (int)scAdj + baseNum;

        int pendingCount = 0;
        int packX = AtlasPad, packY = AtlasPad, rowH = 0;
        const int maxAtlasH = 8192;

        // 1) Overcast rolling cloud deck layers (Main.cloudBG[0/1] = Background[112/113])
        if (_bgPatched == BgCloudSlots && (Main.cloudBGAlpha > 0f || Main.cloudBGActive > 0f) && Main.BackgroundEnabled
            && !WorldGen.drunkWorldGen && (!Main.remixWorld || (Main.gameMenu && !WorldGen.remixWorldGen))
            && (Main.gameMenu || Main.screenPosition.Y / 16.0 <= Main.worldSurface + 10.0))
        {
            int bgPush = (Main.gameMenu ? 180 : 0) + baseNum;
            for (int slot = 0; slot < BgCloudSlots && pendingCount < MaxPending; slot++)
            {
                int bgId = Main.cloudBG[slot];
                if (bgId < 0 || bgId >= TextureAssets.Background.Length) continue;
                self.LoadBackground(bgId);
                Texture2D bgTex = TextureAssets.Background[bgId]?.Value;
                if (bgTex == null) continue;

                float bgScale = slot == 0 ? 1.65f : 1.85f;
                int bgTopY = Main.gameMenu
                    ? (slot == 0 ? -150 : -50) + bgPush
                    : (int)(num4 * (slot == 0 ? 900.0 : 1100.0) + (slot == 0 ? 600.0 : 750.0)) + (int)scAdj + bgPush;
                // Distinct depth tiers for the two rolling overcast decks (drawn behind BackMountainsStep1):
                // slot 0 = far towering deck (depth 0.74, stronger haze veil);
                // slot 1 = near rolling deck (depth 0.48, crisp sunlit crests popping in front of slot 0).
                float depthTier = slot == 0 ? 0.74f : 0.48f;
                float aerialWeight = slot == 0 ? 0.36f : 0.16f;

                TryPackEntry(ref packX, ref packY, ref rowH, maxAtlasH,
                    bgTex, slot, isOvercast: true,
                    sw * 0.5f, bgTopY + bgTex.Height * bgScale * 0.5f,
                    bgScale, aerialWeight, 0f, 1f, depthTier, ref pendingCount);
            }
        }

        // 2) Individual foreground/mid/far cloud sprites (Main.cloud[0..199])
        for (int i = 0; i < Main.cloud.Length && i < MaxClouds && pendingCount < MaxPending; i++)
        {
            Cloud cl = Main.cloud[i];
            if (!cl.active || cl.Alpha <= 0.004f || cl.type < 0 || cl.type >= TextureAssets.Cloud.Length)
                continue;

            Texture2D tex = TextureAssets.Cloud[cl.type]?.Value;
            if (tex == null) continue;

            int w = tex.Width, h = tex.Height;
            float approxY;
            if (cl.scale < 1f)
                approxY = cl.position.Y + farBaseY;
            else if (cl.scale < 1.15f)
                approxY = cl.position.Y * (sh / 600f) + cTopApprox + 200f;
            else
                approxY = cl.position.Y * (sh / 600f) - 100f + cTopApprox;

            float centerX = cl.position.X + w * 0.5f;
            float centerY = approxY + h * 0.5f;
            float cullPadX = w * cl.scale + 1024f;
            if (centerX + cullPadX < -1024f || centerX - cullPadX > sw + 1024f)
                continue;

            // Strictly monotonic 5-tier depth ordering matching Main.DrawSurfaceBG's occlusion stack:
            //   Tier 4 (scale >= 1.15, in front of mid mountains):   depth 0.00..0.14, aerial 0.02..0.06
            //   Tier 3 (1.00 <= scale < 1.15, between mountains):    depth 0.26..0.40, aerial 0.12..0.20
            //   Tier 2 (cloudBG[1], near deck behind far mountains): depth 0.48,       aerial 0.16..0.32
            //   Tier 1 (cloudBG[0], far deck behind cloudBG[1]):     depth 0.74,       aerial 0.36..0.60
            //   Tier 0 (scale < 1.00, far sky behind everything):    depth 0.78..1.00, aerial 0.36..0.56
            float depthTier, aerialWeight;
            if (cl.scale >= 1.15f)
            {
                float t = Math.Clamp((1.30f - cl.scale) / 0.15f, 0f, 1f);
                depthTier = 0.00f + 0.14f * t;
                aerialWeight = 0.02f + 0.04f * t;
            }
            else if (cl.scale >= 1.00f)
            {
                float t = Math.Clamp((1.15f - cl.scale) / 0.15f, 0f, 1f);
                depthTier = 0.26f + 0.14f * t;
                aerialWeight = 0.12f + 0.08f * t;
            }
            else
            {
                float t = Math.Clamp((1.00f - cl.scale) / 0.30f, 0f, 1f);
                depthTier = 0.78f + 0.22f * t;
                aerialWeight = 0.36f + 0.20f * (t * (0.65f + 0.35f * t));
            }
            float flipX = cl.spriteDir == SpriteEffects.FlipHorizontally ? -1f : 1f;

            if (!TryPackEntry(ref packX, ref packY, ref rowH, maxAtlasH,
                tex, i, isOvercast: false,
                centerX, centerY, cl.scale, aerialWeight, cl.rotation, flipX, depthTier, ref pendingCount))
            {
                if (!_errorLogged)
                {
                    _errorLogged = true;
                    _log?.Warn($"[clouds] failed to pack cloud idx={i} type={cl.type} {w}x{h} at {packX},{packY} (maxAtlasH={maxAtlasH})");
                }
            }
        }

        if (pendingCount == 0) return false;

        int reqH = packY + rowH + AtlasPad;
        int atlasH = reqH <= 1024 ? 1024 : (reqH <= 2048 ? 2048 : (reqH <= 4096 ? 4096 : 8192));

        FillCloudFrameCb(sw, sh);
        if (!gpu.BeginCloudAtlas(_frameF, AtlasWidth, atlasH))
            return false;

        try
        {
            for (int k = 0; k < pendingCount; k++)
            {
                ref readonly PendingCloud pc = ref _pending[k];
                if (gpu.DispatchCloudSlice(
                    pc.NativeTex, pc.W, pc.H,
                    pc.DstX, pc.DstY,
                    pc.CenterX, pc.CenterY, pc.Scale, pc.AerialWeight,
                    pc.Rotation, pc.FlipX, pc.IsOvercast, pc.DepthTier))
                {
                    var slice = new Rectangle(pc.DstX, pc.DstY, pc.W, pc.H);
                    if (pc.IsOvercast)
                    {
                        _bgSlices[pc.Index] = slice;
                        _hasBgSlice[pc.Index] = true;
                    }
                    else
                    {
                        _slices[pc.Index] = slice;
                        _hasSlice[pc.Index] = true;
                    }
                }
            }
        }
        finally
        {
            gpu.EndCloudAtlas();
        }

        return EnsureAtlasTexture(gpu);
    }

    private static bool TryPackEntry(
        ref int packX, ref int packY, ref int rowH, int maxAtlasH,
        Texture2D tex, int index, bool isOvercast,
        float centerX, float centerY, float scale, float aerialWeight, float rotation, float flipX,
        float depthTier, ref int pendingCount)
    {
        int w = tex.Width, h = tex.Height;
        int apron = isOvercast ? 1 : 0;
        int slotW = w + apron * 2;
        if (w <= 0 || h <= 0 || slotW + AtlasPad * 2 > AtlasWidth)
            return false;

        // Reflection per cloud per frame (up to ~200 calls on a busy sky) reduced to one
        // lookup per distinct cloud texture: FNA's native handle is stable for the texture's
        // lifetime, and the cloud sprites are vanilla assets that outlive the session.
        if (!_nativeFnaPtr.TryGetValue(tex, out IntPtr fnaPtr))
        {
            fnaPtr = (IntPtr)NativeTexField.GetValue(tex);
            _nativeFnaPtr[tex] = fnaPtr;
        }
        if (fnaPtr == IntPtr.Zero) return false;
        IntPtr native = Fna3dInterop.GetNativeD3D11Resource(fnaPtr);
        if (native == IntPtr.Zero) return false;

        if (packX + slotW + AtlasPad > AtlasWidth)
        {
            packY += rowH + AtlasPad;
            packX = AtlasPad;
            rowH = 0;
        }
        if (packY + h + AtlasPad > maxAtlasH)
            return false;

        _pending[pendingCount++] = new PendingCloud
        {
            Index = index,
            IsOvercast = isOvercast,
            NativeTex = native,
            W = w,
            H = h,
            DstX = packX + apron,
            DstY = packY,
            CenterX = centerX,
            CenterY = centerY,
            Scale = scale,
            AerialWeight = aerialWeight,
            Rotation = rotation,
            FlipX = flipX,
            DepthTier = depthTier,
        };

        packX += slotW + AtlasPad;
        if (h > rowH) rowH = h;
        return true;
    }

    private static void FillCloudFrameCb(int sw, int sh)
    {
        ResolvedSkyState s = SkyTakeover.Resolved;
        RuntimeEnvironmentContext env = SkyTakeover.Env;
        SkyTakeover.GetCloudLightState(out Vector2 sunPx, out Vector2 moonPx, out float horizonY);

        float[] f = _frameF;
        // 0: Zenith.rgb + SunVisibility
        f[0] = s.Zenith.X; f[1] = s.Zenith.Y; f[2] = s.Zenith.Z; f[3] = s.SunVisibility;
        // 1: Horizon.rgb + MoonVisibility
        f[4] = s.Horizon.X; f[5] = s.Horizon.Y; f[6] = s.Horizon.Z; f[7] = s.MoonVisibility;
        // 2: SunColor.rgb + Eclipse
        f[8] = s.SunColor.X; f[9] = s.SunColor.Y; f[10] = s.SunColor.Z; f[11] = s.Eclipse;
        // 3: MoonColor.rgb + CloudAlpha (overcast)
        f[12] = s.SunColor.X * 0.55f; f[13] = s.SunColor.Y * 0.65f; f[14] = s.SunColor.Z * 0.85f;
        f[15] = env.CloudAlpha;
        // 4: CloudTint.rgb + LightningFlash
        f[16] = s.Horizon.X; f[17] = s.Horizon.Y; f[18] = s.Horizon.Z; f[19] = env.LightningFlash;
        // 5: Ambient.rgb + SpaceAtmo
        f[20] = s.Ambient.X; f[21] = s.Ambient.Y; f[22] = s.Ambient.Z; f[23] = s.SpaceAtmo;
        // 6: SunPx.xy + MoonPx.xy
        f[24] = sunPx.X; f[25] = sunPx.Y; f[26] = moonPx.X; f[27] = moonPx.Y;
        // 7: ScreenSize.xy + HorizonY + Strength
        f[28] = sw; f[29] = sh; f[30] = horizonY;
        f[31] = Math.Clamp(SkySettings.CloudReshadeStrength, 0f, 1f);
    }

    private static bool EnsureAtlasTexture(SpikeGpu gpu)
    {
        try
        {
            _fna3dDevice = _fna3dDevice != IntPtr.Zero
                ? _fna3dDevice
                : Fna3dInterop.GetFna3dDevice(Main.graphics.GraphicsDevice);
            if (_fna3dDevice == IntPtr.Zero) return false;

            IntPtr res = gpu.CloudAtlasRes, srv = gpu.CloudAtlasSrv;
            int w = gpu.CloudAtlasW, h = gpu.CloudAtlasH;
            if (res == IntPtr.Zero || srv == IntPtr.Zero || w <= 0 || h <= 0) return false;
            if (_sysTex == IntPtr.Zero || _sysRes != res || _atlasTex == null || _atlasTex.Width != w || _atlasTex.Height != h)
            {
                IntPtr nextSys = Fna3dInterop.CreateSysTexture(_fna3dDevice, res, srv);
                if (nextSys == IntPtr.Zero) return false;
                try { _atlasTex?.Dispose(); } catch { }
                _sysTex = nextSys;
                _sysRes = res;
                _atlasTex = new Texture2D(Main.graphics.GraphicsDevice, 1, 1);
                Fna3dInterop.RedirectTexture(_atlasTex, _sysTex, w, h);
            }
            return _atlasTex != null;
        }
        catch (Exception e)
        {
            if (!_errorLogged)
            {
                _errorLogged = true;
                _log?.Warn("[clouds] atlas texture wrap failed: " + e.Message);
            }
            return false;
        }
    }

    private static void DrawCloudHook(int cloudIndex, Color color, float yOffset)
    {
        if ((uint)cloudIndex < MaxClouds && _hasSlice[cloudIndex] && _atlasTex != null)
        {
            Cloud cloud = Main.cloud[cloudIndex];
            Rectangle slice = _slices[cloudIndex];
            Vector2 position = new Vector2(cloud.position.X + slice.Width * 0.5f, yOffset + slice.Height * 0.5f);
            Vector2 origin = new Vector2(slice.Width * 0.5f, slice.Height * 0.5f);
            byte a = color.A;
            Color alphaOnlyTint = new Color(a, a, a, a);
            var drawData = new DrawData(_atlasTex, position, slice, alphaOnlyTint,
                cloud.rotation, origin, cloud.scale, cloud.spriteDir);
            ModCloud modCloud = cloud.ModCloud;
            if (modCloud == null || modCloud.Draw(Main.spriteBatch, cloud, cloudIndex, ref drawData))
                drawData.Draw(Main.spriteBatch);
            return;
        }

        if (_preparedThisFrame && !_fallbackWarned && color.A > 0)
        {
            Cloud fc = (uint)cloudIndex < MaxClouds ? Main.cloud[cloudIndex] : null;
            if (fc != null && fc.Alpha > 0.004f)
            {
                _fallbackWarned = true;
                _log?.Warn($"[clouds] DrawCloud fallback idx={cloudIndex} active={fc.active} type={fc.type} alpha={fc.Alpha:F3} scale={fc.scale:F2} pos={fc.position}");
            }
        }
        if (_origDrawCloud != null)
        {
            _origDrawCloud(cloudIndex, color, yOffset);
            return;
        }

        Cloud cl = Main.cloud[cloudIndex];
        Texture2D tex = TextureAssets.Cloud[cl.type]?.Value;
        if (tex == null) return;
        var pos = new Vector2(cl.position.X + tex.Width * 0.5f, yOffset + tex.Height * 0.5f);
        var src = new Rectangle(0, 0, tex.Width, tex.Height);
        var org = new Vector2(tex.Width * 0.5f, tex.Height * 0.5f);
        var dd = new DrawData(tex, pos, src, color, cl.rotation, org, cl.scale, cl.spriteDir);
        ModCloud mc = cl.ModCloud;
        if (mc == null || mc.Draw(Main.spriteBatch, cl, cloudIndex, ref dd))
            dd.Draw(Main.spriteBatch);
    }

    private static void DrawCloudBgHook(
        SpriteBatch sb, Texture2D origTex, Vector2 pos, Rectangle? src, Color color,
        float rot, Vector2 origin, float scale, SpriteEffects fx, float layerDepth, int slot)
    {
        if ((uint)slot < BgCloudSlots && _hasBgSlice[slot] && _atlasTex != null)
        {
            byte a = color.A;
            Color alphaOnlyTint = new Color(a, a, a, a);
            sb.Draw(_atlasTex, pos, _bgSlices[slot], alphaOnlyTint, rot, origin, scale, fx, layerDepth);
            return;
        }
        sb.Draw(origTex, pos, src, color, rot, origin, scale, fx, layerDepth);
    }
}
