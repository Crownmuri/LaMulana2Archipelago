using System.Collections.Generic;
using L2Base;
using LaMulana2Archipelago.Archipelago;
using LaMulana2RandomizerShared;
using UnityEngine;

namespace LaMulana2Archipelago.Managers
{
    /// <summary>
    /// Tracker feed for mini-boss kills and fairy unlocks.
    ///
    /// Both are event-only locations in the AP world (no address), so nothing
    /// reaches the server's checked-locations list. Like guardian kills, they
    /// are mirrored to the slot-scoped datastorage key
    /// lamulana2_kill_{LocationID}_{team}_{slot} = 1, and offline to the UAT
    /// guardian_kills variable under the same LocationID name. PopTracker
    /// lights the matching boss_* toggle.
    ///
    /// Unlike guardians, every one of these leaves a permanent save flag, so
    /// the state is read from flags instead of watched as an event. A periodic
    /// poll plus a scene-load scan covers save loads, reconnects and any write
    /// path (shadow endflags go through setEffectFlag, not only setFlagData).
    ///
    /// The flags come from each boss's "call" L2TaskShadow endflag in
    /// sharedassets (written when the boss dies), checked against the flag
    /// table names:
    ///   - most mini-bosses: their *_roomguarder flag, 0 → 1 on the kill.
    ///     Some watchers later commit 2 (or more), so the test is "≥ 1".
    ///   - Kaliya (6,3) D0_ladder, Vedfolnir (8,12) B3_ladder, Vidofnir (8,16)
    ///     D5_slide, Anzu (16,3) D1_tresure: those shadows write these flags
    ///     instead. Anzu's own (16,2) is already 1 before the fight.
    ///   - Raijin and Fujin (12,22): the shadow ADDs 1 per brother, so both
    ///     are dead at 2. A watcher drops a lone 1 back to 0 if you leave.
    ///   - Angra Mainyu (15,2) A2_thunder, Ammit (15,0) B0_roomguarder.
    ///   - Fairies (3,40/41/42) fairyNOpen: weapon / treasure (Money) / key.
    /// HoM Left/Middle/Right Path are left out because each path is a chain of
    /// fights, and the data doesn't show which flag closes which path.
    /// </summary>
    public static class EventFlagTracker
    {
        private struct Entry
        {
            public LocationID Id;
            public int Sheet;
            public int Flag;
            public short Min;

            public Entry(LocationID id, int sheet, int flag, short min = 1)
            {
                Id = id; Sheet = sheet; Flag = flag; Min = min;
            }
        }

        private static readonly Entry[] Entries =
        {
            // Roots of Yggdrasil
            new Entry(LocationID.Ratatoskr1,     4,  1),  // B0_roomguarder
            new Entry(LocationID.Nidhogg,        4,  5),  // D0_roomguarder
            // Annwfn
            new Entry(LocationID.Kaliya,         6,  3),  // D0_ladder
            new Entry(LocationID.Ixtab,          6, 18),  // E3_roomguarder
            new Entry(LocationID.Heimdall,       6, 26),  // B4_roomguarder
            // Immortal Battlefield
            new Entry(LocationID.Cetus,          7, 58),  // F0_open
            new Entry(LocationID.Ratatoskr2,     7, 13),  // C2_roomguarder
            new Entry(LocationID.Svipdagr,       7, 38),  // H5_roomguarder
            // Icefire Treetop
            new Entry(LocationID.Ratatoskr3,     8,  2),  // C0_roomguarder
            new Entry(LocationID.Vedfolnir,      8, 12),  // B3_ladder
            new Entry(LocationID.Vidofnir,       8, 16),  // D5_slide
            // Divine Fortress
            new Entry(LocationID.HuginandMunin,  9,  7),  // E2_roomguarder
            // Shrine of the Frost Giants
            new Entry(LocationID.Balor,         10,  1),  // D0_roomguarder
            new Entry(LocationID.BadhbhCath,    10,  8),  // D2_roomguarder
            new Entry(LocationID.Fenrir,        10, 21),  // C6_roomguarder
            new Entry(LocationID.Tezcatlipoca,  10, 33),  // uB0_roomguarder
            // Gate of the Dead
            new Entry(LocationID.Unicorn,       11,  0),  // C0_roomguarder
            // Takamagahara Shrine
            new Entry(LocationID.Belial,        12, 14),  // A1_roomguarder
            new Entry(LocationID.RaijinandFujin,12, 22, 2), // E2_roomguarder, +1 per brother
            new Entry(LocationID.Daji,          12, 47),  // E5_roomguarder (nine-tailed fox)
            // Heaven's Labyrinth
            new Entry(LocationID.Griffin,       13,  6),  // E1_roomguarder
            new Entry(LocationID.GlasyaLabolas, 13, 10),  // D2_roomguarder
            new Entry(LocationID.Scylla,        13, 15),  // B4_roomguarder
            new Entry(LocationID.Arachne,       13, 18),  // D4_roomguarder
            // Valhalla
            new Entry(LocationID.VucubCaquix,   14,  9),  // C2_roomguarder
            new Entry(LocationID.Jalandhara,    14, 15),  // B3_roomguarder
            // Dark Star Lord's Mausoleum
            new Entry(LocationID.Ammit,         15,  0),  // B0_roomguarder
            new Entry(LocationID.AngraMainyu,   15,  2),  // A2_thunder
            new Entry(LocationID.Sekhmet,       15, 20),  // C6_roomguarder
            // Ancient Chaos
            new Entry(LocationID.Anzu,          16,  3),  // D1_tresure
            new Entry(LocationID.Kisikillillake,16, 13),  // A5_roomguarder (Lilith)
            // Eternal Prison
            new Entry(LocationID.Ratatoskr4,    18, 12),  // A4_roomguarder
            new Entry(LocationID.Hraesvelgr,    18, 30),  // uC4_roomguarder

            // Fairies
            new Entry(LocationID.WeaponFairy,    3, 40),  // fairy2Open
            new Entry(LocationID.MoneyFairy,     3, 41),  // fairy3Open (treasure fairy)
            new Entry(LocationID.KeyFairy,       3, 42),  // fairy4Open
        };

        private const float PollInterval = 1f;
        private static float nextPoll;

        // Reported to the current AP session. UAT dedups on its own (and
        // forgets on ResetRun), so it is simply re-fed on every scan.
        private static readonly HashSet<LocationID> sentToAp = new HashSet<LocationID>();

        /// <summary>Called from Plugin.Update while a seed is active and in a field.</summary>
        public static void Tick(L2System sys)
        {
            if (Time.unscaledTime < nextPoll) return;
            nextPoll = Time.unscaledTime + PollInterval;
            Scan(sys);
        }

        /// <summary>
        /// Called from Plugin.OnSceneLoaded: flags restored from a save are
        /// never written through setFlagData, so read them straight away.
        /// </summary>
        public static void NotifySceneLoaded(string sceneName)
        {
            if (sceneName == "title") return;
            if (!ArchipelagoClient.SeedLoaded) return;
            Scan(UnityEngine.Object.FindObjectOfType<L2System>());
        }

        /// <summary>A new or resumed AP session: resend everything the flags show.</summary>
        public static void OnSessionAttached()
        {
            sentToAp.Clear();
            nextPoll = 0f;
        }

        public static void Reset()
        {
            sentToAp.Clear();
            nextPoll = 0f;
        }

        private static void Scan(L2System sys)
        {
            if (sys == null) return;

            var client = ArchipelagoClientProvider.Client;
            bool uat = UAT.UATServer.Running;
            bool ap = client != null && ArchipelagoClient.Authenticated;
            if (!uat && !ap) return;

            for (int i = 0; i < Entries.Length; i++)
            {
                var e = Entries[i];
                if (ap && sentToAp.Contains(e.Id) && !uat) continue;

                short value = 0;
                try { sys.getFlag(e.Sheet, e.Flag, ref value); }
                catch { continue; }
                if (value < e.Min) continue;

                if (ap && !sentToAp.Contains(e.Id))
                {
                    Plugin.Log.LogInfo(
                        $"[EventFlagTracker] {e.Id} done (({e.Sheet},{e.Flag})={value}), reporting to datastorage");
                    if (client.RecordBossKill(e.Id)) sentToAp.Add(e.Id);
                }

                if (uat) UAT.UATServer.AddGuardianKill(e.Id.ToString());
            }
        }
    }
}
