using Microsoft.Xna.Framework;

namespace RadianceCascadesTML.Ui;

/// <summary>
/// Reusable title-bar drag &amp; viewport-clamping state for floating mod windows.
/// Replaces the separate window-drag implementations that previously lived in
/// <c>QualityPanel</c> and <c>SkySplineWindow</c>.
/// </summary>
internal struct UiWindowDrag
{
    public Vector2 Pos;
    public bool Placed;
    public bool Dragging;
    private Vector2 _grabOffset;

    /// <summary>
    /// Initialize the window position on first open and clamp it inside the current
    /// <see cref="UiViewport"/> on every frame (handles resolution and UIScale changes).
    /// </summary>
    public void EnsurePlaced(Vector2 defaultPos, int width, int height, int margin = 8)
    {
        if (!Placed)
        {
            Placed = true;
            Pos = defaultPos;
        }
        Pos = UiViewport.Clamp(Pos, width, height, margin);
    }

    /// <summary>
    /// Handle title-bar drag start, motion, and release. Returns <c>true</c> while the window
    /// is actively being dragged so the caller can skip body hover/click processing.
    /// </summary>
    public bool Update(Rectangle headerDragRect, int width, int height, int margin = 8)
    {
        if (!Dragging)
        {
            if (UiInput.TryConsumeLeftClick(headerDragRect))
            {
                Dragging = true;
                _grabOffset = UiInput.Mouse - Pos;
            }
        }

        if (Dragging)
        {
            if (UiInput.LeftDown)
            {
                Pos = UiViewport.Clamp(UiInput.Mouse - _grabOffset, width, height, margin);
            }
            else
            {
                Dragging = false;
            }
        }

        return Dragging;
    }

    /// <summary>Abort an active drag (e.g. when closing or unloading the window).</summary>
    public void Cancel() => Dragging = false;
}
