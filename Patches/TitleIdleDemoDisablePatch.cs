using System;
using HarmonyLib;

namespace LaMulana2Archipelago.Patches
{
    /// <summary>
    /// Disables the title screen's idle autoplay of the Opening demo.
    ///
    /// Vanilla <c>Title.Farst</c> fades out and calls
    /// <c>loadDemoSceane("Opening")</c> once <c>title_time</c> is more than 60s old
    /// (it is reset on menu input). Leaving the game on the title screen therefore
    /// unloads it mid-way through long-running title-screen work such as the NPC
    /// door harvest. The prefix keeps <c>title_time</c> fresh every frame so the
    /// idle check never fires.
    /// </summary>
    [HarmonyPatch(typeof(Title), nameof(Title.Farst))]
    internal static class TitleIdleDemoDisablePatch
    {
        private static readonly AccessTools.FieldRef<Title, long> TitleTime =
            AccessTools.FieldRefAccess<Title, long>("title_time");

        private static void Prefix(Title __instance)
        {
            TitleTime(__instance) = DateTime.Now.Ticks;
        }
    }
}
