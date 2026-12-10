using System;
using Terraria;

namespace RadianceCascadesTML;

/// <summary>
/// Removes the remaining pieces of vanilla's lighting culling from the world image so the
/// captured albedo is really albedo and the GI composite is the only light authority:
///
///  1. <c>Lighting.Brightness(x, y)</c> is a *second* light query used for culling, not
///     for colour. Main.DrawBlack uses it to paint blackTarget, oldDrawWater and
///     DrawWires use it to skip drawing entirely (Main.cs:74979, 74451, 75975). Once the
///     real light field is gone it reports 0 in dark places, so water and wires vanish
///     and the void mask is painted - the "dead black tiles" symptom.
///
///  2. <c>Main.blackTarget</c> is handled by LightingSystem's RenderBlack hook.
///
/// Note: Surface sky / parallax backgrounds (gbLayer == 0) no longer need day/night
/// de-tinting here because Relight.hlsl Branch A uses normalized penumbra modulation
/// (<c>lumaGi / lumaOpen</c>) rather than multiplying by sun colour.
/// </summary>
internal static class VanillaLightStripper
{
    /// <summary>True while the world is being rendered as albedo.</summary>
    internal static bool Active;

    private static Action<string> _info, _warn;
    private static bool _installed;

    internal static void Install(Action<string> info, Action<string> warn)
    {
        if (_installed) return;
        _installed = true;
        _info = info; _warn = warn;
        try
        {
            On_Lighting.Brightness += OnBrightness;
            _info?.Invoke("[rc] light stripper: Brightness hook installed");
        }
        catch (Exception e) { _warn?.Invoke("[rc] light stripper install failed: " + e); }
    }

    internal static void Uninstall()
    {
        if (!_installed) return;
        _installed = false;
        try
        {
            On_Lighting.Brightness -= OnBrightness;
        }
        catch { }
        Active = false;
        _info = null;
        _warn = null;
    }

    /// <summary>Vanilla uses this purely to decide "is it dark enough to skip/hide".</summary>
    private static float OnBrightness(On_Lighting.orig_Brightness orig, int x, int y)
        => Active ? 1f : orig(x, y);
}
