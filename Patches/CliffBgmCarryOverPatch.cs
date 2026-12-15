using HarmonyLib;

namespace LaMulana2Archipelago.Patches
{
    /// <summary>
    /// Cliff (fieldP02) plays the BGM of the field you came from, quieter.
    ///
    /// Vanilla Cliff's BaseBGMObject hard-codes Immortal Battlefield's tracks
    /// (24@0.2, 49@0, 44@0; IB itself is 24@1.0, 49@0, 44@0). The vanilla route is
    /// IB → Cavern (fieldP00, its own music 25) → Cliff, so it "remembers" IB across
    /// the Cavern. With entrances randomized, the Cavern/Cliff doors can lead
    /// anywhere, and IB music there makes no sense.
    ///
    /// Fix: remember the tracks of the last BaseBGMObject from any scene other than
    /// Cavern/Cliff. When Cliff's object calls setBaseBGM, its tracks are swapped for
    /// those, scaled by Cliff's vanilla 0.2 ratio. In vanilla routing the remembered
    /// field is IB, so the result is identical to vanilla. If nothing has been
    /// remembered yet (e.g. the first field since launch), vanilla is kept.
    /// </summary>
    [HarmonyPatch(typeof(MusicManager), nameof(MusicManager.setBaseBGM))]
    internal static class CliffBgmCarryOverPatch
    {
        private const string CliffScene = "fieldP02";
        private const string CavernScene = "fieldP00";

        // Cliff's main track is 0.2 against IB's 1.0.
        private const float CliffVolumeScale = 0.2f;

        private static BaseBGMObject.BaseMusicTracks[] _lastTracks;
        private static string _lastScene;

        static void Prefix(BaseBGMObject baseobj)
        {
            try
            {
                if (baseobj == null || baseobj.bgmTracks == null) return;
                string scene = baseobj.gameObject.scene.name;

                if (scene == CliffScene)
                {
                    if (_lastTracks == null) return;

                    var tracks = new BaseBGMObject.BaseMusicTracks[_lastTracks.Length];
                    for (int i = 0; i < tracks.Length; i++)
                    {
                        tracks[i].musicNo = _lastTracks[i].musicNo;
                        tracks[i].startVolume = _lastTracks[i].startVolume * CliffVolumeScale;
                    }
                    baseobj.bgmTracks = tracks;
                    Plugin.Log.LogInfo($"[BGM] Cliff using {_lastScene}'s BGM at {CliffVolumeScale:0.##}x volume");
                    return;
                }

                // Cavern has its own music but is "transparent": vanilla Cliff
                // carries the field before it (IB), not Cavern's track.
                if (scene == CavernScene || baseobj.bgmTracks.Length == 0) return;

                _lastTracks = (BaseBGMObject.BaseMusicTracks[])baseobj.bgmTracks.Clone();
                _lastScene = scene;
            }
            catch (System.Exception e)
            {
                Plugin.Log.LogWarning($"[BGM] CliffBgmCarryOverPatch failed: {e.Message}");
            }
        }
    }
}
