using HarmonyLib;
using L2Base;
using L2Flag;
using LaMulana2Archipelago.Managers;
using LaMulana2RandomizerShared;
using UnityEngine;

namespace LaMulana2Archipelago.Patches
{
    /// <summary>
    /// Enemy-drop and NPC-talk glossary checks that hold our OWN filler (coins /
    /// weights / ammo) skip the Shell Horn chip stage: the check is reported the
    /// moment the chip would appear, and the filler drops physically (enemy drops)
    /// or goes straight into the inventory (NPC talk chips), instead of
    /// spawning a chip that has to be walked to first (MonsterChipGlossaryPatch's
    /// FILLER PATH, which still covers freestanding glossary chips and grants the
    /// filler straight into the inventory on touch).
    ///
    ///   • Enemy drops — <see cref="MonsterChipDropGatePatch"/> calls
    ///     <see cref="TryDropInstead"/> instead of instantiating the chip.
    ///   • NPC talk chips ("chipN-Talk xx-yy", pre-placed and shown once the talk
    ///     sets their active flag) — <see cref="TalkChipInstantFillerPatch"/>
    ///     converts them on the first safe frame they are active.
    /// </summary>
    internal static class GlossaryInstantFiller
    {
        internal const string TalkChipPrefix = "chipN-Talk";

        /// <summary>
        /// Talk chips that keep the normal chip stage. Sakit's chip (field14
        /// `chipN-Talk 14-15`, both copies) appears far from the player once Sakit has
        /// left, so an instant drop there would land out of sight; the player walks to
        /// the chip as usual and MonsterChipGlossaryPatch's FILLER PATH grants it on touch.
        /// Charon's chip ([EPG D-2] Glossary Past The River Styx, talk71, book flag 219)
        /// likewise sits across the River Styx rather than at an NPC door, so it is a
        /// freestanding pickup, not an instant talk grant. Same for Indra's chip
        /// ([ALTAR] Glossary on Left Platform, talk11, book flag 158).
        /// </summary>
        private static readonly int[] TalkChipExcludedBookFlags = { 222, 219, 158 };

        internal static bool IsTalkChipExcluded(MonsterChipScript chip)
        {
            return System.Array.IndexOf(TalkChipExcludedBookFlags, GetBookFlag(chip)) >= 0;
        }

        private static int GetBookFlag(MonsterChipScript chip)
        {
            int chipId = Traverse.Create(chip).Field("chipId").GetValue<int>();
            return chipId > -1 ? chipId : chip.itemValue;
        }

        /// <summary>
        /// If <paramref name="loc"/> holds our own filler and isn't collected, reports
        /// the check and drops the filler at <paramref name="pos"/> — or, with
        /// <paramref name="grantDirect"/>, grants it straight into the inventory.
        /// Returns true when it did (the caller must then not show a chip).
        /// </summary>
        internal static bool TryDropInstead(L2System sys, LocationID loc, Vector3 pos, string caller,
            bool grantDirect = false)
        {
            if (sys == null || loc == LocationID.None) return false;
            if (GlossaryManager.IsLocationCollected(loc)) return false;

            var scouted = ArchipelagoClientProvider.Client?.GetItemAtLocation(430000L + (int)loc);
            if (scouted == null || !scouted.IsOwnItem || scouted.ItemName == null
                || !ItemPotPatch.TryParseReward(scouted.ItemName, out _, out _))
                return false;

            if (grantDirect)
            {
                // Straight into the inventory (popup + SFX), like a freestanding chip.
                if (!ItemGrantManager.GrantFillerReward(sys, scouted.ItemName)) return false;
            }
            else
            {
                pos.y += 1.5f; // same lift as the chip-pickup filler path
                ItemPotPatch.DropFillerAt(sys, pos, scouted.ItemName);
            }

            // Filler shows only its own pop-up on pickup: no dialog prime.
            ItemPotPatch.PotFillerDialog = true;
            CheckManager.NotifyLocation(loc);
            // Nothing in the save proves this location was taken; stamp the probe so
            // it stays collected until a rewind (same as the chip-pickup filler path).
            PersistentInventoryManager.StampLocationProbe(sys, loc);

            Plugin.Log.LogInfo($"[GLOSSARY/instant] {caller}: {loc} → {(grantDirect ? "granted" : "dropped")} {scouted.ItemName} directly");
            return true;
        }

        /// <summary>Glossary location of a chip (chipId, or itemValue for drops).</summary>
        internal static bool TryGetChipLocation(MonsterChipScript chip, out LocationID loc)
        {
            return GlossaryManager.TryGetLocation(GetBookFlag(chip), out loc);
        }
    }

    /// <summary>
    /// NPC talk chips: on the first frame a not-yet-collected talk chip is active
    /// (its talk has run), grant its own filler straight into the inventory (popup +
    /// SFX) and retire the chip — no post-talk wait, since a filler grant opens no dialog.
    /// </summary>
    [HarmonyPatch(typeof(MonsterChipScript), nameof(MonsterChipScript.groundFirst))]
    internal static class TalkChipInstantFillerPatch
    {
        static void Postfix(MonsterChipScript __instance)
        {
            if (!GlossaryManager.Enabled || __instance == null || __instance.dropItem) return;
            if (!__instance.name.StartsWith(GlossaryInstantFiller.TalkChipPrefix, System.StringComparison.Ordinal))
                return;

            try
            {
                if (Traverse.Create(__instance).Field("finished").GetValue<bool>()) return;
                if (!__instance.isItemActive()) return;
                if (GlossaryInstantFiller.IsTalkChipExcluded(__instance)) return;
                if (!GlossaryInstantFiller.TryGetChipLocation(__instance, out LocationID loc)) return;

                // No IsSafe gate here on purpose: its post-talk grace window (1 s after
                // every NPC talk) exists to keep item DIALOGS out of a talk/cutscene.
                // A filler drop opens no dialog — the coins/weights just fall and are
                // collected with their own pop-up — so it goes out immediately. Items
                // at talk chips keep the normal chip pickup and its gating.
                var sys = Traverse.Create(__instance).Field("sys").GetValue<L2System>();
                var pl = sys?.getPlayer();
                if (pl == null || sys.getPlayerHP() <= 0) return; // retry next frame

                if (!GlossaryInstantFiller.TryDropInstead(sys, loc, __instance.transform.position, "TalkChip",
                        grantDirect: true))
                    return;

                __instance.itemLabel = "Nothing";
                __instance.itemGetFlags = new L2FlagBoxEnd[0];
                Traverse.Create(__instance).Field("finished").SetValue(true);
                __instance.gameObject.SetActive(false);
            }
            catch (System.Exception ex)
            {
                Plugin.Log.LogWarning("[GLOSSARY/instant] talk chip conversion failed: " + ex.Message);
            }
        }
    }
}
