using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace RadianceCascadesTML.Ui;

/// <summary>
/// The horizontal value slider, which was previously written out by hand in six places:
/// three times as draw code (the F1 parameter rows, the material rows and the biome rows
/// were the same eleven statements with a different bar colour) and once per family for
/// the hit test.
///
/// Those copies had already drifted into two visible defects that the shared version
/// removes:
/// <list type="bullet">
/// <item>the fill was drawn inset by 2 px but the drag mapped the mouse over an inset of
///   6/12 px (F1 rows) or 4/8 px (material and biome rows), so the thumb under the cursor
///   did not agree with the value it produced at both ends of the track;</item>
/// <item>the spline editor's own sliders skipped step rounding entirely, so two settings
///   surfaces with the same declared step behaved differently under the same drag.</item>
/// </list>
/// The default inset here is the one the fill is drawn with, which is what makes
/// <see cref="NormFromMouse"/> and <see cref="DrawInset"/> describe the same geometry.
/// </summary>
internal static class UiSlider
{
    /// <summary>Pixel inset of the fill inside a track, matching the drawn border.</summary>
    public const int Inset = 2;

    /// <summary>
    /// Draw a bordered track with a proportional fill and a thumb riding the fill's end.
    /// <paramref name="norm"/> is the value position in 0..1.
    /// </summary>
    public static void DrawInset(SpriteBatch sb, Texture2D px, Rectangle track, float norm,
        Color trackFill, Color border, Color fill, Color thumb, int thumbWidth = 6)
    {
        UiKit.Box(sb, px, track, trackFill, border, 1);

        norm = Math.Clamp(norm, 0f, 1f);
        int innerW = track.Width - Inset * 2;
        int fillW = (int)(innerW * norm);
        if (fillW > 0)
            sb.Draw(px, new Rectangle(track.X + Inset, track.Y + Inset, fillW, track.Height - Inset * 2), fill);

        // The thumb's leading edge tracks the fill's, so the upper clamp is what keeps it
        // inside the border at the top of the range rather than letting it ride past the
        // track's right edge.
        int thumbX = track.X + Inset + Math.Clamp(fillW - (thumbWidth + 1) / 2, 0, Math.Max(0, innerW - thumbWidth));
        sb.Draw(px, new Rectangle(thumbX, track.Y + 1, thumbWidth, track.Height - 2), thumb);
    }

    /// <summary>Value position in 0..1 for a cursor on <paramref name="track"/>.</summary>
    public static float NormFromMouse(Vector2 mouse, Rectangle track, int inset = Inset)
        => Math.Clamp((mouse.X - (track.X + inset)) / Math.Max(1f, track.Width - inset * 2), 0f, 1f);

    /// <summary>Value position in 0..1 for an already-computed value.</summary>
    public static float Norm(float value, float min, float max)
        => Math.Clamp((value - min) / Math.Max(1e-5f, max - min), 0f, 1f);

    /// <summary>Snap to the declared step and clamp into range. A step of 0 or less means
    /// continuous, which is what the percentages and multipliers use.</summary>
    public static float Quantize(float raw, float min, float max, float step)
    {
        float v = raw;
        if (step > 1e-6f) v = MathF.Round(v / step) * step;
        return Math.Clamp(v, min, max);
    }
}
