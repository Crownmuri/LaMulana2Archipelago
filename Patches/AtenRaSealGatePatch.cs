using HarmonyLib;
using L2Base;
using LaMulana2Archipelago.Managers;

namespace LaMulana2Archipelago.Patches
{
    /// <summary>
    /// Gate of the Dead start: Aten-Ra A's door is sealed by the four Wedjat
    /// seals (GateOfTheDeadStart) until every white pedestal has been used.
    ///
    /// ShopGateScript.Farst only looks for the player entering while idle
    /// (sta 0: player inside GateWidth x GateHeight + up). While sealed we skip
    /// exactly that state, so the door cannot be entered at all. Keyed on the
    /// door's talk sheet "f11-4" rather than the object, so it also covers the
    /// room's NPC-door-shuffle clones (NpcRoomGate sets sheetName per variant).
    /// </summary>
    [HarmonyPatch(typeof(ShopGateScript), nameof(ShopGateScript.Farst))]
    internal static class AtenRaSealGatePatch
    {
        private static readonly AccessTools.FieldRef<ShopGateScript, int> Sta =
            AccessTools.FieldRefAccess<ShopGateScript, int>("sta");

        static bool Prefix(ShopGateScript __instance, ref bool __result)
        {
            if (!GateOfTheDeadStart.Active || __instance.sheetName != GateOfTheDeadStart.AtenRaSheet)
                return true;
            if (Sta(__instance) != 0)
                return true;

            L2System sys = SceneRandomizer.Instance != null ? SceneRandomizer.Instance.System : null;
            if (sys == null || !GateOfTheDeadStart.AtenRaSealed(sys))
                return true;

            __result = true; // stay registered, just never start the entry
            return false;
        }
    }
}
