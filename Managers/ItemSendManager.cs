using HarmonyLib;
using L2Base;
using L2Word;
using LaMulana2RandomizerShared;
using LM2RandomiserMod;
using System;
using System.Reflection;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using LaMulana2Archipelago.Utils;

namespace LaMulana2Archipelago
{
    /// <summary>
    /// AP placeholder item IDs.
    ///
    /// Every LM2 location that holds an item from another player's world is
    /// assigned a unique placeholder ID in the seed file:
    ///
    ///   AP_ITEM_PLACEHOLDER + 1   (first foreign-item location, sorted by LocationID)
    ///   AP_ITEM_PLACEHOLDER + 2   (second)
    ///   …
    ///
    /// The C# plugin recognises any value in the half-open range
    /// [AP_ITEM_PLACEHOLDER, BASE_ITEM_ID) as an AP placeholder.  Using distinct
    /// IDs means each location can independently track its collection state via
    /// a unique flag in sheet 31, rather than every location sharing flag (31,110).
    /// </summary>
    public static class ApItemIDs
    {
        /// <summary>First value in the AP placeholder range (410000).</summary>
        public const int Placeholder = 410000;

        /// <summary>
        /// All values in [Placeholder, BaseItemId) are AP placeholders.
        /// BaseItemId = 420000 (Python BASE_ITEM_ID).
        /// </summary>
        public static bool IsApPlaceholder(int id) =>
            id >= Placeholder && id < 420000;

        /// <summary>
        /// Sheet-31 flag layout for real game items:
        ///   ChestWeight01-100 → flags   0-99   (real rows in the game flag data)
        ///   FakeItem01-100    → flags 100-199  (real rows in the game flag data)
        ///   NPCMoney01-10     → flags 200-209  (VIRTUAL — past the end of the sheet)
        ///   FakeScan01-15     → flags 210-224  (VIRTUAL — past the end of the sheet)
        ///
        /// Sheet 31 ("31ext8") only declares 200 flag rows (d000..d199), so the last
        /// two families above have no backing storage and must be served by
        /// VirtualFlagManager — see VirtualFlagManager.FirstVirtualFlag (200), which
        /// is the boundary the flag patches actually key off.
        ///
        /// AP placeholder flags start at 225 (FlagOffset). Sheet 31 with
        /// flag >= 225 is fully virtualised by VirtualFlagManager (a
        /// Dictionary), so the upper bound is unbounded — do NOT clamp here,
        /// or distinct foreign-item locations will collide
        /// once a seed has more than ~149 of them.
        ///
        /// NOTE: this is the base for placeholder → flag arithmetic only. The
        /// virtualisation boundary is VirtualFlagManager.FirstVirtualFlag (200),
        /// which is set by the sheet's real row count, not by this constant.
        /// </summary>
        internal const int FlagOffset = 225;

        /// <summary>
        /// Converts a placeholder ID to the sheet-31 flag index used to track
        /// whether this location has been collected.
        /// ID 410001 → flag 226, ID 410002 → flag 227, etc.
        /// </summary>
        public static int ToFlagIndex(int id) =>
            id - Placeholder + FlagOffset;
    }
}

namespace LaMulana2Archipelago.Managers
{
    public static class FillerRewardMap
    {
        public static void GetReward(int itemId, out int coinAmount, out int weightAmount, out string boxName)
        {
            coinAmount = 0; weightAmount = 0; boxName = "Weight1";

            int idx = -1, type = -1;

            if (itemId >= 191 && itemId <= 290) { idx = itemId - 191; type = 0; } // ChestWeight
            else if (itemId >= 291 && itemId <= 390) { idx = itemId - 291; type = 0; } // FakeItem
            else if (itemId >= 391 && itemId <= 400) { idx = itemId - 391; type = 1; } // NPCMoney
            else if (itemId >= 401 && itemId <= 415) { idx = itemId - 401; type = 2; } // FakeScan
            else return;

            if (type == 0) // 100-item distribution
            {
                if (idx < 15) coinAmount = 1;          // 0-14
                else if (idx < 35) coinAmount = 10;    // 15-34
                else if (idx < 50) coinAmount = 30;    // 35-49
                else if (idx < 56) coinAmount = 50;    // 50-55
                else if (idx < 59) coinAmount = 80;    // 56-58
                else if (idx < 60) coinAmount = 100;   // 59
                else if (idx < 84) weightAmount = 1;   // 60-83
                else if (idx < 96) weightAmount = 5;   // 84-95
                else if (idx < 99) weightAmount = 10;  // 96-98
                else weightAmount = 20;                // 99
            }
            else if (type == 1) // 10-item distribution
            {
                switch (idx)
                {
                    case 0: coinAmount = 1; break;
                    case 1: coinAmount = 10; break;
                    case 2: coinAmount = 30; break;
                    case 3: coinAmount = 50; break;
                    case 4: coinAmount = 80; break;
                    case 5: coinAmount = 100; break;
                    case 6: weightAmount = 1; break;
                    case 7: weightAmount = 5; break;
                    case 8: weightAmount = 10; break;
                    case 9: weightAmount = 20; break;
                }
            }
            else if (type == 2) // 15-item distribution
            {
                switch (idx)
                {
                    case 0: coinAmount = 1; break;
                    case 1: case 2: coinAmount = 10; break;
                    case 3: case 4: case 5: coinAmount = 30; break;
                    case 6: coinAmount = 50; break;
                    case 7: coinAmount = 80; break;
                    case 8: coinAmount = 100; break;
                    case 9: weightAmount = 1; break;
                    case 10: case 11: weightAmount = 5; break;
                    case 12: case 13: weightAmount = 10; break;
                    case 14: weightAmount = 20; break;
                }
            }

            if (coinAmount > 0) boxName = "Coin" + coinAmount;
            else if (weightAmount > 0) boxName = "Weight" + weightAmount;
            else boxName = "Weight1";
        }
    }

    // =========================================================================
    // ItemDB — return a valid ItemInfo for every AP placeholder ID
    // =========================================================================

    /// <summary>
    /// Makes ItemDB.GetItemInfo() return a valid ItemInfo for any AP placeholder
    /// instead of null.  Each unique ID maps to a unique flag in sheet 31 so that
    /// collection tracking is independent per location.
    /// </summary>
    [HarmonyPatch(typeof(ItemDB), nameof(ItemDB.GetItemInfo))]
    internal static class ItemDBApPatch
    {
        static bool TryRemapFillerName(ItemID id, out string newBoxName)
        {
            int raw = (int)id;
            if ((raw >= 191 && raw <= 415))
            {
                FillerRewardMap.GetReward(raw, out _, out _, out newBoxName);
                return true;
            }
            newBoxName = null;
            return false;
        }

        static void ForceSetItemInfoNames(ItemInfo info, string boxName)
        {
            // ItemInfo layout varies; Traverse is safest
            var t = Traverse.Create(info);

            if (t.Field("BoxName").FieldExists()) t.Field("BoxName").SetValue(boxName);
            else if (t.Property("BoxName").PropertyExists()) t.Property("BoxName").SetValue(boxName);

            if (t.Field("ShopName").FieldExists()) t.Field("ShopName").SetValue(boxName);
            else if (t.Property("ShopName").PropertyExists()) t.Property("ShopName").SetValue(boxName);

            // safe default
            if (t.Field("ShopType").FieldExists()) t.Field("ShopType").SetValue("item");
            else if (t.Property("ShopType").PropertyExists()) t.Property("ShopType").SetValue("item");
        }

        static void Postfix(ItemID id, ref ItemInfo __result)
        {
            int raw = (int)id;

            // 1) If DB returned null AND this is an AP placeholder, provide a stub.
            if (__result == null && ApItemIDs.IsApPlaceholder(raw))
            {
                int flagIndex = ApItemIDs.ToFlagIndex(raw);

                __result = new ItemInfo("AP Item", "AP Item", "item", 31, flagIndex, 10, 1, -1);
                Plugin.Log.LogDebug($"[AP] ItemDB stub for placeholder {raw} → sheet=31 flag={flagIndex}");
                return; // IMPORTANT: don't remap placeholders
            }

            // 2) If DB returned a real item, remap filler variants into CoinX/WeightX.
            if (__result != null && TryRemapFillerName(id, out var renamed))
            {
                ForceSetItemInfoNames(__result, renamed);
                Plugin.Log.LogDebug($"[AP] Remapped filler ItemInfo: {id} -> BoxName='{renamed}'");
            }
        }
    }

    // =========================================================================
    // setItem — suppress the game grant for AP placeholders
    // =========================================================================

    /// <summary>
    /// Prevents sys.setItem("AP Item", ...) from trying to grant a real in-game
    /// item.  The actual reward is handled by the AP server via CheckManager.
    /// </summary>
    [HarmonyPatch(typeof(L2System), nameof(L2System.setItem))]
    internal static class SetItemApPatch
    {
        // Coin pickup sound (CoinScript.itemGetAction): SE 109 (from your CoinScript comment)
        private const int CoinPickupSe = 109;

        // Generic pickup sound used by DropItemScript (your DropItemScript tooltip notes 23 as basic SE)
        private const int WeightPickupSe = 23;

        static bool Prefix(L2System __instance, ref string item_name, int num, bool direct = false, bool loadcall = false, bool sub_add = true)
        {
            // Suppress AP placeholder (matches "AP Item", "AP Item 0", "AP Item 123", etc.)
            if (item_name == "AP Item" || item_name.StartsWith("AP Item "))
            {
                Plugin.Log.LogInfo($"[AP] Suppressed setItem for AP placeholder: {item_name}");
                return false;
            }

            // Intercept our filler names
            if (TryGrantFiller(__instance, item_name))
                return false;

            // Redirect generic "Ankh Jewel" to the specific numbered jewel so that:
            //   a) the per-jewel flag in 02Items is correctly written (ankh activation)
            //   b) SetItem_Postfix in ItemDialogPatch sees the specific name (dialog label)
            if (item_name == "Ankh Jewel"
                && Patches.GuardianSpecificAnkhPatch.GuardianSpecificAnkhsEnabled
                && !string.IsNullOrEmpty(Managers.CheckManager.PendingAnkhJewelName))
            {
                item_name = Managers.CheckManager.PendingAnkhJewelName;
                Plugin.Log.LogInfo($"[AP] Redirected setItem 'Ankh Jewel' -> '{item_name}'");
            }

            return true;
        }

        private static bool TryGrantFiller(L2System sys, string itemName)
        {
            int coinAmount = 0;
            int weightAmount = 0;
            int flagIndex = -1;

            SetItemApPatch.ChestFillerDialog = false;

            // Parse optional flag suffix (e.g., "Coin30 0")
            string baseName = itemName;
            if (itemName.Contains(" "))
            {
                var parts = itemName.Split(' ');
                if (parts.Length == 2 && int.TryParse(parts[1], out int parsedFlag))
                {
                    flagIndex = parsedFlag;
                    baseName = parts[0];
                }
            }

            // Parse the base name
            if (baseName.StartsWith("Coin") && int.TryParse(baseName.Substring(4), out int parsedCoin))
                coinAmount = parsedCoin;
            else if (baseName.StartsWith("Weight") && int.TryParse(baseName.Substring(6), out int parsedWeight))
                weightAmount = parsedWeight;
            else
                return false; // not ours

            try
            {
                // ---- playerst (Status) ----
                // private Status playerst;
                object st = Traverse.Create(sys).Field("playerst").GetValue();
                if (st == null)
                {
                    Plugin.Log.LogWarning($"[AP] Could not grant {itemName}: playerst is null");
                    return true; // consume to avoid crashes/retries
                }

                // ---- player ----
                // Player pl = sys.getPlayer();
                object pl = Traverse.Create(sys).Method("getPlayer").GetValue();
                if (pl == null)
                {
                    Plugin.Log.LogWarning($"[AP] Could not grant {itemName}: getPlayer() returned null");
                    return true;
                }

                // ---- core + seManager ----
                // L2SystemCore core = sys.getL2SystemCore();
                // core.seManager.playSE(null, seNo)
                // core.seManager.releaseGameObjectFromPlayer(handle)
                object core = Traverse.Create(sys).Method("getL2SystemCore").GetValue();
                object seManager = (core != null) ? Traverse.Create(core).Field("seManager").GetValue() : null;

                // ---- apply reward ----
                if (coinAmount > 0)
                {
                    // The NPC's KataribeScript already opened its own item dialog before
                    // calling setItem(). ItemDialogApItemPatch rewrites that popup's label
                    // to "1 Coin" / "10 Coins" etc. Do NOT open a second dialog here --
                    // just play the coin SFX and grant silently.
                    PlaySe(seManager, CoinPickupSe);

                    using (ItemGrantRecursiveGuard.Begin())
                    {
                        sys.setItem("Gold", coinAmount, direct: false, loadcall: false, sub_add: true);
                    }

                    Plugin.Log.LogInfo($"[AP] Granted {coinAmount} coin(s) via {itemName}");
                    return true;
                }

                if (weightAmount > 0)
                {
                    // Same as coins: NPC popup already shown by KataribeScript, grant silently.
                    PlaySe(seManager, WeightPickupSe);

                    using (ItemGrantRecursiveGuard.Begin())
                    {
                        sys.setItem("Weight", weightAmount, direct: false, loadcall: false, sub_add: true);
                    }

                    Plugin.Log.LogInfo($"[AP] Granted {weightAmount} weight(s) via {itemName}");
                    return true;
                }

                // Mark the shop purchase flag
                if (flagIndex >= 0)
                {
                    sys.setFlagData(31, flagIndex, 1);
                    Plugin.Log.LogInfo($"[AP] Set shop flag 31,{flagIndex}=1 for {itemName}");
                }
                return true;
            }
            catch (System.Exception ex)
            {
                Plugin.Log.LogError($"[AP] TryGrantFiller failed for {itemName}: {ex}");
                return true; // consume to avoid hard crash loops
            }
        }

        public static bool ChestFillerDialog = false;

        private static void PlaySe(object seManager, int seNo)
        {
            if (seManager == null) return;

            try
            {
                // int handle = seManager.playSE(GameObject, int)
                object handleObj = Traverse.Create(seManager).Method("playSE", (GameObject)null, seNo).GetValue();

                // Some builds return int, others might return object; handle both.
                if (handleObj != null)
                {
                    // seManager.releaseGameObjectFromPlayer(int)
                    Traverse.Create(seManager).Method("releaseGameObjectFromPlayer", handleObj).GetValue();
                }
            }
            catch
            {
                // Don't hard fail if SE signature differs
            }
        }

        private static void SetPopup(object playerObj, string popupTypeName, int amount)
        {
            if (playerObj == null) return;

            try
            {
                // We avoid referencing ItemPopUpController.PopUpType at compile time.
                // We find the nested enum type by name, then parse the value.

                var playerType = playerObj.GetType();
                var method = AccessTools.Method(playerType, "setPopUp");
                if (method == null) return;

                var parms = method.GetParameters();
                if (parms.Length != 2) return;

                var enumType = parms[0].ParameterType;
                if (!enumType.IsEnum) return;

                // popupTypeName must match enum member exactly ("Coin" / "Weight")
                object enumValue = System.Enum.Parse(enumType, popupTypeName);

                method.Invoke(playerObj, new object[] { enumValue, amount });
            }
            catch
            {
                // Popup is "nice to have"; don't crash if signatures differ
            }
        }
    }

    // =========================================================================
    // ItemDialog.StartSwitch — safe handling for all special item names
    // =========================================================================

    /// <summary>
    /// Patches ItemDialog.StartSwitch to safely handle every special item name
    /// that would otherwise crash in vanilla getMojiText (unknown item names).
    ///
    ///   "AP Item"    — skip vanilla, set up dialog manually with AP icon
    ///   "CoinX"      — skip vanilla, set up dialog manually (filler)
    ///   "WeightX"    — skip vanilla, set up dialog manually (filler)
    ///   "Research7"  — rename to "Research" and let vanilla handle it
    ///   "Beherit3"   — rename to "Beherit" and let vanilla handle it
    /// </summary>
    [HarmonyPatch(typeof(ItemDialog), "StartSwitch")]
    public class ItemDialogApItemPatch
    {
        /// <summary>
        /// True when the current dialog was originally for an "AP Item" placeholder
        /// (i.e. an item belonging to another player's world, with no native icon).
        /// Consumed by <see cref="Patches.ItemDialogPatch"/> to decide whether to
        /// show the custom AP icon.  NOT set for Coin/Weight filler or real game items.
        /// </summary>
        public static bool WasApPlaceholder { get; set; }

        /// <summary>
        /// Icon class (progression / trap / plain) of the AP placeholder currently
        /// being picked up.  Resolved once at pickup time in
        /// <see cref="Patches.EventItemGetActionPatch"/> (and its sibling pot/costume
        /// patches) from the item's world flag, then read by the pickup animation
        /// (<see cref="SetGetItemIconApPatch"/>) and the item dialog
        /// (<see cref="SetupDialogManually"/> / <see cref="Patches.ItemDialogPatch"/>)
        /// so they show the matching AP icon variant — as chests, pots and
        /// free-standing items already do.
        /// </summary>
        public static ApIconClass CurrentApPickupIconClass { get; set; }

        /// <summary>True when the AP placeholder in the current dialog is one of this player's
        /// glossary ROMs (resolved by id, not name). Read by ItemDialogPatch to pick the chip /
        /// R Book icon.</summary>
        public static bool CurrentApPickupIsGlossary { get; set; }

        /// <summary>game_id of the glossary ROM in the current dialog (drives the N/R/SR/UR chip
        /// tier), or -1 when not an own glossary ROM. Set alongside CurrentApPickupIsGlossary.</summary>
        public static int CurrentApPickupGlossaryGameId { get; set; } = -1;

        /// <summary>game_id of this player's Guardian Soul behind the AP placeholder in the
        /// current dialog (shows the guardian's glossary portrait), or -1.</summary>
        public static int CurrentApPickupSoulGameId { get; set; } = -1;

        /// <summary>Game id of OUR trap behind the current AP pickup (0 = none); shown with the impersonated item's icon.</summary>
        public static int CurrentApPickupTrapGameId { get; set; } = 0;

        /// <summary>AP location id primed by flows that open the item dialog with a bare
        /// "AP Item" (no sheet-31 suffix to resolve from): murals (SnapMenuPatch) and NPCs
        /// (KataribeDialogPatch). Lets StartSwitch resolve the glossary chip icon for those.
        /// -1 when none pending; consumed (reset to -1) each time an AP dialog opens.</summary>
        public static long PendingApLocationId { get; set; } = -1L;

        /// <summary>Icon class resolved at pickup time by
        /// <see cref="Patches.ApPickupProgressionCapture"/>, awaiting the dialog that follows.
        /// null when this pickup flow never ran the capture (murals, NPCs), in which case the
        /// dialog resolves the class from its own location instead. Consumed (reset to null)
        /// each time an AP dialog opens, so a captured answer can never leak into a later
        /// dialog that has nothing to do with it.</summary>
        public static ApIconClass? PendingApPickupIconClass { get; set; }

        /// <summary>AP location id resolved from the picked-up item's itemActiveFlag by
        /// <see cref="Patches.ApPickupProgressionCapture"/> (covers pots, whose "AP Item N"
        /// index is a pot-sheet flag, not sheet 31). -1 when none; consumed like
        /// <see cref="PendingApPickupIconClass"/>.</summary>
        public static long PendingApPickupLocationId { get; set; } = -1L;

        /// <summary>
        /// Prefix: for AP/filler items, skip the vanilla StartSwitch entirely
        /// and set up the dialog manually (vanilla crashes on unknown item names
        /// in getMojiText). For progressive items, just rename and let vanilla run.
        /// </summary>
        static bool Prefix(ItemDialog __instance)
        {
            WasApPlaceholder = false;
            CurrentApPickupIsGlossary = false;
            CurrentApPickupGlossaryGameId = -1;
            CurrentApPickupSoulGameId = -1;
            CurrentApPickupTrapGameId = 0;
            CurrentApPickupIconClass = ApIconClass.Plain;

            // Consume the pickup's captured answer up front, so it is dropped even on the
            // early-outs below and can never be read by a later, unrelated dialog.
            ApIconClass? pickupIconClass = PendingApPickupIconClass;
            PendingApPickupIconClass = null;
            long pickupApLoc = PendingApPickupLocationId;
            PendingApPickupLocationId = -1L;
            long primedApLoc = PendingApLocationId;
            PendingApLocationId = -1L;

            string[] messString = Traverse.Create(__instance)
                .Field("MessString")
                .GetValue<string[]>();
            if (messString == null || messString[0] == null) return true;

            string displayLabel = null;
            bool isAp = false;

            if (messString[0] == "AP Item" || messString[0].StartsWith("AP Item "))
            {
                displayLabel = "AP Item";
                isAp = true;
                WasApPlaceholder = true;

                // Resolve this pickup's AP location so the dialog can show the glossary
                // chip icon (id-based, rename-proof) instead of the generic AP icon:
                //   • "AP Item N" (freestanding/chest/pot/shop) carries the sheet-31 flag
                //     index N in its name.
                //   • bare "AP Item" (murals, NPCs, glossary chips) has no index.
                // Preferred: PendingApLocationId, primed fresh for this dialog by
                // CheckManager's label prime / murals / Kataribe. Then the location the
                // pickup capture resolved from the item (pots: "AP Item N" is a pot-sheet
                // flag, not sheet 31), then the sheet-31 suffix.
                long glossaryApLoc = -1L;
                int sp = messString[0].LastIndexOf(' ');
                if (primedApLoc >= 0)
                {
                    glossaryApLoc = primedApLoc;
                }
                else if (pickupApLoc >= 0)
                {
                    glossaryApLoc = pickupApLoc;
                }
                else if (sp > 0 && int.TryParse(messString[0].Substring(sp + 1), out int flagIdx)
                    && LocationFlagMap.TryGetNumeric(31, flagIdx, out LocationID gloc))
                {
                    glossaryApLoc = 430000L + (int)gloc;
                }

                if (glossaryApLoc >= 0)
                {
                    var sc = ArchipelagoClientProvider.Client?.GetItemAtLocation(glossaryApLoc);
                    CurrentApPickupIsGlossary = GlossaryManager.IsOwnGlossaryRom(sc);
                    if (CurrentApPickupIsGlossary)
                        CurrentApPickupGlossaryGameId = GlossaryManager.RomGameId(sc.ItemId);
                    else if (GuardianSoulManager.TryGetOwnSoulAt((LocationID)(glossaryApLoc - 430000L), out int soulId))
                        CurrentApPickupSoulGameId = soulId;
                    else
                        CurrentApPickupTrapGameId = TrapManager.OwnTrapIdAt((LocationID)(glossaryApLoc - 430000L));
                }

                // Prefer the pickup's own captured answer; flows that skip the capture
                // (murals, NPCs) resolve from the location primed above. Never inherit.
                CurrentApPickupIconClass =
                    pickupIconClass
                    ?? (glossaryApLoc >= 0
                        ? CheckManager.GetApIconClassAt((LocationID)(glossaryApLoc - 430000L))
                        : ApIconClass.Plain);
            }
            else if (messString[0] == "Nothing" || messString[0] == "Fake" || messString[0] == "Money")
            {
                // Not in the vanilla text DB — handle safely
                displayLabel = "";
            }
            else if (messString[0] == "Weight" || messString[0] == "Gold")
            {
                // Bare "Weight"/"Gold" from filler chest/mural — not in vanilla text DB
                displayLabel = messString[0] == "Weight" ? "1 Weight" : "Coins";
            }
            else if (messString[0].StartsWith("Coin") && TryParseFiller(messString[0], "Coin", out int coins))
            {
                displayLabel = coins == 1 ? "1 Coin" : $"{coins} Coins";
            }
            else if (messString[0].StartsWith("Weight") && TryParseFiller(messString[0], "Weight", out int weights))
            {
                displayLabel = weights == 1 ? "1 Weight" : $"{weights} Weights";
            }
            else if ((messString[0].StartsWith("Whip") || messString[0].StartsWith("Shield"))
                     && messString[0].Length > 4
                     && messString[0][messString[0].Length - 1] >= '0'
                     && messString[0][messString[0].Length - 1] <= '9')
            {
                // Moji-DB has "Whip"/"Whip2"/"Whip3" and "Shield"/"Shield2"/"Shield3"
                // but never "Whip1"/"Shield1". Without renaming, vanilla StartSwitch
                // calls getMojiText("02Items","Whip1",...) and crashes inside
                // getMojiNameToNo. Rename to the player's CURRENT (resulting) level so
                // vanilla can resolve the entry and the icon matches what was received.
                //
                // The item dialog always opens AFTER the grant has run (every delivery
                // path — pot, freestanding, glossary/kataribe — writes the count flag
                // before StartSwitch), so the count flag already includes this item.
                // Use the post-increment mapping (count==1 → level 1) — NOT count+1,
                // which would show one tier too high (e.g. Silver rendered as Angel).
                var sys = Traverse.Create(__instance).Field("sys").GetValue<L2System>();
                if (sys != null)
                {
                    bool isWhip = messString[0].StartsWith("Whip");
                    short data = 0;
                    if (isWhip) sys.getFlag(2, "Whip", ref data);
                    else        sys.getFlag(2, 196, ref data);

                    string prefix = isWhip ? "Whip" : "Shield";
                    messString[0] = data <= 1 ? prefix
                                  : data == 2 ? prefix + "2"
                                              : prefix + "3";
                }
                else
                {
                    messString[0] = messString[0].StartsWith("Whip") ? "Whip" : "Shield";
                }
                return true; // let vanilla StartSwitch handle it
            }
            else
            {
                // Progressive item variants: the game only knows the base name.
                // "Research7" → "Research", "Beherit3" → "Beherit", etc.
                string baseName = GetProgressiveBaseName(messString[0]);
                if (baseName != null)
                    messString[0] = baseName;
                return true; // let vanilla StartSwitch handle it
            }

            // --- Skip vanilla StartSwitch: manually set up the dialog ---
            // Vanilla StartSwitch crashes on unknown names (getMojiText → getMojiNameToNo)
            // so we replicate its essential setup here.
            SetupDialogManually(__instance, messString, displayLabel, isAp);
            return false; // skip original
        }

        private static void SetupDialogManually(ItemDialog __instance, string[] messString, string label, bool isAp)
        {
            var t = Traverse.Create(__instance);
            var sys = t.Field("sys").GetValue<L2System>();
            var con = t.Field("con").GetValue<ItemDialogController>();
            if (sys == null || con == null) return;

            // Camera + position (same as vanilla)
            var cam = GameObject.Find("BGScrollSystemBase")?.GetComponent<BGScrollSystem>()?.bgCamera?.BaseCamera;
            t.Field("cam").SetValue(cam);

            float posF, posD;
            if (messString[1] == "kataribe")
            {
                posF = 100f;
                posD = 120f;
            }
            else
            {
                Vector3 position = sys.getPlayer().gameObject.transform.position;
                if (cam != null && cam.WorldToScreenPoint(position).y > 224f)
                {
                    posF = -100f;
                    posD = -120f;
                }
                else
                {
                    posF = 100f;
                    posD = 120f;
                }
                sys.setSysFlag(L2Base.SYSTEMFLAG.MENUOPEN);
            }
            t.Field("PositionF").SetValue(posF);
            t.Field("PositionD").SetValue(posD);

            // Canvas group
            var cgroup = con.DialogBase.GetComponent<CanvasGroup>();
            t.Field("cgroup").SetValue(cgroup);
            cgroup.alpha = 0f;

            // Icon
            if (isAp && ApSpriteLoader.IsLoaded && con.Icon != null)
            {
                // Own glossary ROM → show the chip icon, not the generic AP icon. This is
                // the manual-setup path taken by murals ("snap") and NPCs ("kataribe"),
                // which arrive as a bare "AP Item"; mirrors Patches.ItemDialogPatch.
                var chip = CurrentApPickupIsGlossary
                    ? Patches.GlossaryChipSprite.DialogIcon(CurrentApPickupGlossaryGameId)
                    : CurrentApPickupSoulGameId >= 0
                        ? Patches.GuardianSoulSprite.DialogIcon(CurrentApPickupSoulGameId)
                        : CurrentApPickupTrapGameId != 0
                            ? TrapManager.DisguiseDialogIcon(CurrentApPickupTrapGameId) : null;
                con.Icon.sprite = chip ?? ApSpriteLoader.GetMapSprite(CurrentApPickupIconClass);
                con.Icon.gameObject.SetActive(true);
            }
            else if (isAp)
            {
                // Fallback: use Holy Grail icon for AP items
                var grailSprite = L2Math.Load("Textures/icons_itemmenu", "Holy Grail");
                if (grailSprite != null)
                {
                    con.Icon.sprite = grailSprite;
                    con.Icon.gameObject.SetActive(true);
                }
                else
                {
                    con.Icon.gameObject.SetActive(false);
                }
            }
            else
            {
                // Filler — hide icon
                con.Icon.gameObject.SetActive(false);
            }

            // Build dialog text — use the system dialog prefix/suffix directly
            // ("You got" + label + "!")
            string text;
            try
            {
                string pre = sys.getMojiText(true, "system", "itemDialog1", mojiScriptType.system).Replace("\"", "");
                string post = sys.getMojiText(true, "system", "itemDialog2", mojiScriptType.system).Replace("\"", "");

                // Check if ItemDialogPatch has a better label (e.g. "1 Puzzle Piece (CrownJigsaw)")
                string finalLabel = label;
                if (isAp && Patches.ItemDialogPatch.PendingDisplayLabel != null)
                    finalLabel = Patches.ItemDialogPatch.PendingDisplayLabel;

                text = pre + finalLabel + post;
            }
            catch
            {
                text = label;
            }
            con.DialogText.text = text;

            // Set state and activate — same as vanilla
            sys.setSysFlag(L2Base.SYSTEMFLAG.ITDLRBLOCK);
            t.Field("sta").SetValue(1);
            con.DialogBase.transform.localPosition = new Vector3(0f, posD, 600f);
            t.Field("move_count").SetValue(0f);
            t.Field("m_obj").GetValue<GameObject>().SetActive(true);

            // Let ItemDialogPatch.Postfix do its sender-name overlay if needed
            Patches.ItemDialogPatch.DialogHandled = true;
        }

        /// <summary>
        /// Parses filler names like "Coin30", "Weight5", or "Coin30 15" (with flag suffix).
        /// Returns the numeric amount, stripping any trailing flag index after a space.
        /// </summary>
        private static bool TryParseFiller(string name, string prefix, out int amount)
        {
            amount = 0;
            string remainder = name.Substring(prefix.Length);
            // Strip flag suffix: "30 15" → "30"
            int spaceIdx = remainder.IndexOf(' ');
            if (spaceIdx >= 0)
                remainder = remainder.Substring(0, spaceIdx);
            return int.TryParse(remainder, out amount) && amount > 0;
        }

        /// <summary>
        /// Returns the base game item name for numbered progressive items,
        /// or null if the name doesn't need remapping.
        /// </summary>
        private static string GetProgressiveBaseName(string name)
        {
            if (name == null || name.Length < 2) return null;
            char last = name[name.Length - 1];
            if (last < '0' || last > '9') return null;

            if (name.StartsWith("Research") && name.Length > 8) return "Research";
            if (name.StartsWith("Beherit") && name.Length > 7) return "Beherit";
            if (name.StartsWith("Whip") && name.Length > 4) return null; // handled inline in Prefix (needs L2System flag lookup)
            if (name.StartsWith("Shield") && name.Length > 6) return null; // handled inline in Prefix (needs L2System flag lookup)
            if (name.StartsWith("Mantra") && name.Length > 6) return "Mantra";
            if (name.StartsWith("Ankh Jewel") && name.Length > 10) return "Ankh Jewel";

            return null;
        }

        // =========================================================================
        // L2SystemCore.getItemData — return Holy Grail data for "AP Item" names
        // =========================================================================

        /// <summary>
        /// Makes L2SystemCore.getItemData(string) return Holy Grail's ItemData for
        /// any name that starts with "AP Item".  This is the display database lookup
        /// used by:
        ///   • EventItemScript.itemGetAction — chest/ground pickup animation
        ///     (NewPlayer.setGetItemIcon → L2SystemCore.getMapIconSprite NRE fix)
        ///   • Any other system doing a visual lookup for the AP Item name
        ///
        /// Sets <see cref="LastWasApRedirect"/> so downstream patches (e.g.
        /// <see cref="SetGetItemIconApPatch"/>) can distinguish a real Holy Grail
        /// from an AP placeholder redirect.
        /// </summary>
        [HarmonyPatch(typeof(L2SystemCore), "getItemData", new[] { typeof(string) })]
        internal static class GetItemDataApItemPatch
        {
            /// <summary>
            /// True when the most recent getItemData call was an AP Item redirect.
            /// Consumed (cleared) by <see cref="SetGetItemIconApPatch"/>.
            /// </summary>
            internal static bool LastWasApRedirect;

            static void Postfix(string itemId, ref ItemData __result)
            {
                if (__result == null && itemId != null && itemId.StartsWith("AP Item"))
                {
                    __result = L2SystemCore.getItemData("Holy Grail");
                    LastWasApRedirect = true;
                }
                else
                {
                    LastWasApRedirect = false;
                }
            }
        }

        // =========================================================================
        // NewPlayer.setGetItemIcon — swap pickup animation icon for AP items
        // =========================================================================

        /// <summary>
        /// After setGetItemIcon has set the Holy Grail sprite (due to the
        /// <see cref="GetItemDataApItemPatch"/> redirect), overwrite it with the
        /// custom AP icon if available.
        /// </summary>
        [HarmonyPatch(typeof(NewPlayer), "setGetItemIcon")]
        internal static class SetGetItemIconApPatch
        {
            static void Postfix(NewPlayer __instance)
            {
                try
                {
                    if (!GetItemDataApItemPatch.LastWasApRedirect) return;
                    GetItemDataApItemPatch.LastWasApRedirect = false;

                    if (!ApSpriteLoader.IsLoaded) return;

                    var renderer = Traverse.Create(__instance)
                        .Field("itemRenderer")
                        .GetValue<SpriteRenderer>();

                    if (renderer != null)
                        renderer.sprite = ApSpriteLoader.GetMapSprite(
                            ItemDialogApItemPatch.CurrentApPickupIconClass);
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning("[AP] SetGetItemIconApPatch error: " + ex);
                }
            }
        }

        // =========================================================================
        // ShopScript.itemCallBack — show Holy Grail icon for AP Item shop slots
        // =========================================================================

        /// <summary>
        /// After itemCallBack has registered an "AP Item {flagIndex}" shop slot,
        /// overwrite its icon and display name so the shop UI shows a recognisable
        /// Holy Grail icon with the text "AP Item" instead of a blank slot.
        /// </summary>
        [HarmonyPatch(typeof(ShopScript), "itemCallBack")]
        internal static class ShopItemCallBackApPatch
        {
            // Game item-ids of the five closet costumes ("Kimono Cowgirl", "Valkyria",
            // "Little Devil", "Eastern Europe", "Fish Suit"). These have no entry in the
            // shop icon atlas, so their shop slot would otherwise show a blank white
            // square — we redirect them to the inventory sprite instead.
            private static readonly HashSet<string> CostumeShopNames = BuildCostumeShopNames();

            private static HashSet<string> BuildCostumeShopNames()
            {
                var set = new HashSet<string>();
                foreach (var c in Managers.CostumeManager.Costumes)
                {
                    var info = ItemDB.GetItemInfo(c);
                    if (info != null) set.Add(info.ShopName);
                }
                return set;
            }

            static void Postfix(ShopScript __instance, string name)
            {
                if (name == null) return;

                // item_copunter was incremented at the end of the original method
                int idx = Traverse.Create(__instance).Field("item_copunter").GetValue<int>() - 1;
                if (idx < 0) return;

                var icons = Traverse.Create(__instance).Field("icon").GetValue<Sprite[]>();
                var shopItems = Traverse.Create(__instance).Field("shop_item").GetValue<Image[]>();
                var itemNames = Traverse.Create(__instance).Field("item_name").GetValue<TextMeshProUGUI[]>();

                if (icons == null || shopItems == null || itemNames == null) return;
                if (idx >= icons.Length) return;

                // Safely isolate the base name from the appended flag index (e.g., "Coin30 120" -> "Coin30")
                // We use LastIndexOf to avoid breaking names that naturally have spaces like "AP Item 120"
                string baseName = name;
                int lastSpaceIdx = name.LastIndexOf(' ');

                if (lastSpaceIdx > 0)
                {
                    // Ensure the part after the space is actually a number (the flag index)
                    // This prevents us from truncating valid items like "Fairy Guild Pass"
                    if (int.TryParse(name.Substring(lastSpaceIdx + 1), out _))
                    {
                        baseName = name.Substring(0, lastSpaceIdx);
                    }
                }

                Sprite chosenSprite = null;

                try
                {
                    if (baseName.StartsWith("AP Item"))
                    {
                        // Our own glossary ROMs (placeholder name "AP Item N", but the slot's
                        // display name is "Glossary (...)") show the R Book icon, not the AP icon.
                        if (Patches.ShopDialogPatch.IsGlossarySlot(__instance, idx, out int glossGameId))
                        {
                            chosenSprite = Patches.GlossaryChipSprite.ShopIcon(glossGameId);
                        }
                        else if (Patches.ShopDialogPatch.IsOwnTrapSlot(__instance, idx, out int trapGameId)
                                 && (chosenSprite = TrapManager.DisguiseShopIcon(trapGameId)) != null)
                        {
                            // Own trap → the icon of the item it impersonates.
                        }
                        else if (Patches.ShopDialogPatch.IsSoulSlot(__instance, idx, out int soulGameId)
                                 && (chosenSprite = Patches.GuardianSoulSprite.ShopIcon(soulGameId)) != null)
                        {
                            // Own Guardian Soul → the guardian's glossary portrait.
                        }
                        else
                        {
                            // Show the progressive ("up arrow") or trap icon variant for
                            // this slot's AP item, so the player can tell at a glance what
                            // kind of item it is before buying.
                            ApIconClass iconClass =
                                Patches.ShopDialogPatch.GetSlotIconClass(__instance, idx);

                            if (ApSpriteLoader.IsLoaded)
                                chosenSprite = ApSpriteLoader.GetShopSprite(iconClass);
                            else
                            {
                                var data = L2SystemCore.getItemData("Holy Grail");
                                if (data != null) chosenSprite = L2SystemCore.getShopIconSprite(data);
                            }
                        }
                    }
                    else if (baseName.StartsWith("Coin"))
                    {
                        var data = L2SystemCore.getItemData("Pandora Box"); // "Pandora Box" is a nice alternative for Coins
                        if (data != null) chosenSprite = L2SystemCore.getShopIconSprite(data);
                    }
                    else if (baseName.StartsWith("Weight") && baseName != "Weight")
                    {
                        var data = L2SystemCore.getItemData("Pandora Box"); // The regular Weight icon has the fixed x5...
                        if (data != null) chosenSprite = L2SystemCore.getShopIconSprite(data);
                    }
                    else if (CostumeShopNames.Contains(baseName))
                    {
                        // Costumes have no sprite in the shop atlas (icons_shops), so a
                        // costume slot renders as a blank white square. Substitute the
                        // inventory sprite (icons_itemmenu) — the same icon the fashion
                        // menu shows for that costume.
                        var data = L2SystemCore.getItemData(baseName);
                        if (data != null) chosenSprite = L2SystemCore.getMenuIconSprite(data);
                    }
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning($"[AP] ShopItemCallBackApPatch: failed to pick sprite for '{name}': {ex}");
                }

                if (chosenSprite != null)
                {
                    icons[idx] = chosenSprite;
                    if (shopItems[idx] != null)
                        shopItems[idx].sprite = chosenSprite;
                }
                else
                {
                    Plugin.Log.LogDebug($"[AP] Shop slot {idx}: no custom icon chosen for '{name}'");
                }
            }
        }

        // =========================================================================
        // ShopScript.setSouldOut — sold-out state via sheet 31 for AP Item slots
        // =========================================================================

        /// <summary>
        /// After setSouldOut has run its default inventory-count logic, override the
        /// sold-out state for every "AP Item {flagIndex}" slot by reading the sheet 31
        /// flag that was set by the "thanks" script when the player bought the item.
        /// Also re-calls drawItems() so the price display ("---") is updated.
        /// </summary>
        [HarmonyPatch(typeof(ShopScript), "setSouldOut")]
        internal static class ShopSoldOutApPatch
        {
            static void Prefix(ShopScript __instance)
            {
                var sys = Traverse.Create(__instance).Field("sys").GetValue<L2System>();
                sys?.runToMojiScFlagQ();   // apply any pending flag changes
            }
            static void Postfix(ShopScript __instance)
            {
                var itemId = Traverse.Create(__instance).Field("item_id").GetValue<string[]>();
                var trueName = Traverse.Create(__instance).Field("true_name").GetValue<string[]>();
                var soldOut = Traverse.Create(__instance).Field("isSouldOut").GetValue<bool[]>();
                var sys = Traverse.Create(__instance).Field("sys").GetValue<L2System>();

                if (itemId == null || soldOut == null || sys == null) return;

                bool anyChanged = false;

                for (int i = 0; i < 3 && i < itemId.Length; i++)
                {
                    if (itemId[i] == null) continue;

                    // Own-world Sacred Orbs (incl. bonus orbs >10) don't ride the sheet-31
                    // AP-Item pipeline. Vanilla itemCallBack leaves item_id as the raw name
                    // ("Sacred Orb12"), so vanilla setSouldOut can't mark bonus orbs sold out:
                    // they live in unnamed sheet-2 scratch flags and name-based getItemNum
                    // returns -1. Resolve the slot from the orb's own per-orb flag instead.
                    // (StartsWith also covers the standalone-mode form where item_id == "Sacred Orb".)
                    if (itemId[i].StartsWith("Sacred Orb") && trueName != null && i < trueName.Length
                        && Patches.ShopSetSoldOutPatch.TryGetSacredOrbSoldOut(sys, trueName[i], out bool orbSoldOut))
                    {
                        if (soldOut[i] != orbSoldOut)
                        {
                            soldOut[i] = orbSoldOut;
                            anyChanged = true;
                        }
                        Plugin.Log.LogDebug(
                            $"[AP] Shop setSouldOut slot {i}: Sacred Orb '{trueName[i]}' -> soldOut={orbSoldOut}");
                        continue;
                    }

                    // Format: "ItemName FlagIndex"
                    var parts = itemId[i].Split(' ');
                    if (parts.Length < 2) continue;

                    if (!int.TryParse(parts[parts.Length - 1], out int flagIndex))
                        continue;

                    short flagVal = 0;
                    sys.getFlag(31, flagIndex, ref flagVal);
                    bool nowSoldOut = (flagVal != 0);

                    if (soldOut[i] != nowSoldOut)
                    {
                        soldOut[i] = nowSoldOut;
                        anyChanged = true;
                    }

                    Plugin.Log.LogDebug(
                        $"[AP] Shop setSouldOut slot {i}: flag31[{flagIndex}]={flagVal} -> soldOut={nowSoldOut}");
                }

                // Re-draw price column so "---" reflects updated state
                if (anyChanged)
                    Traverse.Create(__instance).Method("drawItems").GetValue();
            }
        }
    }
}