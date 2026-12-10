using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using ReLogic.Graphics;
using Terraria;

namespace RadianceCascadesTML.Ui;

/// <summary>
/// The four drawing primitives every mod-drawn window in this mod shares.
///
/// There used to be three private copies of each (QualityPanel.DrawBox /
/// BiomeStyleEditor.DrawBox / SkySplineWindow.Box, and the same for centered text and
/// truncation), and they had drifted apart in ways that were visible on screen: the
/// settings panel centred its labels 1 px lower than the biome editor, one truncator returned
/// "" where another returned "X..", and only one of the three skipped the border draws
/// when the border was fully transparent.
///
/// Everything here takes UI units (the space <see cref="UiViewport"/> documents) and the
/// caller's already-begun SpriteBatch. Nothing caches state, so these are safe to call
/// from both the input and the draw pass.
/// </summary>
internal static class UiKit
{
    /// <summary>
    /// Filled rectangle plus an <paramref name="t"/>-pixel border drawn as four edges.
    /// The border is skipped entirely when it is fully transparent, which is not just a
    /// micro-optimisation: the old copies disagreed on whether to emit those four
    /// invisible draws, and <c>Color.Transparent</c> is passed as the border by the
    /// colour-bar frames in the debug legend.
    /// </summary>
    public static void Box(SpriteBatch sb, Texture2D px, Rectangle r, Color fill, Color border, int t = 1)
    {
        if (px == null) return;
        if (fill.A > 0) sb.Draw(px, r, fill);
        if (border.A == 0) return;
        if (r.Width <= 0 || r.Height <= 0) return;
        sb.Draw(px, new Rectangle(r.X, r.Y, r.Width, t), border);
        sb.Draw(px, new Rectangle(r.X, r.Bottom - t, r.Width, t), border);
        sb.Draw(px, new Rectangle(r.X, r.Y, t, r.Height), border);
        sb.Draw(px, new Rectangle(r.Right - t, r.Y, t, r.Height), border);
    }

    /// <summary>One line of text with Terraria's outline, positioned by its top-left.</summary>
    public static void Label(SpriteBatch sb, string text, float x, float y, Color c, float scale = 0.72f)
    {
        if (string.IsNullOrEmpty(text)) return;
        Utils.DrawBorderString(sb, text, new Vector2(x, y), c, scale);
    }

    /// <summary>
    /// One line of text centred in <paramref name="box"/>. The +2 px is not a fudge: the
    /// mouse-text font carries asymmetric internal leading, and centring on the measured
    /// height alone sits the glyphs visually high in button-height boxes.
    /// </summary>
    public static void Centered(SpriteBatch sb, DynamicSpriteFont font, string text, Rectangle box, Color c, float scale)
    {
        if (font == null || string.IsNullOrEmpty(text)) return;
        Vector2 sz = font.MeasureString(text) * scale;
        Utils.DrawBorderString(sb, text,
            new Vector2(box.X + (box.Width - sz.X) * 0.5f, box.Y + (box.Height - sz.Y) * 0.5f + 2f), c, scale);
    }

    /// <summary>
    /// Truncate to a pixel budget, or return <paramref name="text"/> unchanged when it
    /// already fits. MouseText has no ellipsis glyph worth depending on, so this appends
    /// "..". Returns "" rather than an over-long string when even three characters plus
    /// the ellipsis will not fit, so a label can never bleed out of its box.
    /// </summary>
    public static string FitText(DynamicSpriteFont font, string text, float maxWidth, float scale)
    {
        if (font == null || string.IsNullOrEmpty(text)) return text;
        if (maxWidth <= 0f) return "";
        if (font.MeasureString(text).X * scale <= maxWidth) return text;
        for (int n = text.Length - 1; n > 2; n--)
        {
            string s = text.Substring(0, n) + "..";
            if (font.MeasureString(s).X * scale <= maxWidth) return s;
        }
        return "";
    }

    /// <summary>
    /// Draws text explicitly wrapped into at most <paramref name="maxLines"/> lines inside
    /// <paramref name="box"/>. Handles both space-delimited Latin words and CJK characters
    /// (Terraria's <c>DrawBorderString</c> never auto-wraps). Overflow on the final line is
    /// truncated via <see cref="FitText"/> so text can never escape its box.
    /// </summary>
    public static void DrawWrapped(SpriteBatch sb, DynamicSpriteFont font, string text,
        Rectangle box, Color c, float scale, int maxLines = 2, float lineGap = 1f)
    {
        if (font == null || string.IsNullOrEmpty(text) || box.Width <= 4 || maxLines <= 0) return;
        float maxW = box.Width;
        float lineH = font.LineSpacing * scale + lineGap;

        int pos = 0;
        int len = text.Length;
        for (int line = 0; line < maxLines && pos < len; line++)
        {
            while (pos < len && text[pos] == ' ') pos++;
            if (pos >= len) break;

            string rem = text.Substring(pos);
            if (line == maxLines - 1 || font.MeasureString(rem).X * scale <= maxW)
            {
                string draw = FitText(font, rem, maxW, scale);
                Utils.DrawBorderString(sb, draw, new Vector2(box.X, box.Y + line * lineH), c, scale);
                break;
            }

            int lo = 1, hi = len - pos;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) >> 1;
                if (font.MeasureString(text.Substring(pos, mid)).X * scale <= maxW)
                    lo = mid;
                else
                    hi = mid - 1;
            }
            int take = lo;

            // Avoid splitting inside an ASCII word when a cleaner break exists earlier on the line.
            if (pos + take < len && IsAsciiWordChar(text[pos + take - 1]) && IsAsciiWordChar(text[pos + take]))
            {
                int back = take - 1;
                while (back > 0 && IsAsciiWordChar(text[pos + back - 1])) back--;
                if (back > 0) take = back;
            }

            string seg = text.Substring(pos, take).TrimEnd();
            Utils.DrawBorderString(sb, seg, new Vector2(box.X, box.Y + line * lineH), c, scale);
            pos += take;
        }
    }

    private static bool IsAsciiWordChar(char ch)
        => (ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '_' || ch == '-';

    /// <summary>
    /// Is the cursor inside <paramref name="r"/>? Every window used to spell this out as
    /// <c>rect.Contains((int)mouse.X, (int)mouse.Y)</c>, 63 times across the three files.
    /// The receiver is named first so the call reads as "is the mouse over this rect", and
    /// the truncation to int lives in one place (mouse positions are floats in UI units and
    /// Rectangle is integral).
    /// </summary>
    public static bool Hovered(Rectangle r, Vector2 mouse)
        => r.Contains((int)mouse.X, (int)mouse.Y);

    /// <summary>Authored 0..1 RGB to a Color, clamped. Terraria's own light/alpha values are
    /// already in that range; the clamp only protects against an edited config.</summary>
    public static Color Rgb(in Vector3 v)
        => new Color(Math.Clamp(v.X, 0f, 1f), Math.Clamp(v.Y, 0f, 1f), Math.Clamp(v.Z, 0f, 1f));

    /// <inheritdoc cref="Rgb(in Vector3)"/>
    public static Color Rgb(float r, float g, float b)
        => new Color(Math.Clamp(r, 0f, 1f), Math.Clamp(g, 0f, 1f), Math.Clamp(b, 0f, 1f));

    /// <summary>
    /// A horizontal gradient strip of <paramref name="columns"/> bands. <paramref name="colorAt"/>
    /// receives the position in 0..1 with both endpoints inclusive, so a colormap preview
    /// shows its first and last colours exactly.
    /// </summary>
    public static void Gradient(SpriteBatch sb, Texture2D px, Rectangle bar, int columns, Func<float, Color> colorAt)
    {
        if (px == null || colorAt == null || columns <= 0 || bar.Width <= 0 || bar.Height <= 0) return;
        float stepW = bar.Width / (float)columns;
        int w = Math.Max(1, (int)Math.Ceiling(stepW));
        for (int s = 0; s < columns; s++)
        {
            float t = columns > 1 ? s / (float)(columns - 1) : 0f;
            sb.Draw(px, new Rectangle(bar.X + (int)(s * stepW), bar.Y, w, bar.Height), colorAt(t));
        }
    }

    /// <summary>
    /// Same as <see cref="Gradient"/> but inset by one pixel and one band per pixel, for the
    /// gradient sliders that sit inside a 1 px bordered track: the border stays visible and
    /// the knob can travel over the full strip.
    /// </summary>
    public static void GradientInset(SpriteBatch sb, Texture2D px, Rectangle track, Func<float, Color> colorAt)
    {
        if (px == null || colorAt == null) return;
        int columns = track.Width - 2;
        if (columns <= 0 || track.Height < 3) return;
        for (int i = 0; i < columns; i++)
        {
            float t = columns > 1 ? i / (float)(columns - 1) : 0f;
            sb.Draw(px, new Rectangle(track.X + 1 + i, track.Y + 1, 1, track.Height - 2), colorAt(t));
        }
    }
}
