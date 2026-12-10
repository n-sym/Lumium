using System;
using System.Diagnostics;
using System.Reflection;
using Microsoft.Xna.Framework;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.Graphics.Light;

namespace RadianceCascadesTML;

/// <summary>
/// Times vanilla's light engine, because the only remaining candidate for a multi-millisecond
/// CPU win is the light field this mod computes and then discards.
///
/// WHY THESE TWO METHODS
///   Lighting.LightTiles -> _activeEngine.ProcessArea(rect) is the propagation itself: a
///   flood-fill over the camera area's sections. When albedo mode is on, every Light.* query
///   is answered with white, so that field is not used to shade the world any more - but it is
///   still computed, every single frame.
///
///   It cannot simply be deleted, and ProcessorArea is NOT just lighting:
///     * LightingEngine.ProcessArea advances Main.renderCount = (renderCount + 1) % 4, which is
///       the clock that rotates vanilla's five world render targets. Without it, DoDraw renders
///       the same layer forever.
///     * the engine's state machine runs EngineState.MinimapUpdate -> ExportToMiniMap(), which
///       feeds the minimap's shading from the same light field. That output IS user visible.
///   So both are timed separately: "how much would we save" and "how much would we have to
///   keep" have to be separate numbers.
///
/// WHAT IT COSTS WHEN ON
///   two Stopwatch.GetTimestamp per call, once or twice a frame. Everything else is a static
///   field add.
/// </summary>
internal static class LightingEngineProbe
{
    private static bool _installed;
    private static Hook _hAreaNew, _hAreaLegacy, _hMinimap;

    internal static bool Installed => _installed;

    // totals for the per-second delta line
    private static long _areaCalls, _minimapCalls;
    private static long _areaTicks, _minimapTicks;
    private static long _snapAreaCalls, _snapMinimapCalls;
    private static long _snapAreaTicks, _snapMinimapTicks;
    private static long _snapStamp;

    private delegate void NewAreaOrig(LightingEngine self, Rectangle area);
    private delegate void NewAreaHook(NewAreaOrig orig, LightingEngine self, Rectangle area);
    private delegate void LegacyAreaOrig(LegacyLighting self, Rectangle area);
    private delegate void LegacyAreaHook(LegacyAreaOrig orig, LegacyLighting self, Rectangle area);
    private delegate void MiniOrig(LightingEngine self);
    private delegate void MiniHook(MiniOrig orig, LightingEngine self);

    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    internal static void Install(Action<string> log)
    {
        if (_installed) return;
        _installed = true;
        try
        {
            MethodInfo areaNew = typeof(LightingEngine).GetMethod("ProcessArea", Any);
            if (areaNew != null) { _hAreaNew = new Hook(areaNew, (NewAreaHook)OnNewArea); }
            else log?.Invoke("[light] LightingEngine.ProcessArea not found - propagation stays unmeasured");

            MethodInfo areaLegacy = typeof(LegacyLighting).GetMethod("ProcessArea", Any);
            if (areaLegacy != null) { _hAreaLegacy = new Hook(areaLegacy, (LegacyAreaHook)OnLegacyArea); }

            MethodInfo mini = typeof(LightingEngine).GetMethod("ExportToMiniMap", Any);
            if (mini != null) { _hMinimap = new Hook(mini, (MiniHook)OnMinimap); }
            else log?.Invoke("[light] LightingEngine.ExportToMiniMap not found - minimap share unknown");

            _snapStamp = Environment.TickCount64;
            log?.Invoke($"[light] engine probe: areaNew={areaNew != null} areaLegacy={areaLegacy != null} minimap={mini != null}");
        }
        catch (Exception e)
        {
            log?.Invoke("[light] probe install failed: " + e.Message);
        }
    }

    internal static void Uninstall()
    {
        // Queue the Dispose on the MAIN thread: Unload runs on tML's loading thread while the
        // game keeps calling ProcessArea/ExportToMiniMap, and removing a MonoMod detour that is
        // executing on the render thread is not safe. Nothing else here touches game state, so
        // the flags can be dropped immediately.
        var hAreaNew = _hAreaNew;
        var hAreaLegacy = _hAreaLegacy;
        var hMinimap = _hMinimap;
        _hAreaNew = null; _hAreaLegacy = null; _hMinimap = null;
        _installed = false;
        if (hAreaNew != null || hAreaLegacy != null || hMinimap != null)
        {
            Main.QueueMainThreadAction(() =>
            {
                try { hAreaNew?.Dispose(); } catch { }
                try { hAreaLegacy?.Dispose(); } catch { }
                try { hMinimap?.Dispose(); } catch { }
            });
        }
    }

    private static void OnNewArea(NewAreaOrig orig, LightingEngine self, Rectangle area)
    {
        long t0 = RcProfiler.Stamp();
        try { orig(self, area); }
        finally { AddArea(RcProfiler.Stamp() - t0); }
    }

    private static void OnLegacyArea(LegacyAreaOrig orig, LegacyLighting self, Rectangle area)
    {
        long t0 = RcProfiler.Stamp();
        try { orig(self, area); }
        finally { AddArea(RcProfiler.Stamp() - t0); }
    }

    private static void OnMinimap(MiniOrig orig, LightingEngine self)
    {
        long t0 = RcProfiler.Stamp();
        try { orig(self); }
        finally
        {
            long ticks = RcProfiler.Stamp() - t0;
            _minimapCalls++;
            _minimapTicks += ticks;
            RcProfiler.RecordLightMinimapTicks(ticks);
        }
    }

    private static void AddArea(long ticks)
    {
        _areaCalls++;
        _areaTicks += ticks;
        RcProfiler.RecordLightProcessTicks(ticks);
    }

    /// <summary>One line for the [stat] block: how often the engine runs, how long each call
    /// takes, and how much of that is the minimap export we would have to keep.</summary>
    internal static string DeltaSummary()
    {
        long now = Environment.TickCount64;
        long dt = now - _snapStamp;
        if (dt <= 0) dt = 1;
        _snapStamp = now;

        long areaCalls = _areaCalls - _snapAreaCalls;
        long miniCalls = _minimapCalls - _snapMinimapCalls;
        long areaTicks = _areaTicks - _snapAreaTicks;
        long miniTicks = _minimapTicks - _snapMinimapTicks;
        _snapAreaCalls = _areaCalls;
        _snapMinimapCalls = _minimapCalls;
        _snapAreaTicks = _areaTicks;
        _snapMinimapTicks = _minimapTicks;

        double toMs = 1000.0 / Stopwatch.Frequency;
        double perSec = 1000.0 / dt;
        return $"light=[area {areaCalls * perSec:F1}/s {areaTicks * toMs / Math.Max(1, areaCalls):F2}ms" +
               $" minimap {miniCalls * perSec:F1}/s {miniTicks * toMs / Math.Max(1, miniCalls):F2}ms]";
    }
}
