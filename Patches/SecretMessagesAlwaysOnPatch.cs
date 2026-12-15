using HarmonyLib;

namespace LaMulana2Archipelago.Patches
{
    /// <summary>
    /// NPC door shuffle: keeps the "hidden messages" software combo permanently on.
    ///
    /// Icefire Treetop's eight flash tablet rooms ("TalkGate f1".."f8", sheets
    /// flash1-8) are shuffled NPC rooms, and each switches between an empty
    /// variant and its message on <c>(0,44) "hiddenMes"</c>. Vanilla only sets that
    /// flag in <c>NewPlayer.checkEquipSoft</c>, from software combination #6
    /// (<c>secretMsgOn</c>), and clears it again whenever the combo isn't equipped.
    /// A flash room can now sit behind any door, so the combo is forced on and the
    /// tablets always show their information.
    ///
    /// checkEquipSoft re-runs on every equip change and writes (0,44) both ways, so
    /// the postfix re-asserts it after each run.
    /// </summary>
    [HarmonyPatch(typeof(NewPlayer), nameof(NewPlayer.checkEquipSoft))]
    internal static class SecretMessagesAlwaysOnPatch
    {
        /// <summary>Set from slot_data npc_entrances; cleared on disconnect.</summary>
        public static bool Enabled;

        private static void Postfix(NewPlayer __instance)
        {
            if (!Enabled)
                return;

            Traverse.Create(__instance).Field("secretMsgOn").SetValue(true);
            Traverse.Create(__instance).Field("sys").GetValue<L2Base.L2System>()?.setFlagData(0, 44, 1);
        }
    }
}
