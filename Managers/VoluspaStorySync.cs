using L2Flag;

namespace LaMulana2Archipelago.Managers
{
    /// <summary>
    /// NPC door shuffle: lets Voluspa reach her Kujata-ankh conversation wherever she
    /// and Frey were placed.
    ///
    /// Her talk (sheet f02-1) only picks the ankh branch ("3rd" / "3rd-2", which set
    /// (3,12)=1) from story flags that two room-local FlagWatchers in Annwfn (field02)
    /// write. Neither is in her talk script:
    ///   * "FlagWatcher" at (102,-226), her own room:
    ///       (6,38)==1 &amp;&amp; (3,34)>=1  → (6,38)=2   (met her, then talked to Frey)
    ///   * "FlagWatcherQueenCome" at (-876,273), Frey's room:
    ///       (3,35)>=2 &amp;&amp; (6,60)==0  → (6,60)=1   (Frey done before meeting her)
    /// In vanilla you always stand in those rooms when you talk to them. Once their
    /// doors are shuffled you may never pass through them again, so she stays on
    /// the "curse" branch and the ankh never appears.
    ///
    /// We apply both rules from anywhere: when any of their input flags is written,
    /// and on every scene load (for saves made before this fix). Both rules only move
    /// a flag forward from a single value, the same way the watchers do.
    /// Only active with npc_entrances; vanilla door layouts keep the vanilla watchers.
    /// </summary>
    public static class VoluspaStorySync
    {
        private const int StorySheet = 3;
        private const int FreyrTalkFlag = 34;   // (3,34): Frey talked to (1), pendant delivered (2)
        private const int FreyrStateFlag = 35;  // (3,35): Freyr/Freyja story state

        private const int VoluspaSheet = 6;
        private const int VoluspaStateFlag = 38; // (6,38): 1 = met, 2 = ankh talk ready, 3 = done
        private const int QueenComeFlag = 60;    // (6,60): 1 = ankh talk ready (met after Frey), 2 = done

        /// <summary>Numeric flag write (setFlagData by number, or addFlag).</summary>
        public static void OnNumericFlagWrite(L2FlagSystem flagSys, int seet, int flag)
        {
            if (!NpcDoorManager.Enabled) return;
            bool input = (seet == StorySheet && (flag == FreyrTalkFlag || flag == FreyrStateFlag))
                      || (seet == VoluspaSheet && flag == VoluspaStateFlag);
            if (input)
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

            short voluspa = 0, freyrTalk = 0;
            flagSys.getFlag(VoluspaSheet, VoluspaStateFlag, ref voluspa);
            flagSys.getFlag(StorySheet, FreyrTalkFlag, ref freyrTalk);
            if (voluspa == 1 && freyrTalk >= 1)
            {
                flagSys.setFlagData(VoluspaSheet, VoluspaStateFlag, 2);
                Plugin.Log.LogInfo($"[Voluspa] Frey talked to ({StorySheet},{FreyrTalkFlag})={freyrTalk} " +
                    $"→ ({VoluspaSheet},{VoluspaStateFlag})=2 (Kujata ankh talk ready)");
            }

            short freyrState = 0, queenCome = 0;
            flagSys.getFlag(StorySheet, FreyrStateFlag, ref freyrState);
            flagSys.getFlag(VoluspaSheet, QueenComeFlag, ref queenCome);
            if (freyrState >= 2 && queenCome == 0)
            {
                flagSys.setFlagData(VoluspaSheet, QueenComeFlag, 1);
                Plugin.Log.LogInfo($"[Voluspa] Freyr state ({StorySheet},{FreyrStateFlag})={freyrState} " +
                    $"→ ({VoluspaSheet},{QueenComeFlag})=1 (Kujata ankh talk ready)");
            }
        }
    }
}
