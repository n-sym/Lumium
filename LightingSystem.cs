using MonoMod.Cil;
using Mono.Cecil.Cil;
using System;
using System.IO;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.ID;
using Terraria.Graphics;
using Terraria.GameContent;
using Terraria.Graphics.Light;
using Terraria.ModLoader;
using Terraria.UI;
using RadianceCascadesTML.Gpu;
using static RadianceCascadesTML.ConfigIdx;

namespace RadianceCascadesTML;

/// <summary>
/// RC 光照引擎 — 全部跑在 FNA 自己的 D3D11 设备/立即上下文上(无 D3D12):
///  1. RenderTiles/2/Walls detour 期间把 Lighting 光查询族全部置白
///     → vanilla 的 RT 里是"无顶点色、无平滑光照"的纯 albedo
///  2. FilterManager.EndCapture:世界画面已完整(瓦片/墙/树/NPC/水/粒子)
///     → CopyResource 到我们的 SRV 纹理 → Relight.hlsl(albedo × GI 光)
///     → CopyResource 回 screenTarget1 → vanilla 继续它自己的最终合成
///     (可选)按 RT 回写:tileTarget/tile2Target/wallTarget 同样的三板斧
///  3. 实体:原版 GetColor 原样(不 hook)
///  4. 天空/水/UI:原样
/// GI 的几何/吸收率输入来自 CPU 瓦片扫描(材料语义完整);RT 提供 albedo。
/// 同一个设备意味着两个方向的拷贝都是普通 CopyResource:没有共享句柄、
/// 没有跨 API fence、没有命令队列同步。
/// </summary>
public sealed class LightingSystem : ModSystem
{
    public static Color VanillaSkyColor { get; private set; } = Color.White;
    public static Color VanillaTileColor { get; private set; } = Color.White;
    public static LightingSystem Instance { get; private set; }
    public static ModKeybind TogglePanelKeybind { get; private set; }
    /// <summary>Unbound by default (bind in Settings -> Controls): write the rolling in-memory diagnostics
    /// (RcDiag) to radiance_rts\diag_*.txt. One key, one file, no verbose logging needed.</summary>
    public static ModKeybind ExportDiagKeybind { get; private set; }

    /// <summary>The GPU facade (null until the device is bound). Used by the sky takeover to
    /// dispatch its dome pass on the same D3D11 device FNA renders with.</summary>
    public SpikeGpu Gpu => _gpu;

    /// <summary>
    /// Capture Terraria's native sky/sun color before overriding, and apply SkyTakeover's
    /// background colour override when active.
    /// </summary>
    public override void ModifySunLightColor(ref Color tileColor, ref Color backgroundColor)
    {
        // SetBackColor runs BEFORE ApplyColorOfTheSkiesToTiles -> ModifySunLightColor, so when
        // SkyTakeover is active, backgroundColor is already overwritten with s.SkyColor. Always
        // record the true untinted vanilla sky color from SkyTakeover.RawVanillaSkyColor.
        VanillaSkyColor = Sky.SkyTakeover.Active
            ? Sky.SkyTakeover.RawVanillaSkyColor
            : backgroundColor;
        VanillaTileColor = tileColor;

        if (Sky.SkyTakeover.ArmsWritesBackground)
        {
            backgroundColor = Sky.SkyTakeover.OverrideBackground(backgroundColor);
        }
    }

    private volatile bool _unloaded;
    private bool _mainThreadInitRan;
    private bool _enabled;
    private bool _albedoMode;
    private bool _bypassAlbedo;
    private bool ShouldWhiteLight => _albedoMode && !_bypassAlbedo;
    public static bool AlbedoModeActive => Instance != null && Instance._albedoMode && !Main.gameMenu;
    private SpikeGpu _gpu;
    private float _probeGx = float.NaN, _probeGy;
    /// <summary>Render the whole world as unlit albedo: the GI pass in EndCapture then
    /// supplies all lighting. Together with the forced screen capture this is the
    /// SharpPort structure (albedo * irradiance).</summary>
    private static readonly bool SkipVanillaWorldLight = true;

    private int _lastScreenW, _lastScreenH;

    private int _tickCount;
    private long _lastRunFrameStamp;
    /// <summary>0 = not armed yet, -1 = done, otherwise a TickCount64 deadline (RCTML_DIAG).</summary>
    private long _diagAutoExportAt;
    private static readonly bool _diagEnvEnabled = Environment.GetEnvironmentVariable("RCTML_DIAG") == "1";
    private static readonly bool _autotestEnvEnabled = Environment.GetEnvironmentVariable("RC_AUTOTEST") == "1";
    internal string DiagConfigSummary() => _gpu?.DiagConfigSummary();
    internal bool DumpFinalPng(string fullPath) => _gpu?.DumpFinalPng(fullPath) ?? false;
    private long _startTimeTicks;
    private bool _firstFrameLogged;
    private GraphicsDevice _resetDevice;
    private LegacyGameInterfaceLayer _uiPanelLayer;
    private IntPtr _fna3dDevice;

    private readonly System.Collections.Generic.Dictionary<string, byte[]> _preloadedShaders =
        new(StringComparer.OrdinalIgnoreCase);

    private void PreloadCompiledShaders()
    {
        _preloadedShaders.Clear();
        foreach (string entry in Mod.GetFileNames())
        {
            if (!entry.StartsWith("Shaders/compiled/", StringComparison.OrdinalIgnoreCase)
                || !entry.EndsWith(".cso", StringComparison.OrdinalIgnoreCase))
                continue;
            using var s = Mod.GetFileStream(entry);
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            _preloadedShaders[Path.GetFileName(entry)] = ms.ToArray();
        }
    }

    public override void Load()
    {
        RadianceCascadesTML.EnsureWindows();
        if (Main.dedServ)
        {
            Mod.Logger.Info("[rc] dedicated server - disabled");
            return;
        }
        if (Environment.GetEnvironmentVariable("RC_DISABLE") == "1")
        {
            Mod.Logger.Info("[rc] RC_DISABLE=1 - disabled");
            return;
        }
        _unloaded = false;
        _mainThreadInitRan = false;
        Instance = this;
        TogglePanelKeybind = KeybindLoader.RegisterKeybind(Mod, "ToggleSettingsPanel", Microsoft.Xna.Framework.Input.Keys.F6);
        ExportDiagKeybind = KeybindLoader.RegisterKeybind(Mod, "ExportDiagnostics", Microsoft.Xna.Framework.Input.Keys.None);

        // Preload all compiled shaders sequentially on this loader worker before Main.QueueMainThreadAction
        // so Main Thread never touches Mod.GetFileStream while ModContent.Load / LocalizationLoader reads the .tmod.
        PreloadCompiledShaders();

        Main.QueueMainThreadAction(() =>
        {
            if (_unloaded) return;
            try
            {
                _mainThreadInitRan = true;
                BindGpu();
                InitGpu();
                _enabled = true;
                On_Main.DoDraw += OnDoDraw;
                On_Main.DoDraw_UpdateCameraPosition += OnUpdateCameraPositionHook;
                On_Main.DoDraw_WallsTilesNPCs += OnWallsTilesNPCs;
                // named methods: --= with a fresh lambda is a silent no-op
                On_Main.RenderTiles += OnRenderTilesHook;
                On_Main.RenderTiles2 += OnRenderTiles2Hook;
                On_Main.RenderWalls += OnRenderWallsHook;
                On_Main.RenderWater += OnRenderWaterHook;
                On_Main.RenderBackground += OnRenderBackgroundHook;
                On_WaterfallManager.Draw += OnWaterfallDrawHook;
                Terraria.GameContent.Drawing.On_TileDrawing.PostDrawTiles += OnPostDrawTilesHook;
                Terraria.GameContent.Drawing.IL_TileDrawing.DrawTiles_EmitParticles += IlEmitParticlesHook;
                // vanilla's void mask is re-rasterised at the 15 Hz layer cadence from a
                // light field that keeps changing, so the black patches blink
                On_Main.RenderBlack += OnRenderBlackHook;
                On_Main.DrawPlayers_BehindNPCs += OnDrawPlayersBehindNPCsHook;
                On_Main.DoDraw_DrawNPCsOverTiles += OnDrawNPCsOverTilesHook;
                On_Main.DrawCachedNPCs += OnDrawCachedNPCsHook;
                On_Main.DrawSuperSpecialProjectiles += OnDrawSuperSpecialProjectilesHook;
                On_Main.DrawCachedProjs += OnDrawCachedProjsHook;
                On_Main.DrawProjectiles += OnDrawProjectilesHook;
                On_Main.DrawPlayers_AfterProjectiles += OnDrawPlayersAfterProjectilesHook;
                On_Main.DrawItems += OnDrawItemsHook;
                On_Main.DrawGore += OnDrawGoreHook;
                On_Gore.GetAlpha += OnGoreGetAlphaHook;
                On_Main.DrawNPCDirect += OnDrawNPCDirectHook;
                On_Main.DrawProjDirect += OnDrawProjDirectHook;
                On_Main.DrawRain += OnDrawRainHook;
                On_Main.DrawDust += OnDrawDustHook;
                On_Dust.GetAlpha += OnDustGetAlphaHook;
                InstallLightWhiteDetour();
                // Collection point for the vertex-stealing route: one hook per batch flush, which
                // is where the batch array is complete. See TileVertexCapture for why not End/Draw.
                TileVertexCapture.Install();
                // Removes vanilla's 9x-per-tile slice draw, which exists only to interpolate
                // light - and light is forced to white here, so the nine slices are identical.
                // Fails closed: it stays off unless a startup audit proves it pixel-safe.
                TileDrawFastPath.Install(Mod.Logger.Info);
                // The update half of the frame. Cpu_TotalFrame only ever covered DoDraw, so the
                // ~24 ms CPU number this mod was started for had nowhere to show up in the log.
                UpdateTimer.Install(Mod.Logger.Info);
                // Vanilla's light propagation: the one remaining candidate for a multi-ms win,
                // and the two numbers that decide whether it can be removed (area) or has to
                // stay (minimap export).
                //
                // ORDER MATTERS. Both classes hook LightingEngine.ProcessArea, and MonoMod chains
                // same-method detours so the LAST installed one is the outermost. The probe must
                // therefore be installed FIRST (innermost): then the throttle's wrapper can skip
                // `orig` without the probe ever seeing the call. Installed the other way round,
                // every skipped call was still timed - as a ~0 ms ProcessArea - so in albedo mode
                // (where 3 of 4 calls are skipped) the probe reported a fake near-zero average
                // instead of the true cost of the calls that actually ran.
#if RC_DEV_TOOLS
                LightingEngineProbe.Install(Mod.Logger.Info);
#endif
                VanillaLightThrottle.Install(Mod.Logger.Info);
                // Which parts of the world changed. REPORT ONLY for now: nothing consumes it
                // yet, so a miss cannot produce a visual artefact.
                DirtyTiles.Install(Mod.Logger.Info);
                // The dirty-rectangle executor: persistent layer targets (Clear suppressed),
                // scissor-confined repaint, integer-texel scroll. Panel row [37], default OFF.
                PatchScope.Install(Mod.Logger.Info);
                DynamicLightCapture.Install();
                DynamicLightCapture.Enabled = true;
                VanillaLightStripper.Install(Mod.Logger.Info, Mod.Logger.Warn);
                On_Main.InitTargets_int_int += OnInitTargetsHook;
                RequestReinitTargets(true);   // INIT: needs the targets before the first frame
                Mod.Logger.Info("[rc] INIT OK - RT takeover active"
                    + (RcLog.Verbose ? " | VERBOSE logging (RCTML_VERBOSE=1): every line at full rate" : ""));
            }
            catch (Exception e)
            {
                Mod.Logger.Warn($"[rc] INIT FAILED - mod disabled gracefully: {e}");
                _enabled = false;
                // Full rollback: whatever the try block installed before throwing must not
                // stay attached (the old catch only disposed the GPU side, leaving hooks,
                // subsystem detours and QualityPanel callbacks live on a disabled mod).
                QualityPanel.OnChanged = null;
                QualityPanel.OnMaterialChanged = null;
                QualityPanel.OnMaterialMappingChanged = null;
                Instance = null;
                UnhookAndUninstall();
                TeardownGpuOnMainThread();
            }
        });
    }

    private int _tilesX = 176, _tilesY = 120, _giW = 352, _giH = 240;
    private static int _lastAppliedMargin = 20;
    private static int _lastAppliedPrec = 2;

    /// <summary>Vanilla's own InitTargets(int,int). Only used on unload, to hand the world
    /// render targets back at vanilla sizes (our hook is already removed by then).</summary>
    private static readonly MethodInfo _mainInitTargetsMethod = typeof(Main).GetMethod("InitTargets",
        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
        new Type[] { typeof(int), typeof(int) });

    /// <summary>
    /// Re-apply the GI grid and reallocate every world render target immediately.
    ///
    /// This used to go through <c>_mainInitTargetsMethod?.Invoke(...)</c>, i.e. vanilla's
    /// protected InitTargets via reflection. When that MethodInfo could not be resolved the
    /// '?.' turned the whole rebuild into a silent no-op - no exception, no log - so moving
    /// the precision slider changed nothing at all. It also dragged along side effects we
    /// immediately undid (offScreenRange = 192, ReleaseTargets(), screenTarget recreation).
    /// Now the resize runs our own code path directly, and logs what it did.
    /// </summary>
    public static void RequestReinitTargets() => RequestReinitTargets(false);

    /// <summary>
    /// Ask for the grid + every world render target to be rebuilt.
    ///
    /// DEBOUNCED on purpose. Precision and light-margin are sliders, and a slider fires one
    /// value change per pixel of travel; each change used to rebuild immediately (all GI
    /// textures, the layer G-buffers, plus <c>Main.renderNow = true</c>). Measured in one
    /// 10-minute session: 48 rebuilds, 9 of them inside a single second - that is a hitch
    /// storm, and it is invisible in every average because each hitch is one frame long.
    ///
    /// Instead the request is latched and honoured once, 250 ms after the last change, from
    /// the frame tick. The pass that the sliders control is identical either way; only the
    /// number of reallocations changes.
    /// </summary>
    public static void RequestReinitTargets(bool immediate)
    {
        if (Main.instance == null || Main.screenWidth <= 0 || Main.screenHeight <= 0) return;
        if (Instance == null) return;
        _reinitPending = true;
        _reinitDue = Environment.TickCount64 + ReinitDebounceMs;
        if (immediate) TickPendingReinit(force: true);
    }

    private const int ReinitDebounceMs = 250;
    private static bool _reinitPending;
    private static long _reinitDue;

    /// <summary>True physical world backbuffer size, unaffected by Terraria's temporary
    /// UIScale mutation of Main.screenWidth/screenHeight inside ModifyInterfaceLayers.</summary>
    internal static (int W, int H) GetWorldScreenSize()
    {
        var pp = Main.graphics?.GraphicsDevice?.PresentationParameters;
        if (pp != null && pp.BackBufferWidth > 0 && pp.BackBufferHeight > 0)
            return (pp.BackBufferWidth, pp.BackBufferHeight);
        return (Main.screenWidth, Main.screenHeight);
    }

    /// <summary>Schedule any pending debounced reinit to run on the very next RunFrame
    /// (zero 250ms wait, outside UI SpriteBatch and UIScale-mutated screenWidth).</summary>
    internal static void FlushPendingReinitNextFrame()
    {
        if (_reinitPending)
            _reinitDue = 0;
    }

    /// <summary>Run a latched rebuild once the sliders have been still for
    /// <see cref="ReinitDebounceMs"/>. Called every frame; does nothing when idle.</summary>
    internal static void TickPendingReinit(bool force = false)
    {
        if (!_reinitPending) return;
        long now = Environment.TickCount64;
        if (!force && now < _reinitDue) return;
        _reinitPending = false;
        ReinitTargetsNow();
    }

    private static void ReinitTargetsNow()
    {
        var inst = Instance;
        if (inst == null) return;
        var (sw, sh) = GetWorldScreenSize();
        if (Main.instance == null || sw <= 0 || sh <= 0) return;
        try
        {
            inst.ApplyGridAndTargets(sw, sh);
        }
        catch (Exception ex)
        {
            ModContent.GetInstance<LightingSystem>()?.Mod?.Logger?.Warn($"[rc] ReinitTargets failed: {ex}");
        }
    }

    private void OnInitTargetsHook(On_Main.orig_InitTargets_int_int orig, Main self, int width, int height)
    {
        // Vanilla bookkeeping first (targetSet, screenTarget/screenTargetSwap at backbuffer
        // size, ReleaseTargets of the previous generation), then impose the GI grid.
        orig(self, width, height);
        GpuAutoConfig.OnResolutionChanged(width, height);
        ApplyGridAndTargets(width, height);
    }

    /// <summary>
    /// The camera translation T on one axis, in px: <c>W/2 - (W/2)/zoom</c>.
    ///
    /// This is the whole reason the layer RTs must be <c>screen + 2*offScreenRange</c> rather
    /// than <c>screen/zoom + 2*offScreenRange</c>. SpriteViewMatrix.Rebuild sets
    /// <c>_translation = viewport*0.5 - viewport*0.5/zoom</c> (SpriteViewMatrix.cs:228-232), and
    /// the composite blits a layer through <c>Main.Transform</c>, so the world pixel that lands
    /// on screen x=0 is <c>screenPosition + T</c>, not <c>screenPosition</c>. Tile sprites, on the
    /// other hand, are emitted at <c>world - screenPosition + offScreenRange</c>, so layer content
    /// starts T px LEFT of the visible edge. Spend that T out of the right/bottom side and the
    /// margins become (off+T, off-T): at off=320, zoom=1.333 that is (640, 0) - the right and
    /// bottom edges sit exactly on the render target boundary and get clamped, while the left and
    /// top look fine. Adding T/16 tiles to the margin restores off+T on all four sides, which is
    /// exactly vanilla's <c>width += offScreenRange*2</c> (Main.cs:75280-75281).
    /// </summary>
    private static int GapTilesX(int width, float zoom)
        => (int)MathF.Ceiling(MathF.Max(0f, width * 0.5f - width * 0.5f / Math.Clamp(zoom, 0.5f, 4f)) / 16f);

    private static int GapTilesY(int height, float zoom)
        => (int)MathF.Ceiling(MathF.Max(0f, height * 0.5f - height * 0.5f / Math.Clamp(zoom, 0.5f, 4f)) / 16f);

    /// <summary>
    /// Solve the GI grid for this screen/zoom/precision/margin and reallocate every world
    /// render target at that size. Shared by public flips of the panel (RequestReinitTargets)
    /// and by vanilla's own InitTargets hook, so a precision or margin change takes exactly
    /// the same path as a resolution change.
    /// </summary>
    private void ApplyGridAndTargets(int width, int height)
    {
        _reinitPending = false;
        float zoom = Main.GameViewMatrix?.Zoom.X ?? 1f;
        int p = Math.Clamp((int)MathF.Round(QualityPanel.Values[PrecisionRow]), 1, 8);
        int margin = Math.Clamp((int)MathF.Round(QualityPanel.Values[LightMarginRow]), 12, 64);
        bool autoHierarchy = QualityPanel.Values[AutoHierarchyRow] > 0.5f;
        int mergeFix = Math.Clamp((int)MathF.Round(QualityPanel.Values[BilinearFixRow]), 0, 4);
        bool classic4x = QualityPanel.Values[Classic4xRow] > 0.5f;
        float interval = autoHierarchy
            ? QualityPanel.TierIntervalFor(p)
            : Math.Clamp(QualityPanel.Values[CascadeIntervalRow], 1.0f, 4.0f);
        _lastAppliedMargin = margin;
        _lastAppliedPrec = p;

        var (tilesX, tilesY, giW, giH, cascadeCount, maxAtlasShift) =
            GiConfig.SolveOptimalRcGridAndCascades(width, height, zoom, p, interval,
                margin + GapTilesX(width, zoom),
                maxWorldW: GiConfig.MaxWorldTilesW, maxWorldH: GiConfig.MaxWorldTilesH,
                lightMarginTilesY: margin + GapTilesY(height, zoom),
                mergeFixMode: mergeFix, classic4x: classic4x);

        if (autoHierarchy)
        {
            QualityPanel.Values[CascadeCountRow] = cascadeCount;
            QualityPanel.Values[CascadeIntervalRow] = interval;
        }

        _tilesX = tilesX;
        _tilesY = tilesY;
        _giW = giW;
        _giH = giH;

        int targetW = tilesX * 16;
        int targetH = tilesY * 16;

        // offScreenRange is the *composite anchor* offset, i.e. the panel margin - NOT the RT
        // margin. The RT ends up (margin + T) px larger than the visible window on every side,
        // because the solve above was handed margin + T/16 tiles. Deriving offScreenRange from
        // the solved tile count instead (as this used to) folded T into the anchor as well and
        // double-counted it.
        int offscreen = Math.Max(12, margin) * 16;
        Main.offScreenRange = offscreen;

        var inst = Main.instance;
        var gd = inst?.GraphicsDevice;
        if (gd != null)
        {
            var bbFmt = gd.PresentationParameters.BackBufferFormat;
            Main.waterTarget?.Dispose();
            Main.waterTarget = new RenderTarget2D(gd, targetW, targetH, false, bbFmt, DepthFormat.None);
            inst.backWaterTarget?.Dispose();
            inst.backWaterTarget = new RenderTarget2D(gd, targetW, targetH, false, bbFmt, DepthFormat.None);
            inst.blackTarget?.Dispose();
            inst.blackTarget = new RenderTarget2D(gd, targetW, targetH, false, bbFmt, DepthFormat.None);
            inst.tileTarget?.Dispose();
            inst.tileTarget = new RenderTarget2D(gd, targetW, targetH, false, bbFmt, DepthFormat.None);
            inst.tile2Target?.Dispose();
            inst.tile2Target = new RenderTarget2D(gd, targetW, targetH, false, bbFmt, DepthFormat.None);
            inst.wallTarget?.Dispose();
            inst.wallTarget = new RenderTarget2D(gd, targetW, targetH, false, bbFmt, DepthFormat.None);
            inst.backgroundTarget?.Dispose();
            inst.backgroundTarget = new RenderTarget2D(gd, targetW, targetH, false, bbFmt, DepthFormat.None);
            _tileTargetAlt?.Dispose(); _tileTargetAlt = null;
            _wallTargetAlt?.Dispose(); _wallTargetAlt = null;
            _blackTargetClean = false;
            _blackTargetCleanRef = null;
            // Drop borrowed D3D11 SRVs/RTVs (including ping-pong alt SRVs and ClearView RTVs)
            // immediately so disposed FNA world RTs are neither pinned in VRAM nor aliased if
            // a recreated texture reuses a freed native address.
            _gpu?.InvalidateNativeCaches();
        }
        else
        {
            Mod.Logger.Warn("[rc] ApplyGridAndTargets: no GraphicsDevice, render targets NOT resized");
        }

        _gpu?.ResizeGiDomain(tilesX, tilesY, giW, giH, cascadeCount, maxAtlasShift);
        if (_gpu != null)
        {
            try { _gpu.ApplySettings(QualityPanel.Values); }
            catch (Exception e) { Mod.Logger.Warn($"[rc] ApplySettings after the target resize failed: {e}"); }
        }

        // Immediately sync all scene layer anchors to match the new offScreenRange:
        if (Main.screenPosition != Vector2.Zero)
        {
            Vector2 anchor = Main.screenPosition - new Vector2(Main.offScreenRange, Main.offScreenRange);
            Main.sceneTilePos = anchor;
            Main.sceneWallPos = anchor;
            Main.sceneBackgroundPos = anchor;
            Main.sceneTile2Pos = anchor;
            Main.sceneWaterPos = anchor;

            DrawCaptureSystem.EndPass();
            DrawCaptureSystem.RefreshAnchors();
            for (int i = 0; i < LayerGbuffer.LayerCount; i++)
            {
                DrawCaptureSystem.PushAnchorVec[i] = anchor;
            }
            DrawCaptureSystem.DynAnchor = anchor;
        }

        // Force vanilla to immediately redraw all layers on the very next frame:
        Main.renderNow = true;
        Main.screenLastPosition = Main.screenPosition;

        ManagedRtDispatcher.MarkDirty();
        // Grid/RT/GI-domain rebuild: every cached chain input is stale by construction.
        _lastGiValid = false;

        // slack = camera travel (px) the layer can absorb before the composite runs off the
        // edge of its own render target, measured in the frame Matrix.CreateOrthographicOffCenter
        // uses for the composite. The RT is drawn at -offScreenRange, so it must be at least
        // screenWidth + 2*offScreenRange wide to leave offScreenRange of margin on BOTH sides;
        // anything beyond that is headroom for deferred passes. A negative value means the target
        // is smaller than what it is composited over - a strip of screen with no world in it.
        int slackX = targetW - width - offscreen;
        int slackY = targetH - height - offscreen;
        Mod.Logger.Info($"[rc] InitTargets: {width}x{height} -> Grid {tilesX}x{tilesY} (RT {targetW}x{targetH}), GI {giW}x{giH}, prec={p}, " +
                        $"margin={margin}, T=({width * 0.5f - width * 0.5f / Math.Clamp(zoom, 0.5f, 4f):F0}," +
                        $"{height * 0.5f - height * 0.5f / Math.Clamp(zoom, 0.5f, 4f):F0}), offScreenRange={offscreen}, slack={slackX}x{slackY}px");
        if (slackX < 64 || slackY < 64)
            Mod.Logger.Warn($"[rc] InitTargets: drift headroom is only {slackX}x{slackY}px - the composite can run " +
                            $"past the edge of the layer RT. Raise `Light margin` or lower offScreenRange.");
    }

    public override void OnWorldLoad()
    {
        RcProfiler.ResetStats();
        RcDiag.Reset();
    }

    public override void OnWorldUnload()
    {
        RcProfiler.BreakContinuity();
        RcDiag.BreakContinuity();
        RcDiag.ClearNotices();   // a queued dump line must not surface in the next world
        GpuAutoConfig.FlushSave();
        _dynPushPending = false;
        // Cross-world hygiene: the change grids must rebuild at the new world's size (the
        // old grid silently dropped every mark past its bounds), the capture caches must
        // not keep referencing the old world's paint-system textures, and the static
        // emitter scan must not carry glowing objects over from the old world.
        DirtyTiles.OnWorldUnloaded();
        DrawCaptureSystem.Reset();
        _gbufferStarted = false;
        _lastGiValid = false;                 // no cached light field survives a world change
        ManagedRtDispatcher.OnWorldUnloaded(); // GameUpdateCount restarts: re-seed the tick clock
        DynamicLightCapture.ResetWorld();
        QualityPanel.ResetMaterialInspector();
        PathBench.OnWorldUnload();
    }

    public override void Unload()
    {
        _unloaded = true;
        _preloadedShaders.Clear();
        TogglePanelKeybind = null;
        ExportDiagKeybind = null;
        _uiPanelLayer = null;
        GpuAutoConfig.FlushSave();
        PathBench.Unload();
        QualityPanel.Unload();
        Ui.UiInput.Reset();
        PbrMaterialRegistry.Unload();
        UnhookAndUninstall();
        Fna3dInterop.Reset();
        _albedoMode = false;
        _dynPushPending = false;
        // Reset the one-shot log latches too: a reload (mod disable/enable) reuses the same static
        // storage, and a latch left set silently swallowed the "blackTarget neutralised" line.
        _blackLayerLogged = false;
        Instance = null;
        TeardownGpuOnMainThread();
    }

    /// <summary>Undo one subsystem without letting its failure skip the rest: this is also
    /// the init-failure rollback path, and a throwing Uninstall used to leave every subsystem
    /// after it installed.</summary>
    private void TearDown(string what, Action step)
    {
        try { step(); }
        catch (Exception e) { Mod.Logger.Warn($"[rc] unload: {what} failed: {e.Message}"); }
    }

    /// <summary>Every hook and subsystem Unload tears down; also the init-failure rollback
    /// path. All of the Uninstall methods are idempotent, so this stays safe even when init
    /// failed before a subsystem was ever installed.</summary>
    private void UnhookAndUninstall()
    {
        TearDown("screen GI", UninstallScreenGi);
        On_Main.DoDraw -= OnDoDraw;
        On_Main.DoDraw_UpdateCameraPosition -= OnUpdateCameraPositionHook;
        On_Main.DoDraw_WallsTilesNPCs -= OnWallsTilesNPCs;
        On_Main.RenderTiles -= OnRenderTilesHook;
        On_Main.RenderTiles2 -= OnRenderTiles2Hook;
        On_Main.RenderWalls -= OnRenderWallsHook;
        On_Main.RenderWater -= OnRenderWaterHook;
        On_Main.RenderBackground -= OnRenderBackgroundHook;
        On_WaterfallManager.Draw -= OnWaterfallDrawHook;
        Terraria.GameContent.Drawing.IL_TileDrawing.DrawTiles_EmitParticles -= IlEmitParticlesHook;
        Terraria.GameContent.Drawing.On_TileDrawing.PostDrawTiles -= OnPostDrawTilesHook;
        On_Main.RenderBlack -= OnRenderBlackHook;
        On_Main.DrawPlayers_BehindNPCs -= OnDrawPlayersBehindNPCsHook;
        On_Main.DoDraw_DrawNPCsOverTiles -= OnDrawNPCsOverTilesHook;
        On_Main.DrawCachedNPCs -= OnDrawCachedNPCsHook;
        On_Main.DrawSuperSpecialProjectiles -= OnDrawSuperSpecialProjectilesHook;
        On_Main.DrawCachedProjs -= OnDrawCachedProjsHook;
        On_Main.DrawProjectiles -= OnDrawProjectilesHook;
        On_Main.DrawPlayers_AfterProjectiles -= OnDrawPlayersAfterProjectilesHook;
        On_Main.DrawItems -= OnDrawItemsHook;
        On_Main.DrawGore -= OnDrawGoreHook;
        On_Gore.GetAlpha -= OnGoreGetAlphaHook;
        On_Main.DrawNPCDirect -= OnDrawNPCDirectHook;
        On_Main.DrawProjDirect -= OnDrawProjDirectHook;
        On_Main.DrawRain -= OnDrawRainHook;
        On_Main.DrawDust -= OnDrawDustHook;
        On_Dust.GetAlpha -= OnDustGetAlphaHook;
        TearDown("light-white detour", UninstallLightWhiteDetour);
        TearDown("dirty tiles", () => DirtyTiles.Uninstall());
        // Reverse of the install order (probe first, throttle second): the outermost detour is
        // removed first, so the throttle wrapper is never left pointing at a removed probe.
        TearDown("vanilla light throttle", () => VanillaLightThrottle.Uninstall());
#if RC_DEV_TOOLS
        TearDown("lighting engine probe", () => LightingEngineProbe.Uninstall());
#endif
        TearDown("update timer", () => UpdateTimer.Uninstall());
        TearDown("vertex capture", () => TileVertexCapture.Uninstall());
        TearDown("tile fast path", () => TileDrawFastPath.Uninstall());
        PatchScope.NativeShift = null;
        PatchScope.NativeShiftSwap = null;
        PatchScope.NativeEraseRect = null;
        PatchScope.ShiftCompanion = null;
        TearDown("patch scope", () => PatchScope.Uninstall());
        TearDown("RT scroll", () => RtScroll.Reset());
        TearDown("dynamic light capture", () => DynamicLightCapture.Uninstall());
        TearDown("tile emit mask cache", () => TileEmitMaskCache.Clear());
        TearDown("capture system", () => DrawCaptureSystem.Reset());
        TearDown("vanilla light stripper", () => VanillaLightStripper.Uninstall());
        On_Main.InitTargets_int_int -= OnInitTargetsHook;
    }

    /// <summary>Restore vanilla RT sizes and dispose the D3D11 resources on the MAIN thread:
    /// Mod.Unload runs on tML's loading thread (ModLoader.BeginLoad -> Task.Run) while the
    /// main thread keeps rendering, and the immediate context is not thread-safe there. The
    /// queued action keeps the mod assembly alive until it runs - tML's defensive unload
    /// retries the ALC release until then. On a game-exit unload the pump may stop first;
    /// that only leaves the objects to the process teardown, same as a crash would.</summary>
    private void TeardownGpuOnMainThread()
    {
        var logger = Mod.Logger;
        var gd = Main.instance?.GraphicsDevice;
        bool restore = _mainThreadInitRan && !Main.dedServ && gd != null && !gd.IsDisposed;
        var initTargets = _mainInitTargetsMethod;
        _mainThreadInitRan = false;
        Main.QueueMainThreadAction(() =>
        {
            if (_resetDevice != null)
            {
                try { _resetDevice.DeviceReset -= OnGraphicsDeviceReset; } catch { }
                _resetDevice = null;
            }
            if (restore)
            {
                try
                {
                    if (initTargets != null)
                        initTargets.Invoke(Main.instance, new object[] { Main.screenWidth, Main.screenHeight });
                    else
                    {
                        Main.offScreenRange = 192;
                        logger.Warn("[rc] teardown: Main.InitTargets(int,int) not found; " +
                                    "vanilla will resize the RTs on its next InitTargets");
                    }
                }
                catch (Exception e)
                {
                    Main.offScreenRange = 192;
                    logger.Warn("[rc] teardown: restoring vanilla RT sizes failed: " + e.Message);
                }
            }
            try { _weatherCapture?.Dispose(); } catch { }
            _weatherCapture = null;
            try { _bgWeatherCapture?.Dispose(); } catch { }
            _bgWeatherCapture = null;
            try { _ourCapture?.Dispose(); } catch { }
            _ourCapture = null;
            try { _tileTargetAlt?.Dispose(); } catch { }
            _tileTargetAlt = null;
            try { _wallTargetAlt?.Dispose(); } catch { }
            _wallTargetAlt = null;
            _blackTargetClean = false;
            _blackTargetCleanRef = null;
            SafeDispose();
        });
    }

    private void OnGraphicsDeviceReset(object sender, EventArgs e)
    {
        if (_unloaded) return;
        DrawCaptureSystem.OnDeviceReset();
        TileEmitMaskCache.Clear();
        _gbufferStarted = false;
        Sky.CloudReshader.OnDeviceReset();
        Sky.SkyTakeover.OnDeviceReset();
        _lastGiValid = false;   // device reset: every cached GI target is gone or recreated
        _blackTargetClean = false;
        _blackTargetCleanRef = null;
        _gpu?.InvalidateNativeCaches();
        RequestReinitTargets(immediate: false);
    }

    // ---- GPU lifecycle ----------------------------------------------------
    private void BindGpu()
    {
        Log.Sink = s => Mod.Logger.Info(s);
        _gpu = new SpikeGpu();

        // Native fast path for the dirty-rect scroll (RtScroll.Shift): two overlap-only
        // CopySubresourceRegion calls instead of two full-target SpriteBatch quads. It reads
        // _gpu through Instance, so a later GPU re-init needs no rewiring; a null host or any
        // failure makes RtScroll fall back to its SpriteBatch implementation.
        PatchScope.NativeShift = TryNativeShift;
        PatchScope.NativeShiftSwap = TryNativeShiftSwap;
        PatchScope.NativeEraseRect = TryNativeEraseRect;
        PatchScope.ShiftCompanion = TryShiftCompanion;

        if (SkipVanillaWorldLight) Mod.Logger.Info("[rc] vanilla world lighting scoped to DoDraw (albedo world)");
        InstallScreenGi();
    }

    /// <summary>Bridge for <see cref="PatchScope.ShiftCompanion"/>: shift the GPU companion
    /// G-buffer layer in lockstep with vanilla's scrolled RT so GTile/GTile2 stay 1:1 aligned.</summary>
    private static bool TryShiftCompanion(int gpuLayer, int w, int h, int dx, int dy)
        => Instance?._gpu?.ShiftLayerGbuffer(gpuLayer, w, h, dx, dy) ?? false;

    private RenderTarget2D _tileTargetAlt;
    private RenderTarget2D _wallTargetAlt;

    /// <summary>Bridge for <see cref="PatchScope.NativeShiftSwap"/>: single-copy ping-pong scroll
    /// between vanilla's active tileTarget/wallTarget and a matching spare RenderTarget2D.</summary>
    private static RenderTarget2D TryNativeShiftSwap(int gpuLayer, RenderTarget2D rt, int dx, int dy)
    {
        var self = Instance;
        var gpu = self?._gpu;
        var inst = Main.instance;
        var gd = inst?.GraphicsDevice;
        if (self == null || gpu == null || inst == null || gd == null || rt == null || rt.IsDisposed) return null;

        bool isTile = gpuLayer == LayerGbuffer.Tile && ReferenceEquals(rt, inst.tileTarget);
        bool isWall = gpuLayer == LayerGbuffer.Wall && ReferenceEquals(rt, inst.wallTarget);
        if (!isTile && !isWall) return null;

        ref RenderTarget2D alt = ref (isTile ? ref self._tileTargetAlt : ref self._wallTargetAlt);
        if (alt == null || alt.IsDisposed || alt.Width != rt.Width || alt.Height != rt.Height || alt.Format != rt.Format)
        {
            try { alt?.Dispose(); } catch { }
            alt = new RenderTarget2D(gd, rt.Width, rt.Height, false, rt.Format, DepthFormat.None);
        }

        IntPtr srcFna = Fna3dInterop.GetTextureHandle(rt);
        IntPtr dstFna = Fna3dInterop.GetTextureHandle(alt);
        if (srcFna == IntPtr.Zero || dstFna == IntPtr.Zero) return null;
        IntPtr srcNative = Fna3dInterop.GetNativeD3D11Resource(srcFna);
        IntPtr dstNative = Fna3dInterop.GetNativeD3D11Resource(dstFna);
        if (srcNative == IntPtr.Zero || dstNative == IntPtr.Zero) return null;

        if (!gpu.TryShiftNativeRtTo(srcNative, dstNative, rt.Width, rt.Height, dx, dy))
            return null;

        RenderTarget2D newActive = alt;
        alt = rt;
        if (isTile) inst.tileTarget = newActive;
        else inst.wallTarget = newActive;
        return newActive;
    }

    /// <summary>Bridge for <see cref="PatchScope.NativeEraseRect"/>: D3D11.1 ClearView partial-rect erase.</summary>
    private static bool TryNativeEraseRect(RenderTarget2D rt, int x, int y, int w, int h)
    {
        var gpu = Instance?._gpu;
        if (gpu == null || rt == null || rt.IsDisposed) return false;
        IntPtr fna = Fna3dInterop.GetTextureHandle(rt);
        if (fna == IntPtr.Zero) return false;
        IntPtr native = Fna3dInterop.GetNativeD3D11Resource(fna);
        if (native == IntPtr.Zero) return false;
        return gpu.TryClearNativeRtRect(native, x, y, w, h);
    }

    /// <summary>Bridge for <see cref="PatchScope.NativeShift"/>: FNA RenderTarget2D -> native
    /// ID3D11Texture2D, then the GPU host's overlap-only copy.</summary>
    private static bool TryNativeShift(RenderTarget2D rt, int dx, int dy)
    {
        var gpu = Instance?._gpu;
        if (gpu == null || rt == null || rt.IsDisposed) return false;
        IntPtr fna = Fna3dInterop.GetTextureHandle(rt);
        if (fna == IntPtr.Zero) return false;
        IntPtr native = Fna3dInterop.GetNativeD3D11Resource(fna);
        if (native == IntPtr.Zero) return false;
        return gpu.TryShiftNativeRt(native, rt.Width, rt.Height, dx, dy);
    }

    private void InitGpu()
    {
        GraphicsDevice gd = Main.graphics.GraphicsDevice;
        if (gd == null)
            throw new InvalidOperationException("GraphicsDevice not ready");

        if (_resetDevice != gd)
        {
            if (_resetDevice != null)
                try { _resetDevice.DeviceReset -= OnGraphicsDeviceReset; } catch { }
            gd.DeviceReset += OnGraphicsDeviceReset;
            _resetDevice = gd;
        }

        IntPtr fna3dDevice = Fna3dInterop.GetFna3dDevice(gd);
        _fna3dDevice = fna3dDevice;
        Fna3dInterop.GetSysRenderer(fna3dDevice, out IntPtr d3dDevice, out IntPtr d3dContext);
        Mod.Logger.Info($"[rc] FNA3D device={fna3dDevice:x} d3d11 device={d3dDevice:x} ctx={d3dContext:x}");

        int w = Main.screenWidth, h = Main.screenHeight;
        _gpu.Init(
            fna3dDevice, d3dDevice, d3dContext, w, h,
            name => _preloadedShaders.TryGetValue(name, out byte[] bytes)
                ? bytes
                : throw new FileNotFoundException("Preloaded shader bytecode missing: Shaders/compiled/" + name));
        _gpu.SetEmitMaskProvider(TileEmitMaskCache.TryGetMask);
        Mod.Logger.Info($"[rc] D3D11 device on: {_gpu.AdapterName}");

        _lastScreenW = w; _lastScreenH = h;
        _startTimeTicks = DateTime.UtcNow.Ticks;
        RebindDebugTexture();
        QualityPanel.OnChanged = values =>
        {
            // Any panel interaction can change a chain input (features, exposure, fog, material
            // masks, precision...). Conservatively drop the duplicate-tick reuse for one frame
            // instead of trying to prove which rows are inert.
            _lastGiValid = false;
            // The GI master switch and the render-management rows are consumed HERE, not in
            // ApplySettings: they decide whether the mod renders at all, rather than tuning a
            // pass. _enabled already gates both halves of that decision each frame - the composite
            // (:47) and the vanilla-lighting suppression (:1183) - so flipping it is a complete
            // fallback to the unmodded renderer, which is the rollback path the refactor relies on.
            bool on = values[GiEnabledRow] > 0.5f;
            if (on != _enabled)
            {
                _enabled = on;
                if (!on)
                {
                    _albedoMode = false;
                    _bypassAlbedo = false;
                    _blackTargetClean = false;
                    _blackTargetCleanRef = null;
                    DrawCaptureSystem.Enabled = false;
                    VanillaLightStripper.Active = false;
                    DynamicLightCapture.Enabled = false;
                }
                Mod.Logger.Info($"[rc] GI {(_enabled ? "ENABLED" : "DISABLED")} - " +
                    (_enabled
                        ? "compositing our light field again"
                        : "fallback: no composite, vanilla lighting restored"));
            }
            if (values[AutoHierarchyRow] > 0.5f)
            {
                QualityPanel.AutoSolveHierarchy();
            }
            bool precChanged = Math.Clamp((int)MathF.Round(values[PrecisionRow]), 1, 8) != _lastAppliedPrec;
            bool marginChanged = Math.Clamp((int)MathF.Round(values[LightMarginRow]), 12, 64) != _lastAppliedMargin;
            bool needDomainRebuild = precChanged || marginChanged;
            bool prevSubTileEmit = DynamicLightCapture.UseSubTileStaticEmit;
            try { _gpu?.ApplySettings(values, deferGiResize: needDomainRebuild); }
            catch (Exception e) { Mod.Logger.Warn($"[rc] applying the new settings failed: {e}"); }
            if ((values[SubTileEmittersRow] > 0.5f) != prevSubTileEmit)
            {
                Main.renderNow = true;
                ManagedRtDispatcher.MarkDirty();
                Mod.Logger.Info($"[rc] sub-tile emitters {(values[SubTileEmittersRow] > 0.5f ? "ENABLED" : "DISABLED")} (forcing world layer redraw)");
            }
            // The BgDeTint row was retired outright (see VanillaLightStripper). There is no
            // "penumbra on background" row: the cascades already produce the penumbra, and a
            // term for it double-darkened the walls (see Relight.hlsl branch B). "Layer debug"
            // also needs no row - the "Relight view" row already selects debug view 7, which
            // is the layer-tag picture.
            PbrMaterialRegistry.SetSourceCompression(values[SourceSoftCompressRow] > 0.5f);
            float scale = values[SourceScaleRow];
            float knee = values[SourceKneeRow];
            float shoulder = values[SourceShoulderRow];
            float sat = values[SourceSaturationRow];
            PbrMaterialRegistry.SetSourceMapping(scale, knee, shoulder, sat);
            int newPrec = Math.Clamp((int)MathF.Round(values[PrecisionRow]), 1, 8);
            if (newPrec != _lastAppliedPrec)
            {
                Mod.Logger.Info($"[rc] precision {_lastAppliedPrec} -> {newPrec} (rebuilding world RTs + GI domain)");
                _lastAppliedPrec = newPrec;
                RequestReinitTargets();
                ManagedRtDispatcher.MarkDirty();
            }
            // Turning strip scrolling ON from the panel while RT management is Vanilla must
            // actually activate it: Vanilla mode passes every world layer through, so the scroll
            // row would otherwise be a dead switch. Promote to Adaptive ("增量绘制") on the rising
            // edge only - not on the initial env/persisted push (that would break RC_RT_MODE=0 A/B
            // runs) and not when the user deliberately selects Vanilla while strip scroll stays on.
            bool scrollOn = values[ScrollWorldRtsRow] > 0.5f;
            bool scrollFlipOn = scrollOn && !_lastScrollOn;
            _lastScrollOn = scrollOn;
            if (_settingsSeeded && scrollFlipOn && values[RtManagementRow] < 0.5f)
            {
                values[RtManagementRow] = 2f;
                Mod.Logger.Info("[rc] tile strip scroll enabled from panel: RT management auto-promoted " +
                    "to Adaptive (incremental)");
            }
            var newMode = (RtManagementMode)(int)Math.Clamp(values[RtManagementRow], 0f, 2f);
            if (newMode != ManagedRtDispatcher.Mode)
            {
                ManagedRtDispatcher.Mode = newMode;
                // Both managed modes must produce a correct image immediately, not
                // "within RefreshFrames".
                ManagedRtDispatcher.MarkDirty();
                Mod.Logger.Info($"[rc] RT management -> {newMode} " +
                    $"(refresh={ManagedRtDispatcher.RefreshFrames}f, " +
                    $"quantum={ManagedRtDispatcher.AnchorQuantumPx}px)");
            }
            // P1: the world-pass cadence. 4 = vanilla's own 1-in-4 ladder, 1 = the old
            // FullSync cost (five layers every frame).
            int newRefresh = Math.Clamp((int)MathF.Round(values[RtRefreshRow]), 1, 8);
            if (newRefresh != ManagedRtDispatcher.RefreshFrames)
            {
                ManagedRtDispatcher.RefreshFrames = newRefresh;
                Mod.Logger.Info($"[rc] RT refresh -> every {newRefresh} frame(s) " +
                    $"({60f / newRefresh:F1} passes/s ceiling)");
            }
            int newMargin = Math.Clamp((int)MathF.Round(values[LightMarginRow]), 12, 64);
            if (newMargin != _lastAppliedMargin)
            {
                _lastAppliedMargin = newMargin;
                RequestReinitTargets();
                ManagedRtDispatcher.MarkDirty();
            }
            // One interaction fires OnChanged twice (the row write and the sky mirror), and a
            // slider drag fires it once per pixel of travel. The line is pure duplication
            // unless a value in it actually changed, so it is gated on the formatted string.
            string settingsSig = $"casc={values[CascadeCountRow]:F0} int={values[CascadeIntervalRow]:F2} prec={values[PrecisionRow]:F0}" +
                $" exp={values[ExposureRow]:F2} tone={values[ToneMappingRow]:F0} scale={values[LightScaleRow]:F2}" +
                $" relightDbg={values[RelightViewRow]:F0} view={values[DebugThumbnailRow]:F0}";
            if (RcLog.Verbose || settingsSig != _lastSettingsSig)
            {
                _lastSettingsSig = settingsSig;
                Mod.Logger.Info("[rc] settings: " + settingsSig);
            }
        };
        GpuAutoConfig.ReconcileWith(_gpu.AdapterName);
        GpuAutoConfig.ApplyResolutionTier(Main.screenWidth, Main.screenHeight);
        QualityPanel.OnChanged(QualityPanel.Values);
        // From here on an OnChanged call is a real user interaction: only now may flipping the
        // scroll/sticky rows promote RT management out of Vanilla.
        _settingsSeeded = true;
        QualityPanel.OnMaterialChanged = id =>
        {
            DynamicLightCapture.MarkStaticDirty();
            _lastGiValid = false;   // material LUT / static merge change: recompute the chain
            try { _gpu?.ReloadMaterialLut(); }
            catch (Exception e) { Logx.WarnThrottled("mat-lut", $"[rc] material LUT reload failed: {e.Message}"); }
        };
        QualityPanel.OnMaterialMappingChanged = () =>
        {
            DrawCaptureSystem.OnMaterialMappingChanged();
            DynamicLightCapture.MarkStaticDirty();
            ManagedRtDispatcher.MarkDirty();
            _lastGiValid = false;   // material mapping change: recompute the chain
            try { _gpu?.ReloadMaterialLut(); }
            catch (Exception e) { Logx.WarnThrottled("mat-lut", $"[rc] material LUT reload failed: {e.Message}"); }
        };
    }

    /// <summary>Wrap the small debug RT as an FNA texture for the corner thumbnail.</summary>
    private void RebindDebugTexture()
    {
        try
        {
            if (_gpu == null) return;
            IntPtr res = _gpu.DebugRes;
            IntPtr srv = _gpu.DebugSrv;
            if (res == IntPtr.Zero || srv == IntPtr.Zero) return;
            IntPtr sys = Fna3dInterop.CreateSysTexture(_fna3dDevice, res, srv);
            if (sys == IntPtr.Zero) return;
            try { _debugTex?.Dispose(); } catch { }
            _debugTex = new Texture2D(Main.graphics.GraphicsDevice, 1, 1);
            Fna3dInterop.RedirectTexture(_debugTex, sys);
        }
        catch (Exception e) { Mod.Logger.Warn("[rc] debug texture bind failed: " + e.Message); }
    }

    // ---- 1. per-layer companion G-buffer capture ----------------------------
    // Every world layer is captured by the vanilla pass that draws it, so the companion
    // geometry buffer and vanilla's albedo RT are always the same vintage. Previously
    // only RenderTiles was observed, which left walls, torches/furniture and liquids
    // completely invisible to the GI.
    // Split into begin/end so the per-frame hook path allocates nothing. The old overload took an
    // `Action draw` and every call site passed `() => orig(self)`, i.e. one display-class
    // allocation per layer per frame; the hooks now own the three lines of the try/finally.
    private bool BeginWorldLayerHook(Main self, CaptureLayer layer, ProfileMetric metric, out long t0)
    {
        t0 = 0L;
        if (ManagedRtDispatcher.ShouldIntercept(self, layer))
            return false;

        DrawCaptureSystem.Begin(layer);
        ManagedRtDispatcher.EnterWorldLayerHook();
        t0 = RcProfiler.Stamp();
        RcProfiler.BeginCpu(metric);
        return true;
    }

    /// <summary>Closes the scope in the same order the old inline blocks did: stop the CPU meter,
    /// account the pass-through time, then leave the hook, end the capture and push the layer.
    /// Called from a finally, so a throwing vanilla draw still restores every state.</summary>
    private void EndWorldLayerHook(CaptureLayer layer, ProfileMetric metric, long t0)
    {
        RcProfiler.EndCpu(metric);
        RcProfiler.AddPassThroughTicks(RcProfiler.Stamp() - t0);
        ManagedRtDispatcher.ExitWorldLayerHook();
        DrawCaptureSystem.End();
        PushLayer(layer);
    }

    private void OnRenderTilesHook(On_Main.orig_RenderTiles orig, Main self)
    {
        if (!BeginWorldLayerHook(self, CaptureLayer.Tile, ProfileMetric.Cpu_RtTile, out long t0)) return;
        try { orig(self); }
        finally { EndWorldLayerHook(CaptureLayer.Tile, ProfileMetric.Cpu_RtTile, t0); }
    }

    private void OnRenderTiles2Hook(On_Main.orig_RenderTiles2 orig, Main self)
    {
        if (!BeginWorldLayerHook(self, CaptureLayer.Tile2, ProfileMetric.Cpu_RtTile2, out long t0)) return;
        try { orig(self); }
        finally { EndWorldLayerHook(CaptureLayer.Tile2, ProfileMetric.Cpu_RtTile2, t0); }
    }

    private void OnRenderWallsHook(On_Main.orig_RenderWalls orig, Main self)
    {
        if (!BeginWorldLayerHook(self, CaptureLayer.Wall, ProfileMetric.Cpu_RtWall, out long t0)) return;
        try { orig(self); }
        finally { EndWorldLayerHook(CaptureLayer.Wall, ProfileMetric.Cpu_RtWall, t0); }
    }

    /// <summary>Liquids render into waterTarget through LiquidRenderer (TileBatch), on the
    /// same 1-in-4 cadence as the other layers.</summary>
    private void OnRenderWaterHook(On_Main.orig_RenderWater orig, Main self)
    {
        if (ManagedRtDispatcher.Mode == RtManagementMode.Vanilla)
        {
            RunWaterLayerHook(orig, self);
            return;
        }
        // Close the renderCount == 1 blind spot (vanilla only invokes RenderWater on that phase):
        // evaluate/run any needed managed tile/wall update BEFORE LiquidEdgeRenderer samples tileTarget.
        ManagedRtDispatcher.TryDispatchBeforeWater(self);
        Vector2 tileAnchor = ManagedRtDispatcher.LayerAnchorOf(ManagedRtDispatcher.LIdxTile);
        if (float.IsNaN(tileAnchor.X))
        {
            RunWaterLayerHook(orig, self);
            return;
        }
        // LiquidEdgeRenderer.DrawScreenTargetSlices reads Main.sceneTilePos to sample tileTarget;
        // restore tileTarget's true anchor during RenderWater while preserving Main.sceneTilePos afterwards
        // so Main's own distance-based RenderTiles trigger isn't perturbed.
        Vector2 prevTilePos = Main.sceneTilePos;
        Main.sceneTilePos = tileAnchor;
        try
        {
            RunWaterLayerHook(orig, self);
        }
        finally
        {
            Main.sceneTilePos = prevTilePos;
        }
    }

    private void RunWaterLayerHook(On_Main.orig_RenderWater orig, Main self)
    {
        if (!BeginWorldLayerHook(self, CaptureLayer.Water, ProfileMetric.Cpu_RtWater, out long t0)) return;
        try { orig(self); }
        finally { EndWorldLayerHook(CaptureLayer.Water, ProfileMetric.Cpu_RtWater, t0); }
    }

    private static void RunBackgroundWithTileAnchor(On_Main.orig_RenderBackground orig, Main self)
    {
        if (!ManagedRtDispatcher.Active || ManagedRtDispatcher.Mode == RtManagementMode.Vanilla)
        {
            orig(self);
            return;
        }
        Vector2 tileAnchor = ManagedRtDispatcher.LayerAnchorOf(ManagedRtDispatcher.LIdxTile);
        if (float.IsNaN(tileAnchor.X))
        {
            orig(self);
            return;
        }
        // RenderBackground() renders backWaterTarget via DrawWaters(isBackground: true), which invokes
        // LiquidEdgeRenderer.DrawTileMask -> DrawScreenTargetSlices reading Main.sceneTilePos.
        // Restore tileTarget's true anchor during RenderBackground while preserving Main.sceneTilePos
        // afterwards so Main's own distance-based RenderTiles trigger isn't perturbed.
        Vector2 prevTilePos = Main.sceneTilePos;
        Main.sceneTilePos = tileAnchor;
        try { orig(self); }
        finally { Main.sceneTilePos = prevTilePos; }
    }

    /// <summary>
    /// The one world layer that never joins the throttled group. Its composite offset is
    /// consumed by Main.cs:79760/79783 (backWaterTarget + backgroundTarget), i.e. BEFORE
    /// DoDraw_WallsTilesNPCs - the only place where a scene anchor can be rewritten - so a
    /// suppressed render would make the stale backWaterTarget / backgroundTarget slide with
    /// the camera. Note that vanilla only reassigns sceneBackgroundPos on the frames it actually
    /// renders it, so letting it through whenever the managed pass did not render it keeps that
    /// anchor honest by construction.
    /// </summary>
    private void OnRenderBackgroundHook(On_Main.orig_RenderBackground orig, Main self)
    {
        if (ManagedRtDispatcher.ShouldIntercept(self, CaptureLayer.None))
            return;

        if (ManagedRtDispatcher.InManagedPass || !ManagedRtDispatcher.Active)
        {
            // Still timed: this is the managed pass's copy of the background layer, and its
            // metric used to be a stale sample frozen from an earlier pass because nothing on
            // either path updated it.
            RcProfiler.BeginCpu(ProfileMetric.Cpu_RtBackground);
            try { RunBackgroundWithTileAnchor(orig, self); }
            finally { RcProfiler.EndCpu(ProfileMetric.Cpu_RtBackground); }
            return;
        }

        // Passed through on a frame where the managed pass did not render the background:
        // part of this frame's RT-block cost, and resets the dispatcher's background cadence.
        long t0 = RcProfiler.Stamp();
        RcProfiler.BeginCpu(ProfileMetric.Cpu_RtBackground);
        try
        {
            RunBackgroundWithTileAnchor(orig, self);
            ManagedRtDispatcher.NotifyBackgroundRendered();
        }
        finally
        {
            RcProfiler.EndCpu(ProfileMetric.Cpu_RtBackground);
            RcProfiler.AddRtFrameTicks(RcProfiler.Stamp() - t0);
        }
    }

    /// <summary>
    /// Tree canopies, vines, grass, multi-tile chandeliers and pylons are NOT part of any
    /// layer RT: TileDrawing draws them straight to the screen every frame
    /// (PostDrawTiles when intoRenderTargets == false). Waterfalls draw between the
    /// non-solid and solid passes in DoDraw_WallsTilesNPCs, so all three accumulate into
    /// the Dynamic bucket (cleared once per frame) and upload once after solidLayer=true.
    /// </summary>
    private void OnPostDrawTilesHook(Terraria.GameContent.Drawing.On_TileDrawing.orig_PostDrawTiles orig,
        Terraria.GameContent.Drawing.TileDrawing self, bool solidLayer, bool forRenderTargets,
        bool intoRenderTargets)
    {
        if (intoRenderTargets || !_enabled || _gpu == null || Main.drawToScreen)
        {
            orig(self, solidLayer, forRenderTargets, intoRenderTargets);
            return;
        }
        if (!DrawCaptureSystem.WasBegun(CaptureLayer.Dynamic))
            DrawCaptureSystem.UpdateDynamicTransform(ZoomX());
        DrawCaptureSystem.Begin(CaptureLayer.Dynamic);
        try { orig(self, solidLayer, forRenderTargets, intoRenderTargets); }
        finally
        {
            DrawCaptureSystem.End();
            if (solidLayer)
            {
                _dynPushPending = false;
                PushLayer(CaptureLayer.Dynamic);
            }
            else
            {
                _dynPushPending = true;
            }
        }
    }

    private bool _inWallsTilesNPCs;

    // Cached WaterfallManager accessors for splitting RainCloud (11) / SnowCloud (22) weather drops
    // into _bgWeatherCapture without touching liquid waterfalls or polluting GDyn / AlbedoTex.
    private static bool _wfAccessInit;
    private static bool _wfAccessOk;
    private static FieldInfo _wfWaterfallsF;
    private static FieldInfo _wfCurrentMaxF;
    private static FieldInfo _wfDistF;
    private static Action<WaterfallManager, int, float> _drawWaterfallFn;
    private WaterfallManager.WaterfallData[] _wfSaved;
    private WaterfallManager.WaterfallData[] _wfWeather;

    private static bool EnsureWaterfallAccess()
    {
        if (_wfAccessInit) return _wfAccessOk;
        _wfAccessInit = true;
        try
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            _wfWaterfallsF = typeof(WaterfallManager).GetField("waterfalls", flags);
            _wfCurrentMaxF = typeof(WaterfallManager).GetField("currentMax", flags);
            _wfDistF = typeof(WaterfallManager).GetField("waterfallDist", flags);
            var m = typeof(WaterfallManager).GetMethod("DrawWaterfall", flags, null, new[] { typeof(int), typeof(float) }, null);
            if (_wfWaterfallsF != null && _wfCurrentMaxF != null && _wfDistF != null && m != null)
            {
                _drawWaterfallFn = (Action<WaterfallManager, int, float>)Delegate.CreateDelegate(
                    typeof(Action<WaterfallManager, int, float>), m);
                _wfAccessOk = true;
            }
        }
        catch
        {
            _wfAccessOk = false;
        }
        return _wfAccessOk;
    }

    private void OnWaterfallDrawHook(On_WaterfallManager.orig_Draw orig, WaterfallManager self, SpriteBatch spriteBatch)
    {
        // Only capture the DoDraw_WallsTilesNPCs pass (Camera Mode / capture tools invoke Draw outside it).
        // PatchScope (dirty-rect repair) frames must still capture waterfalls: the Dynamic layer is
        // a full-screen screen-space stream and is now allowed through DrawCaptureSystem.Begin.
        if (!_inWallsTilesNPCs || !_enabled || _gpu == null || Main.drawToScreen || Main.gameMenu)
        {
            orig(self, spriteBatch);
            return;
        }

        SpriteBatch sb = spriteBatch ?? Main.spriteBatch;
        if (CaptureWeatherActive && EnsureWaterfallAccess())
        {
            var falls = _wfWaterfallsF.GetValue(self) as WaterfallManager.WaterfallData[];
            int origMax = (int)_wfCurrentMaxF.GetValue(self);
            if (falls != null && origMax > 0)
            {
                int count = Math.Min(origMax, falls.Length);
                int wxCount = 0;
                for (int i = 0; i < count; i++)
                {
                    int t = falls[i].type;
                    if (t is 11 or 12 or 22) wxCount++;
                }
                if (wxCount > 0)
                {
                    if (_wfSaved == null || _wfSaved.Length < count)
                        _wfSaved = new WaterfallManager.WaterfallData[Math.Max(count, falls.Length)];
                    if (_wfWeather == null || _wfWeather.Length < wxCount)
                        _wfWeather = new WaterfallManager.WaterfallData[wxCount];

                    Array.Copy(falls, 0, _wfSaved, 0, count);
                    int liqCount = 0;
                    int wxIdx = 0;
                    int wfDist = (int)_wfDistF.GetValue(self);
                    for (int i = 0; i < count; i++)
                    {
                        var wf = _wfSaved[i];
                        if (wf.type is 11 or 12 or 22)
                        {
                            wf.stopAtStep = wfDist;
                            _wfWeather[wxIdx++] = wf;
                        }
                        else
                        {
                            falls[liqCount++] = wf;
                        }
                    }

                    if (!DrawCaptureSystem.DynamicEnabled || !DrawCaptureSystem.WasBegun(CaptureLayer.Dynamic))
                        DrawCaptureSystem.UpdateDynamicTransform(ZoomX());

                    bool tileBatchEnded = false;
                    bool sbEndedForBg = false;
                    bool bgRtActive = false;
                    bool sbBegunForBg = false;
                    bool savedAmbient = false;
                    bool prevDrewLava = false;
                    float prevWfX = 0f, prevWfY = 0f, prevWfS = 0f;
                    float prevLfX = 0f, prevLfY = 0f, prevLfS = 0f;
                    try
                    {
                        // Pass 1: Liquid waterfalls -> _ourCapture + Dynamic G-buffer.
                        _wfCurrentMaxF.SetValue(self, liqCount);
                        TileVertexCapture.FlushIfPending(sb);
                        DrawCaptureSystem.InWaterfallPass = true;
                        DrawCaptureSystem.Begin(CaptureLayer.Dynamic);
                        try
                        {
                            orig(self, spriteBatch);
                        }
                        finally
                        {
                            try
                            {
                                TileVertexCapture.FlushIfPending(sb);
                                Main.tileBatch.End();
                                tileBatchEnded = true;
                            }
                            finally
                            {
                                DrawCaptureSystem.InWaterfallPass = false;
                                DrawCaptureSystem.End();
                                _dynPushPending = true;
                            }
                        }

                        // Pass 2: RainCloud (11/12) / SnowCloud (22) -> _bgWeatherCapture (not Dynamic G-buffer / AlbedoTex).
                        Array.Copy(_wfWeather, 0, falls, 0, wxCount);
                        _wfCurrentMaxF.SetValue(self, wxCount);

                        prevDrewLava = Main.drewLava;
                        prevWfX = Main.ambientWaterfallX;
                        prevWfY = Main.ambientWaterfallY;
                        prevWfS = Main.ambientWaterfallStrength;
                        prevLfX = Main.ambientLavafallX;
                        prevLfY = Main.ambientLavafallY;
                        prevLfS = Main.ambientLavafallStrength;
                        savedAmbient = true;

                        sb.End();
                        sbEndedForBg = true;
                        bgRtActive = true;
                        BeginBgWeatherCapture();
                        sb.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, Main.DefaultSamplerState,
                            DepthStencilState.None, Main.Rasterizer, null, Main.Transform);
                        sbBegunForBg = true;

                        Main.drewLava = false;
                        _drawWaterfallFn(self, 0, 1f);
                    }
                    finally
                    {
                        if (sbBegunForBg)
                            sb.End();
                        if (bgRtActive)
                            Main.instance.GraphicsDevice.SetRenderTarget(_ourCapture);
                        if (sbEndedForBg)
                            sb.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, Main.DefaultSamplerState,
                                DepthStencilState.None, Main.Rasterizer, null, Main.Transform);
                        if (tileBatchEnded)
                            Main.tileBatch.Begin(Main.Rasterizer, Main.Transform);
                        if (savedAmbient)
                        {
                            Main.drewLava = prevDrewLava;
                            Main.ambientWaterfallX = prevWfX;
                            Main.ambientWaterfallY = prevWfY;
                            Main.ambientWaterfallStrength = prevWfS;
                            Main.ambientLavafallX = prevLfX;
                            Main.ambientLavafallY = prevLfY;
                            Main.ambientLavafallStrength = prevLfS;
                        }
                        Array.Copy(_wfSaved, 0, falls, 0, count);
                        _wfCurrentMaxF.SetValue(self, origMax);
                    }
                    return;
                }
            }
        }

        if (!DrawCaptureSystem.DynamicEnabled || !DrawCaptureSystem.WasBegun(CaptureLayer.Dynamic))
            DrawCaptureSystem.UpdateDynamicTransform(ZoomX());
        TileVertexCapture.FlushIfPending(sb);
        DrawCaptureSystem.InWaterfallPass = true;
        DrawCaptureSystem.Begin(CaptureLayer.Dynamic);
        try
        {
            orig(self, spriteBatch);
        }
        finally
        {
            // Flush both batchers while InWaterfallPass + CaptureLayer.Dynamic are active:
            // DoDraw_WallsTilesNPCs closes Main.tileBatch and Main.spriteBatch only after return.
            TileVertexCapture.FlushIfPending(sb);
            Main.tileBatch.End();
            Main.tileBatch.Begin(Main.Rasterizer, Main.Transform);
            DrawCaptureSystem.InWaterfallPass = false;
            DrawCaptureSystem.End();
            _dynPushPending = true;
        }
    }

    private bool BeginEntityScope(out CaptureLayer prev)
    {
        prev = DrawCaptureSystem.Current;
        if (!_enabled || _gpu == null || Main.drawToScreen || Main.gameMenu)
            return false;
        if (prev != CaptureLayer.Entity)
            DrawCaptureSystem.Begin(CaptureLayer.Entity);
        return true;
    }

    private void EndEntityScope(bool active, CaptureLayer prev, bool flushSharedBatch = false)
    {
        if (!active) return;
        if (flushSharedBatch && DrawCaptureSystem.Current == CaptureLayer.Entity)
            TileVertexCapture.FlushIfPending(Main.spriteBatch);
        DrawCaptureSystem.EntitySelfEmit = 0f;
        if (prev == CaptureLayer.None) DrawCaptureSystem.End();
        else DrawCaptureSystem.Current = prev;
    }

    private static float SelfEmitFromDarkAlpha(Color darkAlpha)
    {
        int maxRgb = Math.Max(darkAlpha.R, Math.Max(darkAlpha.G, darkAlpha.B));
        return maxRgb > 0 ? Math.Clamp((maxRgb / 255f) * 0.70f, 0f, 0.70f) : 0f;
    }

    private void OnDrawNPCDirectHook(On_Main.orig_DrawNPCDirect orig, Main self,
        SpriteBatch mySpriteBatch, NPC rCurrentNPC, bool behindTiles, Vector2 screenPos)
    {
        if (DrawCaptureSystem.Current != CaptureLayer.Entity || rCurrentNPC == null || rCurrentNPC.IsABestiaryIconDummy)
        {
            orig(self, mySpriteBatch, rCurrentNPC, behindTiles, screenPos);
            return;
        }
        float prev = DrawCaptureSystem.EntitySelfEmit;
        float next = 0f;
        try { next = SelfEmitFromDarkAlpha(rCurrentNPC.GetAlpha(Color.Black)); }
        catch { next = 0f; }
        if (next <= 0.01f && !rCurrentNPC.townNPC)
        {
            float dynPeak = DynamicLightCapture.PeakAtWorld(rCurrentNPC.Center.X, rCurrentNPC.Center.Y);
            if (dynPeak > 0.25f) next = Math.Clamp(dynPeak * 0.45f, 0f, 0.55f);
        }

        if (Math.Abs(next - prev) > 0.01f)
        {
            TileVertexCapture.FlushIfPending(mySpriteBatch);
            DrawCaptureSystem.EntitySelfEmit = next;
            try { orig(self, mySpriteBatch, rCurrentNPC, behindTiles, screenPos); }
            finally
            {
                TileVertexCapture.FlushIfPending(mySpriteBatch);
                DrawCaptureSystem.EntitySelfEmit = prev;
            }
        }
        else
        {
            orig(self, mySpriteBatch, rCurrentNPC, behindTiles, screenPos);
        }
    }

    private void OnDrawProjDirectHook(On_Main.orig_DrawProjDirect orig, Main self, Projectile proj)
    {
        if (DrawCaptureSystem.Current != CaptureLayer.Entity || proj == null)
        {
            orig(self, proj);
            return;
        }
        float prev = DrawCaptureSystem.EntitySelfEmit;
        float next = 0f;
        try { next = SelfEmitFromDarkAlpha(proj.GetAlpha(Color.Black)); }
        catch { next = 0f; }
        if (next <= 0.01f)
        {
            float dynPeak = DynamicLightCapture.PeakNearWorld(proj.Center.X, proj.Center.Y);
            if (dynPeak > 0.15f) next = Math.Clamp(dynPeak * 0.60f, 0f, 0.70f);
        }

        if (Math.Abs(next - prev) > 0.01f)
        {
            TileVertexCapture.FlushIfPending(Main.spriteBatch);
            DrawCaptureSystem.EntitySelfEmit = next;
            try { orig(self, proj); }
            finally
            {
                TileVertexCapture.FlushIfPending(Main.spriteBatch);
                DrawCaptureSystem.EntitySelfEmit = prev;
            }
        }
        else
        {
            orig(self, proj);
        }
    }

    // The entity hooks open the scope and call orig directly: the old shared helper took an
    // `Action` and every wrapper built `() => orig(self, ...)`, i.e. one closure per hook per
    // frame. Begin/EndEntityScope already contain all of the logic, so inlining the two calls is
    // behaviour-identical (including the flush flag and the early-out paths).
    private void OnDrawPlayersBehindNPCsHook(On_Main.orig_DrawPlayers_BehindNPCs orig, Main self)
    {
        bool active = BeginEntityScope(out CaptureLayer prev);
        try { orig(self); }
        finally { EndEntityScope(active, prev); }
    }

    private void OnDrawNPCsOverTilesHook(On_Main.orig_DoDraw_DrawNPCsOverTiles orig, Main self)
    {
        bool active = BeginEntityScope(out CaptureLayer prev);
        try { orig(self); }
        finally { EndEntityScope(active, prev); }
    }

    private void OnDrawCachedNPCsHook(On_Main.orig_DrawCachedNPCs orig, Main self,
        System.Collections.Generic.List<int> npcCache, bool behindTiles)
    {
        if (behindTiles) { orig(self, npcCache, behindTiles); return; }
        bool active = BeginEntityScope(out CaptureLayer prev);
        try { orig(self, npcCache, behindTiles); }
        finally { EndEntityScope(active, prev, flushSharedBatch: true); }
    }

    private void OnDrawSuperSpecialProjectilesHook(On_Main.orig_DrawSuperSpecialProjectiles orig, Main self,
        System.Collections.Generic.List<int> projCache, bool startSpriteBatch)
    {
        bool active = BeginEntityScope(out CaptureLayer prev);
        try { orig(self, projCache, startSpriteBatch); }
        finally { EndEntityScope(active, prev, flushSharedBatch: !startSpriteBatch); }
    }

    private void OnDrawCachedProjsHook(On_Main.orig_DrawCachedProjs orig, Main self,
        System.Collections.Generic.List<int> projCache, bool startSpriteBatch)
    {
        bool worldEntityCache = ReferenceEquals(projCache, self.DrawCacheProjsBehindProjectiles)
                             || ReferenceEquals(projCache, self.DrawCacheProjsOverPlayers);
        if (!worldEntityCache) { orig(self, projCache, startSpriteBatch); return; }
        bool active = BeginEntityScope(out CaptureLayer prev);
        try { orig(self, projCache, startSpriteBatch); }
        finally { EndEntityScope(active, prev, flushSharedBatch: !startSpriteBatch); }
    }

    private void OnDrawProjectilesHook(On_Main.orig_DrawProjectiles orig, Main self)
    {
        bool active = BeginEntityScope(out CaptureLayer prev);
        try { orig(self); }
        finally { EndEntityScope(active, prev); }
    }

    private void OnDrawPlayersAfterProjectilesHook(On_Main.orig_DrawPlayers_AfterProjectiles orig, Main self)
    {
        bool active = BeginEntityScope(out CaptureLayer prev);
        try { orig(self); }
        finally { EndEntityScope(active, prev); }
    }

    private void OnDrawItemsHook(On_Main.orig_DrawItems orig, Main self)
    {
        bool active = BeginEntityScope(out CaptureLayer prev);
        try { orig(self); }
        finally { EndEntityScope(active, prev, flushSharedBatch: true); }
    }

    private int[] _atmoGoreIdx;
    private int[] _normalGoreIdx;
    private bool _inWeatherGoreDraw;
    private bool _inGoreAlphaProbe;

    /// <summary>
    /// Translucent atmospheric mist/fog/smoke gores (FogMachine 1202..1204, Graveyard ambient clouds
    /// 1087..1093, Chimney smoke 825..827, generic smoke/cloud puffs). Their low alpha (<c>&lt;= 35</c>)
    /// makes <see cref="TileVertexCapture"/> skip them from <c>EntityTex</c>; drawing them into
    /// <c>_ourCapture</c> bakes forced-white mist into <c>AlbedoTex</c> where Relight shades each pixel
    /// by the background tile/sky layer (leaving tiles punching dark silhouettes over lighthouse beams
    /// and erasing pool mist over dark terrain/water). Routing them into <c>_weatherCapture</c> composites
    /// them uniformly after relight with air-space GI <c>particleIrr</c>.
    /// </summary>
    private static bool IsTranslucentAtmosphereGore(int type)
    {
        if (type <= 0) return false;
        int[] specialAi = GoreID.Sets.SpecialAI;
        if ((uint)type < (uint)specialAi.Length)
        {
            int ai = specialAi[type];
            if (ai is 2 or 4 or 5 or 6) return true;
        }
        return type is (>= 11 and <= 13) or 16 or 17 or (>= 61 and <= 63) or 99
            or (>= 220 and <= 222) or 331 or (>= 375 and <= 377)
            or (>= 435 and <= 437) or (>= 570 and <= 572) or 861 or 862 or 1225;
    }

    private static bool IsGoreDrawnBehind(Gore g)
    {
        int t = g.type;
        if ((uint)t < (uint)GoreID.Sets.DrawBehind.Length && GoreID.Sets.DrawBehind[t])
            return true;
        if ((uint)t < (uint)GoreID.Sets.LiquidDroplet.Length && GoreID.Sets.LiquidDroplet[t]
            && (g.frame < 7 || g.frame > 9))
            return true;
        return false;
    }

    private void OnDrawGoreHook(On_Main.orig_DrawGore orig, Main self)
    {
        Gore[] gores = Main.gore;
        if (!CaptureWeatherActive || gores == null)
        {
            bool active = BeginEntityScope(out CaptureLayer prev);
            try { orig(self); }
            finally { EndEntityScope(active, prev, flushSharedBatch: true); }
            return;
        }

        int maxGores = Math.Min(Main.maxGore, gores.Length);
        if (_atmoGoreIdx == null || _atmoGoreIdx.Length < maxGores)
        {
            _atmoGoreIdx = new int[maxGores];
            _normalGoreIdx = new int[maxGores];
        }

        int atmoCount = 0;
        int normalCount = 0;
        bool anyBackGore = false;
        for (int i = 0; i < maxGores; i++)
        {
            Gore g = gores[i];
            if (g == null || !g.active || g.type <= 0) continue;
            if (IsGoreDrawnBehind(g))
            {
                anyBackGore = true;
                _normalGoreIdx[normalCount++] = i;
            }
            else if (IsTranslucentAtmosphereGore(g.type))
            {
                _atmoGoreIdx[atmoCount++] = i;
            }
            else
            {
                _normalGoreIdx[normalCount++] = i;
            }
        }

        if (atmoCount == 0)
        {
            bool active = BeginEntityScope(out CaptureLayer prev);
            try { orig(self); }
            finally { EndEntityScope(active, prev, flushSharedBatch: true); }
            return;
        }

        bool backGoreSaved = anyBackGore;
        bool sbEndedForWeather = false;
        bool weatherRtActive = false;
        bool weatherSbOpen = false;
        try
        {
            // Pass 1: Opaque/normal gores -> _ourCapture + EntityTex.
            for (int i = 0; i < atmoCount; i++)
                gores[_atmoGoreIdx[i]].active = false;

            if (normalCount > 0)
            {
                bool active = BeginEntityScope(out CaptureLayer prev);
                try
                {
                    orig(self);
                    backGoreSaved |= Main.drawBackGore;
                    // End the shared SpriteBatch while CaptureLayer.Entity is still active so
                    // TileVertexCapture captures Pass 1's opaque gores into EntityTex.
                    Main.spriteBatch.End();
                    sbEndedForWeather = true;
                }
                finally
                {
                    EndEntityScope(active, prev, flushSharedBatch: false);
                }
            }
            else
            {
                Main.spriteBatch.End();
                sbEndedForWeather = true;
            }

            // Pass 2: Translucent atmospheric mist/smoke gores -> _weatherCapture (not EntityTex).
            for (int i = 0; i < normalCount; i++)
                gores[_normalGoreIdx[i]].active = false;
            for (int i = 0; i < atmoCount; i++)
                gores[_atmoGoreIdx[i]].active = true;

            BeginWeatherCapture();
            weatherRtActive = true;
            Main.spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, Main.DefaultSamplerState,
                DepthStencilState.None, Main.Rasterizer, null, Main.Transform);
            weatherSbOpen = true;
            _inWeatherGoreDraw = true;
            orig(self);
            Main.spriteBatch.End();
            weatherSbOpen = false;
        }
        finally
        {
            _inWeatherGoreDraw = false;
            for (int i = 0; i < normalCount; i++)
                gores[_normalGoreIdx[i]].active = true;
            for (int i = 0; i < atmoCount; i++)
                gores[_atmoGoreIdx[i]].active = true;
            Main.drawBackGore = backGoreSaved || Main.drawBackGore;
            if (weatherSbOpen)
                Main.spriteBatch.End();
            if (weatherRtActive)
                Main.instance.GraphicsDevice.SetRenderTarget(_ourCapture);
            if (sbEndedForWeather)
                Main.spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, Main.DefaultSamplerState,
                    DepthStencilState.None, Main.Rasterizer, null, Main.Transform);
        }
    }

    /// <summary>
    /// Scene-lit mist gores such as <c>FogMachineCloud1..3</c> (1202..1204) clamp alpha to 20 while
    /// RGB reaches 30, giving <c>rgb &gt; a</c> even though they are not self-emissive. Without raising
    /// alpha to match RGB inside <c>_weatherCapture</c>, Relight's <c>ShadeAndBlendWeather</c> routes
    /// the excess <c>rgb - 1.08 * a</c> through the unshaded additive sparkle branch (<c>wAdd</c>),
    /// making fog machines glow unlit white in pitch darkness. Probe <c>GetAlpha(Color.Black)</c> so
    /// truly self-emissive gores keep their additive channel while scene-lit mist receives 100% GI.
    /// </summary>
    private Color OnGoreGetAlphaHook(On_Gore.orig_GetAlpha orig, Gore self, Color newColor)
    {
        Color res = orig(self, newColor);
        if (!_inWeatherGoreDraw || _inGoreAlphaProbe || !_albedoMode || _bypassAlbedo)
            return res;
        if (newColor != Color.White)
            return res;

        int peak = Math.Max(res.R, Math.Max(res.G, res.B));
        if (res.A >= peak)
            return res;

        _inGoreAlphaProbe = true;
        Color blackRes;
        try { blackRes = orig(self, Color.Black); }
        finally { _inGoreAlphaProbe = false; }
        if (Math.Max(blackRes.R, Math.Max(blackRes.G, blackRes.B)) > 0 || self.light > 0f)
            return res;

        res.A = (byte)peak;
        return res;
    }

    private bool CaptureWeatherActive =>
        _enabled && _gpu != null && _screenGiOn && _captureActive && !Main.drawToScreen && !Main.gameMenu && _ourCapture != null;

    private static bool HasActiveRain()
    {
        var rains = Main.rain;
        int n = Math.Min(Main.maxRain, rains.Length);
        for (int i = 0; i < n; i++)
            if (rains[i].active) return true;
        return false;
    }

    private static bool HasActiveDust()
    {
        var dusts = Main.dust;
        int n = Math.Min(Main.maxDustToDraw, dusts.Length);
        for (int i = 0; i < n; i++)
            if (dusts[i].active) return true;
        return false;
    }

    private static void BeginAuxWeatherCapture(ref RenderTarget2D rt, ref bool cleared, ref bool captured)
    {
        var gd = Main.instance.GraphicsDevice;
        EnsureWeatherCapture(ref rt, _ourCapture);
        gd.SetRenderTarget(rt);
        if (!cleared)
        {
            gd.Clear(Color.Transparent);
            cleared = true;
        }
        captured = true;
    }

    private void BeginWeatherCapture()
        => BeginAuxWeatherCapture(ref _weatherCapture, ref _weatherClearedThisFrame, ref _weatherCapturedThisFrame);

    private void BeginBgWeatherCapture()
        => BeginAuxWeatherCapture(ref _bgWeatherCapture, ref _bgWeatherClearedThisFrame, ref _bgWeatherCapturedThisFrame);

    private void OnDrawRainHook(On_Main.orig_DrawRain orig, Main self)
    {
        if (!CaptureWeatherActive || !HasActiveRain())
        {
            orig(self);
            return;
        }
        Main.spriteBatch.End();
        BeginWeatherCapture();
        Main.spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, Main.DefaultSamplerState,
            DepthStencilState.None, Main.Rasterizer, null, Main.Transform);
        try
        {
            orig(self);
        }
        finally
        {
            Main.spriteBatch.End();
            Main.instance.GraphicsDevice.SetRenderTarget(_ourCapture);
            Main.spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, Main.DefaultSamplerState,
                DepthStencilState.None, Main.Rasterizer, null, Main.Transform);
        }
    }

    private bool _inWeatherDustDraw;
    private bool _inDustAlphaProbe;
    /// <summary>A Dynamic-layer stream is captured but not yet pushed (waiting for the
    /// non-solid PostDrawTiles pass); flushed before the next Begin if it never arrives.</summary>
    private bool _dynPushPending;

    private void OnDrawDustHook(On_Main.orig_DrawDust orig, Main self)
    {
        if (!CaptureWeatherActive || !HasActiveDust())
        {
            orig(self);
            return;
        }
        BeginWeatherCapture();
        _inWeatherDustDraw = true;
        try
        {
            orig(self);
        }
        finally
        {
            _inWeatherDustDraw = false;
            Main.instance.GraphicsDevice.SetRenderTarget(_ourCapture);
        }
    }

    /// <summary>
    /// Dusts with reduced alpha (notably Dust 43 ore/water sparkles with alpha=254 -> A=1)
    /// write rgb > alpha into _weatherCapture, so Relight's ShadeAndBlendWeather routes them
    /// through the unshaded additive branch (wAdd) instead of multiplying by GI particleIrr.
    /// Leaving Lighting.GetColor forced to Color.White makes those non-emissive sparkles
    /// flash pure white in pitch darkness. For any additive-style dust whose GetAlpha
    /// actually depends on tile light, substitute real unhooked Lighting.GetColor here.
    /// </summary>
    private Color OnDustGetAlphaHook(On_Dust.orig_GetAlpha orig, Dust self, Color newColor)
    {
        Color res = orig(self, newColor);
        if (!_inWeatherDustDraw || _inDustAlphaProbe || !_albedoMode || _bypassAlbedo)
            return res;
        if (newColor != Color.White)
            return res;
        if (self.type == 6 || self.type == 15 || (self.type >= 59 && self.type <= 64))
            return res;

        int peak = Math.Max(res.R, Math.Max(res.G, res.B));
        if (res.A >= peak)
            return res;

        _inDustAlphaProbe = true;
        Color blackRes;
        try { blackRes = orig(self, Color.Black); }
        finally { _inDustAlphaProbe = false; }
        if (blackRes == res)
            return res;

        Color realLight;
        _bypassAlbedo = true;
        try
        {
            realLight = Lighting.GetColor(
                (int)((double)self.position.X + 4.0) / 16,
                (int)((double)self.position.Y + 4.0) / 16);
        }
        finally { _bypassAlbedo = false; }

        return orig(self, realLight);
    }

    /// <summary>
    /// Vanilla's void mask (`Main.blackTarget`): DrawBlack() fills every unlit wall /
    /// solid cell with pure black. It is re-rasterised only when the tile layer
    /// re-renders (1 frame in 4, see the rtHooks/hook counters) and the decision is
    /// taken from a light field that keeps changing, so the black patches blink at
    /// ~15 Hz. They are also baked into the albedo we hand to the GI, i.e. the GI
    /// light gets multiplied by vanilla's darkness on top (double darkening).
    /// Our composite owns the darkness, so the mask is cleared instead of drawn.
    /// </summary>
    private static bool _blackLayerLogged;
    private bool _blackTargetClean;
    private RenderTarget2D _blackTargetCleanRef;

    /// <summary>FNA's GetRenderTargets() allocates a new RenderTargetBinding[] on every call, and
    /// this runs once per black-layer pass. Query the exact bound count with null first and reuse
    /// a cached exact-length buffer so FNA's strict length check never throws and per-frame
    /// allocations stay zero.</summary>
    private static RenderTargetBinding[] _rtQueryBuf = Array.Empty<RenderTargetBinding>();

    private void OnRenderBlackHook(On_Main.orig_RenderBlack orig, Main self)
    {
        if (!_enabled || _gpu == null || Main.drawToScreen || self.blackTarget == null)
        {
            _blackTargetClean = false;
            _blackTargetCleanRef = null;
            orig(self);
            return;
        }
        // While GI is active nothing ever draws into blackTarget; once cleared to transparent
        // for this RenderTarget2D instance, skip all subsequent 23 MB full-RT clears and RT swaps.
        if (_blackTargetClean && ReferenceEquals(_blackTargetCleanRef, self.blackTarget))
            return;
        if (PatchScope.Active && PatchScope.BandIndex > 0)
            return;
        var gd = self.GraphicsDevice;
        int prevCount = gd.GetRenderTargetsNoAllocEXT(null);
        RenderTarget2D prevRt = null;
        if (prevCount > 0)
        {
            if (_rtQueryBuf.Length != prevCount)
                _rtQueryBuf = new RenderTargetBinding[prevCount];
            gd.GetRenderTargetsNoAllocEXT(_rtQueryBuf);
            prevRt = _rtQueryBuf[0].RenderTarget as RenderTarget2D;
            _rtQueryBuf[0] = default;
        }
        try
        {
            gd.SetRenderTarget(self.blackTarget);
            gd.Clear(Color.Transparent);
            _blackTargetClean = true;
            _blackTargetCleanRef = self.blackTarget;
        }
        finally
        {
            gd.SetRenderTarget(prevRt);
        }
        if (!_blackLayerLogged)
        {
            _blackLayerLogged = true;
            Mod.Logger.Info("[rc] blackTarget layer neutralised - GI owns the darkness");
        }
    }

    // ---- Detour 2: screen-space GI composite --------------------------------
    // FilterManager.EndCapture(finalTexture, screenTarget1, screenTarget2, clearColor)
    // is the single step that turns the finished world image into the frame, so it is
    // the one place where a lighting pass covers EVERY object (tiles, walls, trees,
    // NPCs, water, particles) without touching a single vanilla draw call.
    private static bool _screenHookInstalled;
    private static bool _screenGiOn;
    private static int _screenGiConsecFails;
    private const int ScreenGiMaxConsecFails = 5;
    // ApplyScreen's stage selector. There is no F5 cycle any more (the key was retired; the
    // debug views live on panel rows), so this is a constant: 3 = copy in + relight + copy back,
    // the only stage that produces a lit frame. Downgrading it would silently skip the composite.
    private const int ScreenStageFull = 3;

    // ---- own capture target: the world renders into OUR RT, never into FNA's ----
    // Reading/writing FNA's screenTarget mid-frame stalled the driver (fence timeouts),
    // so the capture is redirected here and only the final image is blitted back with a
    // normal FNA draw.
    private static MonoMod.RuntimeDetour.Hook _beginCaptureHook;
    private static RenderTarget2D _ourCapture;
    private static RenderTarget2D _weatherCapture;
    private static RenderTarget2D _bgWeatherCapture;
    private static bool _captureActive;
    private static bool _appliedGiThisFrame;
    private static bool _weatherClearedThisFrame;
    private static bool _weatherCapturedThisFrame;
    private static bool _bgWeatherClearedThisFrame;
    private static bool _bgWeatherCapturedThisFrame;
    private delegate void BeginCaptureOrig(Terraria.Graphics.Effects.FilterManager self,
        RenderTarget2D target, Color clearColor);
    private delegate void BeginCaptureHookD(BeginCaptureOrig orig,
        Terraria.Graphics.Effects.FilterManager self, RenderTarget2D target, Color clearColor);

    private static void EnsureWeatherCapture(ref RenderTarget2D rt, RenderTarget2D match)
    {
        if (match == null || match.IsDisposed) return;
        if (rt != null && !rt.IsDisposed
            && rt.Width == match.Width && rt.Height == match.Height
            && rt.Format == match.Format)
            return;
        rt?.Dispose();
        rt = new RenderTarget2D(Main.instance.GraphicsDevice,
            match.Width, match.Height, false, match.Format, DepthFormat.None,
            0, RenderTargetUsage.PreserveContents);
    }

    private void BeginCaptureHook(BeginCaptureOrig orig, Terraria.Graphics.Effects.FilterManager self,
        RenderTarget2D target, Color clearColor)
    {
        if (target == null || !_enabled || !_screenGiOn || _appliedGiThisFrame || self != Terraria.Graphics.Effects.Filters.Scene)
        {
            orig(self, target, clearColor);
            return;
        }
        try
        {
            if (_ourCapture == null || _ourCapture.IsDisposed || _ourCapture.Width != target.Width || _ourCapture.Height != target.Height)
            {
                _ourCapture?.Dispose();
                _ourCapture = new RenderTarget2D(Main.instance.GraphicsDevice,
                    target.Width, target.Height, false, target.Format, target.DepthStencilFormat,
                    0, RenderTargetUsage.PreserveContents);
                Mod.Logger.Info($"[rc] own capture RT {target.Width}x{target.Height} {target.Format} (PreserveContents)");
            }
            _captureActive = true;
            _weatherClearedThisFrame = false;
            _weatherCapturedThisFrame = false;
            _bgWeatherClearedThisFrame = false;
            _bgWeatherCapturedThisFrame = false;
            orig(self, _ourCapture, clearColor);
        }
        catch (Exception e)
        {
            _captureActive = false;
            Mod.Logger.Warn("[rc] begin capture redirect failed: " + e.Message);
            orig(self, target, clearColor);
        }
    }

    /// <summary>Final blit with FNA's own draw path (no cross-API copy of FNA textures).</summary>
    private void BlitTextureToFna(Texture2D src, RenderTarget2D dst)
    {
        var gd = Main.instance.GraphicsDevice;
        gd.SetRenderTarget(dst);
        Main.spriteBatch.Begin(SpriteSortMode.Immediate, BlendState.Opaque, SamplerState.PointClamp,
            DepthStencilState.None, RasterizerState.CullNone);
        Main.spriteBatch.Draw(src, Vector2.Zero, Color.White);
        Main.spriteBatch.End();
    }
    private static MonoMod.RuntimeDetour.Hook _endCaptureHook;
    private static bool _captureForced;
    private delegate void EndCaptureOrig(Terraria.Graphics.Effects.FilterManager self,
        RenderTarget2D finalTexture, RenderTarget2D screenTarget1,
        RenderTarget2D screenTarget2, Color clearColor);
    /// <summary>MonoMod hook form: the first parameter receives the original delegate.</summary>
    private delegate void EndCaptureHookD(EndCaptureOrig orig,
        Terraria.Graphics.Effects.FilterManager self, RenderTarget2D finalTexture,
        RenderTarget2D screenTarget1, RenderTarget2D screenTarget2, Color clearColor);

    private void InstallScreenGi()
    {
        if (_screenHookInstalled) return;
        _screenHookInstalled = true;
        try
        {
            var mi = typeof(Terraria.Graphics.Effects.FilterManager).GetMethod("EndCapture",
                new[] { typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(Color) })
                ?? throw new MissingMethodException("FilterManager.EndCapture");
            _endCaptureHook = new MonoMod.RuntimeDetour.Hook(mi, new EndCaptureHookD(EndCaptureHook));
            var bmi = typeof(Terraria.Graphics.Effects.FilterManager).GetMethod("BeginCapture",
                new[] { typeof(RenderTarget2D), typeof(Color) })
                ?? throw new MissingMethodException("FilterManager.BeginCapture");
            _beginCaptureHook = new MonoMod.RuntimeDetour.Hook(bmi, new BeginCaptureHookD(BeginCaptureHook));
            // FilterManager.BeginCapture bails (captureThisFrame = false) when no filter is
            // active and OnPostDraw is null - normal play. Subscribing a no-op forces the
            // world through screenTarget so the EndCapture pass has something to touch.
            if (!_captureForced)
            {
                Terraria.Graphics.Effects.Filters.Scene.OnPostDraw += ForceCaptureSink;
                _captureForced = true;
            }
            // ON by default now that the pass runs on FNA's own D3D11 device: both
            // copies are plain CopyResource calls on the same immediate context, so
            // there is no cross-API handshake left that could stall the driver.
            // The stage is the fixed full pipeline (see ScreenStageFull); there is no key that
            // cycles it any more, only the failure path below turns _screenGiOn off.
            _screenGiOn = ScreenStageFull > 0;
            Mod.Logger.Info($"[rc] screen GI hook installed (MonoMod: FilterManager.EndCapture), " +
                $"stage={ScreenStageFull} armed={_screenGiOn}");
        }
        catch (Exception e)
        {
            _screenGiOn = false;   // a half-installed hook stays disarmed: the game keeps
                                   // rendering vanilla, and the log says what failed last
            Mod.Logger.Warn("[rc] screen GI hook failed: " + e);
        }
    }

    private static void ForceCaptureSink() { }

    private void UninstallScreenGi()
    {
        try
        {
            if (_captureForced && Terraria.Graphics.Effects.Filters.Scene != null)
                Terraria.Graphics.Effects.Filters.Scene.OnPostDraw -= ForceCaptureSink;
        }
        catch { }
        _captureForced = false;
        _screenGiOn = false;
        _screenHookInstalled = false;
        var beginHook = _beginCaptureHook;
        _beginCaptureHook = null;
        var endHook = _endCaptureHook;
        _endCaptureHook = null;
        if (beginHook != null || endHook != null)
        {
            Main.QueueMainThreadAction(() =>
            {
                try { beginHook?.Dispose(); } catch { }
                try { endHook?.Dispose(); } catch { }
            });
        }
        _captureActive = false;
        _appliedGiThisFrame = false;
        _weatherClearedThisFrame = false;
        _weatherCapturedThisFrame = false;
        _bgWeatherClearedThisFrame = false;
        _bgWeatherCapturedThisFrame = false;
        // The capture RTs are FNA objects: FNA's ThreadCheck throws ThreadStateException on
        // ANY non-main-thread Dispose (measured on unload), and this method runs on tML's
        // loading thread. Capture local references before clearing the fields and queue their
        // disposal on the main thread (previously nulling the fields first left
        // TeardownGpuOnMainThread's Dispose calls operating on null).
        var weatherCap = _weatherCapture;
        var bgWeatherCap = _bgWeatherCapture;
        var ourCap = _ourCapture;
        _weatherCapture = null;
        _bgWeatherCapture = null;
        _ourCapture = null;
        _screenDst = null;
        if (weatherCap != null || bgWeatherCap != null || ourCap != null)
        {
            Main.QueueMainThreadAction(() =>
            {
                try { weatherCap?.Dispose(); } catch { }
                try { bgWeatherCap?.Dispose(); } catch { }
                try { ourCap?.Dispose(); } catch { }
            });
        }
    }

    private void EndCaptureHook(EndCaptureOrig orig,
        Terraria.Graphics.Effects.FilterManager self,
        RenderTarget2D finalTexture, RenderTarget2D screenTarget1,
        RenderTarget2D screenTarget2, Color clearColor)
    {
        if (_screenGiOn && _captureActive && _ourCapture != null && self == Terraria.Graphics.Effects.Filters.Scene)
        {
            _captureActive = false;
            _appliedGiThisFrame = true;
            _screenDst = screenTarget1;
            if (_enabled && _gpu != null)
            {
                ApplyScreenGi(_ourCapture);
            }
            else
            {
                BlitTextureToFna(_ourCapture, screenTarget1);
            }
        }
        orig(self, finalTexture, screenTarget1, screenTarget2, clearColor);
    }
    /// <summary>
    /// One lighting pass over the finished world image. The SCREEN is zoomed
    /// (16*zoom px per tile) and centre-anchored, unlike the layer RTs which are drawn
    /// with the identity transform (16 px per tile) - the two paths must not share a
    /// mapping.
    /// </summary>
    private static RenderTarget2D _screenDst;

    /// <summary>
    /// Hand vanilla's own unlit layer targets to the GI. Those targets already contain the
    /// exact sprite coverage of every tile (slopes, half bricks, platform ledges, autotile
    /// rounded corners), which is what the SDF/JFA and the composite need for sub-pixel
    /// geometry - no analytic guessing for anything the player can see.
    /// </summary>
    // ---- raw layer RT dump (F6) ------------------------------------------------
    // Writes vanilla's own render targets to disk as raw RGBA so an offline script can
    // composite them and check placement/order before the GI samples them.
    // Triggered by hand (F6) so it captures the exact scene being looked at.
    private long _lastCaptureLog;
    private bool _loggedSamples;
    private int _autoDumpCount, _worldFrames;

    /// <summary>Frames left in the consecutive-frame capture. Flicker is by definition a
    /// frame-to-frame change, so the only useful diagnostic is a short run of consecutive
    /// frames of the relight input and output: dumping one frame per run can never show
    /// it. Auto-start on both auto dumps and on F6.</summary>
    private int _seqLeft, _seqIndex;
    private const int SeqFrames = 12;

    private void StartFrameSequence()
    {
        _seqLeft = SeqFrames;
        _seqIndex = 0;
        PinCompositeView();
    }

    /// <summary>
    /// A dump has to be a picture of the relit frame. If the composite pass is currently
    /// writing one of its intermediate buffers, every frame in the sequence is a picture of
    /// that buffer instead, and a coverage view looks exactly like a render catastrophe
    /// (pure black and white, silhouettes intact) - it cost an afternoon of chasing a
    /// "blown out" output that was really debug view 4. Nothing about a dump is worth
    /// recording unless R_Dbg is 0, so pin it.
    /// </summary>
    private void PinCompositeView()
    {
        if (_gpu == null) return;
        int dbg = _gpu.RelightDebugView;
        if (dbg == 0) return;
        _gpu.RelightDebugView = 0;
        Mod.Logger.Info($"[rc] seq: relight debug view was {dbg}; pinned to 0 so the dump " +
            "is the composite and not an input buffer (the `Corner PiP Monitor` row will read stale)");
    }

    private void FrameSequenceTick()
    {
        if (_seqLeft <= 0) return;
        _seqLeft--;
        PinCompositeView();
        try
        {
            string passes = Path.Combine(Main.SavePath, "radiance_rts", "passes");
            // Record what the composite was actually writing, so the verifier can assert that
            // *_out.png is the relit frame instead of trusting that it is. One key=value per
            // line: the verifier parses this line by line and a shared line silently merges
            // two settings into one half-parsed key.
            if (_seqIndex == 0)
                File.WriteAllText(Path.Combine(passes, "_composite_view.txt"),
                    $"relightDbg={(_gpu?.RelightDebugView ?? -1)}\n" +
                    $"toneMap={(int)QualityPanel.Values[ToneMappingRow]}\n" +
                    $"exposure={QualityPanel.Values[ExposureRow]:F3}\n" +
                    $"lightScale={QualityPanel.Values[LightScaleRow]:F3}\n" +
                    $"debugView={(int)QualityPanel.Values[DebugThumbnailRow]}\n");
            _gpu?.DumpScreenPair(passes, _seqIndex++);
            if (_seqLeft == 0)
                Mod.Logger.Info($"[rc] dumped {SeqFrames} consecutive frames -> {passes}");
        }
        catch (Exception e) { _seqLeft = 0; Mod.Logger.Warn("[rc] frame sequence: " + e.Message); }
    }

    /// <summary>Dump everything to disk automatically (twice, ~10s and ~20s after the world
    /// is up) so the diagnostics need no conversation: radiance_rts\passes\*.png + quads.txt.</summary>
    private void AutoDumpTick()
    {
        // The env vars never change mid-session; they used to cost two P/Invoke-style
        // environment lookups every frame for a feature that is off in normal play.
        _autoDumpEnv ??= (Environment.GetEnvironmentVariable("RC_AUTOTEST") == "1" ||
                         Environment.GetEnvironmentVariable("RC_AUTODUMP") == "1")
                         && Environment.GetEnvironmentVariable("RC_STRESS_TEST") != "1"
                         && Environment.GetEnvironmentVariable("RC_SINGLE_LIGHT_TEST") != "1"
#if RC_DEV_TOOLS
                         && !ShowcaseTour.Enabled
#endif
                         && !PathBench.HeadlessEnabled;
        if (!_autoDumpEnv.Value) return;
        if (Main.gameMenu || !_enabled || _gpu == null) return;
        _worldFrames++;
        if (_autoDumpCount >= 2) return;
        if (_autoDumpCount == 0 && _worldFrames < 600) return;
        if (_autoDumpCount == 1 && _worldFrames < 1200) return;
        _autoDumpCount++;
        try
        {
            PinCompositeView();
            DumpLayerRts();
            string dir = Path.Combine(Main.SavePath, "radiance_rts");
            File.WriteAllText(Path.Combine(dir, $"quads_{_autoDumpCount}.txt"),
                TileVertexCapture.Summary());
            Mod.Logger.Info($"[rc] auto dump {_autoDumpCount} at world frame {_worldFrames}");
            StartFrameSequence();
            // Chat as well as the log: an auto dump fires by itself ~10 s into the world, so
            // without this the only way to know it happened is to go and read client.log.
            // Queued and flushed from the update phase - this runs inside Main.DoDraw.
            RcDiag.NotifyInfo(Loc.Tr("UI.Chat.DumpWritten", "Dump written -> {0}", RcDiag.ShortPath(dir)));
        }
        catch (Exception e)
        {
            Mod.Logger.Warn("[rc] auto dump: " + e.Message);
            RcDiag.NotifyWarn(Loc.Tr("UI.Chat.DumpFailed", "Dump failed - see client.log"));
        }
    }

    /// <summary>Once a second: retry atlas resolution and report what the capture saw.</summary>
    private void MaybeLogCapture()
    {
        if (!RcLog.Verbose)
        {
            if (!_loggedSamples && TileVertexCapture.TotalSprites > 0)
            {
                _loggedSamples = true;
                Mod.Logger.Info("[rc] samples: " + TileVertexCapture.Summary());
            }
            return;
        }
        long now = Environment.TickCount64;
        if (now - _lastCaptureLog < 1000) return;
        _lastCaptureLog = now;

        // S5 of the plan is a number, not an impression: "quads <= 15k, managed allocation
        // < 2 MB/frame, reflections < 1k/frame". Divide by WALL CLOCK and the game's own fps,
        // never by a counter of my own: _worldFrames is advanced by a different tick and
        // reported 480 MB/frame one line and 455 KB/frame the next, which is a broken divisor,
        // not a broken renderer.
        long alloc = GC.GetAllocatedBytesForCurrentThread();
        double secs = (now - _lastAllocTick) / 1000.0;
        double mbPerSec = secs > 0.05 ? (alloc - _lastAlloc) / 1048576.0 / secs : 0.0;
        int fps = Math.Max(1, Main.frameRate);
        double kbPerFrame = mbPerSec * 1024.0 / fps;
        _lastAlloc = alloc;
        _lastAllocTick = now;

        // Idle seconds (nothing re-rendered) are the steady state of a standing player: they
        // accounted for 580 of the ~2000 mod lines in one ten-minute session and told nothing.
        // Keep a 10 s heartbeat so a stall is still visible, and always log a busy second.
        string delta = TileVertexCapture.DeltaSummary();
        bool idleSecond = delta.Length == 0 || delta.StartsWith("(no layer", StringComparison.Ordinal);
        if (!RcLog.Verbose && idleSecond && now - _lastCaptureIdleLog < 10000) return;
        _lastCaptureIdleLog = now;

        Mod.Logger.Info("[rc] capture: " + delta +
            $" | gbuf {TileVertexCapture.PushSummary()}" +
            $" | lights={DynamicLightCapture.LastSubmittedLights}" +
            $"(dyn={DynamicLightCapture.LastDynamicLights},static={DynamicLightCapture.LastStaticEmitters})" +
            $" | managed {mbPerSec:F1} MB/s ~ {kbPerFrame:F0} KB/frame @{fps}fps" +
            $" | {DrawCaptureSystem.TakeProbeStats()}" +
            $" | vc {TileVertexCapture.Report()}" +
            (kbPerFrame / 1024.0 > 2.0 ? "  <-- over S5 budget" : ""));
        if (!_loggedSamples && TileVertexCapture.TotalSprites > 0) { _loggedSamples = true; Mod.Logger.Info("[rc] samples: " + TileVertexCapture.Summary()); }
    }

    private long _lastAlloc;
    private long _lastAllocTick;
    private long _lastCaptureIdleLog;
    private string _lastSettingsSig = "";
    private bool? _autoDumpEnv;
    /// <summary>False until the initial env/persisted values have been pushed through
    /// QualityPanel.OnChanged once. The dirty-renderer auto-promotion must not run there:
    /// RC_RT_MODE=0 with RC_RT_SCROLL=1 has to stay strictly Vanilla in automated A/B runs.</summary>
    private bool _settingsSeeded;
    private bool _lastScrollOn;
    private static readonly bool _rtFreezeEnv = Environment.GetEnvironmentVariable("RC_RT_FREEZE") == "1";
    private static readonly bool _rtStickyEnv = Environment.GetEnvironmentVariable("RC_RT_STICKY") == "1";

    private void PushLayer(CaptureLayer layer)
    {
        if (_gpu == null || !_enabled || !DrawCaptureSystem.Enabled) return;
        int li = DrawCaptureSystem.LayerIndex(layer);
        if (li < 0 || li >= DrawCaptureSystem.LayerCount) return;
        if (PatchScope.Active)
        {
            // Band repair: PatchScope already shifted LayerGbuffer._layer[li] in lockstep with
            // vanilla's RT. Erase and rasterise ONLY the newly captured strip inside CurrentBand.
            Rectangle band = PatchScope.CurrentBand;
            if (band.Width <= 0 || band.Height <= 0) return;
            try
            {
                if (!TileVertexCapture.TryGetStream(li, out IntPtr[] tex, out int[] cnt, out int texCount,
                        out IntPtr verts, out int vcount, out _, out _, out _, out _))
                {
                    texCount = 0;
                    vcount = 0;
                    verts = IntPtr.Zero;
                }
                _gpu.PushLayerBand(li, band.X, band.Y, band.Width, band.Height,
                    tex, cnt, texCount, verts, vcount,
                    _tilesX * 16, _tilesY * 16, PatchScope.BandIndex == 0);
            }
            catch (Exception e) { Mod.Logger.Warn("[rc] push layer band: " + e.Message); }
            return;
        }
        try
        {
            // An EMPTY pass still has to reach the GPU: its vanilla RT was cleared to
            // transparent this frame, so the companion buffer must be cleared too. Returning
            // early here left the previous pass's quads in the layer G-buffer while the RT
            // went empty (walk out of a lake, fly into open sky) and the merge then reported
            // coverage with no albedo behind it - a ghost surface that occludes GI light.
            if (!TileVertexCapture.TryGetStream(li, out IntPtr[] tex, out int[] cnt, out int texCount,
                    out IntPtr verts, out int vcount, out ulong geoSig, out ulong emitSig,
                    out ulong rasterSig, out bool hasCaustic))
            {
                texCount = 0;
                vcount = 0;
                verts = IntPtr.Zero;
                geoSig = 0UL;
                emitSig = 0UL;
                rasterSig = 0UL;
                hasCaustic = false;
            }
            _gpu.PushLayer(li, tex, cnt, texCount, verts, vcount, geoSig, emitSig, rasterSig, hasCaustic,
                _tilesX * 16, _tilesY * 16);
        }
        catch (Exception e) { Mod.Logger.Warn("[rc] push layer: " + e.Message); }
    }

    private bool _gbufferStarted;
    private bool _pbrBuilt;
    private bool _frameRanThisTick;


    private void DumpLayerRts()
    {
        if (Main.gameMenu || _gpu == null) return;
        try
        {
            var inst = Main.instance;
            string dir = Path.Combine(Main.SavePath, "radiance_rts");
            Directory.CreateDirectory(dir);
            foreach (string old in Directory.GetFiles(dir, "*.raw")) try { File.Delete(old); } catch { }
            DumpRt(dir, "black", inst.blackTarget);
            DumpRt(dir, "wall", inst.wallTarget);
            DumpRt(dir, "tile", inst.tileTarget);
            DumpRt(dir, "tile2", inst.tile2Target);
            DumpRt(dir, "screen", Main.screenTarget);
            try
            {
                string passesDir = Path.Combine(dir, "passes");
                _gpu.DumpPasses(passesDir);
                _gpu.CaptureCascadeLevels(passesDir);
            }
            catch (Exception e) { Mod.Logger.Warn("[rc] dump passes failed: " + e.Message); }
            Mod.Logger.Info($"[rc] dumped layer RTs -> {dir}");
        }
        catch (Exception e) { Mod.Logger.Warn("[rc] dump rts failed: " + e); }
    }

    private void DumpRt(string dir, string name, RenderTarget2D rt)
    {
        if (rt == null || rt.IsDisposed) return;
        int w = rt.Width, h = rt.Height;
        var data = new Color[w * h];
        try { rt.GetData(data); }
        catch (Exception e) { Mod.Logger.Warn($"[rc] dump {name} GetData: {e.Message}"); return; }
        var bytes = new byte[w * h * 4];
        for (int i = 0; i < data.Length; i++)
        {
            bytes[i * 4 + 0] = data[i].R;
            bytes[i * 4 + 1] = data[i].G;
            bytes[i * 4 + 2] = data[i].B;
            bytes[i * 4 + 3] = data[i].A;
        }
        File.WriteAllBytes(Path.Combine(dir, $"{name}_{w}x{h}.raw"), bytes);
    }

    private void PushLayerRtSlot(int slot, RenderTarget2D rt)
    {
        if (rt == null || rt.IsDisposed) return;
        IntPtr tex = Fna3dInterop.GetTextureHandle(rt);
        if (tex == IntPtr.Zero) return;
        IntPtr native = Fna3dInterop.GetNativeD3D11Resource(tex);
        if (native == IntPtr.Zero) return;
        try { _gpu.PushLayerRt(slot, native, rt.Width, rt.Height); }
        catch (Exception e) { Mod.Logger.Warn("[rc] push layer rt failed: " + e.Message); }
    }

    private void SyncLayerRts()
    {
        if (_gpu == null) return;
        var inst = Main.instance;
        if (inst == null) return;
        // Fixed slot order: 0 = wall, 1 = tile2, 2 = tile, 3 = water. The merge pass
        // samples vanilla's own unlit layer RTs through these slots.
        PushLayerRtSlot(0, inst.wallTarget);
        PushLayerRtSlot(1, inst.tile2Target);
        PushLayerRtSlot(2, inst.tileTarget);
        PushLayerRtSlot(3, Main.waterTarget);
    }

    /// <summary>
    /// Re-align the per-layer companion G-buffers onto this frame's origin. A layer RT
    /// pixel IS a world pixel (vanilla draws them 1:1, without the zoom), so the offset is
    /// literally P_gi - P_L in pixels - no scaling involved.
    /// </summary>
    /// <summary>
    /// Re-align the per-layer companion G-buffers onto this frame's origin. A layer RT
    /// pixel IS a world pixel (vanilla draws them 1:1, without the zoom), so every offset
    /// is an integer number of pixels.
    ///
    /// There are TWO offset sets and they are NOT the same:
    ///  * our companion buffers are all rasterised from the same live anchor
    ///    (Camera.UnscaledPosition - offScreenRange) in the frame that drew them, so one
    ///    shared offset - sceneTilePos minus that anchor, zero in practice - puts them in
    ///    the GI frame;
    ///  * vanilla's layer RTs each carry their own sceneXxxPos, and those four are assigned
    ///    at four different points inside the renderNow block (Main.cs:79369-79392) with a
    ///    full Draw() between them, so they legitimately differ by the camera motion that
    ///    happens in between.
    /// Using the vanilla anchors for both double corrected by exactly that delta, so the
    /// merged G-buffer shifted a few pixels on every 15 Hz layer refresh.
    /// </summary>
    private long _lastOffsetLog;
    private int _lastOffsetSig = int.MinValue;
    private void MergeGbuffers(int rtW, int rtH)
    {
        if (_gpu == null || rtW <= 0 || rtH <= 0) return;
        Vector2 gi = Main.sceneTilePos;   // P_gi == sceneTilePos: the composite then uses vanilla's own formula
        Vector2 wall = Main.sceneWallPos, tile2 = Main.sceneTile2Pos, water = Main.sceneWaterPos;

        // TileDrawing and WallDrawing rasterise at (int)screenPosition while vanilla writes float
        // screenPosition - offScreenRange into scene*Pos. Floor static-layer anchors to match the
        // actual texel origin inside tileTarget/wallTarget/tile2Target and companion G-buffers.
        Vector2 giF = FloorVec(gi);
        Vector2 wallF = FloorVec(wall);
        Vector2 tile2F = FloorVec(tile2);

        // Vanilla RT offsets, from the anchors the game recorded right after each Render*.
        int wx = (int)(giF.X - wallF.X), wy = (int)(giF.Y - wallF.Y);
        int t2x = (int)(giF.X - tile2F.X), t2y = (int)(giF.Y - tile2F.Y);
        int wtx = (int)MathF.Round(giF.X - water.X), wty = (int)MathF.Round(giF.Y - water.Y);

        // Companion-buffer offsets, from the anchor that was live when each buffer was
        // rasterised. NOT the live anchor: these buffers are static between world
        // re-renders, so a per-frame anchor would slide them every frame.
        Vector2 aw = DrawCaptureSystem.PushAnchorVec[LayerGbuffer.Wall];
        Vector2 a2 = DrawCaptureSystem.PushAnchorVec[LayerGbuffer.Tile2];
        Vector2 at = DrawCaptureSystem.PushAnchorVec[LayerGbuffer.Tile];
        Vector2 awt = DrawCaptureSystem.PushAnchorVec[LayerGbuffer.Water];
        Vector2 dynA = DrawCaptureSystem.DynAnchor;
        Vector2 ow = CompanionOff(giF, aw == Vector2.Zero ? wallF : FloorVec(aw), wallF);
        Vector2 o2 = CompanionOff(giF, a2 == Vector2.Zero ? tile2F : FloorVec(a2), tile2F);
        Vector2 ot = CompanionOff(giF, at == Vector2.Zero ? giF : FloorVec(at), giF);
        Vector2 owt = CompanionOff(giF, awt, water);
        Vector2 od = dynA == Vector2.Zero ? Vector2.Zero : new Vector2(
            MathF.Round(gi.X - dynA.X), MathF.Round(gi.Y - dynA.Y));

        // Log on CHANGE, at most once a second. A static camera keeps every offset at (0,0) and
        // the once-a-second line said the same thing 549 times in one ten-minute session.
        long now = Environment.TickCount64;
        int offSig = HashCode.Combine(
            HashCode.Combine(wx, wy, t2x, t2y, wtx, wty, (int)ow.X, (int)ow.Y),
            HashCode.Combine((int)o2.X, (int)o2.Y, (int)ot.X, (int)ot.Y,
                (int)owt.X, (int)owt.Y, (int)od.X, (int)od.Y));
        if ((RcLog.Verbose || offSig != _lastOffsetSig) && now - _lastOffsetLog > 1000)
        {
            _lastOffsetSig = offSig;
            _lastOffsetLog = now;
            Mod.Logger.Info($"[rc] offsets: A wall=({wx},{wy}) tile2=({t2x},{t2y}) water=({wtx},{wty}) | " +
                $"G wall=({ow.X},{ow.Y}) tile2=({o2.X},{o2.Y}) tile=({ot.X},{ot.Y}) " +
                $"water=({owt.X},{owt.Y}) dyn=({od.X},{od.Y})");
        }

        ReadOnlySpan<Gpu.LayerMergeOffsets> layerOffsets =
        [
            new(wx, wy, (int)ow.X, (int)ow.Y),
            new(t2x, t2y, (int)o2.X, (int)o2.Y),
            new(0, 0, (int)ot.X, (int)ot.Y),
            new(wtx, wty, (int)owt.X, (int)owt.Y),
        ];
        int mod4X = ((int)giF.X) & 3;
        int mod4Y = ((int)giF.Y) & 3;
        _gpu.MergeGbuffers(rtW, rtH, layerOffsets,
            (int)od.X, (int)od.Y,
            DrawCaptureSystem.DynamicBase.X + Main.screenWidth * 0.5f,
            DrawCaptureSystem.DynamicBase.Y + Main.screenHeight * 0.5f,
            ZoomX(), DrawCaptureSystem.DynamicEnabled,
            Main.screenWidth, Main.screenHeight,
            mod4X, mod4Y);
        // The pass is consumed: the next world render takes a fresh anchor.
        DrawCaptureSystem.EndPass();
    }

    private static Vector2 FloorVec(Vector2 v)
        => new Vector2(MathF.Floor(v.X), MathF.Floor(v.Y));

    /// <summary>Placement offset for a companion buffer: GI origin minus the anchor that was
    /// live when that buffer was rasterised. Falls back to the vanilla anchor until the
    /// layer has been captured at least once.</summary>
    private static Vector2 CompanionOff(Vector2 gi, Vector2 captureAnchor, Vector2 vanillaAnchor)
    {
        Vector2 a = captureAnchor == Vector2.Zero ? vanillaAnchor : captureAnchor;
        return new Vector2(MathF.Round(gi.X - a.X), MathF.Round(gi.Y - a.Y));
    }

    // ---- P1: lossless duplicate-tick GI reuse (120/144 FPS) -------------------
    // At 120 fps (HighFPSSupport) Main.DoDraw runs twice per GameUpdateCount. The second draw of a
    // tick re-runs the entire cascade chain for a world state that has not changed at all, and the
    // only reason it was ever needed is that the composite must see the LIVE ScreenIn (the albedo
    // of THIS frame). The light field, however, is a pure function of state that only advances on a
    // simulation tick, so it can be reused verbatim: same tick, same camera/anchor, same viewport,
    // same captured layers, same dynamic lights => the chain would write the identical textures.
    //
    // Every field below is a conservative guard: any doubt takes the normal full path.
    private static long _subTickGiSkips;
    private bool _lastGiValid;
    private uint _lastGiSimTick;
    private Vector2 _lastGiScreenPos;
    private Vector2 _lastGiScenePos;
    private float _lastGiZoom;
    private int _lastGiScreenW, _lastGiScreenH;
    private int _lastGiRtW, _lastGiRtH;
    private int _lastGiGeoVer, _lastGiEmitVer, _lastGiEntVer, _lastGiDynVer;
    private int _lastGiRasterStamp;
    private int _lastGiDynLightCount, _lastGiStaticEmitVer;
    private long _lastGiDirtyMarks;

    /// <summary>
    /// True when this draw frame is a duplicate of the simulation tick the cached GI result was
    /// recorded for AND every input of the compute chain is unchanged since then.
    ///
    /// ALL of the following must hold; anything else re-runs the chain:
    ///  * same Main.GameUpdateCount (a real new tick always recomputes);
    ///  * nothing pending that would change the chain's inputs (latched RT/GI rebuild, profiler
    ///    calibration window, a frame-sequence dump that wants consecutive real frames);
    ///  * identical camera, GI anchor, zoom and viewport (the layer content moves with the anchor,
    ///    and the composite maps screen->GI with the live camera);
    ///  * identical captured layer content: the four LayerGbuffer content versions, the raster
    ///    stamp (bumped by any re-rasterisation, including a UV-only animation frame the content
    ///    versions deliberately ignore) and the dirty-tile mark counter (a pending static-emitter
    ///    scan would produce a different light field);
    ///  * identical dynamic lights: emitter count, static-emit version and no pending static scan.
    /// </summary>
    private bool CanReuseGiFrame(RenderTarget2D rt)
    {
        if (!_lastGiValid || _gpu == null || Main.drawToScreen) return false;
        if (_reinitPending || RcProfiler.IsCalibrating || _seqLeft > 0) return false;
        if (Main.GameUpdateCount != _lastGiSimTick) return false;
        if (Main.screenPosition != _lastGiScreenPos) return false;
        if (Main.sceneTilePos != _lastGiScenePos) return false;
        if (Main.screenWidth != _lastGiScreenW || Main.screenHeight != _lastGiScreenH) return false;
        if (rt.Width != _lastGiRtW || rt.Height != _lastGiRtH) return false;
        if (ZoomX() != _lastGiZoom) return false;
        if (_gpu.GeoContentVersion != _lastGiGeoVer
            || _gpu.EmitContentVersion != _lastGiEmitVer
            || _gpu.EntityContentVersion != _lastGiEntVer
            || _gpu.DynContentVersion != _lastGiDynVer
            || _gpu.RasterStamp != _lastGiRasterStamp) return false;
        if (DirtyTiles.Marks != _lastGiDirtyMarks) return false;
        if (DynamicLightCapture.Count != _lastGiDynLightCount) return false;
        if (DynamicLightCapture.StaticEmitVersion != _lastGiStaticEmitVer) return false;
        if (DynamicLightCapture.StaticDirty) return false;
        return true;
    }

    /// <summary>Snapshot the inputs of the compute chain that was just recorded (or reused).
    /// Does not touch <see cref="_lastGiValid"/>: only a completed chain (or a guard that already
    /// passed) may be reused, a failed one must not be.</summary>
    private void CaptureGiReuseState(RenderTarget2D rt)
    {
        _lastGiSimTick = Main.GameUpdateCount;
        _lastGiScreenPos = Main.screenPosition;
        _lastGiScenePos = Main.sceneTilePos;
        _lastGiZoom = ZoomX();
        _lastGiScreenW = Main.screenWidth;
        _lastGiScreenH = Main.screenHeight;
        _lastGiRtW = rt.Width;
        _lastGiRtH = rt.Height;
        _lastGiGeoVer = _gpu.GeoContentVersion;
        _lastGiEmitVer = _gpu.EmitContentVersion;
        _lastGiEntVer = _gpu.EntityContentVersion;
        _lastGiDynVer = _gpu.DynContentVersion;
        _lastGiRasterStamp = _gpu.RasterStamp;
        _lastGiDirtyMarks = DirtyTiles.Marks;
        _lastGiDynLightCount = DynamicLightCapture.Count;
        _lastGiStaticEmitVer = DynamicLightCapture.StaticEmitVersion;
    }

    private void ApplyScreenGi(RenderTarget2D rt)
    {
        if (!_enabled || _gpu == null) return;
        if (rt == null || rt.IsDisposed || _screenDst == null || _screenDst.IsDisposed) return;
        if (Main.drawToScreen) return;
        try
        {
            float z = ZoomX();
            float halfW = Main.screenWidth * 0.5f, halfH = Main.screenHeight * 0.5f;
            // Vanilla composites a layer RT at screen offset (sceneXxxPos - screenPosition)
            // (Main.cs:81478), and that screenPosition is the value at BLIT time - the live
            // one. The GI domain ORIGIN stays our capture anchor (that is where the layer
            // content was rasterised), but the screen->GI mapping must use the live camera.
            // Using the frozen capture snapshot for both slid the G-buffer sampling by one
            // frame of camera motion every frame: the G-buffer flickered while the albedo -
            // which is blitted 1:1 into the same screen space - could not.
            float leftWorldPx = Main.screenPosition.X + halfW + (0.5f - halfW) / z;
            float topWorldPx = Main.screenPosition.Y + halfH + (0.5f - halfH) / z;
            float minGX = (leftWorldPx - Main.sceneTilePos.X) / 16f;
            float topGY = _tilesY - (topWorldPx - Main.sceneTilePos.Y) / 16f;
            float tileScale = 1f / (16f * z);

            float rightGX = minGX + rt.Width * tileScale;
            float botGY = topGY - rt.Height * tileScale;
            float visLeft = MathF.Max(0f, minGX);
            float visRight = MathF.Min(_tilesX, rightGX);
            float visBot = MathF.Max(0f, botGY);
            float visTop = MathF.Min(_tilesY, topGY);
            float viewW = MathF.Max(1f, rightGX - minGX);
            float viewH = MathF.Max(1f, topGY - botGY);
            float covX = MathF.Max(0f, visRight - visLeft) / viewW;
            float covY = MathF.Max(0f, visTop - visBot) / viewH;
            if (Main.sceneTilePos == Vector2.Zero || covX < 0.75f || covY < 0.75f)
            {
                Main.renderNow = true;
                ManagedRtDispatcher.MarkDirty();
                DrawCaptureSystem.EndPass();
                DynamicLightCapture.MarkStaticDirty();
                _gpu.NotifyTeleport();
                _lastGiValid = false;   // discontinuity: the cached light field is not reusable
                BlitTextureToFna(_ourCapture, _screenDst);
                return;
            }

            Main.instance.GraphicsDevice.SetRenderTarget(null);
            IntPtr srcTex = Fna3dInterop.GetTextureHandle(rt);
            IntPtr dstTex = Fna3dInterop.GetTextureHandle(_screenDst);
            IntPtr src = IntPtr.Zero, dst = IntPtr.Zero;
            if (srcTex != IntPtr.Zero && dstTex != IntPtr.Zero)
            {
                src = Fna3dInterop.GetNativeD3D11Resource(srcTex);
                dst = Fna3dInterop.GetNativeD3D11Resource(dstTex);
            }
            if (src == IntPtr.Zero || dst == IntPtr.Zero)
            {
                // The capture has already been redirected into _ourCapture, so bailing out here
                // without writing _screenDst would present a target the composite never touched
                // (blank/black frame). Fall back to the straight albedo copy and retry the GI on
                // the next frame: a missing handle is transient (device reset, RT rebuild).
                Logx.WarnThrottled("screen-gi-handles",
                    $"[rc] screen GI skipped: no native D3D11 handle for the screen targets " +
                    $"(srcTex=0x{srcTex:x}, dstTex=0x{dstTex:x}) - albedo blit fallback");
                try { BlitTextureToFna(_ourCapture, _screenDst); }
                catch (Exception be)
                {
                    Logx.WarnThrottled("screen-gi-blit", "[rc] albedo fallback blit failed: " + be.Message);
                }
                return;
            }

            SyncLayerRts();
            RcProfiler.MetricsVisible = QualityPanel.Visible || RcProfiler.ShowMiniHud || _diagEnvEnabled || _autotestEnvEnabled
#if RC_DEV_TOOLS
                || LightStressTest.Enabled
#endif
                || PathBench.IsPlaying;
            RcProfiler.GpuBeginFrame();
            bool reuseGi;
            Exception runFrameErr = null;
            // One shared lazy D3DGraphicsStateScope across Dynamic + Entity + DynamicLights AND
            // the trailing direct-RTV screen composite PS (only 1 Get*/Set* round-trip per frame).
            using (_gpu.BeginGraphicsBatch())
            {
                if (_dynPushPending)
                {
                    _dynPushPending = false;
                    PushLayer(CaptureLayer.Dynamic);
                }
                if (!DrawCaptureSystem.WasBegun(CaptureLayer.Entity))
                    TileVertexCapture.BeginLayer(DrawCaptureSystem.LayerIndex(CaptureLayer.Entity));
                PushLayer(CaptureLayer.Entity);
                _gpu.PrepareScreenIn(src, rt.Width, rt.Height);
                IntPtr weatherRes = IntPtr.Zero;
                if (_weatherCapturedThisFrame && _weatherCapture != null && !_weatherCapture.IsDisposed)
                {
                    IntPtr wTex = Fna3dInterop.GetTextureHandle(_weatherCapture);
                    if (wTex != IntPtr.Zero) weatherRes = Fna3dInterop.GetNativeD3D11Resource(wTex);
                }
                IntPtr bgWeatherRes = IntPtr.Zero;
                if (_bgWeatherCapturedThisFrame && _bgWeatherCapture != null && !_bgWeatherCapture.IsDisposed)
                {
                    IntPtr bgTex = Fna3dInterop.GetTextureHandle(_bgWeatherCapture);
                    if (bgTex != IntPtr.Zero) bgWeatherRes = Fna3dInterop.GetNativeD3D11Resource(bgTex);
                }
                _gpu.PrepareWeatherIn(weatherRes, bgWeatherRes);
                // P1 (120 FPS): on a duplicate-tick draw with identical inputs the compute chain would
                // write the same textures it already wrote for this tick, so skip it and only re-run
                // the composite over the LIVE ScreenIn. See CanReuseGiFrame for the exact conditions.
                reuseGi = CanReuseGiFrame(rt);
                if (!reuseGi)
                {
                    _gpu.PrepareDynamicLights(Main.sceneTilePos.X, Main.sceneTilePos.Y);
                }
                // Detach OM RTV (e.g. DynamicLightG0 / LayerG0_Entity) before Compute reads them as SRVs.
                _gpu.UnbindGraphicsRtv();

                // Compute phase: one shared ComputeBatchScope keeps samplers/CBs live across
                // MergeGbuffers -> RunFrame -> ApplyScreen (Relight + FogComposite) and guarantees
                // full CS unbind before returning to FNA.
                using (_gpu.BeginComputeBatch())
                {
                    if (reuseGi)
                    {
                        _subTickGiSkips++;
                        _frameRanThisTick = true;
                        DrawCaptureSystem.EndPass();
                    }
                    else
                    {
                        MergeGbuffers(_tilesX * 16, _tilesY * 16);
                        try
                        {
                            RunFrame();
                            _frameRanThisTick = true;
                            _lastGiValid = true;
                        }
                        catch (Exception e)
                        {
                            _lastGiValid = false;
                            runFrameErr = e;
                        }
                    }
                    if (runFrameErr == null)
                    {
                        CaptureGiReuseState(rt);
                        _gpu.ApplyScreen(src, dst, rt.Width, rt.Height, minGX, topGY, tileScale, ScreenStageFull);
                    }
                }
            }
            if (runFrameErr != null)
            {
                Disable($"frame error (ApplyScreenGi): {runFrameErr}");
                try { DumpGpuDiag(); } catch (Exception de) { Mod.Logger.Warn($"[rc] diagnostic dump after the frame error failed: {de.Message}"); }
                try
                {
                    if (_ourCapture != null && !_ourCapture.IsDisposed
                        && _screenDst != null && !_screenDst.IsDisposed)
                        BlitTextureToFna(_ourCapture, _screenDst);
                }
                catch (Exception be)
                {
                    Logx.WarnThrottled("screen-gi-blit", "[rc] fallback blit after RunFrame error failed: " + be.Message);
                }
                return;
            }
            _screenGiConsecFails = 0;
        }
        catch (Exception e)
        {
            _lastGiValid = false;   // any failure: never reuse a result we are not sure about
            // Put the unlit capture back FIRST, in its own try/catch: the compute phase may have
            // cleared or half-written the destination, and a failed frame must not also be a black
            // frame. This is deliberately inside a nested guard - the exception being handled can
            // itself be a lost device, and a throw from the fallback must not skip the fault
            // accounting below.
            try
            {
                if (_ourCapture != null && !_ourCapture.IsDisposed
                    && _screenDst != null && !_screenDst.IsDisposed)
                    BlitTextureToFna(_ourCapture, _screenDst);
            }
            catch (Exception be)
            {
                Logx.WarnThrottled("screen-gi-blit", "[rc] fallback blit after a screen GI failure failed: " + be.Message);
            }

            _screenGiConsecFails++;
            if (_screenGiConsecFails >= ScreenGiMaxConsecFails)
            {
                Mod.Logger.Warn($"[rc] screen GI failed {_screenGiConsecFails} consecutive frames, fault-disabling:\n" + e);
                // Disable() the whole takeover instead of poking the panel value: writing
                // QualityPanel.Values[GiEnabledRow] = 0f directly does NOT raise OnChanged, so
                // _enabled stayed true and every frame kept paying for the failing chain - and the
                // next save persisted that 0 into the user's config, turning a transient GPU
                // fault into a permanent settings change.
                Disable($"screen GI failed {_screenGiConsecFails} consecutive frames");
                _screenGiOn = false;
            }
            else
            {
                Mod.Logger.Warn($"[rc] screen GI transient failure ({_screenGiConsecFails}/{ScreenGiMaxConsecFails}):\n" + e);
            }
        }
    }

    // ---- 2. light query family: White during albedo mode, orig otherwise ----
    private void InstallLightWhiteDetour()
    {
        On_Lighting.GetColor_int_int += LightHook;
        On_Lighting.GetColor_int_int_Color += LightHook;
        On_Lighting.GetColorClamped += LightHook;
        On_Lighting.GetCornerColors += CornerHook;
        On_Lighting.GetColor9Slice_int_int_refColorArray += SliceHook;
        On_Lighting.GetColor9Slice_int_int_refVector3Array += SliceHookV3;
        On_Lighting.GetColor4Slice_int_int_refColorArray += SliceHook;
        On_Lighting.GetColor4Slice_int_int_refVector3Array += SliceHookV3;
    }

    private void UninstallLightWhiteDetour()
    {
        On_Lighting.GetColor_int_int -= LightHook;
        On_Lighting.GetColor_int_int_Color -= LightHook;
        On_Lighting.GetColorClamped -= LightHook;
        On_Lighting.GetCornerColors -= CornerHook;
        On_Lighting.GetColor9Slice_int_int_refColorArray -= SliceHook;
        On_Lighting.GetColor9Slice_int_int_refVector3Array -= SliceHookV3;
        On_Lighting.GetColor4Slice_int_int_refColorArray -= SliceHook;
        On_Lighting.GetColor4Slice_int_int_refVector3Array -= SliceHookV3;
    }

    private Color LightHook(On_Lighting.orig_GetColor_int_int orig, int x, int y)
        => ShouldWhiteLight ? Color.White : orig(x, y);

    private Color LightHook(On_Lighting.orig_GetColor_int_int_Color orig, int x, int y, Color old)
        => ShouldWhiteLight ? Color.White : orig(x, y, old);

    private Color LightHook(On_Lighting.orig_GetColorClamped orig, int x, int y, Color old)
        => ShouldWhiteLight ? Color.White : orig(x, y, old);

    private void CornerHook(On_Lighting.orig_GetCornerColors orig,
        int centerX, int centerY, out Terraria.Graphics.VertexColors vertices, float scale)
    {
        if (ShouldWhiteLight)
        {
            vertices = default;
            vertices.TopLeftColor = Color.White;
            vertices.TopRightColor = Color.White;
            vertices.BottomLeftColor = Color.White;
            vertices.BottomRightColor = Color.White;
            return;
        }
        orig(centerX, centerY, out vertices, scale);
    }

    private void SliceHook(On_Lighting.orig_GetColor9Slice_int_int_refColorArray orig,
        int centerX, int centerY, ref Color[] slices)
    {
        if (ShouldWhiteLight)
        {
            for (int i = 0; i < slices.Length; i++) slices[i] = Color.White;
            return;
        }
        orig(centerX, centerY, ref slices);
    }

    private void SliceHook(On_Lighting.orig_GetColor4Slice_int_int_refColorArray orig,
        int centerX, int centerY, ref Color[] slices)
    {
        if (ShouldWhiteLight)
        {
            for (int i = 0; i < slices.Length; i++) slices[i] = Color.White;
            return;
        }
        orig(centerX, centerY, ref slices);
    }

    private void SliceHookV3(On_Lighting.orig_GetColor9Slice_int_int_refVector3Array orig,
        int centerX, int centerY, ref Microsoft.Xna.Framework.Vector3[] slices)
    {
        if (ShouldWhiteLight)
        {
            for (int i = 0; i < slices.Length; i++) slices[i] = Microsoft.Xna.Framework.Vector3.One;
            return;
        }
        orig(centerX, centerY, ref slices);
    }

    private void SliceHookV3(On_Lighting.orig_GetColor4Slice_int_int_refVector3Array orig,
        int centerX, int centerY, ref Microsoft.Xna.Framework.Vector3[] slices)
    {
        if (ShouldWhiteLight)
        {
            for (int i = 0; i < slices.Length; i++) slices[i] = Microsoft.Xna.Framework.Vector3.One;
            return;
        }
        orig(centerX, centerY, ref slices);
    }

    /// <summary>
    /// Restore real unhooked lighting (plus vision-changer boosts) at the entry of
    /// TileDrawing.DrawTiles_EmitParticles so dark buried ores do not spawn Dust 43
    /// while tile sprite albedo rendering stays Color.White.
    /// </summary>
    private static void IlEmitParticlesHook(ILContext il)
    {
        var method = typeof(LightingSystem).GetMethod(
            nameof(ResolveParticleTileLight), BindingFlags.NonPublic | BindingFlags.Static);
        if (method == null || il.Method.Parameters.Count < 7 ||
            il.Method.Parameters[6].ParameterType.Name != nameof(Color))
        {
            Instance?.Mod?.Logger.Warn("[rc] IL_TileDrawing.DrawTiles_EmitParticles skipped: unexpected signature");
            return;
        }
        var c = new ILCursor(il);
        c.Emit(OpCodes.Ldarg_1);                          // int j (tileY)
        c.Emit(OpCodes.Ldarg_2);                          // int i (tileX)
        c.Emit(OpCodes.Ldarg_S, il.Method.Parameters[6]); // Color tileLight
        c.Emit(OpCodes.Call, method);
        c.Emit(OpCodes.Starg_S, il.Method.Parameters[6]); // overwrite tileLight
    }

    private static Color ResolveParticleTileLight(int j, int i, Color tileLight)
    {
        LightingSystem sys = Instance;
        if (sys == null || !sys._albedoMode || sys._bypassAlbedo)
            return tileLight;

        Color realLight;
        sys._bypassAlbedo = true;
        try { realLight = Lighting.GetColor(i, j); }
        finally { sys._bypassAlbedo = false; }

        Player localPlayer = Main.LocalPlayer;
        if (localPlayer != null)
        {
            if (localPlayer.dangerSense && Terraria.GameContent.Drawing.TileDrawing.IsTileDangerous(i, j, localPlayer))
            {
                if (realLight.R < 255) realLight.R = 255;
                if (realLight.G < 50) realLight.G = 50;
                if (realLight.B < 50) realLight.B = 50;
            }
            if (localPlayer.findTreasure && Main.IsTileSpelunkable(i, j))
            {
                if (realLight.R < 200) realLight.R = 200;
                if (realLight.G < 170) realLight.G = 170;
            }
            if (localPlayer.biomeSight)
            {
                Color sightColor = Color.White;
                if (Main.IsTileBiomeSightable(i, j, ref sightColor))
                {
                    if (realLight.R < sightColor.R) realLight.R = sightColor.R;
                    if (realLight.G < sightColor.G) realLight.G = sightColor.G;
                    if (realLight.B < sightColor.B) realLight.B = sightColor.B;
                }
            }
        }
        return realLight;
    }

    // ---- 3. per-frame GI + RT relight ----
    public override void PreUpdateEntities()
    {
        DynamicLightCapture.Enabled = _enabled && !Main.gameMenu && _screenGiOn;
        DynamicLightCapture.BeginUpdate();
        PathBench.OnPreUpdateEntities();
    }

    public override void ModifyScreenPosition()
    {
#if RC_DEV_TOOLS
        LightStressTest.LockEmptySkyCamera();
        ShowcaseTour.LockCamera();
#endif
        PathBench.ApplyCamera();
#if RC_DEV_TOOLS
        // RC_AUTOTEST_PAN=1: deterministic walking-camera harness used to exercise the dirty-rect
        // strip repairs (test-only; inert unless both RC_AUTOTEST and RC_AUTOTEST_PAN are 1).
        if (AutoTest.PanEnabled) Main.screenPosition = AutoTest.ApplyPan(Main.screenPosition);
#endif
    }

    public override void PostUpdateEverything()
    {
#if RC_DEV_TOOLS
        LightStressTest.OnUpdateInjectLights();
#endif
        DynamicLightCapture.EndUpdate();
        PathBench.OnPostUpdateEverything();
    }

    private Vector2 _lastCamCheckPos = new(float.NaN, float.NaN);
    private Vector2 _lastPlayerCheckPos = new(float.NaN, float.NaN);

    private void OnUpdateCameraPositionHook(On_Main.orig_DoDraw_UpdateCameraPosition orig)
    {
        orig();
        if (!_enabled || Main.gameMenu)
        {
            _lastCamCheckPos = new Vector2(float.NaN, float.NaN);
            _lastPlayerCheckPos = new Vector2(float.NaN, float.NaN);
            return;
        }

        Vector2 cam = Main.screenPosition;
        Vector2 playerCenter = Main.LocalPlayer != null && Main.LocalPlayer.active
            ? Main.LocalPlayer.Center
            : Vector2.Zero;

        const float jumpPx = 192f; // 12 tiles in a single frame
        bool camJump = !float.IsNaN(_lastCamCheckPos.X) &&
            (MathF.Abs(cam.X - _lastCamCheckPos.X) > jumpPx ||
             MathF.Abs(cam.Y - _lastCamCheckPos.Y) > jumpPx);
        bool playerJump = playerCenter != Vector2.Zero && !float.IsNaN(_lastPlayerCheckPos.X) &&
            (MathF.Abs(playerCenter.X - _lastPlayerCheckPos.X) > jumpPx ||
             MathF.Abs(playerCenter.Y - _lastPlayerCheckPos.Y) > jumpPx);

        _lastCamCheckPos = cam;
        if (playerCenter != Vector2.Zero) _lastPlayerCheckPos = playerCenter;

        Vector2 liveAnchor = cam - new Vector2(Main.offScreenRange, Main.offScreenRange);
        float maxAnchorLag = MathF.Max(16f, Main.offScreenRange - 8f);
        bool anchorOutOfBounds = Main.sceneTilePos != Vector2.Zero &&
            (MathF.Abs(liveAnchor.X - Main.sceneTilePos.X) >= maxAnchorLag ||
             MathF.Abs(liveAnchor.Y - Main.sceneTilePos.Y) >= maxAnchorLag);

        if (camJump || playerJump || Main.renderNow)
        {
            if (camJump || playerJump)
            {
                Main.renderNow = true;
                _gpu?.NotifyTeleport();
            }
            _lastGiValid = false;   // jump / forced redraw: the cached light field is not reusable
            ManagedRtDispatcher.MarkDirty();
            DrawCaptureSystem.EndPass();
            DynamicLightCapture.MarkStaticDirty();
        }
        else if (anchorOutOfBounds)
        {
            // Managed modes repair the exposed bands as the camera walks (PatchScope strips), so
            // each layer's anchor tracks the camera and this guard normally only sees a stale
            // sceneTilePos by a few pixels - never offScreenRange. MarkDirty() here NaN'd all
            // three anchors and latched every dirty chunk, turning a ONE-layer catch-up into a
            // 9 ms three-layer spike on ordinary walking (and the strip trigger could never fire
            // because this guard ran first). Only rebase when the visible window really is about
            // to walk off the target; keep vanilla's exact behaviour in Vanilla mode.
            if (ManagedRtDispatcher.Active && ManagedRtDispatcher.Mode != RtManagementMode.Vanilla)
            {
                bool hardClip =
                    MathF.Abs(liveAnchor.X - Main.sceneTilePos.X) >= Main.offScreenRange ||
                    MathF.Abs(liveAnchor.Y - Main.sceneTilePos.Y) >= Main.offScreenRange;
                if (hardClip)
                {
                    Main.renderNow = true;
                    ManagedRtDispatcher.RequestSoftRebase();
                    _lastGiValid = false;
                }
            }
            else
            {
                Main.renderNow = true;
                _lastGiValid = false;
                ManagedRtDispatcher.MarkDirty();
            }
        }
    }

    private void OnDoDraw(On_Main.orig_DoDraw orig, Main self, GameTime gameTime)
    {
        RcProfiler.BeginCpu(ProfileMetric.Cpu_TotalFrame);
        RcProfiler.RtFrameReset();   // P0: per-frame attribution of the world-RT block
        if (_enabled && _gpu != null && !Main.gameMenu)
        {
            if (!_gbufferStarted) { _gbufferStarted = true; DrawCaptureSystem.RegisterSpecialTextures(); }
            if (!_pbrBuilt) { _pbrBuilt = true; PbrMaterialRegistry.Build(); }
            DrawCaptureSystem.Enabled = true;
            DrawCaptureSystem.BeginFrame();
        }
        else
        {
            DrawCaptureSystem.Enabled = false;
        }
        bool activeGi = _enabled && _gpu != null && !Main.gameMenu && _screenGiOn;
        bool frameAlbedo = activeGi && SkipVanillaWorldLight;
        _albedoMode = frameAlbedo;
        _bypassAlbedo = false;
        VanillaLightStripper.Active = activeGi;
        DynamicLightCapture.Enabled = activeGi;

        // Vanilla's 9-slice tile plan is only equivalent to the single-draw plan while every
        // light query is forced to white (_albedoMode). Audit once, when a world exists and
        // Main.tileSolid / TileID.Sets are meaningful, then gate the override on it.
        // (Guarded by Audited so the log delegate is not allocated every frame.)
        if (!TileDrawFastPath.Audited && _enabled && _albedoMode && !Main.gameMenu)
            TileDrawFastPath.Audit(Mod.Logger.Info);
        TileDrawFastPath.Active = _enabled && _albedoMode;

        DynamicLightCapture.BeginDraw();
        ManagedRtDispatcher.Active = activeGi;
        // Developer benchmark hooks (env-only; retired from the user panel).
        ManagedRtDispatcher.HoldPasses = _rtFreezeEnv;
        ManagedRtDispatcher.StickyLayers = _rtStickyEnv;
        // Scroll/repair the world RTs instead of re-rasterising them on every camera step.
        // Off = every pass is full area, i.e. exactly the pre-dirty-rect behaviour.
        bool patchNow = QualityPanel.Values[ScrollWorldRtsRow] > 0.5f
                        && _enabled && _albedoMode;
        if (patchNow != PatchScope.Enabled) ManagedRtDispatcher.MarkDirty();
        PatchScope.Enabled = patchNow;
        ManagedRtDispatcher.BeginFrame();
        _appliedGiThisFrame = false;
        _captureActive = false;
        _frameRanThisTick = false;
        bool mapOpenAtDrawStart = Main.mapFullscreen;
        try
        {
            orig(self, gameTime);
        }
        finally
        {
            _albedoMode = false;
            _bypassAlbedo = false;
            VanillaLightStripper.Active = false;
            TileDrawFastPath.Active = false;
            if (!_appliedGiThisFrame) DrawCaptureSystem.EndPass();
            ManagedRtDispatcher.EndFrame();
        }
        GpuAutoConfig.TickAutosave();
        RcProfiler.RtFrameFlush();   // P0: fold vanilla/capture/upload split into the HUD
        RcProfiler.EndCpu(ProfileMetric.Cpu_TotalFrame);
        RcProfiler.TickFrameSpikes();
        // Record true wall-clock frame generation time + diagnostic sample once per rendered frame
        // (including 120/144 FPS sub-tick draws where RunFrame is reused) right after EndCpu so
        // DrawMs and RtFrameMs reflect THIS frame rather than the previous frame.
        if (!Main.gameMenu && !Main.gamePaused && Main.hasFocus && !mapOpenAtDrawStart && !Main.mapFullscreen)
        {
            if (_diagPaused)
            {
                _diagPaused = false;
                RcProfiler.BreakContinuity();
                RcDiag.BreakContinuity();
            }
            RcProfiler.RecordFrameBoundary();
            RcDiag.Record();
        }
        else
        {
            _diagPaused = true;
            RcProfiler.BreakContinuity();
            RcDiag.BreakContinuity();
        }
        // When Main.mapFullscreen is true, Main.DoDraw skips FilterManager.BeginCapture/EndCapture,
        // DoDraw_WallsTilesNPCs, PostDrawTiles, and entity/particle draws (returning right after
        // DrawMap). Running RunFrame() here anyway would advance TemporalResolve and BlockLight
        // with missing Draw-phase AddLight entries, an un-merged G-buffer, and (in managed RT
        // modes) an un-restored Main.sceneTilePos, causing a lighting flash when closing the map.
        // Also check mapOpenAtDrawStart because clicking the map close button or wormhole-clicking
        // inside DrawMap clears Main.mapFullscreen right before DoDraw returns early.
        if (!_frameRanThisTick && _enabled && _gpu != null && !Main.gameMenu
            && !mapOpenAtDrawStart && !Main.mapFullscreen)
        {
            try { RunFrame(); }
            catch (Exception e)
            {
                Disable($"frame error: {e}");
                try { DumpGpuDiag(); } catch (Exception de) { Mod.Logger.Warn($"[rc] diagnostic dump after the frame error failed: {de.Message}"); }
            }
        }
        MaybeLogCapture();
        AutoDumpTick();
        FrameSequenceTick();
        if (_debugTextureReady) DrawDebugView();
#if RC_DEV_TOOLS
        ShowcaseTour.OnAfterDrawFrame();
#endif
    }

    /// <summary>
    /// The panel is an interface layer, not something drawn after DoDraw: layers are
    /// composited with the rest of the UI (so the mouse cursor stays ON TOP of it) and
    /// the layer system supplies the UIScale sprite batch, which is the coordinate
    /// space QualityPanel lays itself out in.
    /// </summary>
    public override void ModifyInterfaceLayers(System.Collections.Generic.List<GameInterfaceLayer> layers)
    {
        int idx = layers.FindIndex(l => l.Name == "Vanilla: Mouse Text");
        if (idx < 0) idx = layers.Count;
        _uiPanelLayer ??= new LegacyGameInterfaceLayer("RadianceCascadesTML: GI Panel",
            DrawUiPanelLayer,
            InterfaceScaleType.UI);
        layers.Insert(idx, _uiPanelLayer);
    }

    private static bool DrawUiPanelLayer()
    {
        Ui.UiInput.BeginFrame();
        if (QualityPanel.Visible) QualityPanel.DrawInBatch(Main.spriteBatch);
        if (Sky.SkySplineWindow.Visible) Sky.SkySplineWindow.DrawInBatch(Main.spriteBatch);
        Ui.PathBenchWindow.DrawInBatch(Main.spriteBatch);
        if (RcProfiler.ShowMiniHud) RcProfiler.DrawMiniHud(Main.spriteBatch);
        return true;
    }

    // ---- debug view (intermediate buffer preview on screen) ----
    private Texture2D _debugTex;

    private int DebugMode => (int)QualityPanel.Values[DebugThumbnailRow];
    private bool _debugTextureReady => DebugMode > 0 && _debugTex != null && _enabled;

    private static string DebugViewName(int mode) => mode switch
    {
        1 => "Cascade0 (direct GI)",
        2 => "ScatterMip1",
        3 => "ScatterMip2",
        4 => "ScatterMip3",
        5 => "SDF + emit",
        6 => "BlockLight",
        7 => "WorldData (block/meta/wall/opaque)",
        8 => "World albedo (material)",
        9 => "Emitters",
        _ => "off (vanilla + GI relight)",
    };

    private void DrawDebugView()
    {
        try
        {
            SpriteBatch sb = Main.spriteBatch;
            // Thumbnail must follow the CURRENT GI texture, not the old 384x256 assumption:
            // the field is a square power-of-two now (1024x1024 at prec 2, 512x512 world
            // light), so a fixed 3:2 rect would stretch it.
            // _debugTex is a redirected 1x1 handle: its C# Width/Height stay 1, the real size
            // lives on the GPU-side debug target.
            int texW = 256, texH = 256;
            if (_gpu != null) { texW = _gpu.DebugW; texH = _gpu.DebugH; }
            if (texW < 8) texW = 256; if (texH < 8) texH = 256;
            const int MaxW = 384;
            float k = Math.Min(1f, MaxW / (float)texW);
            int W = Math.Max(1, (int)(texW * k));
            int H = Math.Max(1, (int)(texH * k));
            int x = 18, y = Main.screenHeight - H - 18;

            sb.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.LinearClamp,
                DepthStencilState.None, RasterizerState.CullNone);
            // backdrop so the thumbnail reads over any scene brightness
            sb.Draw(TextureAssets.MagicPixel.Value,
                new Rectangle(x - 3, y - 26, W + 6, H + 34), Color.Black * 0.72f);
            sb.Draw(_debugTex, new Rectangle(x, y, W, H), Color.White);
            Utils.DrawBorderString(sb, $"[{DebugMode}] {DebugViewName(DebugMode)}",
                new Vector2(x + 2f, y - 22f), Color.Yellow, 0.9f);
            sb.End();
        }
        catch (Exception e)
        {
            Mod.Logger.Warn("[rc] debug draw failed, disabling: " + e.Message);
            QualityPanel.Values[DebugThumbnailRow] = 0f;
            try { _gpu?.SetDebugView(0); } catch { }
        }
    }

    private int _wtnCalls;

    private void OnWallsTilesNPCs(On_Main.orig_DoDraw_WallsTilesNPCs orig, Main self)
    {
        _wtnCalls++;
        if (_wtnCalls == 1 || (RcLog.Verbose && _wtnCalls % 600 == 0))
            Mod.Logger.Info($"[rc] WallsTilesNPCs hook fired (call {_wtnCalls})");

        // P1: vanilla reassigns sceneTilePos/sceneTile2Pos/sceneWallPos right after each
        // Render* call (Main.cs:79369-79383), so a throttled (suppressed) render still made
        // the game believe the stale RT was fresh at the LIVE camera. This is the last point
        // before those anchors are read (tileTarget :81478, blackTarget :81609,
        // wallTarget :81611, tile2Target :81517), so the true render anchor goes back here.
        // On a frame where the managed pass ran this is a no-op.
        ManagedRtDispatcher.RestoreWorldAnchors();

        bool prevWtn = _inWallsTilesNPCs;
        _inWallsTilesNPCs = true;
        try { orig(self); }
        finally { _inWallsTilesNPCs = prevWtn; }

        // waterTarget is composited after this method returns (Main.cs:79875). Its scene anchor is
        // driven entirely by vanilla's own ladder (ShouldIntercept always passes Water through),
        // so there is nothing to restore here.

        if (_wtnCalls == 1 || (RcLog.Verbose && (_wtnCalls <= 5 || _wtnCalls % 300 == 0)))
            LogStats();
    }

    private void LogStats()
    {
        var inst = Main.instance;
        // P0/P1: the frame-level split, printed next to the pass-level numbers so the log
        // answers "how often does the pass run" and "who spends the time" without a rebuild.
        float rtFrame = RcProfiler.GetSmooth(ProfileMetric.Cpu_RtFrameTotal);
        float rtCap = RcProfiler.GetSmooth(ProfileMetric.Cpu_RtFrameCapture);
        float rtCapAll = RcProfiler.GetSmooth(ProfileMetric.Cpu_RtFrameCaptureAll);
        float rtUp = RcProfiler.GetSmooth(ProfileMetric.Cpu_RtFrameUpload);
        float rtVan = RcProfiler.GetSmooth(ProfileMetric.Cpu_RtFrameVanilla);
        // CPU breakdown of the stages that already have a stopwatch: the pass-level metrics used
        // to be readable only when the profiler panel was up, so a benchmark log could say "the RT
        // block costs 9 ms" but not which stage owns them.
        float cpuGi = RcProfiler.GetSmooth(ProfileMetric.Cpu_GiCompute);
        float cpuMerge = RcProfiler.GetSmooth(ProfileMetric.Cpu_GbufferMerge);
        float cpuDyn = RcProfiler.GetSmooth(ProfileMetric.Cpu_DynLights);
        float cpuGbr = RcProfiler.GetSmooth(ProfileMetric.Cpu_GbufferRaster);
        float cpuRelit = RcProfiler.GetSmooth(ProfileMetric.Cpu_RelightComposite);
        // The frame budget this mod is judged on: DoDraw total, the world-RT block inside it,
        // and everything else. Before this line existed the log could only show our own share,
        // which is why "where is the remaining CPU" had no answer.
        float frameMs = RcProfiler.GetSmooth(ProfileMetric.Cpu_TotalFrame);
        float updMs = RcProfiler.GetSmooth(ProfileMetric.Cpu_UpdateFrame);
        float restMs = Math.Max(0f, frameMs - rtFrame);
        float lTile = RcProfiler.GetSmooth(ProfileMetric.Cpu_RtTile);
        float lTile2 = RcProfiler.GetSmooth(ProfileMetric.Cpu_RtTile2);
        float lWall = RcProfiler.GetSmooth(ProfileMetric.Cpu_RtWall);
        float lWater = RcProfiler.GetSmooth(ProfileMetric.Cpu_RtWater);
        float lBg = RcProfiler.GetSmooth(ProfileMetric.Cpu_RtBackground);
        Mod.Logger.Info($"[stat] hook={_wtnCalls} tick={_tickCount}" +
            $" {RcProfiler.FrameTimeSummary()}" +
            $" update={updMs:F2}ms(max {RcProfiler.GetMax(ProfileMetric.Cpu_UpdateFrame):F2}, n={UpdateTimer.Calls})" +
            $" draw={frameMs:F2}ms budget={updMs + frameMs:F2}ms rest={restMs:F2}ms" +
#if RC_DEV_TOOLS
            $" {LightingEngineProbe.DeltaSummary()}" +
#endif
            $" rtMode={ManagedRtDispatcher.Mode} refresh={ManagedRtDispatcher.RefreshFrames}f q={ManagedRtDispatcher.AnchorQuantumPx}px" +
            $" rcSolid={(_gpu != null && _gpu.SolidAnalytic ? "analytic" : "steps")}" +
            $" sky={(_gpu != null ? _gpu.SkyTaps : 0)}" +
            $" cap={(_gpu != null ? _gpu.MarchCapScale : 1f):F2}" +
            $" bl={(_gpu != null && _gpu.BilinearFix ? 1 : 0)}" +
            $" skyd={(_gpu != null ? _gpu.SkyEscapeDepth : 0f):F1}/{(_gpu != null ? _gpu.SunEscapeDepth : 0f):F1}" +
            $" skyw={(_gpu != null ? _gpu.SkyWindowGain : 0f):F2}" +
            $" {(_gpu != null ? _gpu.AmortStatusSummary : string.Empty)}" +
            $" dispatches={ManagedRtDispatcher.TotalDispatches} skipped={ManagedRtDispatcher.TotalSkippedFrames} skip/s={ManagedRtDispatcher.SkippedLastSecond} intercepted={ManagedRtDispatcher.TotalInterceptedCalls}" +
            $" rtFrame={rtFrame:F2}ms[vanilla={rtVan:F2} cap={rtCap:F2} up={rtUp:F2}]" +
            $" cpu=[gi={cpuGi:F2} merge={cpuMerge:F2} dyn={cpuDyn:F2} gbr={cpuGbr:F2} relit={cpuRelit:F2} capAll={rtCapAll:F2}" +
            $" gbrSkip={LayerGbuffer.RasterSkips} subSkip={_subTickGiSkips}]" +
            $" {TileVertexCapture.DrawCallReport()}" +
            $" {RcProfiler.GpuSummary()}" +
            $" split=[{ManagedRtDispatcher.GroupSummary()}]" +
            $" patch=[{(PatchScope.Enabled ? 1 : 0)} bands={PatchScope.BandPasses} rects={PatchScope.BandRects}" +
            $" dmg={ManagedRtDispatcher.DamageCountThisPass} full={(ManagedRtDispatcher.FullMask == 7 ? "all" : ManagedRtDispatcher.FullMask.ToString())}" +
            $" {RtScroll.Report()} fail={PatchScope.Failures} csup={PatchScope.ClearSuppressed}]" +
            $" {DirtyTiles.Report(DirtyRectX(), DirtyRectY(), DirtyRectW(), DirtyRectH())}" +
            $" layers=[tile={lTile:F2} tile2={lTile2:F2} wall={lWall:F2} water={lWater:F2} bg={lBg:F2}]" +
            $" tiles9x={(TileDrawFastPath.AuditPassed ? "elided" : "vanilla")} ovr={TileDrawFastPath.Overrides}" +
            $" albedoMode={B(_albedoMode)} drawToScreen={B(Main.drawToScreen)}" +
            $" rtNull=({B(inst == null || inst.tileTarget == null)},{B(inst == null || inst.tile2Target == null)},{B(inst == null || inst.wallTarget == null)})" +
            $" screen={Main.screenWidth}x{Main.screenHeight} off={Main.offScreenRange} zoom={ZoomX():F3}" +
                // GEOMETRY PROBE. The composite places a layer RT at (sceneTilePos - screenPosition)
                // through Main.Transform, so the only three numbers that matter are these. dRT is
                // the offset that actually reaches the blit, minus offScreenRange: it MUST equal
                // that layer's drift. If it does not, the anchor we restore is not the anchor the
                // layer was rasterised with, and the frozen image slides with the camera instead of
                // staying put - which is what a player sees as the world stretching.
                $" geo=[sp={Main.screenPosition.X:F0},{Main.screenPosition.Y:F0}" +
                $" un={Main.Camera.UnscaledPosition.X:F0},{Main.Camera.UnscaledPosition.Y:F0}" +
                $" sc={Main.Camera.ScaledPosition.X:F0},{Main.Camera.ScaledPosition.Y:F0}" +
                $" tile={Main.sceneTilePos.X:F0},{Main.sceneTilePos.Y:F0}" +
                $" dRT={Main.screenPosition.X - Main.sceneTilePos.X - Main.offScreenRange:F0}," +
                $"{Main.screenPosition.Y - Main.sceneTilePos.Y - Main.offScreenRange:F0}" +
                $" lag={Main.screenPosition.X - Main.Camera.UnscaledPosition.X:F0}," +
                $"{Main.screenPosition.Y - Main.Camera.UnscaledPosition.Y:F0}" +
                $" toSc={Main.Camera.UnscaledPosition.X - Main.Camera.ScaledPosition.X:F0}," +
                $"{Main.Camera.UnscaledPosition.Y - Main.Camera.ScaledPosition.Y:F0}]" +
                // ANCHOR PROBE. The composite is exact iff sceneTilePos == the content origin,
                // and the content origin is (int)screenPosition - offScreenRange. So these two
                // have to be IDENTICAL: what we restore, and what the layer was rasterised at.
                // If they differ, the fault is in our bookkeeping. If they match and the picture
                // is still wrong, the fault is outside the composite equation entirely (the GI
                // path reads the same anchors).
                $" anch=[scene=({Main.sceneTilePos.X:F0},{Main.sceneTilePos.Y:F0})" +
                $" tile=({ManagedRtDispatcher.LayerAnchorOf(0).X:F0},{ManagedRtDispatcher.LayerAnchorOf(0).Y:F0})" +
                $" wall=({ManagedRtDispatcher.LayerAnchorOf(2).X:F0},{ManagedRtDispatcher.LayerAnchorOf(2).Y:F0})" +
                $" t2=({ManagedRtDispatcher.LayerAnchorOf(1).X:F0},{ManagedRtDispatcher.LayerAnchorOf(1).Y:F0})" +
                $" want=({MathF.Floor(Main.screenPosition.X) - Main.offScreenRange:F0}," +
                $"{MathF.Floor(Main.screenPosition.Y) - Main.offScreenRange:F0})" +
                $" T={ZoomX():F3}/{Main.GameViewMatrix.Translation.X:F0},{Main.GameViewMatrix.Translation.Y:F0}" +
                $" rt={(Main.instance?.tileTarget?.Width ?? -1)}x{(Main.instance?.tileTarget?.Height ?? -1)}" +
                // GI COMPANION LAG. The companion buffer is a second 1:1 surface built from the
                // captured vertex stream; band repairs skip the capture, so it keeps the anchor of
                // the last FULL pass. If this number grows while walking, the albedo the GI
                // relights is sliding away from the tiles - that is "the G-buffer did not follow".
                $" gianch=({Main.sceneTilePos.X - DrawCaptureSystem.PushAnchorVec[LayerGbuffer.Tile].X:F0}," +
                $"{Main.sceneTilePos.Y - DrawCaptureSystem.PushAnchorVec[LayerGbuffer.Tile].Y:F0})]" +
                $" hold={(ManagedRtDispatcher.HoldPasses ? 1 : 0)}" +
                $" drift=({ManagedRtDispatcher.Drift.X:F0},{ManagedRtDispatcher.Drift.Y:F0})px" +
                $" enabled={B(_enabled)}");
    }

    private static string B(bool v) => v ? "1" : "0";

    // ---- dirty-rectangle report window --------------------------------------
    // The tile rectangle the [stat] dirty counters are sampled over: the layer RT's own world
    // extent (anchor .. anchor + screen + 2*off). Computed from the restored scene anchor, not
    // from the live camera, because that is the region the RTs actually cover.
    private static int DirtyRectX() => (int)(Main.sceneTilePos.X / 16f);
    private static int DirtyRectY() => (int)(Main.sceneTilePos.Y / 16f);
    private static int DirtyRectW()
    {
        float z = ZoomX() > 0.05f ? ZoomX() : 1f;
        return Math.Max(1, (int)(Main.screenWidth / (16f * z)) + 2 * (Main.offScreenRange / 16) + 4);
    }
    private static int DirtyRectH()
    {
        float z = ZoomX() > 0.05f ? ZoomX() : 1f;
        return Math.Max(1, (int)(Main.screenHeight / (16f * z)) + 2 * (Main.offScreenRange / 16) + 4);
    }

    /// <summary>Turn the whole takeover off and make sure vanilla gets its lighting back.</summary>
    private void Disable(string why)
    {
        Mod.Logger.Error($"[rc] {why} - disabling GI (vanilla rendering restored)");
        _enabled = false;
        _albedoMode = false;
        _lastGiValid = false;
    }

    private bool _diagPaused;
    private void RunFrame()
    {
        _tickCount++;
        TickPendingReinit();   // latched slider rebuilds (see RequestReinitTargets)
#if RC_DEV_TOOLS
        if (!Main.gamePaused)
            LightStressTest.OnAfterDrawFrame();
#endif
        if (_diagAutoExportAt == 0) _diagAutoExportAt = Environment.TickCount64 + 20000;
        else if (_diagAutoExportAt > 0 && Environment.TickCount64 >= _diagAutoExportAt)
        {
            // RCTML_DIAG=1: one export, 20 s into the world, for a run nobody is watching.
            _diagAutoExportAt = -1;
            if (Environment.GetEnvironmentVariable("RCTML_DIAG") == "1")
            {
                string p = RcDiag.Export(System.IO.Path.Combine(Main.SavePath, "radiance_rts"), RcDiag.Header());
                Mod.Logger.Info(p != null
                    ? $"[rc] diagnostics exported ({RcDiag.Count} frames) -> {p}"
                    : "[rc] diagnostics export FAILED");
                if (p != null)
                    RcDiag.NotifyInfo(Loc.Tr("UI.Chat.DiagExported",
                        "Diagnostics exported ({0} frames) -> {1}", RcDiag.Count, RcDiag.ShortPath(p)));
                else
                    RcDiag.NotifyWarn(Loc.Tr("UI.Chat.DiagExportFailed",
                        "Diagnostics export failed - see client.log"));
            }
        }
        if (Main.screenWidth != _lastScreenW || Main.screenHeight != _lastScreenH)
        {
            _lastScreenW = Main.screenWidth;
            _lastScreenH = Main.screenHeight;
            _gpu?.Resize(_lastScreenW, _lastScreenH);
            GpuAutoConfig.OnResolutionChanged(_lastScreenW, _lastScreenH);
        }

        var player = Main.player[Main.myPlayer];
        if (player == null)
            return;

        Vector2 giAnchor = Main.sceneTilePos != Vector2.Zero ? Main.sceneTilePos : DrawCaptureSystem.CurrentAnchor;
        float playerGx = (player.Center.X - giAnchor.X) / 16f;
        float playerGy = _tilesY - (player.position.Y + player.height - giAnchor.Y) / 16f;

        float hours = Sky.SkyTime.Hours24();
        float timeSec = (float)((DateTime.UtcNow.Ticks - _startTimeTicks) / TimeSpan.TicksPerSecond) % 3600f;

        bool logFirst = !_firstFrameLogged;
        var sw = logFirst ? System.Diagnostics.Stopwatch.StartNew() : null;

        // alignment probe marker follows the player's feet
        if (MathF.Abs(playerGx - _probeGx) > 0.01f || MathF.Abs(playerGy - _probeGy) > 0.01f)
        {
            _probeGx = playerGx; _probeGy = playerGy;
            try { _gpu?.SetProbe(playerGx, playerGy); }
            catch (Exception e) { Logx.WarnThrottled("probe", $"[rc] alignment probe update failed: {e.Message}"); }
        }

        // Align with vanilla TileLightScanner (y <= (int)Main.worldSurface) and Main.DrawBackground
        // (1-tile grass/dirt transition strip at y == (int)worldSurface, solid underground at y >= ws + 1).
        // Fade strictly across that 1-tile strip [skyLineGridY - 1, skyLineGridY] so unwalled caves
        // below the surface horizon emit zero skylight.
        long nowStamp = System.Diagnostics.Stopwatch.GetTimestamp();
        float frameDtSec = _lastRunFrameStamp != 0
            ? (float)((nowStamp - _lastRunFrameStamp) / (double)System.Diagnostics.Stopwatch.Frequency)
            : (1f / 60f);
        _lastRunFrameStamp = nowStamp;

        float z = ZoomX();
        float marginL = 0f, marginR = 0f, marginT = 0f, marginB = 0f;
        if (Main.sceneTilePos != Vector2.Zero && _tilesX > 0 && _tilesY > 0)
        {
            float halfW = Main.screenWidth * 0.5f, halfH = Main.screenHeight * 0.5f;
            float leftWorldPx = Main.screenPosition.X + halfW + (0.5f - halfW) / z;
            float topWorldPx = Main.screenPosition.Y + halfH + (0.5f - halfH) / z;
            float minGX = (leftWorldPx - giAnchor.X) / 16f;
            float topGY = _tilesY - (topWorldPx - giAnchor.Y) / 16f;
            float rightGX = minGX + Main.screenWidth / (16f * z);
            float botGY = topGY - Main.screenHeight / (16f * z);
            marginL = MathF.Max(0f, minGX);
            marginR = MathF.Max(0f, _tilesX - rightGX);
            marginT = MathF.Max(0f, _tilesY - topGY);
            marginB = MathF.Max(0f, botGY);
        }

        float skyLineGridY = Math.Clamp(_tilesY - (float)((int)Main.worldSurface - giAnchor.Y / 16.0), -100f, _tilesY + 100f);
        float hellLineGridY = Math.Clamp(_tilesY - (float)(Main.UnderworldLayer - giAnchor.Y / 16.0), -100f, _tilesY + 100f);
        float hellPulse = 0.55f + 0.08f * MathF.Sin(Main.GlobalTimeWrappedHourly * 2f);
        _gpu.Frame(playerGx, playerGy, player.width / 16f, player.height / 16f,
            (int)player.direction,
            !player.dead && player.HeldItem != null && player.HeldItem.type == ItemID.Torch,
            Main.screenPosition.X, Main.screenPosition.Y, z, hours, timeSec, _lastScreenW, _lastScreenH,
            skyLineGridY, 1f,
            Main.sceneTilePos.X, Main.sceneTilePos.Y,
            hellLineGridY, hellPulse, frameDtSec,
            marginL, marginR, marginT, marginB,
            simTick: (uint)Main.GameUpdateCount);
        if (_tickCount < 4) DumpGpuDiag();

        if (logFirst)
        {
            Mod.Logger.Info($"[rc] first frame: scan+GI {sw.ElapsedMilliseconds}ms");
            _firstFrameLogged = true;
        }
    }

    /// <summary>Live tile zoom (1.0 = 16 screen px per tile).</summary>
    private static float ZoomX()
    {
        float z = Main.GameViewMatrix.Zoom.X;
        return (z > 0.05f && z < 8f) ? z : 1f;
    }

    private void DumpGpuDiag()
    {
        try { _gpu?.DumpGpuDiag(); } catch { }
    }

    private void SafeDispose()
    {
        _enabled = false;
        _lastRunFrameStamp = 0;
        try { _debugTex?.Dispose(); } catch { }
        _debugTex = null;
        try { _ourCapture?.Dispose(); } catch { }
        _ourCapture = null;
        try { _gpu?.Dispose(); } catch { }
        _gpu = null;
        Log.Sink = static s => Console.WriteLine("[gpu] " + s);
    }
}
