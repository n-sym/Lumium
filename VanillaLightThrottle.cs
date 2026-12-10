using System;
using System.Collections;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.Xna.Framework;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.Graphics.Light;

namespace RadianceCascadesTML;

/// <summary>
/// Throttles vanilla's <see cref="LightingEngine.ProcessArea"/> while Radiance Cascades
/// albedo mode is active.
///
/// State 1 (ExportMetrics) still runs at full 15 Hz so SceneMetrics (biomes/ore/music)
/// stay responsive; states 0, 2, 3 (MinimapUpdate, Scan, Blur) run at 1/4 rate (~3.75 Hz),
/// keeping minimap exploration functional while cutting CPU scan/blur &amp; FastParallel
/// churn by 75%.
/// </summary>
internal static class VanillaLightThrottle
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private delegate void AreaOrig(LightingEngine self, Rectangle area);
    private delegate void AreaHook(AreaOrig orig, LightingEngine self, Rectangle area);

    private static bool _installed;
    private static Hook _hook;

    private static bool _fieldsResolved;
    private static Func<LightingEngine, int> _getState;
    private static Action<LightingEngine, int> _setState;
    private static Func<LightingEngine, IList> _getPerFrameLights;
    private static int _albedoLightCycle;

    internal static void Install(Action<string> log)
    {
        if (_installed) return;
        _installed = true;
        try
        {
            ResolveEngineFields();
            MethodInfo areaNew = typeof(LightingEngine).GetMethod("ProcessArea", Any);
            if (areaNew != null && _getState != null && _setState != null)
                _hook = new Hook(areaNew, (AreaHook)OnProcessArea);
        }
        catch (Exception e)
        {
            log?.Invoke("[light] throttle install failed: " + e.Message);
        }
    }

    internal static void Uninstall()
    {
        _installed = false;
        var hook = _hook;
        _hook = null;
        if (hook != null)
            Main.QueueMainThreadAction(() => { try { hook.Dispose(); } catch { } });
    }

    private static void ResolveEngineFields()
    {
        if (_fieldsResolved) return;
        _fieldsResolved = true;
        try
        {
            var t = typeof(LightingEngine);
            FieldInfo fState = t.GetField("_state", Any);
            FieldInfo fLights = t.GetField("_perFrameLights", Any);
            if (fState != null)
            {
                var dmGet = new DynamicMethod("GetLeState", typeof(int), new[] { typeof(LightingEngine) },
                    typeof(VanillaLightThrottle).Module, skipVisibility: true);
                var ilG = dmGet.GetILGenerator();
                ilG.Emit(OpCodes.Ldarg_0);
                ilG.Emit(OpCodes.Ldfld, fState);
                ilG.Emit(OpCodes.Ret);
                _getState = (Func<LightingEngine, int>)dmGet.CreateDelegate(typeof(Func<LightingEngine, int>));

                var dmSet = new DynamicMethod("SetLeState", typeof(void), new[] { typeof(LightingEngine), typeof(int) },
                    typeof(VanillaLightThrottle).Module, skipVisibility: true);
                var ilS = dmSet.GetILGenerator();
                ilS.Emit(OpCodes.Ldarg_0);
                ilS.Emit(OpCodes.Ldarg_1);
                ilS.Emit(OpCodes.Stfld, fState);
                ilS.Emit(OpCodes.Ret);
                _setState = (Action<LightingEngine, int>)dmSet.CreateDelegate(typeof(Action<LightingEngine, int>));
            }
            if (fLights != null)
            {
                var dmL = new DynamicMethod("GetLeLights", typeof(IList), new[] { typeof(LightingEngine) },
                    typeof(VanillaLightThrottle).Module, skipVisibility: true);
                var ilL = dmL.GetILGenerator();
                ilL.Emit(OpCodes.Ldarg_0);
                ilL.Emit(OpCodes.Ldfld, fLights);
                ilL.Emit(OpCodes.Ret);
                _getPerFrameLights = (Func<LightingEngine, IList>)dmL.CreateDelegate(typeof(Func<LightingEngine, IList>));
            }
        }
        catch
        {
            _getState = null;
            _setState = null;
            _getPerFrameLights = null;
        }
    }

    private static void OnProcessArea(AreaOrig orig, LightingEngine self, Rectangle area)
    {
        if (LightingSystem.AlbedoModeActive && _getState != null && _setState != null)
        {
            int state = _getState(self);
            bool runFullCycle = (_albedoLightCycle & 3) == 0;
            if (!runFullCycle && state != 1)
            {
                // ALWAYS advance the world-layer ladder, in every mode.
                //
                // ProcessArea runs once per frame (its EngineState rotates per call), and vanilla
                // advances Main.renderCount once per call. Skipping that advance here while a
                // managed mode was active stalled the ladder 4x: RenderWater fell from 15 Hz to
                // 3.75 Hz (PrepareDraw is its scrolling-cache clock), and Main.RenderBackground /
                // RenderTiles / RenderWalls could only reach ShouldIntercept every 4th frame - up
                // to 66 ms of extra latency for a camera-drift strip or a world edit. In managed
                // modes ShouldIntercept already suppresses the layer draws it does not want in
                // O(1) and the dispatcher refuses redundant passes, so running the ladder at its
                // true rate costs nothing and fixes both.
                Main.renderCount = (Main.renderCount + 1) % 4;
                if (state == 0 && Main.mapDelay > 0) Main.mapDelay--;
                if (state == 3)
                {
                    _getPerFrameLights?.Invoke(self)?.Clear();
                    _albedoLightCycle++;
                }
                _setState(self, (state + 1) % 4);
                return;
            }
            if (state == 3) _albedoLightCycle++;
        }
        orig(self, area);
    }
}
