using HarmonyLib;

namespace LaMulana2Archipelago.Patches
{
    /// <summary>
    /// Field BGM goes silent after talking to an NPC or entering a shop, and stays silent
    /// until the next field change (seen in Immortal Battlefield at Peibalusa and Haja).
    ///
    /// Vanilla bug in MusicPlayer. Leaving a field calls fadeOut(unload: true) on its tracks,
    /// which sets unloadFlg. When the fade ends, unloadAudioData() runs, but it only clears
    /// unloadFlg if the clip is fully Loaded. If you leave before the clip finishes loading,
    /// the flag survives. Coming back doesn't clear it either: loadAudioData() skips clips
    /// that are already loaded, and play() only clears it when resuming from pause.
    ///
    /// The stale flag then fires on the track's next completed fade. A shop or talk gate
    /// fading the base volume to 0 is that fade, so the clip is unloaded mid-song. The
    /// stopped track never gets a pause flag, so leaving the gate has nothing to resume.
    ///
    /// Fix: a track that is being loaded or started from scratch drops any pending unload.
    /// </summary>
    [HarmonyPatch]
    internal static class BgmStaleUnloadFlagPatch
    {
        private static readonly AccessTools.FieldRef<MusicPlayer, bool> UnloadFlg =
            AccessTools.FieldRefAccess<MusicPlayer, bool>("unloadFlg");
        private static readonly AccessTools.FieldRef<MusicPlayer, bool> PauseFlag =
            AccessTools.FieldRefAccess<MusicPlayer, bool>("pauseflag");
        private static readonly AccessTools.FieldRef<MusicPlayer, UnityEngine.AudioSource> AuSource =
            AccessTools.FieldRefAccess<MusicPlayer, UnityEngine.AudioSource>("au_source");

        [HarmonyPatch(typeof(MusicPlayer), nameof(MusicPlayer.loadAudioData))]
        [HarmonyPrefix]
        static void LoadPrefix(MusicPlayer __instance)
        {
            UnloadFlg(__instance) = false;
        }

        // Only the fresh-start branch: play() on a track that is already playing is a no-op,
        // and must not cancel the unload of a fade-out still in progress.
        [HarmonyPatch(typeof(MusicPlayer), nameof(MusicPlayer.play))]
        [HarmonyPrefix]
        static void PlayPrefix(MusicPlayer __instance)
        {
            var au = AuSource(__instance);
            if (!PauseFlag(__instance) && au != null && !au.isPlaying)
                UnloadFlg(__instance) = false;
        }
    }
}
