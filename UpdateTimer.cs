using System;
using System.Reflection;
using Microsoft.Xna.Framework;
using MonoMod.RuntimeDetour;
using Terraria;

namespace RadianceCascadesTML;

/// <summary>
/// Times Main.DoUpdate - the half of the frame that DoDraw does not cover.
///
/// WHY THIS EXISTED NOWHERE BEFORE
///   Cpu_TotalFrame only wraps Main.DoDraw, so every "frame budget" this mod has ever printed
///   was a DRAW budget. Measured on a 2560x1494 world the whole draw is ~1.4 ms, and the world
///   render-target block inside it is ~0.43 ms. If a 24 ms CPU number still exists, it cannot
///   be in the draw path at all - the only remaining candidate is the update half (lighting
///   engine, NPC/item/dust update, liquid settling, netcode), which had no timer. So the
///   question "where else can we save CPU" had no answer that could be checked against a
///   number. This is that number.
///
/// WHY A DETOUR RATHER THAN A tML HOOK
///   DoUpdate(ref GameTime) is not guaranteed to have an On_Main event in every tML build we
///   target; a MonoMod detour does not care. It is a pure observer: the original is always
///   called, in a finally, so it can never change game behaviour.
/// </summary>
internal static class UpdateTimer
{
    private static bool _installed;
    private static Hook _hook;

    /// <summary>Calls observed since install. Printed next to the timing: if this does not track
    /// the frame count, the detour is not catching the real call and the number means nothing.</summary>
    internal static long Calls;

    private delegate void DoUpdateOrig(Main self, GameTime gameTime);
    private delegate void DoUpdateHook(DoUpdateOrig orig, Main self, GameTime gameTime);

    internal static void Install(Action<string> log)
    {
        if (_installed) return;
        _installed = true;
        try
        {
            // Hook the OVERRIDE that FNA calls exactly once per frame, not DoUpdate(ref GameTime):
            // that one reported 158,075,138 calls over 11,911 frames (13k per frame), i.e. the
            // detour was being entered from somewhere wildly more often than once per frame, and
            // the resulting average was meaningless. Update(GameTime) has no ref parameter and no
            // other caller, and the call counter in [stat] makes that checkable.
            MethodInfo target = typeof(Main).GetMethod("Update",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                null, new[] { typeof(GameTime) }, null);
            if (target == null)
            {
                log?.Invoke("[upd] Main.Update(GameTime) not found - update-side time stays unmeasured");
                return;
            }
            _hook = new Hook(target, (DoUpdateHook)OnDoUpdate);
            log?.Invoke($"[upd] timing {target.DeclaringType?.Name}.{target.Name}(GameTime) " +
                        $"il={target.GetMethodBody()?.GetILAsByteArray()?.Length ?? -1}B");
        }
        catch (Exception e)
        {
            log?.Invoke("[upd] install failed, update time unavailable: " + e.Message);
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

    private static void OnDoUpdate(DoUpdateOrig orig, Main self, GameTime gameTime)
    {
        long t0 = RcProfiler.Stamp();
        try { orig(self, gameTime); }
        finally
        {
            Calls++;
            RcProfiler.RecordUpdateTicks(RcProfiler.Stamp() - t0);
        }
    }
}
