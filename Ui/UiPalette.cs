using Microsoft.Xna.Framework;

namespace RadianceCascadesTML.Ui;

/// <summary>
/// The named colours the mod-drawn windows share.
///
/// The three UI files together carried 431 inline <c>new Color(...)</c> literals and zero
/// named constants, so "the panel frame border" existed as four copies of
/// <c>(74, 96, 148)</c> that had to be edited in lockstep, and the same visual role had
/// already split into near-misses (<c>(48, 62, 92)</c> vs <c>(46, 62, 92)</c>) that render
/// as two slightly different greys.
///
/// This table only names literals that were byte-identical in every site that used them,
/// so introducing it changes no pixel. Near-miss pairs are deliberately still separate -
/// collapsing them is a design decision, not a refactor, and should be made on screen.
/// </summary>
internal static class UiPalette
{
    // ---- frames -----------------------------------------------------------------
    /// <summary>Outer window frame and the full-panel overlays (material/biome grid).</summary>
    public static readonly Color FrameBorder = new(74, 96, 148);

    /// <summary>Border of a row, bar or small control inside a panel.</summary>
    public static readonly Color RowBorder = new(54, 70, 104);

    /// <summary>Border of a footer/section box. Note <see cref="StripBorder"/> is 2/255
    /// lighter; the two are used for different boxes and are kept apart on purpose.</summary>
    public static readonly Color SectionBorder = new(46, 62, 92);

    /// <summary>Border of the 24 h curve strips and of an unselected grid cell.</summary>
    public static readonly Color StripBorder = new(48, 62, 92);

    /// <summary>Header band fill for the telemetry board and the diagnostic legend.</summary>
    public static readonly Color HeaderBarFill = new(24, 32, 52);

    // ---- buttons ----------------------------------------------------------------
    /// <summary>Idle button fill (steppers, presets, material actions).</summary>
    public static readonly Color ButtonFill = new(28, 38, 60);

    /// <summary>Hovered button fill.</summary>
    public static readonly Color ButtonHoverFill = new(56, 86, 142);

    /// <summary>Accent border that marks a hovered or focused control.</summary>
    public static readonly Color FocusBorder = new(98, 136, 204);

    // ---- recessed surfaces ------------------------------------------------------
    /// <summary>Background of a recessed control surface: the empty part of a slider track,
    /// and the read-only telemetry readout that sits in the same visual register.</summary>
    public static readonly Color SunkenFill = new(14, 18, 28);

    /// <summary>Border of a slider track.</summary>
    public static readonly Color TrackBorder = new(62, 80, 120);

    // ---- text -------------------------------------------------------------------
    /// <summary>Highlighted/active label: the selected tab, the open sky window, a lit title.</summary>
    public static readonly Color TextActive = new(255, 242, 155);

    // ---- colour-channel swatches (spline editor RGB/HSB rows) --------------------
    public static readonly Color ChannelR = new(255, 92, 92);
    public static readonly Color ChannelG = new(96, 255, 120);
    public static readonly Color ChannelB = new(110, 156, 255);
}
