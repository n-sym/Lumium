using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.Xna.Framework;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.IO;
using Terraria.ModLoader;

namespace RadianceCascadesTML;

/// <summary>
/// TEST-ONLY scaffolding. When the environment variable RC_AUTOTEST=1 is set, the
/// mod drives the main menu itself: pick the player/world, load them, enter the
/// world. That lets the lighting pipeline be exercised from a script (launch ->
/// wait -> read log/PNG) instead of by hand.
///
/// Nothing happens without the env var; delete this file to remove it entirely.
/// </summary>
internal static class AutoTest
{
    private static Action<string> _log;
    private static Hook _hook;
    private static int _menuFrames;
    private static int _attempts;
    private static bool _entered;
    private static bool _gaveUp;
    private static long _enterTick;
    private static long _installTick;
    private static long _enteredAt;
    private static bool _panelOpened;
    private static bool _clockForced;
    private static bool _underworldPlaced;
    private static Vector2 _underworldPos;

    private static void EnsureUnderworldSpot()
    {
        bool wantHell = Environment.GetEnvironmentVariable("RC_AUTOTEST_UNDERWORLD") == "1";
        bool wantWater = Environment.GetEnvironmentVariable("RC_AUTOTEST_WATER") == "1";
        if (!wantHell && !wantWater) return;
        var p = Main.player[Main.myPlayer];
        if (p == null) return;
        if (!_underworldPlaced)
        {
            _underworldPlaced = true;
            if (wantWater)
            {
                // Find a sunlit surface ocean/lake (prefer Ocean near left/right edge for clear water + sandy seabed)
                int bestX = 160, bestY = (int)Main.worldSurface - 40;
                int bestScore = int.MinValue;
                int yMin = Math.Clamp((int)(Main.worldSurface * 0.45), 40, Main.maxTilesY - 200);
                int yMax = Math.Clamp((int)Main.worldSurface + 10, yMin + 10, Main.maxTilesY - 120);
                int[] scanBands = { 120, 220, Main.maxTilesX - 220, Main.maxTilesX - 120, Main.spawnTileX };
                foreach (int center in scanBands)
                {
                    for (int dx = -80; dx <= 80; dx += 8)
                    {
                        int tx = Math.Clamp(center + dx, 80, Main.maxTilesX - 80);
                        for (int ty = yMin; ty <= yMax; ty += 3)
                        {
                            Tile t = Main.tile[tx, ty];
                            if (t.LiquidAmount < 200 || t.LiquidType != Terraria.ID.LiquidID.Water || t.HasTile) continue;
                            // Look for water surface right above or around (tx, ty)
                            int waterCnt = 0, sandSolid = 0, openAir = 0;
                            for (int oy = -14; oy <= 18; oy += 2)
                            {
                                for (int ox = -24; ox <= 24; ox += 3)
                                {
                                    Tile n = Main.tile[tx + ox, ty + oy];
                                    if (n.LiquidAmount >= 180 && n.LiquidType == Terraria.ID.LiquidID.Water && !n.HasTile) waterCnt++;
                                    else if (n.HasTile && Main.tileSolid[n.TileType]) sandSolid++;
                                    else if (!n.HasTile && n.WallType == Terraria.ID.WallID.None) openAir++;
                                }
                            }
                            if (waterCnt < 40 || sandSolid < 20 || openAir < 20) continue;
                            int score = Math.Min(waterCnt, 120) * 4 + Math.Min(sandSolid, 70) * 3 + Math.Min(openAir, 70) * 2;
                            if (score > bestScore)
                            {
                                bestScore = score;
                                bestX = tx;
                                bestY = ty - 2;
                            }
                        }
                    }
                }
                _underworldPos = new Vector2(bestX * 16f, bestY * 16f);
                p.Teleport(_underworldPos, 1);
                _log?.Invoke($"[autotest] placed in Water scene at tile ({bestX},{bestY}) score={bestScore}");
            }
            else
            {
                int cx = Main.maxTilesX / 2;
                int yMin = Math.Clamp(Main.UnderworldLayer + 35, 100, Main.maxTilesY - 90);
                int yMax = Math.Clamp(Main.UnderworldLayer + 120, yMin + 10, Main.maxTilesY - 60);
                int bestX = cx, bestY = yMin + 20;
                int bestScore = int.MinValue;
                // Search near world center for an open Underworld cavern pocket with nearby terrain/ruins & background
                for (int dx = -180; dx <= 180; dx += 6)
                {
                    int tx = Math.Clamp(cx + dx, 80, Main.maxTilesX - 80);
                    for (int ty = yMin; ty <= yMax; ty += 4)
                    {
                        bool clear = true;
                        for (int oy = -4; oy <= 4 && clear; oy++)
                        {
                            for (int ox = -4; ox <= 4; ox++)
                            {
                                Tile t = Main.tile[tx + ox, ty + oy];
                                if ((t.HasTile && Main.tileSolid[t.TileType]) || t.LiquidAmount > 32)
                                {
                                    clear = false;
                                    break;
                                }
                            }
                        }
                        if (!clear) continue;
                        // Prefer spots with open background (no walls), some solid structures within 24 tiles, and near hell ruins
                        int openBg = 0, solids = 0, walls = 0;
                        for (int oy = -18; oy <= 18; oy += 3)
                        {
                            for (int ox = -24; ox <= 24; ox += 3)
                            {
                                Tile t = Main.tile[tx + ox, ty + oy];
                                if (t.HasTile && Main.tileSolid[t.TileType]) solids++;
                                else if (t.WallType == Terraria.ID.WallID.None) openBg++;
                                else walls++;
                            }
                        }
                        int score = openBg * 3 + Math.Min(solids, 45) * 4 + Math.Min(walls, 25) * 5 - Math.Abs(dx) / 6;
                        if (score > bestScore)
                        {
                            bestScore = score;
                            bestX = tx;
                            bestY = ty;
                        }
                    }
                }
                _underworldPos = new Vector2(bestX * 16f, bestY * 16f);
                p.Teleport(_underworldPos, 1);
                _log?.Invoke($"[autotest] placed in Underworld at tile ({bestX},{bestY}) UnderworldLayer={Main.UnderworldLayer} score={bestScore}");
            }
        }
        p.position = _underworldPos;
        p.velocity = Vector2.Zero;
        p.fallStart = (int)(_underworldPos.Y / 16f);
        p.immune = true;
        p.immuneTime = 60;
        p.lavaImmune = true;
        p.fireWalk = true;
        p.gills = true;
        p.breath = p.breathMax;
        p.statLife = p.statLifeMax2;
        Main.screenPosition = new Vector2(
            Math.Clamp(_underworldPos.X - Main.screenWidth * 0.5f, 0f, (Main.maxTilesX - 100) * 16f),
            Math.Clamp(_underworldPos.Y - Main.screenHeight * 0.5f, 0f, (Main.maxTilesY - 80) * 16f));
    }

    public static bool Enabled { get; private set; }

    // ---- RC_AUTOTEST_PAN: deterministic walking camera --------------------------------
    // The dirty-rect strip repairs only exist while the camera MOVES, but the regular dumps
    // compare consecutive frames and therefore need a STILL camera. This mode splits the run:
    // frames 0..239 pan left-to-right at 3 px/frame (+720 px = ~5.6 strip steps at off=256),
    // then the offset is held so the auto-dump at frame 600 sees a stationary camera.
    // Completely inert unless RC_AUTOTEST=1 and RC_AUTOTEST_PAN=1.
    private static readonly string _panMode =
        Environment.GetEnvironmentVariable("RC_AUTOTEST_PAN") ?? "";
    private static readonly bool _panEnv = _panMode == "1" || _panMode == "fast";
    private static readonly bool _panFast = _panMode == "fast";
    private static int _panFrame;

    internal static bool PanEnabled => Enabled && _panEnv;

    /// <summary>Apply this frame's pan offset. Called from LightingSystem.ModifyScreenPosition,
    /// i.e. after vanilla's camera spring, and clamped to the world so the camera cannot be
    /// pushed outside the tile grid.</summary>
    internal static Vector2 ApplyPan(Vector2 screenPosition)
    {
        if (!PanEnabled || !_entered || Main.gameMenu) return screenPosition;
        int frame = _panFrame++;
        float offset;
        if (_panFast)
        {
            // Fast leftward slide simulating Rod of Discord smooth camera lerp: settle until
            // frame 560, then slide -40 px/frame for 24 frames (-960 px = -60 tiles), then hold
            // right before the frame-600 dump so any missing-GTile / BlockLight trail is caught.
            int step = Math.Clamp(frame - 560, 0, 24);
            offset = -40f * step;
        }
        else
        {
            // Ramp for 240 frames, then hold: 3 * 240 = 720 px.
            offset = 3f * Math.Min(frame, 240);
        }
        if (offset == 0f) return screenPosition;
        if (frame == 0 || frame == 240 || frame == 560 || frame == 584 || frame % 60 == 0)
            _log?.Invoke($"[autotest] pan frame {frame} offset={offset:F0}px " +
                $"camX={screenPosition.X:F0}");
        float maxX = Math.Max(0f, (Main.maxTilesX - 200) * 16f);
        screenPosition.X = Math.Clamp(screenPosition.X + offset, 0f, maxX);
        return screenPosition;
    }

    public static void Install(Action<string> log)
    {
        _log = log;
        try
        {
            MethodInfo mi = typeof(Main).GetMethod("Update",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, new[] { typeof(GameTime) }, null);
            if (mi == null) { log("[autotest] Main.Update not found - disabled"); return; }
            _hook = new Hook(mi, new UpdateHookD(UpdateHook));
            // The game is launched headless-ish (no one is going to click its window), and a
            // background window makes single player stop updating the world - which freezes
            // every counter and makes the whole run useless. Refusing to pause is what keeps
            // the world advancing so the auto dump at world frames 600/1200 lands in motion.
            var pause = typeof(Main).GetMethod("CanPauseGame",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (pause != null) _pauseHook = new Hook(pause, new PauseHookD(PauseHook));
            _installTick = Environment.TickCount64;
            _panFrame = 0;
            Enabled = true;
            log("[autotest] armed: will auto-enter a world");
            if (_panEnv) log("[autotest] pan harness armed: +3px/frame for 240 frames (720px), then hold");
        }
        catch (Exception e)
        {
            log("[autotest] hook failed: " + e);
        }
    }

    private delegate void UpdateOrig(Main self, GameTime gameTime);
    private delegate void UpdateHookD(UpdateOrig orig, Main self, GameTime gameTime);

    private static Hook _pauseHook;
    private delegate bool PauseOrig();
    private delegate bool PauseHookD(PauseOrig orig);
    private static bool PauseHook(PauseOrig orig) => Enabled ? false : orig();

    internal static void Uninstall()
    {
        Enabled = false;
        var pauseHook = _pauseHook;
        _pauseHook = null;
        var hook = _hook;
        _hook = null;
        _log = null;
        if (pauseHook != null || hook != null)
        {
            Main.QueueMainThreadAction(() =>
            {
                try { pauseHook?.Dispose(); } catch { }
                try { hook?.Dispose(); } catch { }
            });
        }
    }

    private static void UpdateHook(UpdateOrig orig, Main self, GameTime gameTime)
    {
        orig(self, gameTime);
        if (!Enabled) return;
        try { Step(); } catch (Exception e) { _log?.Invoke("[autotest] step failed: " + e); }
    }

    private static int _driveFrames;
    private static int _driveDir = 1;

    /// <summary>
    /// Sliding the player horizontally is what makes the camera move, and a static camera
    /// is precisely the case that cannot expose a per-frame placement bug: the world layers
    /// only re-render every few frames, so a mismatch between the G-buffer and the
    /// composite shows up as motion-dependent shimmer. Driving the player here means the
    /// auto-dump at world frames 600/1200 lands in the middle of motion, with no human at
    /// the keyboard.
    /// </summary>
    private static void Drive()
    {
        if (Environment.GetEnvironmentVariable("RC_AUTOTEST_DRIVE") == "0"
            || _panEnv
            || Environment.GetEnvironmentVariable("RC_AUTOTEST_UNDERWORLD") == "1"
            || Environment.GetEnvironmentVariable("RC_AUTOTEST_WATER") == "1"
            || Environment.GetEnvironmentVariable("RC_STRESS_TEST") == "1"
            || Environment.GetEnvironmentVariable("RC_SINGLE_LIGHT_TEST") == "1"
            || ShowcaseTour.Enabled
            || PathBench.HeadlessEnabled) return;
        Main.gamePaused = false;
        // Drive, then HOLD.
        //
        // Frame-differencing a moving camera measures nothing: the GI buffers are anchored to
        // the camera, so the same world content lands on different pixels every frame and a
        // perfectly correct pipeline still shows 20-70% pixel deltas. The only window in
        // which a frame-to-frame delta means "flicker" is one where the camera does not move
        // but everything else keeps running - which is what the hold period below creates.
        // The auto dump at world frames 600/1200 must fall inside it.
        if (_driveFrames > 300) return;
        int frame = _driveFrames++;
        if (frame % 300 == 0)
        {
            _driveDir = -_driveDir;
            if (frame % 600 == 0 && frame > 0) _driveDir = -_driveDir;
            _log?.Invoke($"[autotest] drive frame {frame} dir={_driveDir}");
        }
        var p = Main.player[Main.myPlayer];
        if (p == null || p.dead) return;
        // Move the CAMERA, not the player.
        //
        // The camera is a spring toward the player and then ClampScreenPositionToWorld()
        // (Main.cs:82138) pins it; teleport-stepping the player gets swallowed by both, which
        // is why earlier runs showed the player moving and screenPosition frozen. Every world
        // draw call reads Main.screenPosition, so stepping that field after Main.Update is
        // exactly the input the layer renderers, the merge and the composite all consume.
        //
        // X and Y BOTH move, on different periods. Y is the axis that matters: every anchor
        // disagreement this pipeline has ever shown up on was Y-only, because
        // RenderBackground writes Main.screenPosition.Y while the layer anchors are being
        // read - and the vertical clamp in ClampScreenPositionToWorld is active at the
        // surface. Driving X alone cannot exercise any of that.
        Main.screenPosition = new Vector2(
            Math.Clamp(Main.screenPosition.X + 3f * _driveDir, 0f, (Main.maxTilesX - 200) * 16f),
            Math.Clamp(Main.screenPosition.Y + 2f * ((frame / 150) % 2 == 0 ? 1f : -1f),
                       0f, (Main.maxTilesY - 200) * 16f));
        if (frame % 120 == 0)
            _log?.Invoke($"[autotest] drive {frame} camX={Main.screenPosition.X:F0} " +
                $"camY={Main.screenPosition.Y:F0} playerX={p.position.X:F0}");
    }

    private static void Step()
    {
        if (_entered)
        {
            if (ShowcaseTour.Enabled)
            {
                ShowcaseTour.OnUpdatePin();
                return;
            }
            if (PathBench.HeadlessEnabled)
                return;
            EnsureUnderworldSpot();
            Drive();
            // Deterministic lighting for the dumps: park the world clock at noon (or midnight for Moon Lord test).
            // TEST-ONLY (only reachable with RC_AUTOTEST=1); nothing in the mod reads this.
            bool wantMoonLord = Environment.GetEnvironmentVariable("RC_AUTOTEST_MOONLORD") == "1";
            bool wantNight = Environment.GetEnvironmentVariable("RC_AUTOTEST_NIGHT") == "1";
            if (!_clockForced && _enteredAt != 0 && Environment.TickCount64 - _enteredAt > 4000)
            {
                _clockForced = true;
                if (wantMoonLord || wantNight)
                {
                    Main.dayTime = false;
                    Main.time = 16200.0;   // 00:00 midnight
                    Main.dayRate = 0;
                    _log?.Invoke(wantMoonLord
                        ? $"[autotest] MoonLord mode: clock forced to midnight"
                        : $"[autotest] Night mode: clock forced to midnight");
                }
                else
                {
                    Main.dayTime = true;
                    Main.time = 27000.0;   // 12:00
                    Main.dayRate = 0;      // freeze the clock
                    _log?.Invoke($"[autotest] clock forced to noon: dayTime={Main.dayTime} time={Main.time:F0}");
                }
            }
            if (wantMoonLord && _clockForced)
            {
                var p = Main.player[Main.myPlayer];
                if (p != null)
                {
                    p.moonLordMonolithShader = true;
                    var sky = Terraria.Graphics.Effects.SkyManager.Instance?["MonolithMoonLord"];
                    if (sky != null && !sky.IsActive())
                        Terraria.Graphics.Effects.SkyManager.Instance.Activate("MonolithMoonLord", p.Center);
                    var flt = Terraria.Graphics.Effects.Filters.Scene?["MonolithMoonLord"];
                    if (flt != null && !flt.IsActive())
                        Terraria.Graphics.Effects.Filters.Scene.Activate("MonolithMoonLord", p.Center);
                }
            }
            // one line 5s after entering the world, then stay quiet
            if (_log != null && _enterTick != 0 && Environment.TickCount64 - _enterTick > 5000)
            {
                _log($"[autotest] in world (gameMenu={Main.gameMenu} drawToScreen={Main.drawToScreen} " +
                    $"screen={Main.screenWidth}x{Main.screenHeight})");
                _enterTick = 0;
            }
            // RC_AUTOTEST_PANEL=1 also opens the settings panel (F6) so the harness can screenshot it
            if (!_panelOpened && _log != null && _enteredAt != 0
                && Environment.TickCount64 - _enteredAt > 9000
                && Environment.GetEnvironmentVariable("RC_AUTOTEST_PANEL") == "1")
            {
                _panelOpened = true;
                QualityPanel.Visible = true;
                _log("[autotest] settings panel forced open");
            }
            return;
        }

        if (!Main.gameMenu)
        {
            _entered = true;
            _enteredAt = Environment.TickCount64;
            _enterTick = _enteredAt;
            _log?.Invoke("[autotest] world entered");
            return;
        }
        if (_gaveUp) return;

        // let tML finish loading mods and build its menu first
        if (++_menuFrames < 240) return;
        if (Environment.TickCount64 - _installTick < 8000) return;   // menu must be settled
        // EXACTLY ONE attempt: WorldFile.LoadWorld is not reentrant, and a second
        // playWorld() while the first is still on its worker thread corrupts the
        // tile arrays (other mods then NRE inside their OnWorldLoad).
        if (_attempts > 0) return;

        _attempts++;

        Main.LoadPlayers();
        Main.LoadWorlds();

        // Optional RC_AUTOTEST_PLAYER, matched by exact name first, then substring. With no
        // override, use the first available character instead of a hard-coded personal name.
        string playerSpec = Environment.GetEnvironmentVariable("RC_AUTOTEST_PLAYER")?.Trim();
        var player = Main.PlayerList.FirstOrDefault(p => p != null && !string.IsNullOrEmpty(p.Name))
                     ?? Main.PlayerList.FirstOrDefault(p => p != null);
        if (!string.IsNullOrEmpty(playerSpec))
        {
            player = Main.PlayerList.FirstOrDefault(p =>
                         p != null && string.Equals(p.Name, playerSpec, StringComparison.OrdinalIgnoreCase))
                     ?? Main.PlayerList.FirstOrDefault(p =>
                         p != null && p.Name != null &&
                         p.Name.Contains(playerSpec, StringComparison.OrdinalIgnoreCase));
            if (player == null)
            {
                _gaveUp = true;
                _log($"[autotest] RC_AUTOTEST_PLAYER='{playerSpec}' not found " +
                     $"(players={Main.PlayerList.Count})");
                return;
            }
        }
        string worldSpec = Environment.GetEnvironmentVariable("RCTML_AUTOTEST_WORLD")?.Trim();
        if (string.IsNullOrEmpty(worldSpec))
            worldSpec = PathBench.GetPreferredWorldName();
        var world = SelectWorld(worldSpec);
        if (player == null || world == null)
        {
            _gaveUp = true;
            string reason = !string.IsNullOrEmpty(worldSpec) && world == null
                ? $"RCTML_AUTOTEST_WORLD='{worldSpec}' not found"
                : "no world/player found";
            _log($"[autotest] {reason} (players={Main.PlayerList.Count} worlds={Main.WorldList.Count})");
            return;
        }

        _log($"[autotest] attempt {_attempts}: world '{world.Name}' player '{player.Name}' " +
            $"menuMode={Main.menuMode}");

        // exactly what UIWorldListItem.PlayGame does for single player
        Main.SelectPlayer(player);              // active player + LoadWorlds() + menuMode 6
        Main.ActiveWorldFileData = world;
        world.SetAsActive();
        Main.clrInput();
        Main.GetInputText("");
        Main.menuMode = 10;
        WorldGen.playWorld();
    }

    private static string SafeFullPath(string p)
    {
        try { return Path.GetFullPath(p); }
        catch { return p; }
    }

    /// <summary>
    /// Resolves the target world from RCTML_AUTOTEST_WORLD when set (matching full .wld path,
    /// filename with/without .wld, exact world name, substring, or an external .wld file on disk).
    /// Falls back to the default world selection only when RCTML_AUTOTEST_WORLD is unset/empty.
    /// </summary>
    private static WorldFileData SelectWorld(string spec)
    {
        if (string.IsNullOrEmpty(spec))
        {
            // No name hard-coded: pick the first usable world in the loaded list.
            return Main.WorldList.FirstOrDefault(w => w != null && !string.IsNullOrEmpty(w.Name))
                   ?? Main.WorldList.FirstOrDefault();
        }

        string fullSpec = null;
        try { fullSpec = Path.GetFullPath(spec); } catch { }

        if (fullSpec != null)
        {
            var byFullPath = Main.WorldList.FirstOrDefault(w =>
                !string.IsNullOrEmpty(w.Path) &&
                string.Equals(SafeFullPath(w.Path), fullSpec, StringComparison.OrdinalIgnoreCase));
            if (byFullPath != null) return byFullPath;
        }

        var byFileName = Main.WorldList.FirstOrDefault(w =>
            !string.IsNullOrEmpty(w.Path) &&
            (string.Equals(Path.GetFileName(w.Path), spec, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(Path.GetFileNameWithoutExtension(w.Path), spec, StringComparison.OrdinalIgnoreCase)));
        if (byFileName != null) return byFileName;

        var byExactName = Main.WorldList.FirstOrDefault(w =>
            !string.IsNullOrEmpty(w.Name) &&
            string.Equals(w.Name, spec, StringComparison.OrdinalIgnoreCase));
        if (byExactName != null) return byExactName;

        var bySubstr = Main.WorldList.FirstOrDefault(w =>
            !string.IsNullOrEmpty(w.Name) &&
            w.Name.Contains(spec, StringComparison.OrdinalIgnoreCase));
        if (bySubstr != null) return bySubstr;

        if (fullSpec != null && File.Exists(fullSpec))
        {
            try { return WorldFile.GetAllMetadata(fullSpec, cloudSave: false); }
            catch (Exception e) { _log?.Invoke($"[autotest] failed to load metadata for '{fullSpec}': {e.Message}"); }
        }

        return null;
    }
}
