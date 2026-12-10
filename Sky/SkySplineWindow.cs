using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using ReLogic.Graphics;
using Terraria;
using Terraria.GameContent;
using RadianceCascadesTML.Ui;

namespace RadianceCascadesTML.Sky;

/// <summary>
/// In-game 24 h sky curve editor. Opened from the control panel footer button (F1 -> "Sky editor");
/// it deliberately has no keybind of its own.
///
/// Unity-AnimationCurve style interaction on a 2D canvas: drag keys (time is clamped
/// between neighbours), right-click deletes, double-click on the curve inserts a
/// shape-preserving key, and the tangent mode of the selected key is one click away.
/// Colour tracks expose R/G/B as three curves that share one key time grid, plus a live
/// 24 h colour strip so the whole day can be judged at a glance.
///
/// Drawn inside the tML UI layer, so the batch is already in UI space and
/// <c>Main.MouseScreen</c> is already in the same pixels the window is laid out in.
/// </summary>
public static class SkySplineWindow
{
    private static bool _visible;

    /// <summary>
    /// Closing the editor through any path (the X button, the control panel toggle, or
    /// Mod.Unload) clears the session-only preview hour so the sky and GI solar state
    /// cannot remain frozen at a scrubbed time.
    /// </summary>
    public static bool Visible
    {
        get => _visible;
        set
        {
            _visible = value;
            if (!value)
            {
                SkySettings.PreviewHours = -1f;
                CancelInteraction();
            }
        }
    }
    private static int _viewTab; // 0 = 24h Curves, 1 = Biome & Fog Styles

    /// <summary>True while any drag (window, key, tangent, slider, colour, or biome slider) is active.</summary>
    public static bool IsDragging => _windowDrag.Dragging || _drag != DragMode.None || BiomeStyleEditor.IsDragging;

    private static void CancelInteraction()
    {
        _windowDrag.Cancel();
        _drag = DragMode.None;
        _slider = -1;
        BiomeStyleEditor.CancelInteraction();
    }

    public static void OpenBiomesTab()
    {
        Visible = true;
        _viewTab = 1;
    }

    // ---- layout (UI pixels) ----
    // 600 (was 576): the status line is pinned at ty + step * 8 (below every toggle row), while
    // the selected-colour rows start at H - 54; without the extra 24 px the status text landed
    // on the "selected key colour" caption when a colour key was selected.
    private const int W = 820, H = 600;
    private const int HeaderH = 28;
    private const int TabBarY = 32, TabH = 24;
    private const int ListX = 8, ListY = 62, ListW = 146, ListRowH = 20;
    private const int CanvasX = 162, CanvasY = 62, CanvasW = 648, CanvasH = 224;
    // Two readout bars under the canvas: the domain (t) and the spline's image (f(t)).
    private const int StripY = CanvasY + CanvasH + 5;
    private const int TBarH = 10, FBarH = 22;
    private const int FBarY = StripY + TBarH + 3;
    private const int StripH = TBarH + 3 + FBarH;
    // The tangent-mode buttons sit on this row; it must end at or above ToggleY, otherwise the
    // six mode buttons overlap the first toggle row by five pixels.
    private const int InfoY = StripY + StripH;
    private const int SliderX = 10, SliderY = 346, SliderW = 368, SliderH = 14;
    private const int ToggleX = 396, ToggleY = 346, ToggleW = 188, ToggleH = 17;
    private const int ColorRowY = H - 54;

    private static UiWindowDrag _windowDrag;

    private enum DragMode { None, Key, Slider, Color, Tangent }

    private static DragMode _drag;
    private static int _dragChannel = -1;   // 0=R 1=G 2=B for colour tracks
    private static int _slider = -1;
    private static int _selTrack;
    private static int _selKey = -1;
    private static int _channel = 3;         // 3 = all
    private static int _lastClickTick;
    private static Vector2 _lastClickPos;
    private static float _yMin = -0.05f, _yMax = 1.1f;
    // The hard-coded _yMax above clips HDR tracks (Sun Irradiance peaks at 1.26) until the user
    // happens to click a track. Seed the range from the actual selected track on first draw.
    private static bool _yRangeSeeded;

    private static readonly string[] ScalarNamesTail =
    {
        "Sun Intensity", "Rayleigh Density", "Aerosol Density", "Mie Anisotropy",
        "Sun Disk Size", "Corona Intensity", "Vanilla Blend",
    };

    private static readonly string[] ModeNames = { "Auto", "Smooth", "Free", "Broken", "Linear", "Const" };
    private static readonly TangentMode[] ModeValues =
    {
        TangentMode.AutoMonotone, TangentMode.CatmullRom, TangentMode.FreeSmooth,
        TangentMode.Broken, TangentMode.Linear, TangentMode.Constant,
    };

    // --- sliders over SkySettings ---
    private struct SliderDef
    {
        public string Label;
        public float Min, Max;
        public Func<float> Get;
        public Action<float> Set;
        public bool Percent;
        public bool Hours;      // -1 renders as "live"
        public bool IsFogKnob;  // shows (A) when FogAuto drives this value
    }

    private static readonly SliderDef[] SliderDefs =
    {
        new SliderDef { Label = "Dome strength", Min = 0f, Max = 1f, Percent = true,
            Get = () => SkySettings.DomeStrength, Set = v => SkySettings.DomeStrength = v },
        new SliderDef { Label = "Sky authority", Min = 0f, Max = 1f, Percent = true,
            Get = () => SkySettings.SkyAuthority, Set = v => SkySettings.SkyAuthority = v },
        new SliderDef { Label = "Aureole gain", Min = 0f, Max = 1.5f, Percent = false,
            Get = () => SkySettings.AureoleGain, Set = v => SkySettings.AureoleGain = v },
        new SliderDef { Label = "Hue authority", Min = 0f, Max = 1f, Percent = true,
            Get = () => SkySettings.TintStrength, Set = v => SkySettings.TintStrength = v },
        new SliderDef { Label = "Radiance scale", Min = 0.2f, Max = 3f, Percent = false,
            Get = () => SkySettings.RadianceScale, Set = v => SkySettings.RadianceScale = v },
        new SliderDef { Label = "Ambient scale", Min = 0.05f, Max = 1.2f, Percent = false,
            Get = () => SkySettings.AmbientScale, Set = v => SkySettings.AmbientScale = v },
        new SliderDef { Label = "Ambient gamma", Min = 0.3f, Max = 2f, Percent = false,
            Get = () => SkySettings.AmbientGamma, Set = v => SkySettings.AmbientGamma = v },
        new SliderDef { Label = "Dome resolution", Min = 0.25f, Max = 1f, Percent = true,
            Get = () => SkySettings.DomeResScale, Set = v => SkySettings.DomeResScale = v },
        new SliderDef { Label = "Fog strength", Min = 0f, Max = 1f, Percent = true, IsFogKnob = true,
            Get = () => SkySettings.FogAuto ? FogDynamics.LastState.FogStrength : SkySettings.FogStrength,
            Set = v => { QualityPanel.SetFogAuto(false); QualityPanel.SetFogStrength(v); } },
        new SliderDef { Label = "Fog density", Min = 0f, Max = 3f, Percent = false, IsFogKnob = true,
            Get = () => SkySettings.FogAuto ? 1f : SkySettings.FogDensityScale,
            Set = v => { QualityPanel.SetFogAuto(false); SkySettings.FogDensityScale = v; } },
        new SliderDef { Label = "Fog depth", Min = 0f, Max = 3f, Percent = false, IsFogKnob = true,
            Get = () => SkySettings.FogAuto ? FogDynamics.LastState.FogDepth : SkySettings.FogDepthScale,
            Set = v => { QualityPanel.SetFogAuto(false); SkySettings.FogDepthScale = v; } },
        new SliderDef { Label = "Tyndall shafts", Min = 0f, Max = 2f, Percent = false, IsFogKnob = true,
            Get = () => SkySettings.FogAuto ? FogDynamics.LastState.FogTyndall : SkySettings.FogTyndallScale,
            Set = v => { QualityPanel.SetFogAuto(false); QualityPanel.SetFogTyndall(v); } },
        new SliderDef { Label = "Fog knee", Min = 0.01f, Max = 0.6f, Percent = false, IsFogKnob = true,
            Get = () => SkySettings.FogAuto ? FogDynamics.LastState.FogKnee : SkySettings.FogKnee,
            Set = v => { QualityPanel.SetFogAuto(false); SkySettings.FogKnee = v; } },
        new SliderDef { Label = "Preview hour", Min = -1f, Max = 24f, Percent = false, Hours = true,
            Get = () => SkySettings.PreviewHours, Set = v => SkySettings.PreviewHours = v },
    };

    // ------------------------------------------------------------------ helpers
    private static bool IsColorTrack(int i) => i < 4;

    private static int HandleChannel => IsColorTrack(_selTrack) ? (_channel == 3 ? 0 : _channel) : 0;

    private static PeriodicSplineTrack ChannelTrack(int i, int ch) => ch <= 0
        ? ColorTrack(i).R : ch == 1 ? ColorTrack(i).G : ColorTrack(i).B;

    private static TangentMode SelMode()
    {
        if (!SkyTakeover.Ready || _selKey < 0 || _selKey >= KeyCount(_selTrack)) return TangentMode.AutoMonotone;
        return IsColorTrack(_selTrack)
            ? ChannelTrack(_selTrack, HandleChannel).Keys[_selKey].Mode
            : ScalarTrack(_selTrack).Keys[_selKey].Mode;
    }

    private static void SelTangents(out float inT, out float outT)
    {
        inT = outT = 0f;
        if (!SkyTakeover.Ready || _selKey < 0 || _selKey >= KeyCount(_selTrack)) return;
        if (IsColorTrack(_selTrack))
        {
            var k = ChannelTrack(_selTrack, HandleChannel).Keys[_selKey];
            inT = k.InTangent; outT = k.OutTangent;
        }
        else
        {
            var k = ScalarTrack(_selTrack).Keys[_selKey];
            inT = k.InTangent; outT = k.OutTangent;
        }
    }

    private static void SetSelTangent(float inT, float outT, bool broken)
    {
        if (!SkyTakeover.Ready || _selKey < 0 || _selKey >= KeyCount(_selTrack)) return;
        if (IsColorTrack(_selTrack))
        {
            if (_channel == 3)
            {
                var c = ColorTrack(_selTrack);
                c.R.SetTangent(_selKey, inT, outT, broken);
                c.G.SetTangent(_selKey, inT, outT, broken);
                c.B.SetTangent(_selKey, inT, outT, broken);
            }
            else ChannelTrack(_selTrack, _channel).SetTangent(_selKey, inT, outT, broken);
        }
        else ScalarTrack(_selTrack).SetTangent(_selKey, inT, outT, broken);
    }

    /// <summary>Screen positions of the two tangent handles of the selected key.</summary>
    private static bool HandlePositions(Rectangle c, out Vector2 pIn, out Vector2 pOut)
    {
        pIn = pOut = default;
        if (!SkyTakeover.Ready || _selKey < 0 || _selKey >= KeyCount(_selTrack)) return false;
        SelTangents(out float inT, out float outT);
        float kx = MapX(KeyTime(_selTrack, _selKey), c);
        float kv = KeyValue(_selTrack, _selKey, HandleChannel);
        float dtH = 40f / Math.Max(1, c.Width) * 24f;    // hours covered by 40 px
        pOut = new Vector2(kx + 40f, MapY(kv + outT * dtH, c));
        pIn = new Vector2(kx - 40f, MapY(kv - inT * dtH, c));
        return true;
    }

    private static PeriodicColorSplineTrack ColorTrack(int i) => SkyTakeover.Preset.ColorTracks[i];

    private static PeriodicSplineTrack ScalarTrack(int i) => SkyTakeover.Preset.ScalarTracks[i - 4];

    private static string TrackName(int i)
    {
        // Localised by INDEX, never by the track's Name: Name is the key in the preset JSON
        // (SkyPresetIO.ToDto/FromDto), so translating it would orphan every saved preset.
        string fallback = IsColorTrack(i)
            ? SkyTakeover.Preset.ColorTracks[i].Name
            : ScalarNamesTail[i - 4];
        return Loc.Tr($"UI.Sky.Tracks.{i}", fallback);
    }

    private static string ModeName(int i) => Loc.Tr($"UI.Sky.Modes.{i}", ModeNames[i]);

    private static string SliderName(int i) => Loc.Tr($"UI.Sky.Sliders.{i}", SliderDefs[i].Label);

    private static int TrackCount => 11;

    private static int KeyCount(int t)
    {
        if (!SkyTakeover.Ready) return 0;
        return IsColorTrack(t) ? ColorTrack(t).Count : ScalarTrack(t).Count;
    }

    private static float KeyTime(int t, int k)
        => IsColorTrack(t) ? ColorTrack(t).R.Keys[k].Time : ScalarTrack(t).Keys[k].Time;

    private static float KeyValue(int t, int k, int ch)
    {
        if (!IsColorTrack(t)) return ScalarTrack(t).Keys[k].Value;
        var c = ColorTrack(t);
        return ch == 0 ? c.R.Keys[k].Value : ch == 1 ? c.G.Keys[k].Value : c.B.Keys[k].Value;
    }

    private static float EvalAt(int t, float h, int ch)
    {
        if (!IsColorTrack(t)) return ScalarTrack(t).Evaluate(h);
        var c = ColorTrack(t);
        return ch == 0 ? c.R.Evaluate(h) : ch == 1 ? c.G.Evaluate(h) : c.B.Evaluate(h);
    }

    private static void ComputeYRange(int t)
    {
        if (!SkyTakeover.Ready) return;
        float lo, hi;
        if (IsColorTrack(t))
        {
            var c = ColorTrack(t);
            c.R.ValueRange(out float r0, out float r1);
            c.G.ValueRange(out float g0, out float g1);
            c.B.ValueRange(out float b0, out float b1);
            lo = Math.Min(r0, Math.Min(g0, b0));
            hi = Math.Max(r1, Math.Max(g1, b1));
        }
        else
        {
            ScalarTrack(t).ValueRange(out lo, out hi);
        }
        float pad = Math.Max(0.02f, (hi - lo) * 0.15f);
        _yMin = lo - pad;
        _yMax = hi + pad;
    }

    private static void EnsureInitialYRange()
    {
        if (_yRangeSeeded || !SkyTakeover.Ready || SkyTakeover.Preset == null) return;
        _yRangeSeeded = true;
        ComputeYRange(_selTrack);
    }

    private static float MapX(float h, Rectangle c) => c.X + h / 24f * c.Width;
    private static float InvX(float x, Rectangle c) => Math.Clamp((x - c.X) / Math.Max(1f, c.Width) * 24f, 0f, 23.999f);
    private static float MapY(float v, Rectangle c)
    {
        float k = (v - _yMin) / Math.Max(1e-4f, _yMax - _yMin);
        return c.Y + c.Height - k * c.Height;
    }
    private static float InvY(float y, Rectangle c)
    {
        float k = (c.Y + c.Height - y) / Math.Max(1f, c.Height);
        return _yMin + k * (_yMax - _yMin);
    }

    private static Rectangle CanvasRect => new((int)_windowDrag.Pos.X + CanvasX, (int)_windowDrag.Pos.Y + CanvasY, CanvasW, CanvasH);
    private static Rectangle WindowRect => new((int)_windowDrag.Pos.X, (int)_windowDrag.Pos.Y, W, H);

    /// <summary>Screen rect of the window (UI pixels).</summary>
    public static Rectangle Bounds => WindowRect;

    /// <summary>True when the window is open and either owns an active drag or has the cursor
    /// over it. The control panel asks this first and yields, so one click or drag can never
    /// drive both windows at once.</summary>
    public static bool BlocksMouse(Vector2 mouse)
        => Visible && (IsDragging || UiKit.Hovered(WindowRect, mouse));

    private static readonly DynamicSpriteFont Font = FontAssets.MouseText.Value;

    private static string FmtH(float h)
    {
        int hh = (int)h % 24;
        int mm = (int)((h - MathF.Floor(h)) * 60f);
        return $"{hh:D2}:{mm:D2}";
    }

    // -------------------------------------------------------------------- draw
    public static void DrawInBatch(SpriteBatch sb)
    {
        if (!Visible) return;
        // First layout happens here, not in a field initialiser: the viewport (and the UI
        // scale it is derived from) does not exist yet when statics are created. Placed
        // left of centre so it does not open on top of the control panel at the right edge.
        _windowDrag.EnsurePlaced(new Vector2((UiViewport.Width - W) * 0.35f, 48f), W, H);

        if (SkyTakeover.Preset == null)
        {
            UiKit.Label(sb, Loc.Tr("UI.Sky.PresetMissing", "sky preset unavailable (see log)"),
                _windowDrag.Pos.X + 12, _windowDrag.Pos.Y + 12, Color.OrangeRed);
            return;
        }

        EnsureInitialYRange();

        var px = TextureAssets.MagicPixel.Value;
        Vector2 m = UiInput.Mouse;
        bool yieldedToPanel = QualityPanel.IsDragging;
        bool inside = UiKit.Hovered(WindowRect, m);
        if (!yieldedToPanel && (inside || IsDragging))
        {
            // same contract as the control panel: the cursor belongs to the window, so no
            // swinging / block placement / item use while editing curves
            UiInput.BlockGameMouse();
        }

        HandleInput(m, inside, !yieldedToPanel);
        _canClickControls = !yieldedToPanel && !_windowDrag.Dragging && _drag == DragMode.None;
        if (Environment.TickCount64 > _presetRescan) RescanPresets();

        // ---- window frame ----
        int x = (int)_windowDrag.Pos.X, y = (int)_windowDrag.Pos.Y;
        sb.Draw(px, new Rectangle(x + 4, y + 4, W, H), new Color(0, 0, 0, 150));
        UiKit.Box(sb, px, new Rectangle(x, y, W, H), new Color(14, 17, 26, 246), UiPalette.FrameBorder);

        sb.Draw(px, new Rectangle(x + 2, y + 2, W - 4, HeaderH - 4), new Color(26, 34, 54));

        // ---- header: preset cycler + actions (spline presets shown only in Curves tab) ----
        Rectangle bClose = new(x + W - 30, y + 4, 24, 20);
        Rectangle bPrev = new(x + W - 418, y + 4, 20, 20);
        if (_viewTab == 0)
        {
            Rectangle bReload = new(x + W - 100, y + 4, 66, 20);
            Rectangle bSave = new(x + W - 162, y + 4, 58, 20);
            Rectangle bNew = new(x + W - 216, y + 4, 50, 20);
            Rectangle bNext = new(x + W - 240, y + 4, 20, 20);
            Rectangle nameBox = new(x + W - 394, y + 4, 150, 20);

            string presetLabel = _presetSel < 0
                ? Loc.Tr("UI.Sky.BuiltIn", "(built-in)")
                : _presetFiles[_presetSel];
            Btn(sb, px, bPrev, "<", new Color(30, 40, 62), m);
            Btn(sb, px, bNext, ">", new Color(30, 40, 62), m);
            UiKit.Box(sb, px, nameBox, new Color(12, 16, 26), new Color(56, 72, 108));
            UiKit.Label(sb, UiKit.FitText(Font, presetLabel, nameBox.Width - 10, 0.66f),
                nameBox.X + 5, nameBox.Y + 3, new Color(180, 205, 240), 0.66f);
            Btn(sb, px, bNew, Loc.Tr("UI.Sky.BtnNew", "New"), new Color(40, 62, 86), m);
            Btn(sb, px, bSave, Loc.Tr("UI.Sky.BtnSave", "Save"), new Color(46, 74, 118), m);
            Btn(sb, px, bReload, Loc.Tr("UI.Sky.BtnReload", "Reload"), new Color(46, 66, 74), m);

            if (Click(bPrev)) CyclePreset(-1);
            if (Click(bNext)) CyclePreset(+1);
            if (Click(bNew)) DuplicatePreset();
            if (Click(bSave)) SaveCurrentPreset();
            if (Click(bReload)) ReloadCurrentPreset();
        }
        Btn(sb, px, bClose, "X", new Color(96, 40, 48), m);
        if (Click(bClose))
            Visible = false;

        // title, truncated in front of the preset cycler
        float titleMax = (_viewTab == 0 ? bPrev.X : bClose.X) - (x + 10f) - 8f;
        string hdrTitle = _viewTab == 0
            ? Loc.Tr("UI.Sky.Title", "Sky & Atmosphere — 24h Spline Editor")
            : Loc.Tr("UI.Sky.TitleBiomes", "Sky & Atmosphere — Biome & Dynamic Fog Styles");
        UiKit.Label(sb, UiKit.FitText(Font, hdrTitle, titleMax, 0.74f),
            x + 10, y + 6, new Color(255, 228, 130), 0.74f);

        // ---- view switch tabs (24h Sky Curves | Biome & Fog Styles) ----
        int tabW = (W - 22) / 2;
        string[] tabLabels =
        {
            Loc.Tr("UI.Sky.ViewCurves", "24h Sky Curves (Diurnal Splines)"),
            Loc.Tr("UI.Sky.ViewBiomes", "Biome & Dynamic Fog Styles (Material-Style Editor)"),
        };
        for (int t = 0; t < 2; t++)
        {
            Rectangle tr = new(x + 8 + t * (tabW + 6), y + TabBarY, tabW, TabH);
            bool active = _viewTab == t;
            bool hov = UiKit.Hovered(tr, m);
            UiKit.Box(sb, px, tr,
                active ? new Color(56, 94, 158) : hov ? new Color(36, 48, 76) : new Color(20, 26, 40),
                active ? new Color(158, 210, 255) : UiPalette.RowBorder);
            Vector2 lSz = Font.MeasureString(tabLabels[t]) * 0.66f;
            UiKit.Label(sb, tabLabels[t], tr.X + (tr.Width - lSz.X) * 0.5f, tr.Y + 4,
                active ? UiPalette.TextActive : new Color(185, 200, 225), 0.66f);
            if (Click(tr))
            {
                _viewTab = t;
                CancelInteraction();
            }
        }

        if (_viewTab == 1)
        {
            BiomeStyleEditor.DrawAndHandle(sb, Font, px, x + 10, y + 62, W - 20, H - 68,
                !yieldedToPanel && !_windowDrag.Dragging);
            return;
        }

        // ---- track list ----
        bool isPreview = SkySettings.PreviewHours >= 0f;
        float nowH = isPreview ? SplineKey.Wrap(SkySettings.PreviewHours) : SkyTime.Hours24();
        UiKit.Box(sb, px, new Rectangle(x + ListX - 2, y + ListY - 2, ListW + 4, TrackCount * ListRowH + 4),
            new Color(10, 13, 20), UiPalette.StripBorder);
        for (int i = 0; i < TrackCount; i++)
        {
            Rectangle r = new(x + ListX, y + ListY + i * ListRowH, ListW, ListRowH - 1);
            bool sel = i == _selTrack;
            bool hov = UiKit.Hovered(r, m);
            Color fill = sel ? new Color(52, 88, 148) : hov ? new Color(30, 40, 62) : new Color(16, 20, 30);
            sb.Draw(px, r, fill);
            Color label = sel ? new Color(255, 240, 160) : new Color(186, 200, 224);
            if (IsColorTrack(i))
            {
                ColorTrack(i).Evaluate(nowH, out float rr, out float gg, out float bb);
                var sw = new Color((int)(Math.Clamp(rr, 0f, 1f) * 255), (int)(Math.Clamp(gg, 0f, 1f) * 255),
                    (int)(Math.Clamp(bb, 0f, 1f) * 255));
                sb.Draw(px, new Rectangle(r.X + 3, r.Y + 5, 9, 9), sw);
                UiKit.Label(sb, TrackName(i), r.X + 16, r.Y + 2, label, 0.70f);
            }
            else
            {
                UiKit.Label(sb, "—", r.X + 3, r.Y + 2, label, 0.70f);
                UiKit.Label(sb, TrackName(i), r.X + 16, r.Y + 2, label, 0.70f);
            }
            if (UiKit.Hovered(r, m) && Click(r))
            {
                _selTrack = i;
                _selKey = -1;
                ComputeYRange(i);
            }
        }

        // ---- canvas ----
        var cvs = CanvasRect;
        UiKit.Box(sb, px, cvs, new Color(8, 10, 16, 250), UiPalette.RowBorder);

        // horizontal grid (5 lines) with value labels
        for (int i = 0; i <= 4; i++)
        {
            float v = _yMin + (_yMax - _yMin) * (i / 4f);
            int gy = (int)MapY(v, cvs);
            if (gy <= cvs.Y || gy >= cvs.Bottom) continue;
            sb.Draw(px, new Rectangle(cvs.X, gy, cvs.Width, 1), new Color(34, 44, 66));
            UiKit.Label(sb, v.ToString("F2"), cvs.X + 3, gy - 12, new Color(96, 116, 150), 0.58f);
        }
        // vertical grid at the vanilla landmarks
        float[] hours = { 4.5f, 12f, 19.5f };
        foreach (float h in hours)
        {
            int gx = (int)MapX(h, cvs);
            sb.Draw(px, new Rectangle(gx, cvs.Y, 1, cvs.Height),
                h == 12f ? new Color(40, 52, 78) : new Color(52, 40, 40));
            UiKit.Label(sb, FmtH(h), gx + 2, cvs.Y + 2, new Color(110, 96, 88), 0.55f);
        }

        // curves
        if (IsColorTrack(_selTrack))
        {
            var track = ColorTrack(_selTrack);
            DrawCurve(sb, px, cvs, h => track.R.Evaluate(h), new Color(255, 92, 92, _channel == 3 || _channel == 0 ? 255 : 70));
            DrawCurve(sb, px, cvs, h => track.G.Evaluate(h), new Color(96, 255, 120, _channel == 3 || _channel == 1 ? 255 : 70));
            DrawCurve(sb, px, cvs, h => track.B.Evaluate(h), new Color(110, 156, 255, _channel == 3 || _channel == 2 ? 255 : 70));
        }
        else
        {
            var track = ScalarTrack(_selTrack);
            DrawCurve(sb, px, cvs, track.Evaluate, new Color(255, 214, 96));
        }

        // keys
        int keys = KeyCount(_selTrack);
        for (int k = 0; k < keys; k++)
        {
            float kt = KeyTime(_selTrack, k);
            int kx = (int)MapX(kt, cvs);
            if (IsColorTrack(_selTrack))
            {
                for (int ch = 0; ch < 3; ch++)
                {
                    if (_channel != 3 && _channel != ch) continue;
                    float kv = KeyValue(_selTrack, k, ch);
                    int ky = (int)MapY(kv, cvs);
                    Color kc = ch == 0 ? UiPalette.ChannelR : ch == 1 ? UiPalette.ChannelG : UiPalette.ChannelB;
                    bool sel = _selKey == k && _dragChannel == ch;
                    int s = sel ? 5 : 4;
                    sb.Draw(px, new Rectangle(kx - s, ky - s, s * 2, s * 2), kc);
                    if (sel) sb.Draw(px, new Rectangle(kx - 2, ky - 2, 4, 4), Color.White);
                }
            }
            else
            {
                float kv = KeyValue(_selTrack, k, 0);
                int ky = (int)MapY(kv, cvs);
                bool sel = _selKey == k;
                int s = sel ? 5 : 4;
                sb.Draw(px, new Rectangle(kx - s, ky - s, s * 2, s * 2),
                    sel ? Color.White : new Color(255, 214, 96));
            }
        }

        // playhead on the curve ("0" prefix = previewing another hour, see Preview hour)
        {
            int px0 = (int)MapX(nowH, cvs);
            sb.Draw(px, new Rectangle(px0, cvs.Y, 1, cvs.Height),
                isPreview ? new Color(120, 236, 255, 220) : new Color(255, 236, 120, 220));
            UiKit.Label(sb, FmtH(nowH), px0 + 2, cvs.Bottom - 14,
                isPreview ? new Color(150, 240, 255) : new Color(255, 236, 140), 0.58f);
        }

        // ---- tangent handles of the selected key (plan 5.2 item 3) ----
        if (HandlePositions(cvs, out Vector2 hIn, out Vector2 hOut))
        {
            float kx = MapX(KeyTime(_selTrack, _selKey), cvs);
            float ky = MapY(KeyValue(_selTrack, _selKey, HandleChannel), cvs);
            bool free = SelMode() == TangentMode.FreeSmooth || SelMode() == TangentMode.Broken;
            Color hc = free ? new Color(150, 236, 255) : new Color(96, 120, 150);
            // the tangent line itself, sampled so it visibly curves into the handle
            for (int i = 1; i <= 12; i++)
            {
                float t = i / 12f;
                var a = new Vector2(kx + (hOut.X - kx) * t, ky + (hOut.Y - ky) * t * 0.55f);
                sb.Draw(px, new Rectangle((int)a.X, (int)a.Y, 1, 1), hc * 0.7f);
                var b = new Vector2(kx + (hIn.X - kx) * t, ky + (hIn.Y - ky) * t * 0.55f);
                sb.Draw(px, new Rectangle((int)b.X, (int)b.Y, 1, 1), hc * 0.7f);
            }
            sb.Draw(px, new Rectangle((int)hOut.X - 3, (int)hOut.Y - 3, 6, 6), hc);
            sb.Draw(px, new Rectangle((int)hIn.X - 3, (int)hIn.Y - 3, 6, 6), hc);
        }

        // ==========================================================================
        // Two readout bars under the canvas:
        //   t    - the domain: hours 0..24 as a plain ramp with hour ticks, the vanilla
        //          landmarks (04:30 / 12:00 / 19:30) and the playhead.
        //   f(t) - the image of the spline that is currently selected: a colour ramp for a
        //          colour track, a filled curve for a scalar one. Same x scale as the canvas,
        //          so a feature on the curve can be read straight down into both bars.
        // ==========================================================================
        Color playCol = isPreview ? new Color(120, 236, 255, 230) : new Color(255, 236, 120, 230);

        var tbar = new Rectangle(x + CanvasX, y + StripY, CanvasW, TBarH);
        UiKit.Box(sb, px, tbar, new Color(8, 10, 16), UiPalette.StripBorder);
        for (int i = 1; i < tbar.Width - 1; i++)
        {
            float u = i / (float)Math.Max(1, tbar.Width - 3);
            var c = new Color((int)(26 + 34 * u), (int)(32 + 40 * u), (int)(44 + 52 * u));
            sb.Draw(px, new Rectangle(tbar.X + i, tbar.Y + 1, 1, tbar.Height - 2), c);
        }
        for (int h = 0; h <= 24; h += 2)
        {
            int tx = (int)MapX(Math.Min(h, 23.999f), tbar);
            bool major = h % 6 == 0;
            sb.Draw(px, new Rectangle(tx, tbar.Y + (major ? 1 : 4), 1, major ? tbar.Height - 2 : 4),
                major ? new Color(170, 200, 240) : new Color(96, 118, 152));
            if (major && h < 24)
                UiKit.Label(sb, h.ToString(), tx + 2, tbar.Y - 1, new Color(132, 152, 186), 0.50f);
        }
        foreach (float h in new[] { 4.5f, 19.5f })   // vanilla dawn / dusk
        {
            int tx = (int)MapX(h, tbar);
            sb.Draw(px, new Rectangle(tx, tbar.Y + 1, 1, tbar.Height - 2), new Color(198, 132, 96));
        }
        int tpx = (int)MapX(nowH, tbar);
        sb.Draw(px, new Rectangle(tpx, tbar.Y, 2, tbar.Height), playCol);
        sb.Draw(px, new Rectangle(tbar.X + 1, tbar.Y + 1, 14, tbar.Height - 2), new Color(8, 10, 16, 210));
        UiKit.Label(sb, "t", tbar.X + 3, tbar.Y - 1, new Color(170, 192, 226), 0.50f);

        var fbar = new Rectangle(x + CanvasX, y + FBarY, CanvasW, FBarH);
        UiKit.Box(sb, px, fbar, new Color(8, 10, 16), UiPalette.StripBorder);
        EnsureFCache();
        if (IsColorTrack(_selTrack))
        {
            int back = _fCache.Length;
            UiKit.GradientInset(sb, px, fbar, t =>
            {
                float f = t * (back - 1);
                int i0 = Math.Clamp((int)f, 0, back - 1);
                int i1 = Math.Min(i0 + 1, back - 1);
                return Color.Lerp(_fCache[i0], _fCache[i1], f - i0);
            });
            // key chips: the colour each keyframe contributes
            var ct = ColorTrack(_selTrack);
            for (int k = 0; k < ct.Count; k++)
            {
                int gx = (int)MapX(ct.R.Keys[k].Time, fbar);
                var chip = new Color(
                    (int)(Math.Clamp(ct.R.Keys[k].Value, 0f, 1f) * 255),
                    (int)(Math.Clamp(ct.G.Keys[k].Value, 0f, 1f) * 255),
                    (int)(Math.Clamp(ct.B.Keys[k].Value, 0f, 1f) * 255));
                sb.Draw(px, new Rectangle(gx - 3, fbar.Y + 2, 7, fbar.Height - 4), chip);
                sb.Draw(px, new Rectangle(gx - 3, fbar.Y + 2, 7, 1), Color.Black);
                sb.Draw(px, new Rectangle(gx - 3, fbar.Bottom - 3, 7, 1), Color.Black);
            }
        }
        else
        {
            // scalar: draw f(t) as a filled curve normalised to the track's own range
            int back2 = _fCache.Length;
            int prevY = -1;
            for (int i = 1; i < fbar.Width - 1; i++)
            {
                float f = i / (float)Math.Max(1, fbar.Width - 3) * (back2 - 1);
                int i0 = Math.Clamp((int)f, 0, back2 - 1);
                int i1 = Math.Min(i0 + 1, back2 - 1);
                float u = Math.Clamp(_fVal[i0] + (_fVal[i1] - _fVal[i0]) * (f - i0), 0f, 1f);
                int yy = fbar.Bottom - 1 - (int)(u * (fbar.Height - 2));
                sb.Draw(px, new Rectangle(fbar.X + i, yy, 1, fbar.Bottom - 1 - yy),
                    new Color(96, 72, 34));
                sb.Draw(px, new Rectangle(fbar.X + i, yy, 1, 1), new Color(255, 214, 96));
                if (prevY >= 0 && Math.Abs(yy - prevY) > 1)
                {
                    int y0 = Math.Min(yy, prevY), y1 = Math.Max(yy, prevY);
                    sb.Draw(px, new Rectangle(fbar.X + i, y0, 1, y1 - y0 + 1), new Color(255, 214, 96));
                }
                prevY = yy;
            }
            var track = ScalarTrack(_selTrack);
            for (int k = 0; k < track.Count; k++)
            {
                int gx = (int)MapX(track.Keys[k].Time, fbar);
                sb.Draw(px, new Rectangle(gx - 2, fbar.Y + 2, 5, fbar.Height - 4),
                    new Color(255, 214, 96, 150));
            }
        }
        // f(t) axis ends: min/max of the selected track, so the bar is readable on its own
        UiKit.Label(sb, _yMax.ToString("F2"), fbar.Right - 54, fbar.Y + 2, new Color(150, 172, 206), 0.50f);
        UiKit.Label(sb, _yMin.ToString("F2"), fbar.Right - 54, fbar.Bottom - 10, new Color(150, 172, 206), 0.50f);
        sb.Draw(px, new Rectangle(fbar.X + 1, fbar.Y + 1, 24, fbar.Height - 2), new Color(8, 10, 16, 210));
        UiKit.Label(sb, "f(t)", fbar.X + 3, fbar.Y + 6, new Color(170, 192, 226), 0.50f);

        int fpx = (int)MapX(nowH, fbar);
        sb.Draw(px, new Rectangle(fpx, fbar.Y, 2, fbar.Height), playCol);
        // live sky swatch next to the playhead: what the whole sky looks like right now
        {
            var env = SkyTakeover.Env;
            var e2 = env;
            e2.TimeHours24 = nowH;
            var sk = SkyEvaluator.Evaluate(SkyTakeover.Preset, e2, Color.White, Color.White, Color.White);
            Vector3 c = Vector3.Lerp(sk.Zenith, sk.Horizon, 0.42f) + sk.SunColor * 0.05f + sk.Ambient * 0.15f;
            var sw = new Color((int)(Math.Clamp(c.X, 0f, 1f) * 255), (int)(Math.Clamp(c.Y, 0f, 1f) * 255),
                (int)(Math.Clamp(c.Z, 0f, 1f) * 255));
            sb.Draw(px, new Rectangle(fbar.Right - 24, fbar.Y + 1, 22, fbar.Height - 2), sw);
            sb.Draw(px, new Rectangle(fbar.Right - 24, fbar.Y + 1, 22, 1), new Color(120, 148, 196));
        }

        // ---- selected key info + tangent mode buttons ----
        int iy = y + InfoY;
        string info = _selKey >= 0 && _selKey < keys
            ? Loc.Tr("UI.Sky.KeyInfo", "t = {0}   v = {1:F3}   keys = {2}",
                FmtH(KeyTime(_selTrack, _selKey)),
                KeyValue(_selTrack, _selKey, _channel == 3 ? 0 : _channel), keys)
            : Loc.Tr("UI.Sky.KeyHint",
                "keys = {0}   (double-click the curve to insert, right-click a key to delete)", keys);
        // 318 px is where the tangent-mode buttons start; the hint is long, so clamp it
        UiKit.Label(sb, UiKit.FitText(Font, info, 312f, 0.70f), x + CanvasX, iy + 3, new Color(196, 210, 234), 0.70f);

        int bx = x + CanvasX + 318;
        for (int i = 0; i < ModeNames.Length; i++)
        {
            Rectangle r = new(bx + i * 50, iy, 48, 20);
            TangentMode cur = TangentMode.AutoMonotone;
            if (_selKey >= 0 && _selKey < keys)
                cur = IsColorTrack(_selTrack)
                    ? ColorTrack(_selTrack).R.Keys[_selKey].Mode
                    : ScalarTrack(_selTrack).Keys[_selKey].Mode;
            bool active = _selKey >= 0 && cur == ModeValues[i];
            bool hov = UiKit.Hovered(r, m);
            Btn(sb, px, r, ModeName(i),
                active ? new Color(62, 104, 172) : hov ? new Color(40, 54, 82) : new Color(22, 28, 44), m);
            if (Click(r) && _selKey >= 0 && _selKey < keys)
            {
                if (IsColorTrack(_selTrack))
                {
                    var c = ColorTrack(_selTrack);
                    c.R.SetMode(_selKey, ModeValues[i]);
                    c.G.SetMode(_selKey, ModeValues[i]);
                    c.B.SetMode(_selKey, ModeValues[i]);
                }
                else ScalarTrack(_selTrack).SetMode(_selKey, ModeValues[i]);
                SkyTakeover.Invalidate();
                SkyTakeover.SaveAllSoon();
            }
        }

        // ---- toggles ----
        int ty = y + ToggleY;
        int step = ToggleH + 3;
        Toggle(sb, px, m, new Rectangle(x + ToggleX, ty, ToggleW, ToggleH),
            Loc.Tr("UI.Sky.Toggles.Takeover", "[x] Takeover"),
            SkySettings.Enabled, SkyTakeover.SetMasterEnabled);
        Toggle(sb, px, m, new Rectangle(x + ToggleX + ToggleW + 12, ty, ToggleW, ToggleH),
            Loc.Tr("UI.Sky.Toggles.CloudReshade", "[x] Cloud takeover"),
            SkySettings.CloudReshadeEnabled, SkyTakeover.SetCloudReshadeEnabled);
        Toggle(sb, px, m, new Rectangle(x + ToggleX, ty + step, ToggleW, ToggleH),
            Loc.Tr("UI.Sky.Toggles.WriteColours", "[x] Write colours"),
            SkySettings.WriteBack, v => { SkySettings.WriteBack = v; SkyTakeover.Invalidate(); SkyTakeover.SaveAllSoon(); });
        Toggle(sb, px, m, new Rectangle(x + ToggleX, ty + step * 2, ToggleW, ToggleH),
            Loc.Tr("UI.Sky.Toggles.SkyDome", "[x] Sky dome"),
            SkySettings.DomeEnabled, v => { SkySettings.DomeEnabled = v; SkyTakeover.Invalidate(); SkyTakeover.SaveAllSoon(); });
        Toggle(sb, px, m, new Rectangle(x + ToggleX, ty + step * 3, ToggleW, ToggleH),
            Loc.Tr("UI.Sky.Toggles.Fog", "[x] Fog (Volumetric)"),
            SkySettings.FogEnabled, v => { QualityPanel.SetFogStrength(v ? QualityPanel.FogStrengthMemory : 0f); SkyTakeover.Invalidate(); });
        Toggle(sb, px, m, new Rectangle(x + ToggleX, ty + step * 4, ToggleW, ToggleH),
            Loc.Tr("UI.Sky.Toggles.AutoFog", "[x] Auto fog (Dynamic)"),
            SkySettings.FogAuto, v => { QualityPanel.SetFogAuto(v); SkyTakeover.Invalidate(); });
        Toggle(sb, px, m, new Rectangle(x + ToggleX, ty + step * 5, ToggleW, ToggleH),
            Loc.Tr("UI.Sky.Toggles.AllChannels", "[x] All channels"),
            _channel >= 3, v => _channel = v ? 3 : 0);

        // Per-channel selection. The All toggle alone could only produce 3 (all) or 0 (red),
        // so the green and blue edit/draw branches were unreachable dead code. These three
        // buttons make every channel selectable, and All is just "show/edit R" + all curves.
        if (IsColorTrack(_selTrack))
        {
            string[] chLabels = { "R", "G", "B" };
            Color[] chCols = { UiPalette.ChannelR, UiPalette.ChannelG, UiPalette.ChannelB };
            for (int ch = 0; ch < 3; ch++)
            {
                Rectangle r = new(x + ToggleX + ToggleW + 12 + ch * 64, ty + step * 5, 60, ToggleH);
                bool chActive = _channel == ch;
                bool chHover = UiKit.Hovered(r, m);
                UiKit.Box(sb, px, r,
                    chActive ? new Color(52, 84, 128) : chHover ? new Color(36, 48, 74) : new Color(22, 28, 44),
                    chActive ? chCols[ch] : new Color(60, 78, 112));
                UiKit.Label(sb, chLabels[ch], r.X + 6, r.Y + 1,
                    chActive ? Color.White : new Color(170, 184, 206), 0.64f);
                if (chHover && Click(r)) _channel = ch;
            }
        }

        Toggle(sb, px, m, new Rectangle(x + ToggleX, ty + step * 6, ToggleW, ToggleH),
            Loc.Tr("UI.Sky.Toggles.DomeDumps", "[x] Dome dumps"),
            SkySettings.DebugDumpDome, v => { SkySettings.DebugDumpDome = v; SkyTakeover.SaveAllSoon(); });

        // status line
        var res = SkyTakeover.Resolved;
        string status = !SkySettings.Enabled
            ? Loc.Tr("UI.Sky.StatusOff", "takeover OFF - vanilla sky (curves still editable)")
            : SkyTakeover.HasState
            ? Loc.Tr("UI.Sky.StatusLine",
                "T {0:F2}h sun {1:F2},{2:F2},{3:F2}  amb {4:F3},{5:F3},{6:F3}  bM {7:F2} g {8:F2} atmo {9:F2}",
                nowH, res.SunColor.X, res.SunColor.Y, res.SunColor.Z,
                res.Ambient.X, res.Ambient.Y, res.Ambient.Z,
                res.Aerosol, res.Anisotropy, res.SpaceAtmo)
            : Loc.Tr("UI.Sky.StatusNoState", "no state yet (open a world)");
        UiKit.Label(sb, UiKit.FitText(Font, status, W - ToggleX - 10, 0.58f), x + ToggleX, ty + step * 8 + 2,
            SkySettings.Enabled ? new Color(150, 176, 206) : new Color(224, 152, 132), 0.58f);

        // ---- sliders ----
        for (int i = 0; i < SliderDefs.Length; i++)
        {
            var d = SliderDefs[i];
            Rectangle r = new(x + SliderX, y + SliderY + i * (SliderH + 1), SliderW, SliderH);
            UiKit.Label(sb, SliderName(i), r.X, r.Y - 1, new Color(186, 200, 224), 0.60f);
            Rectangle bar = new(r.X + 124, r.Y + 3, r.Width - 196, 7);
            UiKit.Box(sb, px, bar, new Color(18, 22, 34), UiPalette.RowBorder);
            float val = d.Get();
            float k = Math.Clamp((val - d.Min) / Math.Max(1e-4f, d.Max - d.Min), 0f, 1f);
            sb.Draw(px, new Rectangle(bar.X, bar.Y, (int)(bar.Width * k), bar.Height), new Color(70, 122, 190));
            int knobX = bar.X + (int)(bar.Width * k);
            sb.Draw(px, new Rectangle(knobX - 2, bar.Y - 3, 5, 13), new Color(180, 214, 255));
            string shown = d.Hours
                ? (val < 0f ? Loc.Tr("UI.Sky.Live", "live") : FmtH(val))
                : d.Percent ? $"{val * 100f:F0}%" : val.ToString("F2");
            if (d.IsFogKnob && SkySettings.FogAuto) shown += " (A)";
            UiKit.Label(sb, shown, bar.Right + 6, r.Y - 1,
                (d.IsFogKnob && SkySettings.FogAuto) ? new Color(150, 235, 185) : new Color(214, 226, 245), 0.60f);

            Rectangle barHit = new(bar.X - 4, bar.Y - 4, bar.Width + 28, bar.Height + 8);
            if (_drag == DragMode.Slider && _slider == i && UiInput.LeftDown)
            {
                float nk = UiSlider.NormFromMouse(m, bar, 0);
                d.Set(d.Min + nk * (d.Max - d.Min));
                SkyTakeover.Invalidate();
            }
            else if (_canClickControls && UiInput.TryConsumeLeftClick(barHit))
            {
                _drag = DragMode.Slider;
                _slider = i;
                _canClickControls = false;
                float nk = UiSlider.NormFromMouse(m, bar, 0);
                d.Set(d.Min + nk * (d.Max - d.Min));
                SkyTakeover.Invalidate();
            }
        }

        // ---- selected colour key: RGB rows (the picker half of the plan's "dual mode") ----
        if (IsColorTrack(_selTrack) && _selKey >= 0 && _selKey < KeyCount(_selTrack))
        {
            var ct = ColorTrack(_selTrack);
            int ry = y + ColorRowY;
            UiKit.Label(sb, Loc.Tr("UI.Sky.SelectedKeyColour", "selected key colour"),
                x + ToggleX, ry - 16, new Color(150, 176, 206), 0.58f);
            // the key's own RGB, i.e. the colour this keyframe contributes (not the evaluated
            // one - that is what the 24 h strip below is for)
            var keyCol = new Color(
                (int)(Math.Clamp(ct.R.Keys[_selKey].Value, 0f, 1f) * 255),
                (int)(Math.Clamp(ct.G.Keys[_selKey].Value, 0f, 1f) * 255),
                (int)(Math.Clamp(ct.B.Keys[_selKey].Value, 0f, 1f) * 255));
            UiKit.Box(sb, px, new Rectangle(x + ToggleX + 116, ry - 17, 36, 13), keyCol, new Color(120, 148, 196));

            for (int ch = 0; ch < 3; ch++)
            {
                Rectangle row = new(x + ToggleX + ch * 126, ry, 94, 12);
                float v = KeyValue(_selTrack, _selKey, ch);
                float kk = Math.Clamp(v / Math.Max(1e-3f, ct.R.MaxLimit), 0f, 1f);
                Color cc = ch == 0 ? UiPalette.ChannelR : ch == 1 ? UiPalette.ChannelG : UiPalette.ChannelB;
                UiKit.Box(sb, px, row, new Color(10, 13, 20), UiPalette.RowBorder);

                // the bar itself IS the scale: black -> pure channel, so the knob position
                // reads as "how much of this channel", and the colour at the knob is what
                // that channel contributes at this key.
                UiKit.GradientInset(sb, px, row, t => new Color((int)(cc.R * t), (int)(cc.G * t), (int)(cc.B * t)));
                int knobX = row.X + 1 + (int)((row.Width - 3) * kk);
                sb.Draw(px, new Rectangle(knobX - 1, row.Y - 1, 3, row.Height + 2), Color.White);
                UiKit.Label(sb, v.ToString("F2"), row.Right + 4, row.Y - 2, new Color(214, 226, 245), 0.58f);

                if (_canClickControls && UiInput.TryConsumeLeftClick(row)) { _drag = DragMode.Color; _slider = ch; _canClickControls = false; }
                if (_drag == DragMode.Color && _slider == ch && UiInput.LeftDown)
                {
                    float nk = UiSlider.NormFromMouse(m, row, 0);
                    float nv = nk * ct.R.MaxLimit;
                    if (ch == 0) _selKey = ct.R.MoveKey(_selKey, ct.R.Keys[_selKey].Time, nv);
                    else if (ch == 1) _selKey = ct.G.MoveKey(_selKey, ct.G.Keys[Math.Min(_selKey, ct.G.Count - 1)].Time, nv);
                    else _selKey = ct.B.MoveKey(_selKey, ct.B.Keys[Math.Min(_selKey, ct.B.Count - 1)].Time, nv);
                    SkyTakeover.Invalidate();
                }
            }

            // ---- HSB row: one handle drives all three channels together ----
            float kt = ct.R.Keys[_selKey].Time;
            RgbToHsv(ct.R.Keys[_selKey].Value, ct.G.Keys[_selKey].Value, ct.B.Keys[_selKey].Value,
                out float hue, out float sat, out float val);
            float[] hsb = { hue / 360f, sat, val };
            int ry2 = ry + 15;
            for (int ch = 0; ch < 3; ch++)
            {
                Rectangle row = new(x + ToggleX + ch * 126, ry2, 94, 12);
                UiKit.Box(sb, px, row, new Color(10, 13, 20), UiPalette.RowBorder);
                UiKit.GradientInset(sb, px, row, t =>
                {
                    if (ch == 0) { HsvToRgb(t * 360f, 1f, 1f, out float r, out float g, out float b); return UiKit.Rgb(r, g, b); }
                    if (ch == 1) { HsvToRgb(hue, t, val, out float r, out float g, out float b); return UiKit.Rgb(r, g, b); }
                    HsvToRgb(hue, sat, t, out float r2, out float g2, out float b2); return UiKit.Rgb(r2, g2, b2);
                });
                int knobX = row.X + 1 + (int)((row.Width - 3) * Math.Clamp(hsb[ch], 0f, 1f));
                sb.Draw(px, new Rectangle(knobX - 1, row.Y - 1, 3, row.Height + 2), Color.White);
                string lbl = ch == 0 ? "H" : ch == 1 ? "S" : "V";
                UiKit.Label(sb, lbl, row.X - 10, row.Y - 2, new Color(186, 200, 224), 0.58f);
                UiKit.Label(sb, ch == 0 ? $"{(int)hue}°" : hsb[ch].ToString("F2"), row.Right + 4, row.Y - 2,
                    new Color(214, 226, 245), 0.58f);

                if (_canClickControls && UiInput.TryConsumeLeftClick(row)) { _drag = DragMode.Color; _slider = 10 + ch; _canClickControls = false; }
                if (_drag == DragMode.Color && _slider == 10 + ch && UiInput.LeftDown)
                {
                    float nk = UiSlider.NormFromMouse(m, row, 0);
                    if (ch == 0) hue = nk * 360f;
                    else if (ch == 1) sat = nk;
                    else val = nk;
                    HsvToRgb(hue, sat, val, out float nr, out float ng, out float nb);
                    _selKey = ct.R.MoveKey(_selKey, kt, nr);
                    ct.G.MoveKey(_selKey, kt, ng);
                    ct.B.MoveKey(_selKey, kt, nb);
                    SkyTakeover.Invalidate();
                }
            }
        }

        // ---- hint ----
        UiKit.Label(sb, Loc.Tr("UI.Sky.FooterHint",
                "opened from the control panel    drag key/handle   right-click deletes   double-click inserts   wheel zooms"),
            x + ListX, y + H - 16, new Color(120, 140, 170), 0.58f);
    }

    // ------------------------------------------------------------ f(t) cache
    // The lower readout bar draws the image of the SELECTED spline: a colour ramp for a
    // colour track (normalised by its own daily peak, so an HDR track like Sun Irradiance
    // keeps its hue instead of clipping to white) or a filled curve for a scalar one. Sampled
    // at 128 hours and only rebuilt when the curve, the track or the y-range actually change.
    private static readonly Color[] _fCache = new Color[128];
    private static readonly float[] _fVal = new float[128];
    private static int _fRev = -1, _fTrack = -1, _fYMin = int.MinValue, _fYMax = int.MinValue;

    private static void EnsureFCache()
    {
        int y0 = (int)(_yMin * 1000f), y1 = (int)(_yMax * 1000f);
        if (_fRev == SkyTakeover.Revision && _fTrack == _selTrack && _fYMin == y0 && _fYMax == y1) return;
        _fRev = SkyTakeover.Revision;
        _fTrack = _selTrack;
        _fYMin = y0;
        _fYMax = y1;

        int n = _fCache.Length;
        if (IsColorTrack(_selTrack))
        {
            var ct = ColorTrack(_selTrack);
            float peak = 1f;
            for (int i = 0; i < n; i++)
            {
                ct.Evaluate((i + 0.5f) / n * 24f, out float r, out float g, out float b);
                peak = Math.Max(peak, Math.Max(r, Math.Max(g, b)));
            }
            float inv = 1f / peak;
            for (int i = 0; i < n; i++)
            {
                ct.Evaluate((i + 0.5f) / n * 24f, out float r, out float g, out float b);
                _fCache[i] = Rgb256(r * inv, g * inv, b * inv);
                _fVal[i] = Math.Clamp((r + g + b) / (3f * peak), 0f, 1f);
            }
        }
        else
        {
            var track = ScalarTrack(_selTrack);
            for (int i = 0; i < n; i++)
            {
                float v = track.Evaluate((i + 0.5f) / n * 24f);
                _fVal[i] = Math.Clamp((v - _yMin) / Math.Max(1e-4f, _yMax - _yMin), 0f, 1f);
                _fCache[i] = new Color((int)(_fVal[i] * 255), (int)(_fVal[i] * 255), (int)(_fVal[i] * 255));
            }
        }
    }

    // ------------------------------------------------------ preset management
    // Files live in ModConfigs/RadianceCascadesTML_SkyPresets (the same folder the mod
    // loads sky_user.json from at startup). The cycler lists every .json there plus a
    // "(built-in)" entry; New copies the current curves into the first free userN file so a
    // variant can be created without a text-input field (Terraria has no usable text box).
    private static string[] _presetFiles = Array.Empty<string>();
    private static int _presetSel = -1;
    private static long _presetRescan;

    private static void RescanPresets()
    {
        _presetRescan = Environment.TickCount64 + 2000;
        string dir = SkyPresetIO.Dir;
        try
        {
            if (!System.IO.Directory.Exists(dir)) { _presetFiles = Array.Empty<string>(); _presetSel = -1; return; }
            var list = new List<string>();
            foreach (string f in System.IO.Directory.GetFiles(dir, "*.json"))
            {
                string n = System.IO.Path.GetFileNameWithoutExtension(f);
                if (!string.Equals(n, "sky_settings", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(n, "biome_styles", StringComparison.OrdinalIgnoreCase))
                    list.Add(n);
            }
            list.Sort(StringComparer.OrdinalIgnoreCase);
            _presetFiles = list.ToArray();
        }
        catch { _presetFiles = Array.Empty<string>(); }
        // Point the cycler at the file the takeover actually loaded from. Matching by
        // `Preset.PresetName` was wrong for sky_user.json: its stored Name is the display name
        // inside the JSON ("Terraria Physical Golden Hour"), not the file stem, so the match
        // failed and Save fell through to DuplicatePreset, creating user1.json, user2.json, ...
        // on every click. PresetPath is the authoritative file identity; PresetName is only a
        // fallback for callers that have no path yet.
        _presetSel = -1;
        string path = SkyTakeover.PresetPath;
        if (!string.IsNullOrEmpty(path))
        {
            string stem = System.IO.Path.GetFileNameWithoutExtension(path);
            for (int i = 0; i < _presetFiles.Length; i++)
                if (string.Equals(_presetFiles[i], stem, StringComparison.OrdinalIgnoreCase))
                    _presetSel = i;
        }
        else if (!string.IsNullOrEmpty(SkyTakeover.Preset?.PresetName))
        {
            for (int i = 0; i < _presetFiles.Length; i++)
                if (string.Equals(_presetFiles[i], SkyTakeover.Preset.PresetName, StringComparison.OrdinalIgnoreCase))
                    _presetSel = i;
        }
    }

    private static void CyclePreset(int dir)
    {
        if (_presetFiles.Length == 0) { RescanPresets(); if (_presetFiles.Length == 0) return; }
        int n = _presetFiles.Length + 1;                   // + the built-in entry at -1
        int cur = _presetSel + 1;                          // 0 = built-in
        cur = ((cur + dir) % n + n) % n;
        _presetSel = cur - 1;
        ReloadCurrentPreset();
    }

    private static void ReloadCurrentPreset()
    {
        if (_presetSel < 0 || _presetSel >= _presetFiles.Length)
        {
            SkyTakeover.ResetToDefault();
        }
        else
        {
            string name = _presetFiles[_presetSel];
            var p = SkyAtmospherePreset.CreateDefaultPreset();
            if (SkyPresetIO.Load(p, SkyPresetIO.PathFor(name)))
                SkyTakeover.ReplacePreset(p, SkyPresetIO.PathFor(name));
        }
        _selKey = -1;
        ComputeYRange(_selTrack);
        SkyTakeover.Invalidate();
    }

    private static void SaveCurrentPreset()
    {
        if (_presetSel < 0) { DuplicatePreset(); return; }  // never silently overwrite the built-in
        string name = _presetFiles[_presetSel];
        SkyTakeover.Preset.PresetName = name;
        if (SkyPresetIO.Save(SkyTakeover.Preset, SkyPresetIO.PathFor(name)))
        {
            SkyTakeover.ReplacePreset(SkyTakeover.Preset, SkyPresetIO.PathFor(name));
            RescanPresets();
        }
    }

    private static void DuplicatePreset()
    {
        try
        {
            System.IO.Directory.CreateDirectory(SkyPresetIO.Dir);
            for (int n = 1; n < 100; n++)
            {
                string name = "user" + n;
                string path = SkyPresetIO.PathFor(name);
                if (System.IO.File.Exists(path)) continue;
                SkyTakeover.Preset.PresetName = name;
                if (!SkyPresetIO.Save(SkyTakeover.Preset, path))
                {
                    Gpu.Log.Warn("[sky] duplicate preset failed: could not write " + path);
                    return;
                }
                SkyTakeover.ReplacePreset(SkyTakeover.Preset, path);
                RescanPresets();
                return;
            }
        }
        catch (Exception e) { Gpu.Log.Warn("[sky] duplicate preset failed: " + e.Message); }
    }

    // ------------------------------------------------------------- HSV helpers
    private static Color Rgb256(float r, float g, float b)
        => new((int)(Math.Clamp(r, 0f, 1f) * 255), (int)(Math.Clamp(g, 0f, 1f) * 255),
               (int)(Math.Clamp(b, 0f, 1f) * 255));

    private static void RgbToHsv(float r, float g, float b, out float h, out float s, out float v)
    {
        float max = Math.Max(r, Math.Max(g, b));
        float min = Math.Min(r, Math.Min(g, b));
        float d = max - min;
        v = max;
        s = max <= 1e-6f ? 0f : d / max;
        if (d <= 1e-6f) { h = 0f; return; }
        if (max == r) h = (g - b) / d % 6f;
        else if (max == g) h = (b - r) / d + 2f;
        else h = (r - g) / d + 4f;
        h *= 60f;
        if (h < 0f) h += 360f;
    }

    private static void HsvToRgb(float h, float s, float v, out float r, out float g, out float b)
    {
        h = ((h % 360f) + 360f) % 360f;
        s = Math.Clamp(s, 0f, 1f);
        v = Math.Clamp(v, 0f, 1f);
        float c = v * s;
        float x = c * (1f - Math.Abs(h / 60f % 2f - 1f));
        float m = v - c;
        float rr = 0f, gg = 0f, bb = 0f;
        switch ((int)(h / 60f) % 6)
        {
            case 0: rr = c; gg = x; break;
            case 1: rr = x; gg = c; break;
            case 2: gg = c; bb = x; break;
            case 3: gg = x; bb = c; break;
            case 4: rr = x; bb = c; break;
            default: rr = c; bb = x; break;
        }
        r = rr + m; g = gg + m; b = bb + m;
    }

    private static void DrawCurve(SpriteBatch sb, Texture2D px, Rectangle c, Func<float, float> f, Color col)
    {
        int lastY = int.MinValue;
        for (int i = 0; i < c.Width; i++)
        {
            float h = i / (float)Math.Max(1, c.Width) * 24f;
            float v = f(h);
            int yy = (int)MathHelper.Clamp(MapY(v, c), c.Y, c.Bottom - 2);
            if (lastY != int.MinValue && Math.Abs(yy - lastY) < c.Height)
            {
                int y0 = Math.Min(yy, lastY), y1 = Math.Max(yy, lastY);
                sb.Draw(px, new Rectangle(c.X + i, y0, 1, Math.Max(1, y1 - y0 + 1)), col);
            }
            else
            {
                sb.Draw(px, new Rectangle(c.X + i, yy, 1, 1), col);
            }
            lastY = yy;
        }
    }

    private static void Btn(SpriteBatch sb, Texture2D px, Rectangle r, string label, Color fill, Vector2 m)
    {
        bool hov = UiKit.Hovered(r, m);
        UiKit.Box(sb, px, r, hov ? Color.Lerp(fill, Color.White, 0.18f) : fill, new Color(120, 148, 196));
        UiKit.Label(sb, label, r.X + 4, r.Y + 2, Color.White, 0.66f);
    }

    private static void Toggle(SpriteBatch sb, Texture2D px, Vector2 m, Rectangle r, string label,
        bool on, Action<bool> set)
    {
        bool hov = UiKit.Hovered(r, m);
        UiKit.Box(sb, px, r, hov ? new Color(42, 56, 84) : new Color(22, 28, 44), new Color(60, 78, 112));
        sb.Draw(px, new Rectangle(r.X + 4, r.Y + 4, 11, 11),
            on ? new Color(96, 200, 120) : new Color(60, 66, 82));
        string s = on ? label.Replace("[x]", "[+]") : label.Replace("[x]", "[ ]");
        UiKit.Label(sb, s, r.X + 19, r.Y + 1, on ? new Color(220, 240, 220) : new Color(160, 172, 194), 0.64f);
        if (UiKit.Hovered(r, m) && Click(r)) set(!on);
    }

    // ------------------------------------------------------------------- input
    private static bool _canClickControls;

    /// <summary>Edge-triggered left click on a rect (one per input frame), gated so an active
    /// window/canvas/slider drag cannot trigger unrelated buttons.</summary>
    private static bool Click(Rectangle r)
        => _canClickControls && UiInput.TryConsumeLeftClick(r);

    private static void HandleInput(Vector2 m, bool inside, bool canInteract)
    {
        var cvs = CanvasRect;
        bool left = UiInput.LeftDown;

        if (!canInteract)
        {
            if (!left) CancelInteraction();
            return;
        }

        if (!SkyTakeover.Ready)
        {
            if (!left) CancelInteraction();
            return;
        }

        int keyCount = KeyCount(_selTrack);

        // --- window drag (header title area, excluding right-side buttons in current tab) ---
        int dragW = _viewTab == 0 ? W - 422 : W - 34;
        Rectangle headerDrag = new((int)_windowDrag.Pos.X, (int)_windowDrag.Pos.Y, dragW, HeaderH);
        if (_drag == DragMode.None && !BiomeStyleEditor.IsDragging)
        {
            if (_windowDrag.Update(headerDrag, W, H))
                return;
        }
        else if (!left)
        {
            _windowDrag.Cancel();
        }

        // --- curve canvas: pick / drag / delete / insert (only on 24h Curves view) ---
        if (_viewTab == 0 && _drag == DragMode.None && UiKit.Hovered(cvs, m))
        {
            // wheel = zoom the value axis around the cursor
            int wheel = UiInput.ScrollDelta;
            if (wheel != 0)
            {
                UiInput.ConsumeScroll();
                float anchor = InvY(m.Y, cvs);
                float factor = wheel > 0 ? 0.86f : 1.16f;
                _yMin = anchor + (_yMin - anchor) * factor;
                _yMax = anchor + (_yMax - anchor) * factor;
                if (_yMax - _yMin < 1e-3f) { _yMin = anchor - 1e-3f; _yMax = anchor + 1e-3f; }
            }

            // tangent handle grab takes priority over key picking
            bool handleGrabbed = false;
            if (UiInput.LeftPressed && HandlePositions(cvs, out Vector2 hIn, out Vector2 hOut))
            {
                if (Vector2.Distance(m, hOut) <= 8f) { _drag = DragMode.Tangent; _dragChannel = 1; handleGrabbed = true; UiInput.ConsumeLeftClick(); }
                else if (Vector2.Distance(m, hIn) <= 8f) { _drag = DragMode.Tangent; _dragChannel = 0; handleGrabbed = true; UiInput.ConsumeLeftClick(); }
            }

            int hitKey = -1, hitCh = -1;
            float best = handleGrabbed ? -1f : 12f;
            for (int k = 0; k < keyCount; k++)
            {
                int kx = (int)MapX(KeyTime(_selTrack, k), cvs);
                int nch = IsColorTrack(_selTrack) ? 3 : 1;
                for (int ch = 0; ch < nch; ch++)
                {
                    if (IsColorTrack(_selTrack) && _channel != 3 && _channel != ch) continue;
                    int ky = (int)MapY(KeyValue(_selTrack, k, ch), cvs);
                    float d = Vector2.Distance(new Vector2(kx, ky), m);
                    if (d < best) { best = d; hitKey = k; hitCh = ch; }
                }
            }

            if (UiInput.RightPressed && hitKey >= 0)
            {
                UiInput.ConsumeRightClick();
                if (IsColorTrack(_selTrack))
                {
                    var c = ColorTrack(_selTrack);
                    if (c.Count > 2) { c.R.RemoveKeyAt(hitKey); c.G.RemoveKeyAt(hitKey); c.B.RemoveKeyAt(hitKey); }
                }
                else ScalarTrack(_selTrack).RemoveKeyAt(hitKey);
                _selKey = -1;
                SkyTakeover.Invalidate();
                SkyTakeover.SaveAllSoon();
            }
            else if (UiInput.LeftPressed)
            {
                UiInput.ConsumeLeftClick();
                if (hitKey >= 0)
                {
                    _selKey = hitKey;
                    _dragChannel = hitCh;
                    _drag = DragMode.Key;
                }
                else
                {
                    int tick = Environment.TickCount;
                    bool dbl = tick - _lastClickTick < 380 && Vector2.Distance(_lastClickPos, m) < 10f;
                    _lastClickTick = tick;
                    _lastClickPos = m;
                    if (dbl)
                    {
                        float h = InvX(m.X, cvs);
                        if (IsColorTrack(_selTrack))
                        {
                            var c = ColorTrack(_selTrack);
                            c.R.InsertKeyAt(h); c.G.InsertKeyAt(h); c.B.InsertKeyAt(h);
                        }
                        else ScalarTrack(_selTrack).InsertKeyAt(h);
                        _selKey = -1;
                        SkyTakeover.Invalidate();
                        SkyTakeover.SaveAllSoon();
                    }
                    else _selKey = -1;
                }
            }
        }

        // --- drag update ---
        if (_drag == DragMode.Key && left && _selKey >= 0 && _selKey < KeyCount(_selTrack))
        {
            float h = InvX(m.X, cvs);
            float v = InvY(m.Y, cvs);
            if (IsColorTrack(_selTrack))
            {
                var c = ColorTrack(_selTrack);
                // time moves all three channels together; the value only the picked channel.
                // MoveKey re-sorts and returns the key's NEW index, so pass the original index
                // to all three channels before updating _selKey.
                int oldIdx = _selKey;
                int newIdx = c.R.MoveKey(oldIdx, h, _dragChannel == 0 ? v : c.R.Keys[oldIdx].Value);
                c.G.MoveKey(oldIdx, h, _dragChannel == 1 ? v : c.G.Keys[oldIdx].Value);
                c.B.MoveKey(oldIdx, h, _dragChannel == 2 ? v : c.B.Keys[oldIdx].Value);
                _selKey = newIdx;
            }
            else
            {
                _selKey = ScalarTrack(_selTrack).MoveKey(_selKey, h, v);
            }
            SkyTakeover.Invalidate();
        }
        else if (_drag == DragMode.Tangent && left && _selKey >= 0 && _selKey < KeyCount(_selTrack))
        {
            // A handle drag is a manual tangent: the mode promotes to FreeSmooth (or stays
            // Broken if it already was), exactly like Unity's helper handles do.
            float kx = MapX(KeyTime(_selTrack, _selKey), cvs);
            float kv = KeyValue(_selTrack, _selKey, HandleChannel);
            float dtH = (m.X - kx) / Math.Max(1, cvs.Width) * 24f;
            float dv = InvY(m.Y, cvs) - kv;
            float tan = Math.Abs(dtH) > 1e-3f ? dv / dtH : 0f;
            SelTangents(out float inT, out float outT);
            if (_dragChannel == 1) outT = tan; else inT = tan;
            bool broken = SelMode() == TangentMode.Broken;
            SetSelTangent(inT, outT, broken);
            SkyTakeover.Invalidate();
        }
        if (UiInput.LeftReleased || !left)
        {
            if (_drag != DragMode.None)
            {
                _drag = DragMode.None;
                _slider = -1;
                SkyTakeover.SaveAllSoon();
            }
            else
            {
                _slider = -1;
            }
        }
    }
}
