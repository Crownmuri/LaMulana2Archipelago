using System;
using HarmonyLib;
using L2Base;
using L2Flag;
using L2MobTask;
using L2Task;

namespace LaMulana2Archipelago.Patches
{
    /// <summary>
    /// Fixes the ceiling "HoleSwitch" softlock you get when the screen changes
    /// while the switch is still retracting (e.g. IB C-0, hit from below with the
    /// Flare Gun and then leaving the room).
    ///
    /// Every HoleSwitch in the game is an <c>AnimatorController</c> with the same
    /// shape (decoded from level2/5/8/12):
    ///   CheckFlags  (s,f) &gt;= 1    — set by the WeaponHitArea on hit
    ///   ActionFlags (s,f) = 2  [+ a sheet-1 chime flag]
    ///   autoFinish  = true
    /// The wall/ladder it opens checks (s,f) &gt;= 2 (IB C-0: HoleSwitch (7,2),
    /// C0slide waits on (7,2)&gt;=2).
    ///
    /// ActionFlags are only written by <c>ActionCharacterFarst</c> case 2, once the
    /// "Open" animation has finished. A VIEW-scoped task stops ticking as soon as
    /// the current view leaves its room. When the view moves (leaving or coming
    /// back) or the scene reloads, <c>resetActionCharacter</c> runs. It sees
    /// CheckFlags (s,f)&gt;=1 true and, because of autoFinish, jumps straight to the
    /// finished pose (sta=3). That skips the ActionFlags. (s,f) is stuck at 1 for
    /// good: the switch shows as pressed and can't be hit again, and the wall
    /// never moves.
    ///
    /// Fix: after the reset, if a HoleSwitch landed in the finished state while
    /// its own flag is still below the ActionFlags value, apply the ActionFlags
    /// it skipped. This only fires in that interrupted state. A completed switch
    /// already holds the value, and an un-hit switch fails CheckFlags.
    ///
    /// Deliberately not generic. ~150 other autoFinish AnimatorControllers have
    /// the same "action advances own check flag" shape (shellhorn calls,
    /// roomguarders, boss intros, DLC story steps). Fast-forwarding those on room
    /// re-entry could skip or double-fire cutscenes.
    /// </summary>
    [HarmonyPatch(typeof(AnimatorController), nameof(AnimatorController.resetActionCharacter))]
    internal static class HoleSwitchInterruptedActionPatch
    {
        private const string HoleSwitchName = "HoleSwitch";
        private const int StaFinished = 3;

        private static readonly AccessTools.FieldRef<MoveCharacterBase, int> Sta =
            AccessTools.FieldRefAccess<MoveCharacterBase, int>("sta");

        private static readonly AccessTools.FieldRef<L2TaskSystemBase, L2System> Sys =
            AccessTools.FieldRefAccess<L2TaskSystemBase, L2System>("sys");

        static void Postfix(AnimatorController __instance)
        {
            try
            {
                if (__instance == null || __instance.gameObject.name != HoleSwitchName)
                    return;
                if (!__instance.autoFinish || Sta(__instance) != StaFinished)
                    return;

                L2FlagBoxEnd[] actions = __instance.ActionFlags;
                if (actions == null || actions.Length == 0)
                    return;

                L2System sys = Sys(__instance);
                if (sys == null)
                    return;

                // The switch's own flag is the ActionFlag that assigns a value to
                // a flag CheckFlags reads.
                L2FlagBoxEnd own = FindOwnFlagAction(__instance.CheckFlags, actions);
                if (own == null)
                    return;

                short cur = 0;
                if (!sys.getFlagSys().getFlag(own.seet_no1, own.flag_no1, ref cur))
                    return;
                if (cur >= own.data)
                    return; // action already ran (normal completed switch)

                Plugin.Log.LogInfo(
                    $"[HoleSwitch] interrupted retract: ({own.seet_no1},{own.flag_no1})={cur} " +
                    $"< {own.data}, applying skipped ActionFlags");
                sys.setEffectFlag(actions);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[HoleSwitch] catch-up failed: {ex.Message}");
            }
        }

        private static L2FlagBoxEnd FindOwnFlagAction(L2FlagBoxParent[] check, L2FlagBoxEnd[] actions)
        {
            if (check == null)
                return null;
            foreach (L2FlagBoxEnd a in actions)
            {
                if (a == null || a.calcu != CALCU.EQR)
                    continue;
                foreach (L2FlagBoxParent p in check)
                {
                    if (p?.BOX == null)
                        continue;
                    foreach (L2FlagBox b in p.BOX)
                    {
                        if (b != null && b.seet_no1 == a.seet_no1 && b.flag_no1 == a.flag_no1)
                            return a;
                    }
                }
            }
            return null;
        }
    }
}
