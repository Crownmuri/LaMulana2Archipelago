using System;
using HarmonyLib;

namespace LaMulana2Archipelago.Patches
{
    /// <summary>
    /// Holds off the title screen's idle autoplay of the Opening demo while
    /// title-screen initialization is still running.
    ///
    /// Vanilla <c>Title.Farst</c> fades out and calls
    /// <c>loadDemoSceane("Opening")</c> once <c>title_time</c> is more than 60s old
    /// (it is reset on menu input). Leaving the game on the title screen would
    /// therefore unload it mid-way through the AP connection or the NPC door
    /// harvest. While either is in progress the prefix keeps <c>title_time</c>
    /// fresh; once both are done the vanilla 60s idle timer runs again, counted
    /// from the end of initialization.
    /// </summary>
    [HarmonyPatch(typeof(Title), nameof(Title.Farst))]
    internal static class TitleIdleDemoDisablePatch
    {
        private static readonly AccessTools.FieldRef<Title, long> TitleTime =
            AccessTools.FieldRefAccess<Title, long>("title_time");

        private static void Prefix(Title __instance)
        {
            var client = Plugin.ArchipelagoClient;
            bool connecting = client != null && client.IsConnecting;
            if (connecting || Managers.NpcDoorHarvester.IsRunning)
                TitleTime(__instance) = DateTime.Now.Ticks;
        }
    }
}
