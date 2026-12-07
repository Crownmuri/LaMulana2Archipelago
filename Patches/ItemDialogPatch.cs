using HarmonyLib;
using L2Base;
using L2Word;
using LaMulana2Archipelago.Archipelago;
using LaMulana2Archipelago.Managers;
using System;
using System.Reflection;
using UnityEngine;

namespace LaMulana2Archipelago.Patches
{
    /// <summary>
    /// Patches the item acquisition dialog to display:
    ///   1. The AP item label instead of the internal game name.
    ///      e.g.  "Ankh Jewel" acquired.       →  "Ankh Jewel (Fafnir)" acquired.
    ///            "Map Software" acquired.      →  "Map (Village of Departure)" acquired.
    ///   2. The sending player's name appended to the suffix (AP grants only).
    ///      e.g.  "Ankh Jewel (Fafnir)" acquired from APJigsaw.
    ///
    /// How it works:
    ///   The dialog assembles three pieces in StartSwitch():
    ///     text1  =  getMojiText("system", "itemDialog1")   → opening colored quote
    ///     text2  =  getMojiText(itemSheet, itemKey)         → localized item name
    ///     text3  =  getMojiText("system", "itemDialog2")   → closing quote + " acquired."
    ///
    ///   MessString[0] must be left unchanged so icon loading and moji-text lookups
    ///   succeed.  Once StartSwitch() has run, this postfix overwrites DialogText.text
    ///   with the desired label + text3.
    ///
    ///   For AP grants:   PendingDisplayLabel / PendingSenderName are set by Plugin.Update.
    ///   For in-game ankh pickups (guardian_specific_ankhs):
    ///                    CheckManager.PendingAnkhJewelName is set by ReportLocation.
    /// </summary>
    [HarmonyPatch]
    public static class ItemDialogPatch
    {
        // ---------------------------------------------------------------
        // Set by Plugin.Update before each AP item grant.
        // ---------------------------------------------------------------
        private static string _pendingDisplayLabel;

        public static string PendingDisplayLabel
        {
            get => _pendingDisplayLabel;
            set
            {
                _pendingDisplayLabel = value;
                if (!string.IsNullOrEmpty(value))
                    LastPrimedFrame = Time.frameCount;
            }
        }

        // Frame at which PendingDisplayLabel was last set to a non-empty value.
        // Used by CheckManager to detect a stale prime leaked from a prior pickup
        // whose dialog never opened (e.g. AP placeholder chest with no dialog).
        public static int LastPrimedFrame { get; private set; } = -1;

        public static string PendingSenderName { get; set; }
        public static string PendingRecipientName { get; set; }

        /// <summary>
        /// TextMeshPro RRGGBBAA colour (no '#') for the sent item's name in the
        /// "Sent … to …" dialog, chosen from the item's AP classification flags by
        /// the send-site that primes <see cref="PendingRecipientName"/>. Null falls
        /// back to the legacy gold. Reset alongside the other pending fields.
        /// </summary>
        public static string PendingRecipientColorHex { get; set; }

        /// <summary>
        /// Icon class (progression / trap / plain) for the sent item in the
        /// "Sent … to …" dialog, resolved from the item's scouted AP flags by the
        /// send-site that primes <see cref="PendingRecipientName"/>. Authoritative for
        /// the outgoing icon — the shared
        /// <see cref="ItemDialogApItemPatch.CurrentApPickupIconClass"/> is a pickup-time
        /// static that pot deliveries don't refresh, so it can carry a stale value from a
        /// previous pickup. Reset alongside the other pending fields.
        /// </summary>
        public static ApIconClass? PendingRecipientIconClass { get; set; }

        /// <summary>
        /// Set to true when this patch has already overwritten DialogText.
        /// Checked by ItemDialogApItemPatch to avoid clobbering the result.
        /// </summary>
        public static bool DialogHandled { get; set; }

        // Cached references for retroactive dialog updates (e.g. AP items at NPCs).
        private static ItemDialogController _activeCon;
        private static L2System _activeSys;

        // ---------------------------------------------------------------
        // Boss name lookup for numbered ankh jewels.
        // ---------------------------------------------------------------
        private static readonly string[] AnkhBossNames =
        {
            "Fafnir", "Vritra", "Kujata", "Aten-Ra",
            "Jormungand", "Anu", "Surtr", "Echidna", "Hel"
        };

        private static string GetAnkhDisplayLabel(string jewel)
        {
            // "Ankh Jewel1"–"Ankh Jewel9" → "Ankh Jewel (BossName)"
            if (jewel != null
                && jewel.StartsWith("Ankh Jewel", StringComparison.Ordinal)
                && jewel.Length == 11
                && int.TryParse(jewel.Substring(10), out int idx)
                && idx >= 1 && idx <= 9)
            {
                return "Ankh Jewel (" + AnkhBossNames[idx - 1] + ")";
            }
            return null;
        }

        // ---------------------------------------------------------------
        // cellData reference captured once at construction.
        // ---------------------------------------------------------------
        private static string[][][][] _talkCellData;

        private const string OriginalEnglishSuffix = " acquired.";
        private const int Row = 11;  // "itemDialog2" row
        private const int ColEnglish = 3;
        private const int TextIndex = 1;   // [0]=color open  [1]=text  [2]=color close

        // ===============================================================
        // A) Capture cellData from L2TalkSystemDataBase after construction.
        // ===============================================================

        [HarmonyPostfix]
        [HarmonyPatch(typeof(L2TalkSystemDataBase), MethodType.Constructor)]
        private static void TalkDB_Ctor_Postfix(L2TalkSystemDataBase __instance)
        {
            if (_talkCellData != null) return;

            FieldInfo fi =
                typeof(L2TalkSystemDataBase).BaseType?
                    .GetField("cellData", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?? typeof(L2TalkSystemDataBase)
                    .GetField("cellData", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

            if (fi != null)
            {
                _talkCellData = (string[][][][])fi.GetValue(__instance);
                Plugin.Log.LogInfo("[AP] ItemDialogPatch: captured cellData.");
            }
            else
            {
                Plugin.Log.LogWarning("[AP] ItemDialogPatch: cellData not found — sender suffix disabled.");
            }
        }

        // ===============================================================
        // B) Overwrite dialog text after StartSwitch completes.
        // ===============================================================

        [HarmonyPostfix]
        [HarmonyPatch(typeof(ItemDialog), "StartSwitch")]
        private static void ItemDialog_StartSwitch_Postfix(ItemDialog __instance)
        {
            bool consumeLabel = false;
            try
            {
                // If first == true, Init() hasn't run yet and the dialog body was
                // skipped — preserve labels for the next call.
                FieldInfo firstField = FindFieldInHierarchy(typeof(ItemDialog), "first");
                if (firstField != null && (bool)firstField.GetValue(__instance))
                    return;

                consumeLabel = true;

                L2System sys = (L2System)FindFieldInHierarchy(typeof(ItemDialog), "sys")
                    ?.GetValue(__instance);

                ItemDialogController con = (ItemDialogController)AccessTools
                    .Field(typeof(ItemDialog), "con")
                    ?.GetValue(__instance);

                if (sys == null || con == null || con.DialogText == null)
                {
                    Plugin.Log.LogWarning("[AP] ItemDialogPatch: sys or con is null.");
                    return;
                }

                // Cache for retroactive updates (CheckManager may need to update
                // the dialog text after StartSwitch has already run).
                _activeCon = con;
                _activeSys = sys;

                // Priority 1: AP grant label (set by Plugin.Update).
                string label = PendingDisplayLabel;

                // Priority 2: In-game ankh jewel pickup when guardian_specific_ankhs is on.
                if (string.IsNullOrEmpty(label)
                    && GuardianSpecificAnkhPatch.GuardianSpecificAnkhsEnabled
                    && !string.IsNullOrEmpty(CheckManager.PendingAnkhJewelName))
                {
                    label = GetAnkhDisplayLabel(CheckManager.PendingAnkhJewelName);
                }

                if (string.IsNullOrEmpty(label))
                    return;

                ApplyDialogText(con, sys, label, PendingRecipientName, PendingSenderName);
                Plugin.Log.LogInfo($"[AP] Dialog label substituted: \"{label}\"");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[AP] ItemDialogPatch.StartSwitch_Postfix: {ex}");
                if (_talkCellData != null)
                    _talkCellData[0][Row][ColEnglish][TextIndex] = OriginalEnglishSuffix;
            }
            finally
            {
                if (consumeLabel)
                {
                    PendingDisplayLabel = null;
                    PendingSenderName = null;
                    PendingRecipientName = null;
                    PendingRecipientColorHex = null;
                    PendingRecipientIconClass = null;
                    CheckManager.PendingAnkhJewelName = null;
                    GuardianSoulSprite.PendingDialogSoul = -1;
                }
            }
        }

        // ===============================================================
        // B2) Shared helper: build and apply dialog text.
        // ===============================================================

        private static void ApplyDialogText(
            ItemDialogController con, L2System sys,
            string label, string recipientName, string senderName)
        {
            // Patch cellData with sender/recipient suffix before fetching text3, then restore.
            if (_talkCellData != null)
            {
                if (!string.IsNullOrEmpty(recipientName))
                {
                    _talkCellData[0][Row][ColEnglish][TextIndex] =
                        $"<line-height=50%>\nto <color=#4FFD84FF>{recipientName}</color>.<line-height=100%>";
                }
                else
                {
                    _talkCellData[0][Row][ColEnglish][TextIndex] =
                        string.IsNullOrEmpty(senderName)
                            ? OriginalEnglishSuffix
                            : $"<color=#FFD700FF><line-height=50%></color>\nacquired from <color=#4FFD84FF>{senderName}</color>.<line-height=100%>";
                }
            }

            string text3 = sys.getMojiText(true, "system", "itemDialog2", mojiScriptType.system)
                .Replace("\"", "");

            if (_talkCellData != null)
                _talkCellData[0][Row][ColEnglish][TextIndex] = OriginalEnglishSuffix;

            // Colour the sent item's name by its AP classification (progression /
            // useful / trap / filler) instead of a flat gold; fall back to gold when
            // the send-site couldn't resolve the flags (offline, unscouted).
            string sentColor = PendingRecipientColorHex ?? "FFD700FF";
            string displayPrefix = !string.IsNullOrEmpty(recipientName)
                ? $"Sent <color=#{sentColor}>"
                : "</color>";
            con.DialogText.text = displayPrefix + label + text3;
            DialogHandled = true;

            // Show custom AP icon in the dialog (StartSwitch hid it for "Nothing").
            if (ItemDialogApItemPatch.WasApPlaceholder
                && ApSpriteLoader.IsLoaded && con.Icon != null)
            {
                // Glossary entries are our own items — show the pixelated chip icon (or R Book
                // if the chip sprite hasn't been harvested yet), not the AP icon. Identified by
                // id at dialog setup (ItemDialogApItemPatch), so it survives renaming the items.
                var chip = ItemDialogApItemPatch.CurrentApPickupIsGlossary
                    ? GlossaryChipSprite.DialogIcon(ItemDialogApItemPatch.CurrentApPickupGlossaryGameId)
                    // Own trap → the icon of the item it impersonates. Not for a "Sent …
                    // to …" dialog: that is someone else's item.
                    : ItemDialogApItemPatch.CurrentApPickupTrapGameId != 0 && string.IsNullOrEmpty(recipientName)
                        ? TrapManager.DisguiseDialogIcon(ItemDialogApItemPatch.CurrentApPickupTrapGameId)
                        : null;
                // For an outgoing "Sent … to …" dialog prefer the send-site's scouted
                // icon class; the pickup-time static isn't refreshed on pot deliveries
                // and would otherwise leak a stale icon from a prior pickup. Received-item
                // dialogs (no recipient) keep the pickup static.
                ApIconClass iconClass =
                    !string.IsNullOrEmpty(recipientName) && PendingRecipientIconClass.HasValue
                        ? PendingRecipientIconClass.Value
                        : ItemDialogApItemPatch.CurrentApPickupIconClass;
                con.Icon.sprite = chip != null
                    ? chip
                    : ApSpriteLoader.GetMapSprite(iconClass);
                con.Icon.gameObject.SetActive(true);
            }

            // Guardian Soul → the guardian's glossary portrait. Own souls picked up
            // behind a placeholder resolve at dialog setup; directly granted souls
            // (network / Obliterated) open as an "Ankh Jewel" dialog and flag it.
            // A "Sent … to …" dialog is someone else's item, so never swap there.
            int soul = ItemDialogApItemPatch.CurrentApPickupSoulGameId >= 0
                ? ItemDialogApItemPatch.CurrentApPickupSoulGameId
                : GuardianSoulSprite.PendingDialogSoul;
            if (soul >= 0 && string.IsNullOrEmpty(recipientName) && con.Icon != null)
            {
                var soulIcon = GuardianSoulSprite.DialogIcon(soul);
                if (soulIcon != null)
                {
                    con.Icon.sprite = soulIcon;
                    con.Icon.gameObject.SetActive(true);
                }
            }
        }

        // ===============================================================
        // B3) Retroactive update for deferred priming (AP items at NPCs).
        //     Called by CheckManager when the flag fires after StartSwitch.
        // ===============================================================

        public static void RetroUpdateDialog(string itemName, string recipientName)
        {
            if (_activeCon == null || _activeCon.DialogText == null || _activeSys == null)
                return;

            try
            {
                ApplyDialogText(_activeCon, _activeSys, itemName, recipientName, null);
                Plugin.Log.LogInfo($"[AP] Dialog label retroactively updated: \"{itemName}\"");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[AP] RetroUpdateDialog: {ex}");
                if (_talkCellData != null)
                    _talkCellData[0][Row][ColEnglish][TextIndex] = OriginalEnglishSuffix;
            }
        }

        // ===============================================================
        // C) Safety-net restore when the dialog closes.
        // ===============================================================

        [HarmonyPostfix]
        [HarmonyPatch(typeof(L2System), nameof(L2System.closeItemDialog))]
        private static void CloseItemDialog_Postfix()
        {
            if (_talkCellData != null)
                _talkCellData[0][Row][ColEnglish][TextIndex] = OriginalEnglishSuffix;

            PendingDisplayLabel = null;
            PendingSenderName = null;
            PendingRecipientName = null;
            PendingRecipientColorHex = null;
            PendingRecipientIconClass = null;
            DialogHandled = false;
            CheckManager.PendingAnkhJewelName = null;
            GuardianSoulSprite.PendingDialogSoul = -1;
            _activeCon = null;
            _activeSys = null;
        }

        // ---------------------------------------------------------------
        // Helper: walk the type hierarchy to find a field by name.
        // ---------------------------------------------------------------
        internal static FieldInfo FindFieldInHierarchy(Type type, string name)
        {
            for (Type t = type; t != null && t != typeof(object); t = t.BaseType)
            {
                FieldInfo fi = t.GetField(name,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (fi != null) return fi;
            }
            return null;
        }
    }
}