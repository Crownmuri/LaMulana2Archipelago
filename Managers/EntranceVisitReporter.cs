using System.Collections.Generic;
using LaMulana2Archipelago.Archipelago;
using LaMulana2RandomizerShared;

namespace LaMulana2Archipelago.Managers
{
    /// <summary>
    /// Reports shuffled entrances the player has walked through, so the tracker
    /// can autofill the pairing. One directed edge per report: (exit taken ->
    /// exit whose anchor it lands on), exactly the exitToExitMap entry. The
    /// tracker owns coupling, so the reverse is never added here.
    ///
    /// Online: datastorage key lamulana2_entrances_{team}_{slot}
    /// (ArchipelagoClient.RecordEntranceVisit). Offline: UAT variable
    /// entrances_visited (UATServer.AddEntranceVisit). Both take the same
    /// object shape, {"&lt;from ExitID&gt;": &lt;to ExitID&gt;}.
    /// </summary>
    internal static class EntranceVisitReporter
    {
        // Per-seed dedup. Both sinks merge idempotently, so this only saves
        // traffic; a resend after Reset is harmless.
        private static readonly HashSet<ExitID> Sent = new HashSet<ExitID>();

        /// <summary>Called when a seed's slot_data is (re)loaded.</summary>
        public static void Reset()
        {
            Sent.Clear();
        }

        public static void Report(ExitID from, ExitID to)
        {
            if (!Sent.Add(from)) return;

            Plugin.Log.LogInfo($"[Entrances] Walked {from} ({(int)from}) -> {to} ({(int)to})");
            ArchipelagoClientProvider.Client?.RecordEntranceVisit((int)from, (int)to);
            UAT.UATServer.AddEntranceVisit((int)from, (int)to);
        }
    }
}
