using LaMulana2Archipelago.Archipelago;

namespace LaMulana2Archipelago.Managers
{
    /// <summary>
    /// Reports the field the player is in so the tracker can switch to that
    /// area's individual map tab. The value is the Unity scene name of the field
    /// ("field00".."field15", "fieldL00", "fieldEx1", "fieldEden", ...). The
    /// tracker maps scene name to tab and ignores names it doesn't know.
    ///
    /// Boss arenas ("fieldBoss", "fieldBossL") are not reported, so the tracker
    /// stays on the area the guardian was entered from. Title, ending and other
    /// non-field scenes are skipped as well.
    ///
    /// Online: datastorage key lamulana2_current_field_{team}_{slot} (string).
    /// Offline: UAT variable current_field.
    /// </summary>
    internal static class CurrentFieldReporter
    {
        private static string _current;

        /// <summary>Last reported field, re-sent when the AP session (re)attaches.</summary>
        public static string Current => _current;

        /// <summary>Called from Plugin.OnSceneLoaded.</summary>
        public static void NotifySceneLoaded(string sceneName)
        {
            if (string.IsNullOrEmpty(sceneName)) return;

            // Back on the title: forget the field so loading a save into the
            // same field still reports it.
            if (sceneName == "title")
            {
                _current = null;
                return;
            }

            if (!sceneName.StartsWith("field")) return;
            if (sceneName.StartsWith("fieldBoss")) return;
            if (sceneName == _current) return;

            _current = sceneName;
            Plugin.Log.LogInfo($"[CurrentField] Entered {sceneName}");
            ArchipelagoClientProvider.Client?.RecordCurrentField(sceneName);
            UAT.UATServer.SetCurrentField(sceneName);
        }
    }
}
