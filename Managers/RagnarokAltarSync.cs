using L2Flag;

namespace LaMulana2Archipelago.Managers
{
    /// <summary>
    /// Switches the Altar (fieldP01) to its post-Ragnarok version, the one with
    /// the Secret Treasure of Life, without needing a trip through Immortal
    /// Battlefield.
    ///
    /// Vanilla chain:
    ///   * Heimdall kill → (3,86) "ragnarok" = 1.
    ///   * "ragnarok" FlagWatcher: (3,86)==1 &amp; (7,93)==0 → (7,93)=1, (7,92)=3.
    ///     The rando adds (3,14)&gt;=2 so the rescue event can't fire before
    ///     Jormungand's Ankh exists. Once (7,93)&gt;=1 the altar runs the rescue
    ///     drama, Indra no longer offers the Ankh, and "ItemSym Secret Treasure"
    ///     spawns on (2,50)==0 &amp; (7,93)&gt;=1.
    ///   * That watcher sits under fieldChecker/f03/On, which is only active in
    ///     field03, so it only ever runs in Immortal Battlefield. In vanilla
    ///     both altar doors are in IB, so you always pass through it. Under
    ///     entrance randomizer you often don't, and the Secret Treasure never
    ///     appears.
    ///
    /// Gate: (3,86)&gt;=1 &amp; (7,93)==0 &amp; ((7,61)&gt;=1 | (3,14)&gt;=1).
    /// (7,61) "E4_ankh" is set to 1 by Indra ("I shall call upon the Ankh of
    /// Jormungand!"). From then on IB's own "ankh" watcher spawns the Ankh
    /// ((7,61)=2, (3,14)=1) on the next IB visit no matter what (7,93) is, so
    /// the rando's softlock guard still holds. (3,14)&gt;=1 covers saves where the
    /// Ankh is already up or Jormungand is dead; Indra's "you lie" branch for a
    /// dead Jormungand never writes (7,61).
    ///
    /// Timing: this runs on every scene load, which happens before the new
    /// scene's objects run Start(), so the altar loads straight into the right
    /// version. Live flag writes are ignored while inside fieldP01: talking to
    /// Indra sets (7,61) mid-visit, and the altar should only change on the
    /// next visit, not in the middle of the conversation.
    /// </summary>
    public static class RagnarokAltarSync
    {
        private const string AltarScene = "fieldP01";

        private const int RagnarokSheet = 3, RagnarokFlag = 86;   // "ragnarok"
        private const int JormSheet = 3, JormFlag = 14;           // "guardian04"
        private const int AnkhSheet = 7, AnkhFlag = 61;           // "E4_ankh"
        private const int RescueSheet = 7, RescueFlag = 93;       // "resuQ2" — post-Ragnarok altar
        private const int DeviceSheet = 7, DeviceFlag = 92;       // "resuQ1" — vanilla sets 3 alongside

        private static string _currentScene = string.Empty;

        /// <summary>Called from Plugin.OnSceneLoaded.</summary>
        public static void NotifySceneLoaded(string sceneName)
        {
            if (!string.IsNullOrEmpty(sceneName) && sceneName.StartsWith("field"))
                _currentScene = sceneName;

            var sys = UnityEngine.Object.FindObjectOfType<L2Base.L2System>();
            if (sys == null) return;
            Apply(sys.getFlagSys(), "scene load " + sceneName);
        }

        /// <summary>
        /// Numeric flag write (setFlagData or addFlag). Filters internally to
        /// the gate flags and does nothing while inside the altar.
        /// </summary>
        public static void OnNumericFlagWrite(L2FlagSystem flagSys, int seet, int flag)
        {
            bool relevant = (seet == RagnarokSheet && flag == RagnarokFlag)
                         || (seet == AnkhSheet && flag == AnkhFlag)
                         || (seet == JormSheet && flag == JormFlag);
            if (!relevant) return;
            if (_currentScene == AltarScene) return; // takes effect on the next altar visit
            Apply(flagSys, $"flag write ({seet},{flag})");
        }

        private static void Apply(L2FlagSystem flagSys, string source)
        {
            if (flagSys == null) return;

            short ragnarok = 0, rescue = 0, ankh = 0, jorm = 0;
            flagSys.getFlag(RagnarokSheet, RagnarokFlag, ref ragnarok);
            if (ragnarok < 1) return;                       // Heimdall not down

            flagSys.getFlag(RescueSheet, RescueFlag, ref rescue);
            if (rescue != 0) return;                        // already post-Ragnarok — never rewrite

            flagSys.getFlag(AnkhSheet, AnkhFlag, ref ankh);
            flagSys.getFlag(JormSheet, JormFlag, ref jorm);
            if (ankh < 1 && jorm < 1) return;               // Indra hasn't called the Ankh yet

            flagSys.setFlagData(RescueSheet, RescueFlag, 1);
            flagSys.setFlagData(DeviceSheet, DeviceFlag, 3);
            Plugin.Log.LogInfo(
                $"[RAGNAROK] {source}: (3,86)={ragnarok} (7,61)={ankh} (3,14)={jorm} → " +
                $"set (7,93)=1, (7,92)=3 (altar now post-Ragnarok)");
        }
    }
}
