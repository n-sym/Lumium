using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using Terraria;

namespace RadianceCascadesTML.Ui;

/// <summary>
/// Single per-frame mouse input snapshot shared by every mod-drawn UI window.
///
/// Previously QualityPanel polled <see cref="Mouse.GetState"/> directly while SkySplineWindow
/// read <see cref="Main.mouseLeft"/> / <see cref="Main.mouseRight"/> and BiomeStyleEditor read
/// <c>PlayerInput.ScrollWheelDelta</c>. That split caused three subtle defects:
/// <list type="bullet">
/// <item>opening SkySplineWindow from QualityPanel's header button could leak the same click
///   into SkySplineWindow on the opening frame;</item>
/// <item>re-opening a window with stale previous-button flags could fire a phantom click or
///   scroll jump;</item>
/// <item>each window maintained its own click-consumption and mouse-blocking rules.</item>
/// </list>
///
/// <see cref="BeginFrame"/> is called once at the top of the mod's UI interface layer so all
/// windows observe the exact same edges, wheel delta, and click-consumption state.
/// </summary>
internal static class UiInput
{
    private static bool _initialized;
    private static bool _prevLeft;
    private static bool _prevRight;
    private static int _prevScroll;

    private static bool _leftPressedRaw;
    private static bool _rightPressedRaw;
    private static bool _leftConsumed;
    private static bool _rightConsumed;
    private static int _scrollDelta;

    /// <summary>Cursor position in UI units (same space as <see cref="UiViewport"/>).</summary>
    public static Vector2 Mouse { get; private set; }

    /// <summary>True while the left mouse button is held down (and the game window has focus).</summary>
    public static bool LeftDown { get; private set; }

    /// <summary>True while the right mouse button is held down (and the game window has focus).</summary>
    public static bool RightDown { get; private set; }

    /// <summary>Unconsumed left-button press edge on this frame.</summary>
    public static bool LeftPressed => _leftPressedRaw && !_leftConsumed;

    /// <summary>Unconsumed right-button press edge on this frame.</summary>
    public static bool RightPressed => _rightPressedRaw && !_rightConsumed;

    /// <summary>Left-button release edge on this frame.</summary>
    public static bool LeftReleased { get; private set; }

    /// <summary>Unconsumed mouse wheel delta since the previous UI frame.</summary>
    public static int ScrollDelta => _scrollDelta;

    /// <summary>
    /// Latch the current frame's mouse state. Called once per frame at the start of the
    /// mod's <c>GameInterfaceLayer</c> draw callback — even when no window is open — so
    /// opening a window never inherits a stale button or wheel delta.
    /// </summary>
    public static void BeginFrame()
    {
        MouseState ms = Microsoft.Xna.Framework.Input.Mouse.GetState();
        Mouse = Main.MouseScreen;

        bool focused = Main.hasFocus;
        bool left = focused && ms.LeftButton == ButtonState.Pressed;
        bool right = focused && ms.RightButton == ButtonState.Pressed;
        int scroll = ms.ScrollWheelValue;

        if (!_initialized)
        {
            _initialized = true;
            _prevLeft = left;
            _prevRight = right;
            _prevScroll = scroll;
        }

        LeftDown = left;
        RightDown = right;
        _leftPressedRaw = left && !_prevLeft;
        _rightPressedRaw = right && !_prevRight;
        LeftReleased = !left && _prevLeft;
        _scrollDelta = focused ? scroll - _prevScroll : 0;

        _leftConsumed = false;
        _rightConsumed = false;

        _prevLeft = left;
        _prevRight = right;
        _prevScroll = scroll;
    }

    /// <summary>Reset cached state on mod unload.</summary>
    public static void Reset()
    {
        _initialized = false;
        _prevLeft = false;
        _prevRight = false;
        _prevScroll = 0;
        LeftDown = false;
        RightDown = false;
        _leftPressedRaw = false;
        _rightPressedRaw = false;
        LeftReleased = false;
        _leftConsumed = false;
        _rightConsumed = false;
        _scrollDelta = 0;
    }

    /// <summary>Consume the current frame's left click if it landed inside <paramref name="rect"/>.</summary>
    public static bool TryConsumeLeftClick(Rectangle rect)
    {
        if (!LeftPressed || !UiKit.Hovered(rect, Mouse)) return false;
        _leftConsumed = true;
        return true;
    }

    /// <summary>Consume the current frame's right click if it landed inside <paramref name="rect"/>.</summary>
    public static bool TryConsumeRightClick(Rectangle rect)
    {
        if (!RightPressed || !UiKit.Hovered(rect, Mouse)) return false;
        _rightConsumed = true;
        return true;
    }

    /// <summary>Explicitly mark the left click as handled for the remainder of this frame.</summary>
    public static void ConsumeLeftClick() => _leftConsumed = true;

    /// <summary>Explicitly mark the right click as handled for the remainder of this frame.</summary>
    public static void ConsumeRightClick() => _rightConsumed = true;

    /// <summary>Consume and return the current frame's scroll delta (0 if already consumed).</summary>
    public static int ConsumeScroll()
    {
        int d = _scrollDelta;
        _scrollDelta = 0;
        return d;
    }

    /// <summary>
    /// Prevent Terraria from swinging weapons, placing blocks, or scrolling the hotbar while
    /// the cursor is over or dragging a mod window.
    /// </summary>
    public static void BlockGameMouse()
    {
        if (Main.LocalPlayer != null) Main.LocalPlayer.mouseInterface = true;
        Main.blockMouse = true;
    }
}
