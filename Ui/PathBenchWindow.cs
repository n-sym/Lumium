using System;
using System.Globalization;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using ReLogic.Graphics;
using Terraria;
using Terraria.GameContent;

namespace RadianceCascadesTML.Ui;

/// <summary>
/// Compact floating UI for deterministic fixed-path recording, replay, and Vanilla vs Incremental A/B benchmarking.
///
/// Opened from QualityPanel Tab 3's [Bench] button. While recording or replaying, collapses into an
/// unobtrusive floating status pill at the top of the screen so gameplay and GPU timings are not
/// obstructed or biased by a large window.
/// </summary>
internal static class PathBenchWindow
{
    private static bool _visible;
    public static bool Visible
    {
        get => _visible;
        set
        {
            _visible = value;
            if (value) PathBench.RefreshSlots();
            else _windowDrag.Cancel();
        }
    }

    public static bool IsDragging => _windowDrag.Dragging || _pillDrag.Dragging;

    private static UiWindowDrag _windowDrag;
    private static UiWindowDrag _pillDrag;
    private static string _hoverTip = "";

    // Full window dimensions
    private const int W = 388;
    private const int H = 318;
    private const int HeaderH = 28;

    // Compact active pill dimensions
    private const int PillW = 360;
    private const int PillH = 30;

    private static string Tr(string key, string fallback) => Loc.Tr(key, fallback);
    private static string Tr(string key, string fallback, params object[] args) => Loc.Tr(key, fallback, args);

    // ---- Shared geometry helpers (single source of truth for input + draw) ----

    private static Rectangle WindowRect(int x, int y) => new(x, y, W, H);
    private static Rectangle CloseRect(int x, int y) => new(x + W - 26, y + 4, 22, 20);
    private static Rectangle HeaderDragRect(int x, int y) => new(x, y, W - 28, HeaderH);

    private static Rectangle SlotPrevRect(int x, int y) => new(x + 10, y + 34, 26, 26);
    private static Rectangle SlotDelRect(int x, int y) => new(x + W - 10 - 44, y + 34, 44, 26);
    private static Rectangle SlotNextRect(int x, int y) => new(SlotDelRect(x, y).X - 4 - 26, y + 34, 26, 26);
    private static Rectangle SlotLabelRect(int x, int y)
    {
        int left = SlotPrevRect(x, y).Right + 4;
        int right = SlotNextRect(x, y).X - 4;
        return new Rectangle(left, y + 34, Math.Max(40, right - left), 26);
    }

    private static Rectangle ActionBtnRect(int x, int y, int idx)
    {
        int totalW = W - 20;
        int gap = 6;
        int btnW = (totalW - gap * 2) / 3;
        int bx = x + 10 + idx * (btnW + gap);
        int bw = (idx == 2) ? (x + W - 10 - bx) : btnW;
        return new Rectangle(bx, y + 66, bw, 28);
    }

    private static Rectangle OptLockRect(int x, int y)
    {
        int halfW = (W - 20 - 6) / 2;
        return new Rectangle(x + 10, y + 100, halfW, 22);
    }

    private static Rectangle OptHideUiRect(int x, int y)
    {
        var left = OptLockRect(x, y);
        return new Rectangle(left.Right + 6, y + 100, x + W - 10 - (left.Right + 6), 22);
    }

    private static Rectangle ResultCardRect(int x, int y) => new(x + 10, y + 128, W - 20, 152);
    private static Rectangle FooterBarRect(int x, int y) => new(x + 10, y + H - 30, W - 20, 22);

    // Active status pill rects
    private static Rectangle PillRect(int x, int y) => new(x, y, PillW, PillH);
    private static Rectangle PillCancelRect(int x, int y) => new(x + PillW - 26, y + 4, 22, 22);
    private static Rectangle PillStopRect(int x, int y, bool hasCancel)
    {
        int right = hasCancel ? PillCancelRect(x, y).X - 4 : x + PillW - 6;
        int w = hasCancel ? 76 : 64;
        return new Rectangle(right - w, y + 4, w, 22);
    }
    private static Rectangle PillDragRect(int x, int y, bool hasCancel)
        => new(x, y, Math.Max(40, PillStopRect(x, y, hasCancel).X - x - 4), PillH);

    /// <summary>True when cursor is over this window/pill (or dragging it) so QualityPanel yields input.</summary>
    public static bool BlocksMouse(Vector2 mouse)
    {
        if (PathBench.IsActive)
        {
            if (_pillDrag.Dragging) return true;
            if (!_pillDrag.Placed) return false;
            return UiKit.Hovered(PillRect((int)_pillDrag.Pos.X, (int)_pillDrag.Pos.Y), mouse);
        }
        if (!_visible) return false;
        if (_windowDrag.Dragging) return true;
        if (!_windowDrag.Placed) return false;
        return UiKit.Hovered(WindowRect((int)_windowDrag.Pos.X, (int)_windowDrag.Pos.Y), mouse);
    }

    public static void Unload()
    {
        _visible = false;
        _windowDrag.Cancel();
        _pillDrag.Cancel();
    }

    public static void DrawInBatch(SpriteBatch sb)
    {
        if (Main.gameMenu || PathBench.HeadlessEnabled) return;
        if (PathBench.IsActive)
        {
            UpdateAndDrawPill(sb);
            return;
        }
        if (!_visible) return;
        UpdateAndDrawWindow(sb);
    }

    // ---- Compact Active Pill (Recording / Warmup / Playing) ----

    private static void UpdateAndDrawPill(SpriteBatch sb)
    {
        int viewW = UiViewport.Width;
        _pillDrag.EnsurePlaced(new Vector2(Math.Max(16, (viewW - PillW) * 0.5f), 14), PillW, PillH);
        int px = (int)_pillDrag.Pos.X;
        int py = (int)_pillDrag.Pos.Y;

        bool isRec = PathBench.IsRecording;
        Rectangle pill = PillRect(px, py);
        Rectangle stopBtn = PillStopRect(px, py, hasCancel: isRec);
        Rectangle cancelBtn = PillCancelRect(px, py);
        Rectangle dragRect = PillDragRect(px, py, hasCancel: isRec);

        Vector2 mouse = UiInput.Mouse;
        bool inside = UiKit.Hovered(pill, mouse);
        if (inside || _pillDrag.Dragging)
            UiInput.BlockGameMouse();

        if (!_pillDrag.Dragging)
        {
            if (UiInput.TryConsumeLeftClick(stopBtn))
            {
                if (isRec) PathBench.StopRecordingAndSave();
                else PathBench.Stop(cancelled: true);
                return;
            }
            if (isRec && UiInput.TryConsumeLeftClick(cancelBtn))
            {
                PathBench.Stop(cancelled: true);
                return;
            }
        }
        _pillDrag.Update(dragRect, PillW, PillH);
        px = (int)_pillDrag.Pos.X;
        py = (int)_pillDrag.Pos.Y;
        pill = PillRect(px, py);
        stopBtn = PillStopRect(px, py, hasCancel: isRec);
        cancelBtn = PillCancelRect(px, py);

        var font = FontAssets.MouseText.Value;
        var pxTex = TextureAssets.MagicPixel.Value;
        if (font == null || pxTex == null) return;

        Color border = isRec ? new Color(225, 85, 85) : new Color(90, 195, 255);
        UiKit.Box(sb, pxTex, pill, new Color(14, 18, 28, 236), border, 1);

        // Progress bar background during playback
        if (!isRec)
        {
            float frac = PathBench.State == PathBench.BenchState.Warmup
                ? (float)PathBench.WarmupTick / Math.Max(1, PathBench.WarmupTotal)
                : (float)PathBench.PlayTick / Math.Max(1, PathBench.TotalPlayTicks);
            frac = Math.Clamp(frac, 0f, 1f);
            int barW = Math.Max(0, (int)((stopBtn.X - pill.X - 8) * frac));
            if (barW > 0)
            {
                Color barCol = PathBench.State == PathBench.BenchState.Warmup
                    ? new Color(185, 145, 50, 70)
                    : new Color(45, 135, 200, 75);
                sb.Draw(pxTex, new Rectangle(pill.X + 2, pill.Y + 2, barW, pill.Height - 4), barCol);
            }
        }

        // Status text
        string statusText;
        Color statusCol;
        if (isRec)
        {
            bool blink = (Main.GameUpdateCount / 20) % 2 == 0;
            string dot = blink ? "●" : "○";
            statusText = Tr("UI.Bench.PillRec", "{0} REC {1}  {2:F1}s ({3}t)",
                dot, PathBench.CurrentSlot.Name, PathBench.RecordedTicks / 60f, PathBench.RecordedTicks);
            statusCol = new Color(255, 130, 130);
        }
        else if (PathBench.State == PathBench.BenchState.Warmup)
        {
            string modeName = PathBench.ShortModeName(PathBench.CurrentPassMode);
            statusText = Tr("UI.Bench.PillWarmup", "Warmup [{0}/{1} {2}] {3:F1}s",
                PathBench.PassIndex, PathBench.PassTotal, modeName,
                (PathBench.WarmupTotal - PathBench.WarmupTick) / 60f);
            statusCol = new Color(255, 225, 125);
        }
        else
        {
            string modeName = PathBench.ShortModeName(PathBench.CurrentPassMode);
            int pct = (int)(100f * PathBench.PlayTick / Math.Max(1, PathBench.TotalPlayTicks));
            statusText = Tr("UI.Bench.PillPlay", "▶ [{0}/{1} {2}] {3}% ({4:F1}/{5:F1}s)",
                PathBench.PassIndex, PathBench.PassTotal, modeName, pct,
                PathBench.PlayTick / 60f, PathBench.TotalPlayTicks / 60f);
            statusCol = new Color(145, 235, 255);
        }

        float textMaxW = stopBtn.X - (pill.X + 8) - 6f;
        Utils.DrawBorderString(sb, UiKit.FitText(font, statusText, textMaxW, 0.66f),
            new Vector2(pill.X + 8, pill.Y + 6), statusCol, 0.66f);

        // Stop (or Save) button
        bool stopHover = UiKit.Hovered(stopBtn, mouse);
        Color stopFill = isRec
            ? (stopHover ? new Color(56, 156, 98) : new Color(36, 118, 72))
            : (stopHover ? new Color(155, 64, 64) : new Color(108, 44, 48));
        Color stopBorder = isRec ? new Color(120, 235, 165) : new Color(235, 125, 125);
        UiKit.Box(sb, pxTex, stopBtn, stopFill, stopBorder, 1);
        UiKit.Centered(sb, font,
            isRec ? Tr("UI.Bench.BtnSave", "Save") : Tr("UI.Bench.BtnStop", "Stop"),
            stopBtn, Color.White, 0.62f);

        // Discard button while recording
        if (isRec)
        {
            bool cHover = UiKit.Hovered(cancelBtn, mouse);
            UiKit.Box(sb, pxTex, cancelBtn,
                cHover ? new Color(150, 52, 52) : new Color(74, 34, 40),
                cHover ? new Color(255, 150, 150) : new Color(150, 82, 88), 1);
            UiKit.Centered(sb, font, "X", cancelBtn, Color.White, 0.62f);
        }
    }

    // ---- Full Floating Benchmark Window ----

    private static void UpdateAndDrawWindow(SpriteBatch sb)
    {
        int viewW = UiViewport.Width;
        _windowDrag.EnsurePlaced(new Vector2(Math.Max(16, viewW - W - 470), 84), W, H);
        int x = (int)_windowDrag.Pos.X;
        int y = (int)_windowDrag.Pos.Y;

        Vector2 mouse = UiInput.Mouse;
        Rectangle win = WindowRect(x, y);
        bool inside = UiKit.Hovered(win, mouse);
        if (inside || _windowDrag.Dragging)
            UiInput.BlockGameMouse();

        _hoverTip = "";

        Rectangle closeBtn = CloseRect(x, y);
        Rectangle headerDrag = HeaderDragRect(x, y);
        Rectangle prevBtn = SlotPrevRect(x, y);
        Rectangle nextBtn = SlotNextRect(x, y);
        Rectangle delBtn = SlotDelRect(x, y);
        Rectangle slotBox = SlotLabelRect(x, y);
        Rectangle recBtn = ActionBtnRect(x, y, 0);
        Rectangle playBtn = ActionBtnRect(x, y, 1);
        Rectangle abBtn = ActionBtnRect(x, y, 2);
        Rectangle optLock = OptLockRect(x, y);
        Rectangle optHide = OptHideUiRect(x, y);

        var slot = PathBench.CurrentSlot;
        bool hasPath = slot.Exists && slot.TickCount >= 15;

        // Input pass
        if (!_windowDrag.Dragging)
        {
            if (UiKit.Hovered(closeBtn, mouse))
            {
                _hoverTip = Tr("UI.CloseTooltip", "Close");
                if (UiInput.TryConsumeLeftClick(closeBtn))
                {
                    Visible = false;
                    return;
                }
            }

            if (UiKit.Hovered(prevBtn, mouse))
            {
                _hoverTip = Tr("UI.Bench.SlotPrevTip", "Previous path slot");
                if (UiInput.TryConsumeLeftClick(prevBtn)) PathBench.SelectSlotDelta(-1);
            }
            else if (UiKit.Hovered(nextBtn, mouse))
            {
                _hoverTip = Tr("UI.Bench.SlotNextTip", "Next path slot");
                if (UiInput.TryConsumeLeftClick(nextBtn)) PathBench.SelectSlotDelta(1);
            }
            else if (UiKit.Hovered(delBtn, mouse))
            {
                _hoverTip = hasPath
                    ? Tr("UI.Bench.DeleteTip", "Delete recorded CSV in this slot")
                    : Tr("UI.Bench.EmptySlotTip", "Slot is empty");
                if (hasPath && UiInput.TryConsumeLeftClick(delBtn)) PathBench.DeleteSelectedSlot();
            }
            else if (UiKit.Hovered(recBtn, mouse))
            {
                _hoverTip = Tr("UI.Bench.RecTip", "Start recording player + camera path at 60 Hz into this slot");
                if (UiInput.TryConsumeLeftClick(recBtn))
                {
                    PathBench.StartRecording();
                    return;
                }
            }
            else if (UiKit.Hovered(playBtn, mouse))
            {
                _hoverTip = hasPath
                    ? Tr("UI.Bench.PlayTip", "Replay path deterministically under current Composite mode and export diag_*.txt")
                    : Tr("UI.Bench.RecordFirstTip", "Record a path in this slot first");
                if (hasPath && UiInput.TryConsumeLeftClick(playBtn))
                {
                    PathBench.StartReplay(abCompare: false);
                    return;
                }
            }
            else if (UiKit.Hovered(abBtn, mouse))
            {
                _hoverTip = hasPath
                    ? Tr("UI.Bench.AbTip", "Auto-run Vanilla then Incremental on this exact path and compare FPS/percentiles")
                    : Tr("UI.Bench.RecordFirstTip", "Record a path in this slot first");
                if (hasPath && UiInput.TryConsumeLeftClick(abBtn))
                {
                    PathBench.StartReplay(abCompare: true);
                    return;
                }
            }
            else if (UiKit.Hovered(optLock, mouse))
            {
                _hoverTip = Tr("UI.Bench.LockEnvTip", "Freeze time of day, weather, and zoom to the recorded values during replay");
                if (UiInput.TryConsumeLeftClick(optLock))
                    PathBench.LockEnvironment = !PathBench.LockEnvironment;
            }
            else if (UiKit.Hovered(optHide, mouse))
            {
                _hoverTip = Tr("UI.Bench.HideUiTip", "Hide F6 panel & Mini HUD during replay so UI draw cost does not skew results");
                if (UiInput.TryConsumeLeftClick(optHide))
                    PathBench.HideUiDuringPlay = !PathBench.HideUiDuringPlay;
            }
        }

        _windowDrag.Update(headerDrag, W, H);
        x = (int)_windowDrag.Pos.X;
        y = (int)_windowDrag.Pos.Y;

        // Refresh geometry after potential drag
        win = WindowRect(x, y);
        closeBtn = CloseRect(x, y);
        prevBtn = SlotPrevRect(x, y);
        nextBtn = SlotNextRect(x, y);
        delBtn = SlotDelRect(x, y);
        slotBox = SlotLabelRect(x, y);
        recBtn = ActionBtnRect(x, y, 0);
        playBtn = ActionBtnRect(x, y, 1);
        abBtn = ActionBtnRect(x, y, 2);
        optLock = OptLockRect(x, y);
        optHide = OptHideUiRect(x, y);
        Rectangle card = ResultCardRect(x, y);
        Rectangle footer = FooterBarRect(x, y);

        slot = PathBench.CurrentSlot;
        hasPath = slot.Exists && slot.TickCount >= 15;

        var font = FontAssets.MouseText.Value;
        var pxTex = TextureAssets.MagicPixel.Value;
        if (font == null || pxTex == null) return;

        // Window frame
        UiKit.Box(sb, pxTex, win, new Color(14, 18, 28, 240), UiPalette.FrameBorder, 1);
        sb.Draw(pxTex, new Rectangle(x + 1, y + 1, W - 2, HeaderH - 1), UiPalette.HeaderBarFill);
        sb.Draw(pxTex, new Rectangle(x + 1, y + HeaderH, W - 2, 1), UiPalette.RowBorder);

        Utils.DrawBorderString(sb, Tr("UI.Bench.Title", "Path Benchmark (Deterministic Replay)"),
            new Vector2(x + 10, y + 5), UiPalette.TextActive, 0.72f);

        bool closeHover = UiKit.Hovered(closeBtn, mouse);
        UiKit.Box(sb, pxTex, closeBtn,
            closeHover ? new Color(165, 58, 58) : new Color(46, 36, 48),
            closeHover ? new Color(255, 150, 150) : new Color(96, 74, 96), 1);
        UiKit.Centered(sb, font, "X", closeBtn, Color.White, 0.66f);

        // Slot selector row
        DrawSimpleBtn(sb, font, pxTex, prevBtn, "<", true, UiKit.Hovered(prevBtn, mouse));
        DrawSimpleBtn(sb, font, pxTex, nextBtn, ">", true, UiKit.Hovered(nextBtn, mouse));

        bool delHover = hasPath && UiKit.Hovered(delBtn, mouse);
        UiKit.Box(sb, pxTex, delBtn,
            !hasPath ? new Color(22, 26, 36) : (delHover ? new Color(145, 56, 56) : new Color(82, 38, 44)),
            !hasPath ? new Color(44, 52, 70) : (delHover ? new Color(255, 160, 160) : new Color(155, 86, 92)), 1);
        UiKit.Centered(sb, font, Tr("UI.Bench.BtnDel", "Del"), delBtn,
            hasPath ? Color.White : new Color(95, 105, 125), 0.60f);

        bool worldMismatch = hasPath && !string.IsNullOrEmpty(slot.WorldName) &&
            !string.Equals(slot.WorldName, Main.worldName, StringComparison.OrdinalIgnoreCase);
        UiKit.Box(sb, pxTex, slotBox, UiPalette.SunkenFill,
            worldMismatch ? new Color(220, 165, 70) : UiPalette.TrackBorder, 1);

        string slotSummary = hasPath
            ? (worldMismatch
                ? Tr("UI.Bench.SlotInfoMismatch", "{0} · {1:F1}s ({2}t) [!{3}]", slot.Name, slot.DurationSec, slot.TickCount, slot.WorldName)
                : Tr("UI.Bench.SlotInfo", "{0} · {1:F1}s ({2}t)", slot.Name, slot.DurationSec, slot.TickCount))
            : Tr("UI.Bench.SlotEmpty", "{0} · (Empty)", slot.Name);
        UiKit.Centered(sb, font, UiKit.FitText(font, slotSummary, slotBox.Width - 10, 0.64f), slotBox,
            worldMismatch ? new Color(255, 210, 115) : (hasPath ? new Color(180, 235, 255) : new Color(135, 150, 175)), 0.64f);

        // Action row: Rec / Play / A-B
        bool recHover = UiKit.Hovered(recBtn, mouse);
        UiKit.Box(sb, pxTex, recBtn,
            recHover ? new Color(172, 54, 60) : new Color(116, 38, 44),
            recHover ? new Color(255, 145, 145) : new Color(205, 92, 98), 1);
        UiKit.Centered(sb, font, Tr("UI.Bench.BtnRec", "● Record"), recBtn, Color.White, 0.68f);

        bool playHover = hasPath && UiKit.Hovered(playBtn, mouse);
        UiKit.Box(sb, pxTex, playBtn,
            !hasPath ? new Color(22, 26, 36) : (playHover ? new Color(46, 146, 94) : new Color(32, 106, 68)),
            !hasPath ? new Color(44, 52, 70) : (playHover ? new Color(130, 245, 180) : new Color(84, 190, 130)), 1);
        UiKit.Centered(sb, font, Tr("UI.Bench.BtnPlay", "▶ Play"), playBtn,
            hasPath ? Color.White : new Color(95, 105, 125), 0.68f);

        bool abHover = hasPath && UiKit.Hovered(abBtn, mouse);
        UiKit.Box(sb, pxTex, abBtn,
            !hasPath ? new Color(22, 26, 36) : (abHover ? new Color(48, 118, 182) : new Color(32, 82, 134)),
            !hasPath ? new Color(44, 52, 70) : (abHover ? new Color(140, 215, 255) : new Color(86, 158, 220)), 1);
        UiKit.Centered(sb, font, Tr("UI.Bench.BtnAb", "⇄ A/B Test"), abBtn,
            hasPath ? Color.White : new Color(95, 105, 125), 0.68f);

        // Option pills
        DrawTogglePill(sb, font, pxTex, optLock,
            Tr("UI.Bench.OptLockEnv", "Lock Time/Weather: {0}",
                PathBench.LockEnvironment ? Tr("UI.Common.On", "ON") : Tr("UI.Common.Off", "OFF")),
            PathBench.LockEnvironment, UiKit.Hovered(optLock, mouse));

        DrawTogglePill(sb, font, pxTex, optHide,
            Tr("UI.Bench.OptHideUi", "Hide UI in Play: {0}",
                PathBench.HideUiDuringPlay ? Tr("UI.Common.On", "ON") : Tr("UI.Common.Off", "OFF")),
            PathBench.HideUiDuringPlay, UiKit.Hovered(optHide, mouse));

        // Result / Guide card
        DrawResultCard(sb, font, pxTex, card);

        // Footer
        UiKit.Box(sb, pxTex, footer, new Color(12, 15, 24, 242), UiPalette.SectionBorder, 1);
        string footText = !string.IsNullOrEmpty(_hoverTip)
            ? _hoverTip
            : (!string.IsNullOrEmpty(PathBench.LastStatusMessage)
                ? PathBench.LastStatusMessage
                : Tr("UI.Bench.FooterDefault", "Mode: {0} | Paths saved in radiance_rts/paths", PathBench.ShortModeName(ManagedRtDispatcher.Mode)));
        Color footCol = !string.IsNullOrEmpty(_hoverTip)
            ? new Color(195, 222, 250)
            : (PathBench.LastStatusIsWarn ? new Color(255, 175, 105) : new Color(165, 205, 235));
        Utils.DrawBorderString(sb, UiKit.FitText(font, footText, footer.Width - 10, 0.56f),
            new Vector2(footer.X + 6, footer.Y + 4), footCol, 0.56f);
    }

    private static void DrawResultCard(SpriteBatch sb, DynamicSpriteFont font, Texture2D pxTex, Rectangle card)
    {
        UiKit.Box(sb, pxTex, card, new Color(12, 16, 26, 235), UiPalette.RowBorder, 1);
        Rectangle head = new(card.X + 1, card.Y + 1, card.Width - 2, 20);
        sb.Draw(pxTex, head, UiPalette.HeaderBarFill);

        int lx = card.X + 8;
        int ly = card.Y + 26;
        float maxW = card.Width - 16f;

        if (PathBench.LastAbVanilla.HasValue && PathBench.LastAbIncremental.HasValue)
        {
            var va = PathBench.LastAbVanilla.Value;
            var inc = PathBench.LastAbIncremental.Value;
            var vs = va.Stats;
            var ins = inc.Stats;

            Utils.DrawBorderString(sb,
                UiKit.FitText(font, Tr("UI.Bench.AbResultTitle", "A/B Compare ({0})  Vanilla vs Incremental", inc.PathName), maxW, 0.62f),
                new Vector2(head.X + 6, head.Y + 3), UiPalette.TextActive, 0.62f);

            string l1 = string.Format(CultureInfo.InvariantCulture,
                "Vanilla : FPS {0:F1} | 10%L {1:F1} | 1%L {2:F1} | 0.1%L {3:F1}",
                vs.AvgFps, vs.Low10Fps, vs.Low1Fps, vs.Low01Fps);
            string l2 = string.Format(CultureInfo.InvariantCulture,
                "Incr.   : FPS {0:F1} | 10%L {1:F1} | 1%L {2:F1} | 0.1%L {3:F1}",
                ins.AvgFps, ins.Low10Fps, ins.Low1Fps, ins.Low01Fps);

            float dAvg = vs.AvgFps > 0.1f ? (ins.AvgFps - vs.AvgFps) / vs.AvgFps * 100f : 0f;
            float d10 = vs.Low10Fps > 0.1f ? (ins.Low10Fps - vs.Low10Fps) / vs.Low10Fps * 100f : 0f;
            float d1 = vs.Low1Fps > 0.1f ? (ins.Low1Fps - vs.Low1Fps) / vs.Low1Fps * 100f : 0f;
            string l3 = string.Format(CultureInfo.InvariantCulture,
                "Delta   : avg {0:+0.0;-0.0}% | 10%L {1:+0.0;-0.0}% | 1%L {2:+0.0;-0.0}%",
                dAvg, d10, d1);

            string l4 = string.Format(CultureInfo.InvariantCulture,
                "FT p99  : Van {0:F1}ms (max {1:F1}) vs Inc {2:F1}ms (max {3:F1})",
                vs.FtP99, vs.FtMax, ins.FtP99, ins.FtMax);
            string l5 = string.Format(CultureInfo.InvariantCulture,
                "RT p99  : Van {0:F2}ms (max {1:F1}) vs Inc {2:F2}ms (max {3:F1})",
                vs.RtP99, vs.RtMax, ins.RtP99, ins.RtMax);
            string l6 = string.Format(CultureInfo.InvariantCulture,
                "GPU p99 : Van {0:F2}ms | Inc {1:F2}ms  |  stut {2:F1}% -> {3:F1}%",
                vs.GpuP99, ins.GpuP99, vs.StutterPct, ins.StutterPct);
            string l7 = Tr("UI.Bench.SavedIn", "Exported: {0}", RcDiag.ShortPath(ins.FilePath));

            Color deltaCol = d1 >= 2f ? new Color(120, 255, 155)
                : d1 <= -2f ? new Color(255, 120, 120)
                : new Color(255, 225, 130);

            Utils.DrawBorderString(sb, UiKit.FitText(font, l1, maxW, 0.56f), new Vector2(lx, ly), new Color(210, 220, 238), 0.56f);
            Utils.DrawBorderString(sb, UiKit.FitText(font, l2, maxW, 0.56f), new Vector2(lx, ly + 17), new Color(150, 235, 255), 0.56f);
            Utils.DrawBorderString(sb, UiKit.FitText(font, l3, maxW, 0.58f), new Vector2(lx, ly + 35), deltaCol, 0.58f);
            sb.Draw(pxTex, new Rectangle(lx, ly + 54, card.Width - 16, 1), new Color(44, 58, 86));
            Utils.DrawBorderString(sb, UiKit.FitText(font, l4, maxW, 0.54f), new Vector2(lx, ly + 59), new Color(200, 218, 240), 0.54f);
            Utils.DrawBorderString(sb, UiKit.FitText(font, l5, maxW, 0.54f), new Vector2(lx, ly + 75), new Color(175, 230, 210), 0.54f);
            Utils.DrawBorderString(sb, UiKit.FitText(font, l6, maxW, 0.54f), new Vector2(lx, ly + 91), new Color(185, 215, 245), 0.54f);
            Utils.DrawBorderString(sb, UiKit.FitText(font, l7, maxW, 0.50f), new Vector2(lx, ly + 109), new Color(145, 165, 195), 0.50f);
            return;
        }

        if (PathBench.LastSingleResult.HasValue)
        {
            var r = PathBench.LastSingleResult.Value;
            var s = r.Stats;
            Utils.DrawBorderString(sb,
                UiKit.FitText(font, Tr("UI.Bench.SingleResultTitle", "Last Run: {0} [{1}] ({2} frames)", r.PathName, r.ModeLabel, s.Frames), maxW, 0.62f),
                new Vector2(head.X + 6, head.Y + 3), UiPalette.TextActive, 0.62f);

            Color fpsCol = s.Low1Fps < 35f ? new Color(255, 110, 110)
                : s.Low1Fps < 55f ? new Color(255, 220, 105)
                : new Color(130, 255, 155);

            string l1 = string.Format(CultureInfo.InvariantCulture,
                "FPS : avg {0:F1} | 10%L {1:F1} | 1%L {2:F1} | 0.1%L {3:F1}",
                s.AvgFps, s.Low10Fps, s.Low1Fps, s.Low01Fps);
            string l2 = string.Format(CultureInfo.InvariantCulture,
                "FT  : p50 {0:F2} | p90 {1:F2} | p99 {2:F2} | max {3:F1} ms",
                s.FtP50, s.FtP90, s.FtP99, s.FtMax);
            string l3 = string.Format(CultureInfo.InvariantCulture,
                "Stut: {0:F1}%  |  >16.7ms: {1:F1}%  |  >33.3ms: {2:F1}%",
                s.StutterPct, s.Over16Pct, s.Over33Pct);
            string l4 = string.Format(CultureInfo.InvariantCulture,
                "CPU : Draw {0:F2} (p99 {1:F1}) | RT {2:F2} (p99 {3:F1}, max {4:F1}) ms",
                s.DrawMean, s.DrawP99, s.RtMean, s.RtP99, s.RtMax);
            string l5 = string.Format(CultureInfo.InvariantCulture,
                "GPU : GI {0:F2} (p99 {1:F1}) | RC {2:F2} (p99 {3:F1}) ms",
                s.GpuMean, s.GpuP99, s.RcMean, s.RcP99);
            string l6 = Tr("UI.Bench.SavedIn", "Exported: {0}", RcDiag.ShortPath(s.FilePath));

            Utils.DrawBorderString(sb, UiKit.FitText(font, l1, maxW, 0.58f), new Vector2(lx, ly), fpsCol, 0.58f);
            Utils.DrawBorderString(sb, UiKit.FitText(font, l2, maxW, 0.56f), new Vector2(lx, ly + 19), new Color(215, 228, 245), 0.56f);
            Utils.DrawBorderString(sb, UiKit.FitText(font, l3, maxW, 0.56f), new Vector2(lx, ly + 37), new Color(255, 220, 140), 0.56f);
            sb.Draw(pxTex, new Rectangle(lx, ly + 56, card.Width - 16, 1), new Color(44, 58, 86));
            Utils.DrawBorderString(sb, UiKit.FitText(font, l4, maxW, 0.54f), new Vector2(lx, ly + 62), new Color(175, 230, 210), 0.54f);
            Utils.DrawBorderString(sb, UiKit.FitText(font, l5, maxW, 0.54f), new Vector2(lx, ly + 80), new Color(180, 218, 250), 0.54f);
            Utils.DrawBorderString(sb, UiKit.FitText(font, l6, maxW, 0.50f), new Vector2(lx, ly + 104), new Color(145, 165, 195), 0.50f);
            return;
        }

        // Empty state guide
        Utils.DrawBorderString(sb, Tr("UI.Bench.GuideTitle", "Quick Guide"),
            new Vector2(head.X + 6, head.Y + 3), UiPalette.TextActive, 0.62f);

        Utils.DrawBorderString(sb, UiKit.FitText(font, Tr("UI.Bench.Guide1", "1. Click [Record], fly/run your test route, then click [Save]."), maxW, 0.56f),
            new Vector2(lx, ly + 4), new Color(205, 220, 240), 0.56f);
        Utils.DrawBorderString(sb, UiKit.FitText(font, Tr("UI.Bench.Guide2", "2. Click [Play] for current mode, or [A/B Test] for Vanilla vs Inc."), maxW, 0.56f),
            new Vector2(lx, ly + 26), new Color(175, 225, 250), 0.56f);
        Utils.DrawBorderString(sb, UiKit.FitText(font, Tr("UI.Bench.Guide3", "3. Includes 1s warmup + auto-reset + full diag_*.txt export."), maxW, 0.56f),
            new Vector2(lx, ly + 48), new Color(175, 235, 195), 0.56f);
        Utils.DrawBorderString(sb, UiKit.FitText(font, Tr("UI.Bench.Guide4", "Tip: Offline script tools/bench_path.ps1 replays any saved slot."), maxW, 0.54f),
            new Vector2(lx, ly + 78), new Color(255, 220, 130), 0.54f);
    }

    private static void DrawSimpleBtn(SpriteBatch sb, DynamicSpriteFont font, Texture2D pxTex, Rectangle r, string text, bool enabled, bool hover)
    {
        UiKit.Box(sb, pxTex, r,
            !enabled ? new Color(22, 26, 36) : (hover ? UiPalette.ButtonHoverFill : UiPalette.ButtonFill),
            !enabled ? new Color(44, 52, 70) : (hover ? UiPalette.FocusBorder : UiPalette.RowBorder), 1);
        UiKit.Centered(sb, font, text, r, enabled ? Color.White : new Color(95, 105, 125), 0.68f);
    }

    private static void DrawTogglePill(SpriteBatch sb, DynamicSpriteFont font, Texture2D pxTex, Rectangle r, string text, bool on, bool hover)
    {
        Color fill = on
            ? (hover ? new Color(44, 126, 84) : new Color(30, 92, 62))
            : (hover ? new Color(54, 66, 92) : new Color(30, 36, 52));
        Color border = on
            ? new Color(105, 220, 155)
            : (hover ? new Color(120, 148, 200) : new Color(68, 84, 118));
        UiKit.Box(sb, pxTex, r, fill, border, 1);
        UiKit.Centered(sb, font, UiKit.FitText(font, text, r.Width - 8, 0.56f), r, Color.White, 0.56f);
    }
}
