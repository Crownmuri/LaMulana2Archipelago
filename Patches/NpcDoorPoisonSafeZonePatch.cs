using HarmonyLib;
using L2Base;
using LaMulana2Archipelago.Managers;
using UnityEngine;

namespace LaMulana2Archipelago.Patches
{
    /// <summary>
    /// NPC door shuffle: no poison around the shuffled Anubis/Osiris door spots.
    ///
    /// EPD E-4 is one POISON_GUS EnvironmentSetter (-50 HP every 5 frames) that
    /// covers both NPC doors. Environments are found by <c>L2System.isWater</c>
    /// (a +z raycast from the probe point), so the postfix reports "no environment"
    /// for a poison hit inside a door spot's pocket; NewPlayer.waterCheck then
    /// takes its normal-air branch and clears the slip damage. The pockets are only
    /// registered for spots that are actually shuffled (NpcDoorManager.ApplyScene).
    /// </summary>
    [HarmonyPatch(typeof(L2System), nameof(L2System.isWater))]
    internal static class NpcDoorPoisonSafeZonePatch
    {
        private static void Postfix(ref Vector3 pos, ref uint __result, ref EnvironmentSetter envset)
        {
            if (__result == 0U || envset == null ||
                envset.environmentType != EnvironmentSetter.EnvironmentEffectType.POISON_GUS)
                return;
            if (!NpcDoorManager.IsPoisonSafe(pos))
                return;
            __result = 0U;
            envset = null;
        }
    }
}
