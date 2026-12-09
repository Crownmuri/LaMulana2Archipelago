using L2Flag;

namespace LaMulana2Archipelago.Managers
{
    /// <summary>
    /// Stops Nidhogg and Cetus respawning when the player leaves through the
    /// exit the fight opens and comes straight back (gate / ladder rando).
    ///
    /// Each boss has a room-state flag: 0 = not fought yet, 1 = fight running,
    /// 2 = done. The kill does not write 2. Only FlagWatchers on the screen
    /// past the boss's exit do that:
    ///
    ///   Nidhogg (field00 / RoY): the boss shadow "f00 D0 call Nidhogg" spawns on
    ///   (4,58) == 1. The kill sets (4,5)=1, (4,3)=1, (1,11)=1. Only the D1
    ///   watchers set (4,58)=2: "FlagWatcher (1)" on (4,5)==1 &amp;&amp; (4,58)==1,
    ///   and "FlagWatcherRG (2)" on (4,49)==0 &amp;&amp; (4,5)>=1.
    ///
    ///   Cetus (field03 / IB): "f03 D0 call Roomguardian" spawns on
    ///   (7,58) &lt;= 1 &amp;&amp; (7,3) >= 1. The kill sets (7,58)=1, (1,11)=1. Only
    ///   the "FlagWatcherRG" objects in E0 and G0 set (7,58) from 1 to 2.
    ///
    /// In vanilla, the gate and the ladder lead onto those screens, so the 2
    /// always gets written. When the exit is randomized it leads to another
    /// field instead, the state stays at 1, and the spawn check passes again on
    /// the way back. We do the same commit on every scene load. This runs before
    /// the boss shadow's first startflag check, so the boss never respawns.
    ///
    /// The commit only moves 1 to 2 after a real kill. It never fires before
    /// the fight (state 0) or during it (Nidhogg needs (4,5) set; Cetus's state
    /// only reaches 1 from the kill), so it can't skip a fight.
    /// </summary>
    public static class MinibossStateCommitSync
    {
        private const short Running = 1;
        private const short Done = 2;

        // Nidhogg: state (4,58), killed (4,5).
        private const int NidhoggSheet = 4;
        private const int NidhoggStateFlag = 58;
        private const int NidhoggKilledFlag = 5;
        private const int NidhoggAftermathFlag = 49;

        // Cetus: state (7,58). The kill itself writes 1.
        private const int CetusSheet = 7;
        private const int CetusStateFlag = 58;

        /// <summary>Called from Plugin.OnSceneLoaded.</summary>
        public static void NotifySceneLoaded()
        {
            var sys = UnityEngine.Object.FindObjectOfType<L2Base.L2System>();
            if (sys == null) return;

            var flagSys = sys.getFlagSys();
            if (flagSys == null) return;

            short killed = 0;
            flagSys.getFlag(NidhoggSheet, NidhoggKilledFlag, ref killed);
            if (killed >= 1)
            {
                Commit(flagSys, NidhoggSheet, NidhoggStateFlag, "Nidhogg");
                CommitNidhoggAftermath(flagSys);
            }

            Commit(flagSys, CetusSheet, CetusStateFlag, "Cetus");
        }

        /// <summary>
        /// The other half of D1's "FlagWatcherRG (2)": (4,49)==0 &amp;&amp; (4,5)>=1
        /// sets (4,49)=1. (4,49) is "afterRG2", which the flag table describes as
        /// "small enemies appear after Nidhogg is defeated". Its only reader is the
        /// sharedassets2 shadow "f00 D0 after Nidhogg" (startflag (4,49)==1),
        /// which brings the boss room's post-fight enemies in. It doesn't affect
        /// progression, but we set it so the room matches vanilla.
        /// </summary>
        private static void CommitNidhoggAftermath(L2FlagSystem flagSys)
        {
            short cur = 0;
            flagSys.getFlag(NidhoggSheet, NidhoggAftermathFlag, ref cur);
            if (cur != 0) return;

            flagSys.setFlagData(NidhoggSheet, NidhoggAftermathFlag, 1);
            Plugin.Log.LogInfo(
                $"[MINIBOSS] Nidhogg killed but ({NidhoggSheet},{NidhoggAftermathFlag}) was 0 " +
                "(D1 never visited) → set to 1");
        }

        private static void Commit(L2FlagSystem flagSys, int sheet, int flag, string boss)
        {
            short state = 0;
            flagSys.getFlag(sheet, flag, ref state);
            if (state != Running) return;

            flagSys.setFlagData(sheet, flag, Done);
            Plugin.Log.LogInfo(
                $"[MINIBOSS] {boss} killed but state ({sheet},{flag}) was still {Running} " +
                $"(left through a randomized exit) → set to {Done}");
        }
    }
}
