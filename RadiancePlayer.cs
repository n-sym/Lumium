using System.IO;
using Terraria;
using Terraria.GameInput;
using Terraria.ModLoader;

namespace RadianceCascadesTML;

/// <summary>
/// Handles player-specific input triggers: the quality panel keybind and the diagnostics export.
/// </summary>
public sealed class RadiancePlayer : ModPlayer
{
    public override void ProcessTriggers(TriggersSet triggersSet)
    {
        // Drains the chat notices the draw-phase dumps queued last frame (see RcDiag.Notify).
        // ProcessTriggers is the update phase, which is the only place Main.NewText is safe.
        RcDiag.FlushNotices();

        if (LightingSystem.TogglePanelKeybind != null && LightingSystem.TogglePanelKeybind.JustPressed)
        {
            QualityPanel.Visible = !QualityPanel.Visible;
            LightingSystem.Instance?.Mod?.Logger?.Info($"[rc] quality panel {(QualityPanel.Visible ? "opened" : "closed")}");
        }

        if (LightingSystem.ExportDiagKeybind != null && LightingSystem.ExportDiagKeybind.JustPressed)
        {
            // One key, one file: the ring is what makes this useful after the fact, so the
            // player never has to have had verbose logging on to report a hitch.
            string dir = Path.Combine(Main.SavePath, "radiance_rts");
            string path = RcDiag.Export(dir, RcDiag.Header());
            LightingSystem.Instance?.Mod?.Logger?.Info(path != null
                ? $"[rc] diagnostics exported ({RcDiag.Count} frames) -> {path}"
                : "[rc] diagnostics export FAILED (see the warning above)");
            if (path != null)
                RcDiag.NotifyInfo(Loc.Tr("UI.Chat.DiagExported",
                    "Diagnostics exported ({0} frames) -> {1}", RcDiag.Count, RcDiag.ShortPath(path)));
            else
                RcDiag.NotifyWarn(Loc.Tr("UI.Chat.DiagExportFailed",
                    "Diagnostics export failed - see client.log"));
        }
    }
}
