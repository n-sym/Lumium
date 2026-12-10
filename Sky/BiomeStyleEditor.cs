using System;
using System.IO;
using System.Text;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using ReLogic.Graphics;
using Terraria;
using Terraria.GameContent;
using RadianceCascadesTML.Ui;

namespace RadianceCascadesTML.Sky;

/// <summary>
/// Material-Editor-style Biome &amp; Dynamic Fog customizer living inside the Sky module
/// (<see cref="SkySplineWindow"/>). Provides an expandable 14-card Biome/Event grid with
/// live activation badges, real-time humidity/aerosol/fog telemetry, colored RGB &amp; scalar
/// sliders with right-click per-property reset, atmosphere presets, and JSON persistence.
/// </summary>
public static class BiomeStyleEditor
{
    private static int _selectedId;
    private static bool _gridExpanded;
    private static int _draggingProp = -1;
    private static string _statusMsg = "";
    private static int _statusTimer;
    private static string _hoverTip = "";
    private static readonly float[] _liveWeights = new float[BiomeStyleRegistry.BiomeCount];

    public static bool IsDragging => _draggingProp >= 0;

    /// <summary>Abort any active slider drag (e.g. when switching tabs or closing the sky window).</summary>
    public static void CancelInteraction() => _draggingProp = -1;

    private delegate void PropSetter(ref BiomeStyleProfile p, float v);

    private readonly struct PropDef
    {
        public readonly string Name;
        public readonly float Min, Max, Step;
        public readonly Color BarColor;
        public readonly string Tip;
        public readonly int Col; // 0 = left climate/fog, 1 = right tint colors
        public readonly bool HasSwatch;
        public readonly Func<BiomeStyleProfile, float> Get;
        public readonly PropSetter Set;

        public PropDef(string name, float min, float max, float step, Color barCol, int col, string tip,
            Func<BiomeStyleProfile, float> get, PropSetter set, bool hasSwatch = false)
        {
            Name = name; Min = min; Max = max; Step = step; BarColor = barCol; Col = col; Tip = tip;
            Get = get; Set = set; HasSwatch = hasSwatch;
        }
    }

    /// <summary>Built once: the 18 definitions are immutable, and rebuilding the array (plus its
    /// 18 Loc.Tr lookups) on every draw frame was pure garbage.</summary>
    private static readonly PropDef[] _propDefs = BuildPropDefs();

    private static PropDef[] BuildPropDefs() => new[]
    {
        // Left Column (0..6): Climate, Fog & Solar
        new PropDef(Loc.Tr("UI.Biomes.Props.HumidityBias", "Humidity Bias"), -0.50f, 0.60f, 0.01f, new Color(70, 175, 225, 225), 0,
            Loc.Tr("UI.Biomes.Props.HumidityBiasTip", "Moisture contribution added to dynamic air humidity (Jungle +, Desert -)"),
            p => p.HumidityBias, (ref BiomeStyleProfile p, float v) => p.HumidityBias = v),
        new PropDef(Loc.Tr("UI.Biomes.Props.AerosolBias", "Aerosol Bias"), 0.00f, 1.50f, 0.01f, new Color(225, 165, 65, 225), 0,
            Loc.Tr("UI.Biomes.Props.AerosolBiasTip", "Airborne particulate/haze load added to Mie scattering"),
            p => p.AerosolBias, (ref BiomeStyleProfile p, float v) => p.AerosolBias = v),
        new PropDef(Loc.Tr("UI.Biomes.Props.FogSigmaMul", "Fog Density Mul"), 0.00f, 2.50f, 0.02f, new Color(95, 155, 220, 225), 0,
            Loc.Tr("UI.Biomes.Props.FogSigmaMulTip", "Multiplier on volumetric extinction sigma in this biome"),
            p => p.FogSigmaMul, (ref BiomeStyleProfile p, float v) => p.FogSigmaMul = v),
        new PropDef(Loc.Tr("UI.Biomes.Props.TyndallMul", "Tyndall Mul"), 0.00f, 2.50f, 0.02f, new Color(245, 200, 80, 225), 0,
            Loc.Tr("UI.Biomes.Props.TyndallMulTip", "Multiplier on directional God Rays and local volumetric light cones"),
            p => p.TyndallMul, (ref BiomeStyleProfile p, float v) => p.TyndallMul = v),
        new PropDef(Loc.Tr("UI.Biomes.Props.DepthMul", "Depth Mul"), 0.20f, 2.50f, 0.02f, new Color(75, 205, 170, 225), 0,
            Loc.Tr("UI.Biomes.Props.DepthMulTip", "Multiplier on 2.5D atmospheric air-column depth thickness"),
            p => p.DepthMul, (ref BiomeStyleProfile p, float v) => p.DepthMul = v),
        new PropDef(Loc.Tr("UI.Biomes.Props.SunMul", "Sun Transmit Mul"), 0.05f, 2.00f, 0.02f, new Color(240, 220, 155, 225), 0,
            Loc.Tr("UI.Biomes.Props.SunMulTip", "Direct sunlight/moonlight transmission factor through biome atmosphere"),
            p => p.SunMul, (ref BiomeStyleProfile p, float v) => p.SunMul = v),
        new PropDef(Loc.Tr("UI.Biomes.Props.CoronaMul", "Corona Mul"), 0.00f, 3.00f, 0.02f, new Color(235, 130, 70, 225), 0,
            Loc.Tr("UI.Biomes.Props.CoronaMulTip", "Solar aureole / forward scatter halo intensity multiplier"),
            p => p.CoronaMul, (ref BiomeStyleProfile p, float v) => p.CoronaMul = v),

        // Right Column (7..17): Fog & Sky Color Tints
        new PropDef(Loc.Tr("UI.Biomes.Props.FogTintWeight", "Fog Tint Mix"), 0.00f, 1.00f, 0.01f, new Color(115, 185, 230, 225), 1,
            Loc.Tr("UI.Biomes.Props.FogTintWeightTip", "Blend weight between neutral sky horizon scatter and biome Fog Tint"),
            p => p.FogTintWeight, (ref BiomeStyleProfile p, float v) => p.FogTintWeight = v),
        new PropDef(Loc.Tr("UI.Biomes.Props.FogTintR", "Fog Tint R"), 0.05f, 1.30f, 0.01f, new Color(220, 65, 65, 225), 1,
            Loc.Tr("UI.Biomes.Props.FogTintRTip", "Biome volumetric mist scattering albedo Red"),
            p => p.FogTint.X, (ref BiomeStyleProfile p, float v) => p.FogTint.X = v, hasSwatch: true),
        new PropDef(Loc.Tr("UI.Biomes.Props.FogTintG", "Fog Tint G"), 0.05f, 1.30f, 0.01f, new Color(65, 200, 90, 225), 1,
            Loc.Tr("UI.Biomes.Props.FogTintGTip", "Biome volumetric mist scattering albedo Green"),
            p => p.FogTint.Y, (ref BiomeStyleProfile p, float v) => p.FogTint.Y = v, hasSwatch: true),
        new PropDef(Loc.Tr("UI.Biomes.Props.FogTintB", "Fog Tint B"), 0.05f, 1.30f, 0.01f, new Color(70, 125, 235, 225), 1,
            Loc.Tr("UI.Biomes.Props.FogTintBTip", "Biome volumetric mist scattering albedo Blue"),
            p => p.FogTint.Z, (ref BiomeStyleProfile p, float v) => p.FogTint.Z = v, hasSwatch: true),

        new PropDef(Loc.Tr("UI.Biomes.Props.TintWeight", "Sky Tint Mix"), 0.00f, 1.00f, 0.01f, new Color(165, 135, 230, 225), 1,
            Loc.Tr("UI.Biomes.Props.TintWeightTip", "How strongly this biome's Horizon/Ambient tints shift the sky colors"),
            p => p.TintWeight, (ref BiomeStyleProfile p, float v) => p.TintWeight = v),
        new PropDef(Loc.Tr("UI.Biomes.Props.HorizonR", "Horizon Tint R"), 0.10f, 1.50f, 0.01f, new Color(220, 65, 65, 225), 1,
            Loc.Tr("UI.Biomes.Props.HorizonRTip", "Sky zenith & horizon color multiplier Red"),
            p => p.HorizonTint.X, (ref BiomeStyleProfile p, float v) => p.HorizonTint.X = v, hasSwatch: true),
        new PropDef(Loc.Tr("UI.Biomes.Props.HorizonG", "Horizon Tint G"), 0.10f, 1.50f, 0.01f, new Color(65, 200, 90, 225), 1,
            Loc.Tr("UI.Biomes.Props.HorizonGTip", "Sky zenith & horizon color multiplier Green"),
            p => p.HorizonTint.Y, (ref BiomeStyleProfile p, float v) => p.HorizonTint.Y = v, hasSwatch: true),
        new PropDef(Loc.Tr("UI.Biomes.Props.HorizonB", "Horizon Tint B"), 0.10f, 1.50f, 0.01f, new Color(70, 125, 235, 225), 1,
            Loc.Tr("UI.Biomes.Props.HorizonBTip", "Sky zenith & horizon color multiplier Blue"),
            p => p.HorizonTint.Z, (ref BiomeStyleProfile p, float v) => p.HorizonTint.Z = v, hasSwatch: true),

        new PropDef(Loc.Tr("UI.Biomes.Props.AmbientR", "Ambient Tint R"), 0.10f, 1.50f, 0.01f, new Color(220, 65, 65, 225), 1,
            Loc.Tr("UI.Biomes.Props.AmbientRTip", "Hemisphere ambient floor color multiplier Red"),
            p => p.AmbientTint.X, (ref BiomeStyleProfile p, float v) => p.AmbientTint.X = v, hasSwatch: true),
        new PropDef(Loc.Tr("UI.Biomes.Props.AmbientG", "Ambient Tint G"), 0.10f, 1.50f, 0.01f, new Color(65, 200, 90, 225), 1,
            Loc.Tr("UI.Biomes.Props.AmbientGTip", "Hemisphere ambient floor color multiplier Green"),
            p => p.AmbientTint.Y, (ref BiomeStyleProfile p, float v) => p.AmbientTint.Y = v, hasSwatch: true),
        new PropDef(Loc.Tr("UI.Biomes.Props.AmbientB", "Ambient Tint B"), 0.10f, 1.50f, 0.01f, new Color(70, 125, 235, 225), 1,
            Loc.Tr("UI.Biomes.Props.AmbientBTip", "Hemisphere ambient floor color multiplier Blue"),
            p => p.AmbientTint.Z, (ref BiomeStyleProfile p, float v) => p.AmbientTint.Z = v, hasSwatch: true),
    };

    public static void DrawAndHandle(
        SpriteBatch sb, DynamicSpriteFont font, Texture2D px,
        int bx, int by, int bw, int bh,
        bool interactable)
    {
        if (_statusTimer > 0) _statusTimer--;
        _hoverTip = "";

        Vector2 m = UiInput.Mouse;
        bool leftDown = UiInput.LeftDown;
        if (!leftDown || !interactable) _draggingProp = -1;
        bool canInteract = interactable && _draggingProp < 0;

        var env = SkyTakeover.Instance != null ? SkyTakeover.Env : SkyEnvironment.SampleStandalone();
        BiomeStyleRegistry.EvaluateBlended(env, out var blended, _liveWeights);
        var fogDyn = FogDynamics.LastState;
        // The weights were just filled above; picking the largest one here avoids a second
        // EvaluateBlended pass (plus a fresh float[] allocation) per frame.
        int dominantId = 0;
        float dominantW = _liveWeights.Length > 0 ? _liveWeights[0] : 0f;
        for (int i = 1; i < _liveWeights.Length; i++)
        {
            if (_liveWeights[i] > dominantW) { dominantW = _liveWeights[i]; dominantId = i; }
        }
        int count = BiomeStyleRegistry.BiomeCount;
        var profile = BiomeStyleRegistry.GetProfile(_selectedId);
        var defProfile = BiomeStyleRegistry.GetDefaultProfile(_selectedId);
        bool changed = false;

        // ---- 1. Selector Bar (Material Editor pattern): [<] [■ #ID Name | Grid ▼] [Live] [>] ----
        Rectangle prevBtn = new(bx, by, 32, 26);
        Rectangle selBox = new(bx + 36, by, bw - 208, 26);
        Rectangle liveBtn = new(selBox.Right + 4, by, 132, 26);
        Rectangle nextBtn = new(bx + bw - 32, by, 32, 26);

        bool prevHov = canInteract && UiKit.Hovered(prevBtn, m);
        bool nextHov = canInteract && UiKit.Hovered(nextBtn, m);
        bool selHov = canInteract && UiKit.Hovered(selBox, m);
        bool liveHov = canInteract && UiKit.Hovered(liveBtn, m);

        UiKit.Box(sb, px, prevBtn, prevHov ? UiPalette.ButtonHoverFill : UiPalette.ButtonFill, UiPalette.FocusBorder, 1);
        UiKit.Centered(sb, font, "<", prevBtn, Color.White, 0.76f);
        UiKit.Box(sb, px, nextBtn, nextHov ? UiPalette.ButtonHoverFill : UiPalette.ButtonFill, UiPalette.FocusBorder, 1);
        UiKit.Centered(sb, font, ">", nextBtn, Color.White, 0.76f);

        if (prevHov) { _hoverTip = Loc.Tr("UI.Biomes.PrevTip", "Previous biome (Click or Mouse Wheel)"); if (UiInput.TryConsumeLeftClick(prevBtn)) _selectedId = (_selectedId - 1 + count) % count; }
        if (nextHov) { _hoverTip = Loc.Tr("UI.Biomes.NextTip", "Next biome (Click or Mouse Wheel)"); if (UiInput.TryConsumeLeftClick(nextBtn)) _selectedId = (_selectedId + 1) % count; }

        if (selHov)
        {
            _hoverTip = Loc.Tr("UI.Biomes.GridExpandTip", "Click to expand/collapse Biome Grid ({0} entries)", count);
            if (UiInput.TryConsumeLeftClick(selBox) || UiInput.TryConsumeRightClick(selBox)) { _gridExpanded = !_gridExpanded; _draggingProp = -1; }
            int wheel = UiInput.ScrollDelta;
            if (wheel != 0)
            {
                UiInput.ConsumeScroll();
                _selectedId = (_selectedId + (wheel > 0 ? -1 : 1) + count) % count;
            }
        }

        UiKit.Box(sb, px, selBox,
            _gridExpanded ? new Color(38, 56, 94) : (selHov ? new Color(36, 48, 76) : new Color(22, 28, 44)),
            (_gridExpanded || selHov) ? new Color(145, 198, 255) : new Color(110, 145, 215), 1);

        // Two-tone swatch: left FogTint, right HorizonTint
        Rectangle swF = new(selBox.X + 6, selBox.Y + 5, 9, 16);
        Rectangle swH = new(swF.Right, selBox.Y + 5, 9, 16);
        UiKit.Box(sb, px, swF, UiKit.Rgb(profile.FogTint), Color.White * 0.6f, 1);
        UiKit.Box(sb, px, swH, UiKit.Rgb(profile.HorizonTint), Color.White * 0.6f, 1);

        string toggleHint = _gridExpanded
            ? Loc.Tr("UI.Materials.GridCloseHint", "Close ^")
            : Loc.Tr("UI.Materials.GridOpenHint", "Grid \u25bc");
        Vector2 hintSz = font.MeasureString(toggleHint) * 0.62f;
        Rectangle hintPill = new(selBox.Right - (int)hintSz.X - 18, selBox.Y + 4, (int)hintSz.X + 12, 18);
        UiKit.Box(sb, px, hintPill, _gridExpanded ? new Color(56, 92, 152) : new Color(32, 46, 74), new Color(120, 165, 235), 1);
        UiKit.Centered(sb, font, toggleHint, hintPill, Color.White, 0.60f);

        float wSel = _liveWeights[_selectedId];
        string activeTag = wSel > 0.01f ? $"  [{wSel * 100f:F0}% LIVE]" : "";
        string selTitle = UiKit.FitText(font, $"#{_selectedId:D2}  {BiomeStyleRegistry.GetName(_selectedId)}{activeTag}",
            hintPill.X - swH.Right - 14f, 0.72f);
        Utils.DrawBorderString(sb, selTitle, new Vector2(swH.Right + 8f, selBox.Y + 4f),
            wSel > 0.01f ? new Color(145, 245, 175) : new Color(255, 238, 140), 0.72f);

        // Follow Live Biome button
        bool onDom = _selectedId == dominantId;
        UiKit.Box(sb, px, liveBtn,
            onDom ? new Color(36, 92, 68) : (liveHov ? new Color(48, 72, 112) : new Color(26, 34, 54)),
            onDom ? new Color(110, 225, 165) : new Color(84, 118, 175), 1);
        UiKit.Centered(sb, font, Loc.Tr("UI.Biomes.FollowLive", "Live: {0}", BiomeStyleRegistry.GetName(dominantId)),
            liveBtn, onDom ? new Color(225, 255, 235) : new Color(200, 220, 245), 0.60f);
        if (liveHov)
        {
            _hoverTip = Loc.Tr("UI.Biomes.FollowLiveTip", "Jump directly to the strongest biome currently around the player");
            if (UiInput.TryConsumeLeftClick(liveBtn)) { _selectedId = dominantId; _gridExpanded = false; }
        }

        // ---- 2. Live Atmosphere Readout + Auto Fog + 3 Style Presets (by + 31) ----
        int bar2Y = by + 31;
        Rectangle telemetryRect = new(bx, bar2Y, 430, 25);
        Rectangle autoFogRect = new(telemetryRect.Right + 6, bar2Y, 112, 25);
        int presetW = (bw - 554) / 3;

        UiKit.Box(sb, px, telemetryRect, UiPalette.SunkenFill, UiPalette.RowBorder, 1);
        Rectangle liveFogSw = new(telemetryRect.X + 5, telemetryRect.Y + 4, 15, 17);
        UiKit.Box(sb, px, liveFogSw, UiKit.Rgb(fogDyn.FogAlbedo), Color.White * 0.75f, 1);

        string tele = Loc.Tr("UI.Biomes.LiveTelemetry",
            "Hum {0:F0}%  Aero {1:F2}  Sig {2:F2}  Str {3:F0}%  Tyn {4:F2}  Dep {5:F2}",
            fogDyn.Humidity * 100f, fogDyn.Aerosol, fogDyn.FogSigma,
            fogDyn.FogStrength * 100f, fogDyn.FogTyndall, fogDyn.FogDepth);
        Utils.DrawBorderString(sb, UiKit.FitText(font, tele, telemetryRect.Width - 28f, 0.58f),
            new Vector2(liveFogSw.Right + 6f, telemetryRect.Y + 5f),
            SkySettings.FogAuto ? new Color(175, 235, 205) : new Color(225, 200, 150), 0.58f);

        bool autoOn = SkySettings.FogAuto;
        bool autoHov = canInteract && UiKit.Hovered(autoFogRect, m);
        UiKit.Box(sb, px, autoFogRect,
            autoOn ? (autoHov ? new Color(46, 138, 92) : new Color(34, 108, 72))
                   : (autoHov ? new Color(92, 54, 62) : new Color(68, 38, 46)),
            autoOn ? new Color(115, 235, 165) : new Color(165, 105, 115), 1);
        UiKit.Centered(sb, font,
            autoOn ? Loc.Tr("UI.Biomes.AutoFogOn", "Auto Fog: ON") : Loc.Tr("UI.Biomes.AutoFogOff", "Auto Fog: OFF"),
            autoFogRect, Color.White, 0.60f);
        if (autoHov)
        {
            _hoverTip = Loc.Tr("UI.Biomes.AutoFogTip", "Automatically drives Volumetric Fog & Tyndall intensity from weather humidity, aerosol load, and biomes");
            if (UiInput.TryConsumeLeftClick(autoFogRect)) QualityPanel.SetFogAuto(!autoOn);
        }

        string[] presetLabels =
        {
            Loc.Tr("UI.Biomes.PresetNatural", "Natural+"),
            Loc.Tr("UI.Biomes.PresetMist", "Cinematic Mist"),
            Loc.Tr("UI.Biomes.PresetClear", "Crisp Clear"),
        };
        for (int p = 0; p < 3; p++)
        {
            Rectangle pr = new(autoFogRect.Right + 6 + p * (presetW + 4), bar2Y, presetW, 25);
            bool ph = canInteract && UiKit.Hovered(pr, m);
            UiKit.Box(sb, px, pr, ph ? UiPalette.ButtonHoverFill : UiPalette.ButtonFill, new Color(76, 102, 152), 1);
            UiKit.Centered(sb, font, presetLabels[p], pr, Color.White, 0.58f);
            if (ph)
            {
                _hoverTip = Loc.Tr("UI.Biomes.PresetTip", "Apply atmosphere style preset '{0}' across all biomes", presetLabels[p]);
                if (UiInput.TryConsumeLeftClick(pr))
                {
                    BiomeStyleRegistry.ApplyAtmospherePreset(p);
                    profile = BiomeStyleRegistry.GetProfile(_selectedId);
                    _statusMsg = Loc.Tr("UI.Biomes.StatusPreset", "Applied preset: {0}", presetLabels[p]);
                    _statusTimer = 180;
                }
            }
        }

        // ---- 3. Main Body (Grid Picker or 2-Col Property Sliders) ----
        int bodyY = by + 62;
        int bodyH = bh - 102;
        if (_gridExpanded)
        {
            _draggingProp = -1;
            Rectangle gridPanel = new(bx, bodyY, bw, bodyH);
            UiKit.Box(sb, px, gridPanel, new Color(12, 16, 26, 245), UiPalette.FrameBorder, 1);

            const int cols = 4, rows = 4, pad = 10, gap = 8;
            int cellW = (gridPanel.Width - pad * 2 - gap * (cols - 1)) / cols;
            int cellH = (gridPanel.Height - pad * 2 - gap * (rows - 1)) / rows;

            for (int id = 0; id < count; id++)
            {
                int col = id % cols, row = id / cols;
                Rectangle cell = new(gridPanel.X + pad + col * (cellW + gap), gridPanel.Y + pad + row * (cellH + gap), cellW, cellH);
                bool sel = id == _selectedId;
                bool hov = canInteract && UiKit.Hovered(cell, m);
                float lw = _liveWeights[id];
                var bp = BiomeStyleRegistry.GetProfile(id);

                Color fill = sel ? new Color(46, 76, 128, 245) : hov ? new Color(36, 52, 86, 240) : new Color(22, 27, 42, 230);
                Color border = sel ? new Color(255, 224, 115) : lw > 0.05f ? new Color(95, 215, 145) : hov ? new Color(135, 195, 255) : new Color(48, 62, 92);
                UiKit.Box(sb, px, cell, fill, border, sel ? 2 : 1);

                // Two-tone vertical biome swatch strip
                int halfH = (cell.Height - 10) / 2;
                UiKit.Box(sb, px, new Rectangle(cell.X + 5, cell.Y + 5, 7, halfH), UiKit.Rgb(bp.FogTint), Color.White * 0.4f, 1);
                UiKit.Box(sb, px, new Rectangle(cell.X + 5, cell.Y + 5 + halfH, 7, halfH), UiKit.Rgb(bp.HorizonTint), Color.White * 0.4f, 1);

                string badge = lw > 0.01f ? $"LIVE {lw * 100f:F0}%" : BiomeStyleRegistry.GetBadge(id);
                Color badgeCol = lw > 0.01f ? new Color(115, 245, 165) : new Color(135, 170, 215);
                Utils.DrawBorderString(sb, $"#{id:D2}", new Vector2(cell.X + 16f, cell.Y + 4f), new Color(145, 170, 210), 0.52f);
                Vector2 bSz = font.MeasureString(badge) * 0.50f;
                Utils.DrawBorderString(sb, badge, new Vector2(cell.Right - bSz.X - 6f, cell.Y + 4f), badgeCol, 0.50f);

                Utils.DrawBorderString(sb, UiKit.FitText(font, BiomeStyleRegistry.GetName(id), cell.Width - 22f, 0.66f),
                    new Vector2(cell.X + 16f, cell.Y + 19f), sel ? Color.White : new Color(225, 234, 248), 0.66f);

                string sub = $"Hum {bp.HumidityBias:+0.00;-0.00}  Aero {bp.AerosolBias:0.00}  Tyn {bp.TyndallMul:0.00}x";
                Utils.DrawBorderString(sb, UiKit.FitText(font, sub, cell.Width - 22f, 0.52f),
                    new Vector2(cell.X + 16f, cell.Y + 38f), new Color(150, 172, 204), 0.52f);

                if (hov)
                {
                    _hoverTip = Loc.Tr("UI.Biomes.GridCardTip", "#{0:D2} {1} | L-Click: Select & Close | R-Click: Pin Grid", id, BiomeStyleRegistry.GetName(id));
                    if (UiInput.TryConsumeLeftClick(cell)) { _selectedId = id; _gridExpanded = false; }
                    else if (UiInput.TryConsumeRightClick(cell)) { _selectedId = id; }
                }
            }
        }
        else
        {
            var props = _propDefs;
            int colW = (bw - 12) / 2;
            int leftIdx = 0, rightIdx = 0;

            for (int i = 0; i < props.Length; i++)
            {
                var pd = props[i];
                bool isLeft = pd.Col == 0;
                int rowIdx = isLeft ? leftIdx++ : rightIdx++;
                int rowH = isLeft ? 28 : 24;
                int stepY = isLeft ? 34 : 28;
                int rx = bx + (isLeft ? 0 : colW + 12);
                int ry = bodyY + rowIdx * stepY;

                Rectangle rowRect = new(rx, ry, colW, rowH);
                int swatchOffset = pd.HasSwatch ? 26 : 0;
                int ctrlW = isLeft ? 168 : 154;
                Rectangle ctrlRect = new(rowRect.Right - ctrlW - swatchOffset - 4, rowRect.Y + 2, ctrlW, rowRect.Height - 4);
                bool draggingThis = _draggingProp == i;
                bool hov = draggingThis || (canInteract && UiKit.Hovered(rowRect, m));

                float val = pd.Get(profile);
                float defVal = pd.Get(defProfile);

                UiKit.Box(sb, px, rowRect,
                    hov ? new Color(34, 44, 70, 235) : new Color(20, 24, 38, 210),
                    hov ? new Color(90, 126, 190) : new Color(40, 52, 78), 1);

                Utils.DrawBorderString(sb, UiKit.FitText(font, pd.Name, ctrlRect.X - rowRect.X - 10f, 0.64f),
                    new Vector2(rowRect.X + 7f, rowRect.Y + (isLeft ? 5f : 3f)),
                    hov ? Color.White : new Color(212, 222, 238), 0.64f);

                UiSlider.DrawInset(sb, px, ctrlRect, UiSlider.Norm(val, pd.Min, pd.Max),
                    new Color(12, 16, 26), UiPalette.TrackBorder, pd.BarColor, new Color(225, 245, 255), 5);
                string valStr = (pd.Min < 0f && Math.Abs(val) > 0.005f)
                    ? val.ToString("+0.00;-0.00;0.00")
                    : val.ToString("0.00");
                UiKit.Centered(sb, font, valStr, ctrlRect, Color.White, 0.64f);

                if (hov)
                {
                    _hoverTip = $"{pd.Name}: {pd.Tip}  [{Loc.Tr("UI.ResetSuffix", "Reset to")}: {defVal:0.00}]";
                    if (canInteract && UiInput.TryConsumeRightClick(rowRect))
                    {
                        pd.Set(ref profile, defVal);
                        changed = true;
                    }
                    else if (canInteract && UiInput.TryConsumeLeftClick(rowRect))
                    {
                        _draggingProp = i;
                        canInteract = false;
                    }
                }

                if (_draggingProp == i && leftDown)
                {
                    float t = UiSlider.NormFromMouse(m, ctrlRect);
                    float stepped = UiSlider.Quantize(pd.Min + t * (pd.Max - pd.Min), pd.Min, pd.Max, pd.Step);
                    pd.Set(ref profile, stepped);
                    changed = true;
                }
            }

            // Three Color Swatch Boxes beside Right Column RGB groups (matching Material Editor!)
            int rightX = bx + colW + 12;
            DrawRgbSwatch(sb, px, new Rectangle(rightX + colW - 24, bodyY + 1 * 28 + 2, 20, 3 * 28 - 8), profile.FogTint);
            DrawRgbSwatch(sb, px, new Rectangle(rightX + colW - 24, bodyY + 5 * 28 + 2, 20, 3 * 28 - 8), profile.HorizonTint);
            DrawRgbSwatch(sb, px, new Rectangle(rightX + colW - 24, bodyY + 8 * 28 + 2, 20, 3 * 28 - 8), profile.AmbientTint);

            // Bottom Left Blended Style Swatch Box (aligns bottom edge with Right Column)
            int blendY = bodyY + 7 * 34 + 2;
            Rectangle blendBox = new(bx, blendY, colW, bodyY + 11 * 28 - blendY - 4);
            UiKit.Box(sb, px, blendBox, new Color(13, 17, 27, 230), UiPalette.SectionBorder, 1);
            Utils.DrawBorderString(sb, Loc.Tr("UI.Biomes.BlendedPreview", "Live Blended Style:"),
                new Vector2(blendBox.X + 8f, blendBox.Y + 6f), new Color(195, 212, 238), 0.58f);
            Rectangle swB1 = new(blendBox.X + 8, blendBox.Y + 28, 36, 18);
            Rectangle swB2 = new(swB1.Right + 6, blendBox.Y + 28, 36, 18);
            Rectangle swB3 = new(swB2.Right + 6, blendBox.Y + 28, 36, 18);
            DrawRgbSwatch(sb, px, swB1, fogDyn.FogAlbedo);
            DrawRgbSwatch(sb, px, swB2, blended.HorizonTint);
            DrawRgbSwatch(sb, px, swB3, blended.AmbientTint);
            string swDesc = $"Sun {blended.SunMul:F2}x  Cor {blended.CoronaMul:F2}x  Knee {fogDyn.FogKnee:F3}";
            Utils.DrawBorderString(sb, UiKit.FitText(font, swDesc, blendBox.Right - swB3.Right - 14f, 0.56f),
                new Vector2(swB3.Right + 8f, blendBox.Y + 30f), new Color(170, 200, 230), 0.56f);

            // Full-width Weather & Active Biome Telemetry Strip below both columns
            int infoY = bodyY + 11 * 28 + 6;
            Rectangle wxBox = new(bx, infoY, bw, Math.Max(48, bodyY + bodyH - infoY));
            UiKit.Box(sb, px, wxBox, new Color(13, 17, 27, 230), UiPalette.SectionBorder, 1);

            var sbActive = new StringBuilder();
            for (int k = 0; k < count; k++)
            {
                if (_liveWeights[k] > 0.02f)
                {
                    if (sbActive.Length > 0) sbActive.Append(" + ");
                    sbActive.Append($"{BiomeStyleRegistry.GetName(k)} {_liveWeights[k] * 100f:F0}%");
                }
            }
            string activeLine = Loc.Tr("UI.Biomes.ActiveMix", "Active Mix: {0}", sbActive.Length > 0 ? sbActive.ToString() : "Forest");
            string wxLine1 = Loc.Tr("UI.Biomes.WeatherLine",
                "Rain {0:F0}%  PostRain {1:F0}%  Cloud {2:F0}%  Sand {3:F0}%",
                env.RainIntensity * 100f, fogDyn.PostRainMoisture * 100f, env.CloudAlpha * 100f, env.SandstormSeverity * 100f);
            string wxLine2 = Loc.Tr("UI.Biomes.AtmoLine",
                "Atmo {0:F2}  Wind {1:+0.00;-0.00}  CaveFade {2:F0}%  Clock {3:F2}h",
                env.SpaceAtmo, env.WindSpeed, env.UndergroundFade * 100f, env.TimeHours24);

            Utils.DrawBorderString(sb, UiKit.FitText(font, activeLine, wxBox.Width - 16f, 0.60f),
                new Vector2(wxBox.X + 8f, wxBox.Y + 6f), new Color(145, 240, 180), 0.60f);
            Utils.DrawBorderString(sb, UiKit.FitText(font, wxLine1, wxBox.Width * 0.5f - 12f, 0.56f),
                new Vector2(wxBox.X + 8f, wxBox.Y + 29f), new Color(175, 205, 238), 0.56f);
            Utils.DrawBorderString(sb, UiKit.FitText(font, wxLine2, wxBox.Width * 0.5f - 12f, 0.56f),
                new Vector2(wxBox.X + wxBox.Width / 2 + 4f, wxBox.Y + 29f), new Color(155, 180, 210), 0.56f);
        }

        // ---- 4. Bottom Action Bar: Save JSON | Reload | Reset Biome | Reset All ----
        int btnY = by + bh - 34;
        int actW = (bw - 12) / 4;
        string[] actLabels =
        {
            Loc.Tr("UI.Materials.BtnSave", "Save JSON"),
            Loc.Tr("UI.Materials.BtnReload", "Reload"),
            Loc.Tr("UI.Biomes.BtnResetOne", "Reset Biome"),
            Loc.Tr("UI.Materials.BtnResetAll", "Reset All"),
        };
        string[] actTips =
        {
            $"{Loc.Tr("UI.Materials.BtnSave", "Save JSON")} ({Path.GetFileName(BiomeStyleRegistry.ConfigPath)})",
            $"{Loc.Tr("UI.Materials.BtnReload", "Reload")} ({Path.GetFileName(BiomeStyleRegistry.ConfigPath)})",
            $"{Loc.Tr("UI.Biomes.BtnResetOne", "Reset Biome")} ({BiomeStyleRegistry.GetName(_selectedId)})",
            $"{Loc.Tr("UI.Materials.BtnResetAll", "Reset All")} ({count})",
        };
        for (int b = 0; b < 4; b++)
        {
            Rectangle ar = new(bx + b * (actW + 4), btnY, actW, 26);
            bool ah = canInteract && UiKit.Hovered(ar, m);
            UiKit.Box(sb, px, ar, ah ? UiPalette.ButtonHoverFill : UiPalette.ButtonFill, new Color(66, 86, 128), 1);
            UiKit.Centered(sb, font, actLabels[b], ar, ah ? Color.White : new Color(205, 220, 245), 0.66f);
            if (ah)
            {
                _hoverTip = actTips[b];
                if (UiInput.TryConsumeLeftClick(ar))
                {
                    switch (b)
                    {
                        case 0:
                            if (BiomeStyleRegistry.SaveConfig())
                            {
                                _statusMsg = Loc.Tr("UI.Biomes.StatusSaved", "Saved to biome_styles.json!");
                                _statusTimer = 180;
                            }
                            break;
                        case 1:
                            if (BiomeStyleRegistry.LoadConfig())
                            {
                                _statusMsg = Loc.Tr("UI.Biomes.StatusReloaded", "Reloaded from biome_styles.json!");
                                _statusTimer = 180;
                            }
                            break;
                        case 2:
                            BiomeStyleRegistry.ResetProfile(_selectedId);
                            _statusMsg = Loc.Tr("UI.Biomes.StatusResetOne", "Reset {0} to default!", BiomeStyleRegistry.GetName(_selectedId));
                            _statusTimer = 180;
                            break;
                        case 3:
                            BiomeStyleRegistry.ResetAll();
                            _statusMsg = Loc.Tr("UI.Biomes.StatusResetAll", "Reset all biome styles to defaults!");
                            _statusTimer = 180;
                            break;
                    }
                }
            }
        }

        // Footer hint / status line
        string foot = _statusTimer > 0 && !string.IsNullOrEmpty(_statusMsg)
            ? _statusMsg
            : !string.IsNullOrEmpty(_hoverTip)
                ? _hoverTip
                : Loc.Tr("UI.Biomes.FooterHint", "L-Click/Drag sliders  |  R-Click any slider to reset  |  Saved to biome_styles.json");
        Color footCol = _statusTimer > 0 ? new Color(130, 235, 165) : new Color(155, 175, 210);
        Utils.DrawBorderString(sb, UiKit.FitText(font, foot, bw, 0.58f), new Vector2(bx, btnY + 29f), footCol, 0.58f);

        if (changed) BiomeStyleRegistry.SetProfile(_selectedId, profile);
        if (!leftDown) _draggingProp = -1;
    }

    private static void DrawRgbSwatch(SpriteBatch sb, Texture2D px, Rectangle r, in Vector3 v)
        => UiKit.Box(sb, px, r, UiKit.Rgb(v), Color.White * 0.85f, 1);
}
