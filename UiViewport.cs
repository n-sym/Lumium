using Microsoft.Xna.Framework;
using Terraria;

namespace RadianceCascadesTML;

/// <summary>
/// The one place that knows which coordinate space a mod-drawn window lives in.
///
/// Vanilla evidence (Terraria 1.4.4):
///   * <c>Main.UIScaleMatrix == Matrix.CreateScale(UIScale)</c> — a SpriteBatch begun with it
///     maps UI units to backbuffer pixels by multiplying with UIScale.
///   * <c>PlayerInput.SetZoom_UI()</c> calls <c>SetZoom_Scaled(1 / Main.UIScale)</c>, and
///     <c>SetZoom_Scaled</c> scales **mouseX/mouseY AND screenWidth/screenHeight** by that same
///     factor. So inside the UI zoom context — which is the context tML gives a
///     <c>InterfaceScaleType.UI</c> layer, and the context every vanilla inventory is laid out
///     in — <c>Main.screenWidth/Height</c> are ALREADY in UI units and <c>Main.MouseScreen</c>
///     matches them 1:1.
///
/// Consequence: the UI-space viewport is <c>Main.screenWidth x Main.screenHeight</c> as-is.
/// Dividing by <c>Main.UIScale</c> a second time shrinks the believed viewport by 1/UIScale,
/// which pushes right/bottom-docked windows away from the screen edge (and puts them off
/// screen at the other end) as soon as the scale is not exactly 1.
///
/// Only the scissor rectangle and any raw backbuffer math need the multiplication by
/// <see cref="Scale"/>; layout, hit tests and clamping use UI units.
/// </summary>
internal static class UiViewport
{
    /// <summary>Backbuffer pixels per UI unit (only for scissor/cursor/backbuffer math).</summary>
    public static float Scale => Main.UIScale > 0.01f ? Main.UIScale : 1f;

    /// <summary>Viewport width in UI units (already UI-scaled by the zoom context).</summary>
    public static int Width => System.Math.Max(64, Main.screenWidth);

    /// <summary>Viewport height in UI units (already UI-scaled by the zoom context).</summary>
    public static int Height => System.Math.Max(64, Main.screenHeight);

    /// <summary>Keep a window fully inside the viewport (with a margin). A window larger than
    /// the viewport is pinned to the margin instead of going negative.</summary>
    public static Vector2 Clamp(Vector2 pos, int w, int h, int margin = 8)
    {
        float maxX = System.Math.Max(margin, Width - w - margin);
        float maxY = System.Math.Max(margin, Height - h - margin);
        return new Vector2(
            MathHelper.Clamp(pos.X, margin, maxX),
            MathHelper.Clamp(pos.Y, margin, maxY));
    }
}
