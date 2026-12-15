using HarmonyLib;
using LaMulana2Archipelago.Managers;

namespace LaMulana2Archipelago.Patches
{
    /// <summary>
    /// Detects a committed gate transition so walked entrances can be reported
    /// to the tracker (EntranceVisitReporter).
    ///
    /// AnchorGateZ.Farst is a state machine on the private <c>sta</c> field:
    /// 0 idle -> (1 zoom) -> 2 wipe -> 3 waiting for the async load -> 0. The
    /// 3 -> 0 edge is the single point where the gate applies its gateFlags and
    /// calls setAsyncScene(true), i.e. the transition really happened. The only
    /// other write of 0 is the 255 (player left the rect) reset, which never
    /// starts from 3. Covers scene gates, soul gates, late-spawned NPC escapes
    /// and the cloned AP escape doors alike, since all of them are AnchorGateZ.
    /// </summary>
    [HarmonyPatch(typeof(AnchorGateZ), nameof(AnchorGateZ.Farst))]
    internal static class EntranceVisitPatch
    {
        private static readonly AccessTools.FieldRef<AnchorGateZ, int> Sta =
            AccessTools.FieldRefAccess<AnchorGateZ, int>("sta");

        static void Prefix(AnchorGateZ __instance, out int __state)
        {
            __state = Sta(__instance);
        }

        static void Postfix(AnchorGateZ __instance, int __state)
        {
            if (__state != 3 || Sta(__instance) != 0) return;
            SceneRandomizer.Instance?.OnGateTransitionFired(__instance);
            NpcDoorManager.OnGateFired(__instance);
        }
    }
}
