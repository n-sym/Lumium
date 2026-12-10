using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Xna.Framework;
using RadianceCascadesTML.Gpu;
using RadianceCascadesTML.Sky;
using Terraria;
using Terraria.ID;

namespace RadianceCascadesTML;

/// <summary>
/// TEST-ONLY showcase capture harness (activated ONLY when RC_SHOWCASE_TOUR=&lt;output_dir&gt; is set).
/// Teleports the camera across a list of architectural landmarks (RC_SHOWCASE_SPOTS), hides UI and
/// player, freezes exact time-of-day, and captures pixel-aligned Vanilla vs RC GI pairs via backbuffer
/// readback so real builds can be compared apples-to-apples.
/// </summary>
internal static class ShowcaseTour
{
    private readonly struct Spot
    {
        public readonly string Name;
        public readonly int TileX, TileY;
        public readonly bool DayTime;
        public readonly double Time;

        public Spot(string name, int tileX, int tileY, bool dayTime, double time)
        {
            Name = name;
            TileX = tileX;
            TileY = tileY;
            DayTime = dayTime;
            Time = time;
        }
    }

    private static readonly string _outDir = Environment.GetEnvironmentVariable("RC_SHOWCASE_TOUR");
    private static readonly List<Spot> _spots = ParseSpots(Environment.GetEnvironmentVariable("RC_SHOWCASE_SPOTS"));
    private static readonly StringBuilder _summary = new();

    private const int WarmupFrames = 55;
    private static int _spotIdx;
    private static int _modeIdx; // 0 = RC GI, 1 = Vanilla
    private static int _modeFrame;
    private static bool _started;
    private static bool _done;
    private static bool _savedState;
    private static float _origGiEnabled;
    private static bool _origSkyEnabled;
    private static bool _origCloudReshade;
    private static int _shotCount;
    private static int _shotFailures;
    private static byte[] _readbackBuf;

    internal static bool Enabled => !string.IsNullOrWhiteSpace(_outDir) && _spots.Count > 0;
    internal static bool Completed => _done;

    private static List<Spot> ParseSpots(string raw)
    {
        var list = new List<Spot>();
        if (string.IsNullOrWhiteSpace(raw)) return list;
        foreach (string part in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] f = part.Trim().Split(':');
            if (f.Length < 4) continue;
            if (!int.TryParse(f[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int tx)) continue;
            if (!int.TryParse(f[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int ty)) continue;
            string tm = f[3].Trim().ToLowerInvariant();
            (bool day, double t) = tm switch
            {
                "morning" => (true, 16200.0),   // 9:00 AM angled warm morning sun
                "noon"    => (true, 27000.0),   // 12:00 PM midday
                "sunset"  => (true, 49500.0),   // 6:15 PM golden hour sunset
                "dusk"    => (true, 52200.0),   // 7:00 PM late dusk
                "night"   => (false, 16200.0),  // 00:00 AM midnight
                _         => (true, 27000.0),
            };
            list.Add(new Spot(f[0].Trim(), tx, ty, day, t));
        }
        return list;
    }

    internal static void OnUpdatePin()
    {
        if (!Enabled || _done || Main.gameMenu || Main.netMode != NetmodeID.SinglePlayer) return;
        if (_spotIdx >= _spots.Count) return;

        var p = Main.player[Main.myPlayer];
        if (p == null) return;

        Spot s = _spots[_spotIdx];
        Vector2 worldPos = new Vector2(s.TileX * 16f, s.TileY * 16f);

        if (!_started)
        {
            _started = true;
            _spotIdx = 0;
            _modeIdx = 0;
            _modeFrame = 0;
            if (!_savedState)
            {
                _savedState = true;
                _origGiEnabled = QualityPanel.Values[ConfigIdx.GiEnabledRow];
                _origSkyEnabled = SkySettings.Enabled;
                _origCloudReshade = SkySettings.CloudReshadeEnabled;
            }
            Directory.CreateDirectory(_outDir);
            ApplyMode(rcOn: true);
        }

        // Keep player pinned at spot so biome detection (Snow/Desert/Mushroom/Ocean/Cavern) matches exact landmark,
        // but make player invisible and strip light-emitting buffs/held torches so no player glow pollutes builds.
        p.position = worldPos;
        p.velocity = Vector2.Zero;
        p.fallStart = s.TileY;
        p.invis = true;
        p.immune = true;
        p.immuneTime = 60;
        p.lavaImmune = true;
        p.fireWalk = true;
        p.gills = true;
        p.breath = p.breathMax;
        p.statLife = p.statLifeMax2;
        p.noFallDmg = true;
        p.selectedItem = 9;
        for (int b = 0; b < Player.MaxBuffs; b++)
        {
            if (p.buffType[b] > 0) p.DelBuff(b);
        }

        Main.dayTime = s.DayTime;
        Main.time = s.Time;
        Main.dayRate = 0;
        Main.raining = false;
        Main.rainTime = 0;
        Main.maxRaining = 0f;
        Main.cloudAlpha = 0f;
        Main.hideUI = true;
        Main.GameZoomTarget = 1.0f;
        QualityPanel.Visible = false;
        RcProfiler.ShowMiniHud = false;
    }

    internal static void LockCamera()
    {
        if (!Enabled || _done || Main.gameMenu || _spotIdx >= _spots.Count) return;
        Spot s = _spots[_spotIdx];
        float wx = s.TileX * 16f;
        float wy = s.TileY * 16f;
        Main.screenPosition = new Vector2(
            Math.Clamp(wx - Main.screenWidth * 0.5f, 16f * 45f, Math.Max(16f * 45f, (Main.maxTilesX - 45) * 16f - Main.screenWidth)),
            Math.Clamp(wy - Main.screenHeight * 0.5f, 16f * 45f, Math.Max(16f * 45f, (Main.maxTilesY - 45) * 16f - Main.screenHeight)));
    }

    private static void ApplyMode(bool rcOn)
    {
        QualityPanel.Values[ConfigIdx.GiEnabledRow] = rcOn ? 1f : 0f;
        SkySettings.Enabled = rcOn;
        SkySettings.CloudReshadeEnabled = rcOn;
        SkyTakeover.Invalidate();
        QualityPanel.OnChanged?.Invoke(QualityPanel.Values);
        Main.renderNow = true;
        Lighting.Clear();
    }

    internal static void OnAfterDrawFrame()
    {
        if (!Enabled || !_started || _done || Main.gameMenu || _spotIdx >= _spots.Count) return;

        _modeFrame++;
        if (_modeFrame < WarmupFrames) return;

        Spot s = _spots[_spotIdx];
        string suffix = _modeIdx == 0 ? "rc" : "vanilla";
        string path = Path.Combine(_outDir, $"{s.Name}_{suffix}.png");
        bool ok = DumpBackbufferPng(path);
        _shotCount++;
        if (!ok)
        {
            _shotFailures++;
            _summary.AppendLine($"  capture FAILED: {Path.GetFileName(path)}");
        }

        if (_modeIdx == 0)
        {
            _summary.AppendLine($"{s.Name} ({s.TileX},{s.TileY}) day={s.DayTime} time={s.Time:F0} | rc_png={ok} | {RcProfiler.GpuSummary()}");
            // Switch to Vanilla baseline at exact same camera/clock
            _modeIdx = 1;
            _modeFrame = 0;
            ApplyMode(rcOn: false);
        }
        else
        {
            _summary.AppendLine($"  vanilla_png={ok}");
            _spotIdx++;
            if (_spotIdx >= _spots.Count)
            {
                _done = true;
                if (_savedState)
                {
                    QualityPanel.Values[ConfigIdx.GiEnabledRow] = _origGiEnabled;
                    SkySettings.Enabled = _origSkyEnabled;
                    SkySettings.CloudReshadeEnabled = _origCloudReshade;
                    SkyTakeover.Invalidate();
                    QualityPanel.OnChanged?.Invoke(QualityPanel.Values);
                    Main.renderNow = true;
                    Lighting.Clear();
                }
                else
                {
                    ApplyMode(rcOn: true);
                }
                Main.hideUI = false;
                try
                {
                    // A partially-captured tour must not look like a completed one: the marker
                    // carries the status and the exact number of failed backbuffer dumps.
                    var done = new StringBuilder();
                    done.AppendLine(_shotFailures > 0 ? "STATUS=FAIL" : "STATUS=OK");
                    done.AppendLine($"shots={_shotCount}");
                    done.AppendLine($"failures={_shotFailures}");
                    done.Append(_summary);
                    File.WriteAllText(Path.Combine(_outDir, "tour_done.txt"), done.ToString(), Encoding.UTF8);
                }
                catch { }
            }
            else
            {
                _modeIdx = 0;
                _modeFrame = 0;
                ApplyMode(rcOn: true);
            }
        }
    }

    private static unsafe bool DumpBackbufferPng(string fullPath)
    {
        try
        {
            var gd = Main.graphics?.GraphicsDevice;
            if (gd == null) return false;
            int w = gd.PresentationParameters.BackBufferWidth;
            int h = gd.PresentationParameters.BackBufferHeight;
            if (w <= 0 || h <= 0) return false;
            int need = w * h * 4;
            if (_readbackBuf == null || _readbackBuf.Length != need)
                _readbackBuf = new byte[need];
            gd.GetBackBufferData(_readbackBuf);
            fixed (byte* p = _readbackBuf)
            {
                PngDump.WriteRgbFromRgba(fullPath, p, w, h, w * 4);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }
}
