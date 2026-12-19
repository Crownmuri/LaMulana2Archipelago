using L2Flag;

namespace LaMulana2Archipelago.Managers
{
    /// <summary>
    /// NPC door shuffle: lets Alsedana hand over his item (LocationID.AlsedanaItem)
    /// wherever his room was placed.
    ///
    /// His talk (sheet 2, "alsedana") only reaches the item row "2nd-5" when the story
    /// flag (3,36) "alsedana" is 2. Nothing in his script sets that. A FlagWatcher named
    /// "getBeherit" sets it, and it only exists under fieldChecker/f01/On, so it runs only
    /// in Village of Departure (field01):
    ///   (3,11) guardian01 (Vritra) >= 4  &amp;&amp;  (3,36) &lt;= 1   →  (3,36) = 2
    /// In vanilla his room is in field01, so you always pass the watcher before you talk
    /// to him after Vritra. With his door shuffled into another field, you can go from
    /// Vritra straight to his room without entering field01. He then keeps the "go
    /// defeat Vritra" branch (3,36)==1 and the item never comes.
    ///
    /// We apply the same rule from anywhere: when either input flag is written, and on
    /// every scene load (covers saves made before this fix). Like the watcher, it only
    /// moves (3,36) forward from 0/1, so the post-item value 3 is never touched.
    /// Only active with npc_entrances; vanilla door layouts keep the vanilla watcher.
    /// </summary>
    public static class AlsedanaStorySync
    {
        private const int StorySheet = 3;
        private const int VritraFlag = 11;         // (3,11) "guardian01": 4+ = ankh used / Vritra down
        private const string VritraFlagName = "guardian01";
        private const int AlsedanaFlag = 36;       // (3,36) "alsedana": 1 = met, 2 = item talk ready, 3 = done

        /// <summary>Numeric flag write (setFlagData by number, or addFlag).</summary>
        public static void OnNumericFlagWrite(L2FlagSystem flagSys, int seet, int flag)
        {
            if (!NpcDoorManager.Enabled) return;
            if (seet == StorySheet && (flag == VritraFlag || flag == AlsedanaFlag))
                Apply(flagSys);
        }

        /// <summary>Named flag write: the guardian state is written as setFlagData(3, "guardian01", n).</summary>
        public static void OnNamedFlagWrite(L2FlagSystem flagSys, int seet, string name)
        {
            if (!NpcDoorManager.Enabled) return;
            if (seet == StorySheet && name == VritraFlagName)
                Apply(flagSys);
        }

        /// <summary>Called from Plugin.OnSceneLoaded.</summary>
        public static void NotifySceneLoaded()
        {
            if (!NpcDoorManager.Enabled) return;
            var sys = UnityEngine.Object.FindObjectOfType<L2Base.L2System>();
            Apply(sys?.getFlagSys());
        }

        private static void Apply(L2FlagSystem flagSys)
        {
            if (flagSys == null) return;

            short vritra = 0, alsedana = 0;
            flagSys.getFlag(StorySheet, VritraFlag, ref vritra);
            flagSys.getFlag(StorySheet, AlsedanaFlag, ref alsedana);
            if (vritra >= 4 && alsedana <= 1)
            {
                flagSys.setFlagData(StorySheet, AlsedanaFlag, 2);
                Plugin.Log.LogInfo($"[Alsedana] Vritra ({StorySheet},{VritraFlag})={vritra} " +
                    $"→ ({StorySheet},{AlsedanaFlag})=2 (item talk ready)");
            }
        }
    }
}
