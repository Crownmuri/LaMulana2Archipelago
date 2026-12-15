using BepInEx;
using L2Base;
using L2Hit;
using LaMulana2RandomizerShared;
using LM2RandomiserMod;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace LaMulana2Archipelago.Managers
{
    public static class ItemGrantManager
    {
        private const long BaseApItemId = 420000;
        private const long BaseApLocationId = 430000;

        // Backoff so a failing item doesn't hard-freeze the game loop.
        // Keyed by the AP queue Index (unique per delivery), NOT by apItemId —
        // multiple deliveries of the same logical item (e.g. all 7 Progressive
        // Beherits share apItemId 420175) must not share a backoff slot, or
        // one transient failure would stall every queued sibling.
        private static readonly Dictionary<int, float> NextAttemptTime = new();
        private static float GlobalCooldownUntil = 0f;

        // True when the most recent successful grant used the popup UI (coins,
        // weights, ammo, pot filler) instead of the item dialog. Plugin.Update
        // reads this to clear ItemDialogPatch.Pending* — otherwise the prime
        // it set before TryGrantItem would leak into the next location check
        // and overwrite that check's dialog label.
        public static bool LastGrantUsedPopupOnly { get; private set; }

        // ─── ItemFlag range for the 12 individually-tracked Crystal Skulls ────────
        private const int CrystalSkullNumberedFlagMin = 140;
        private const int CrystalSkullNumberedFlagMax = 151;

        // The game ships twelve Crystal Skulls and its UI assumes no more.
        // Also enforced in SetItemPatch, which is where the held count grows.
        internal const int MaxCrystalSkulls = 12;

        // Story items that contribute to the vanilla difficulty/progress tally
        // (sheet 3, flag 30). Must mirror SceneRandomizer.CreateGetFlags exactly.
        // Ankh Jewels are handled separately via range check.
        private static readonly ItemID[] DifficultyTallyStoryItems =
        {
            ItemID.DjedPillar,  ItemID.Mjolnir, ItemID.AncientBattery, ItemID.LampofTime, ItemID.PochetteKey,
            ItemID.PyramidCrystal, ItemID.Vessel, ItemID.EggofCreation, ItemID.GiantsFlute, ItemID.CogofAntiquity, ItemID.MulanaTalisman,
            ItemID.HolyGrail, ItemID.Gloves, ItemID.DinosaurFigure, ItemID.GaleFibula, ItemID.FlameTorc, ItemID.PowerBand, ItemID.GrappleClaw,
            ItemID.GaneshaTalisman, ItemID.MaatsFeather, ItemID.Feather, ItemID.FreysShip, ItemID.Harp, ItemID.DestinyTablet, ItemID.SecretTreasureofLife,
            ItemID.OriginSigil, ItemID.BirthSigil, ItemID.LifeSigil, ItemID.DeathSigil, ItemID.ClaydollSuit
        };

        // If true: restored items will show GETITEM animation + SFX + dialogs just like normal grants.
        // If false: restore is silent (recommended default).
        private const bool RestoreWithAnimations = true;

        /// <summary>Time.frameCount of the last GETITEM presentation order.</summary>
        public static int LastPresentationFrame = -100;

        /// <summary>
        /// Set for the duration of a grant that must produce no GETITEM animation,
        /// SFX or dialog. PersistentInventoryManager raises this while replaying
        /// own-world checks after a death/load: those items are ones the player
        /// already collected once, so re-announcing every one of them would mean
        /// sitting through a long dialog chain before regaining control.
        /// </summary>
        public static bool SuppressPresentation = false;

        private static bool ShowPresentation => RestoreWithAnimations && !SuppressPresentation;

        public static bool TryGrantItem(L2System sys, NewPlayer pl, int queueIndex, long apItemId)
        {
            float now = Time.realtimeSinceStartup;

            //if (!ShadowSaveManager.IsApplying)
            //{
            if (now < GlobalCooldownUntil)
                return false;

            if (NextAttemptTime.TryGetValue(queueIndex, out float next) && now < next)
                return false;
            //}

            // Reset before each attempt; only the popup-only branches set this true.
            LastGrantUsedPopupOnly = false;

            try
            {
                int gameId = (int)(apItemId - BaseApItemId);

                // Recognize explicit coin/weight AP IDs 901-910 (coins: 901-906, weights: 907-910).
                // These match ids.py in the apworld (AP Trash block, contiguous with ammo 911-917).
                if (gameId >= 901 && gameId <= 910)
                {
                    LastGrantUsedPopupOnly = true;
                    switch (gameId)
                    {
                        case 901:
                            Plugin.Log.LogInfo($"[ITEM] AP coins: granting 1 coin (AP {apItemId})");
                            GrantCoins(sys, 1, "Coin1");
                            break;
                        case 902:
                            Plugin.Log.LogInfo($"[ITEM] AP coins: granting 10 coins (AP {apItemId})");
                            GrantCoins(sys, 10, "Coin10");
                            break;
                        case 903:
                            Plugin.Log.LogInfo($"[ITEM] AP coins: granting 30 coins (AP {apItemId})");
                            GrantCoins(sys, 30, "Coin30");
                            break;
                        case 904:
                            Plugin.Log.LogInfo($"[ITEM] AP coins: granting 50 coins (AP {apItemId})");
                            GrantCoins(sys, 50, "Coin50");
                            break;
                        case 905:
                            Plugin.Log.LogInfo($"[ITEM] AP coins: granting 80 coins (AP {apItemId})");
                            GrantCoins(sys, 80, "Coin80");
                            break;
                        case 906:
                            Plugin.Log.LogInfo($"[ITEM] AP coins: granting 100 coins (AP {apItemId})");
                            GrantCoins(sys, 100, "Coin100");
                            break;
                        case 907:
                            Plugin.Log.LogInfo($"[ITEM] AP weights: granting 1 weight (AP {apItemId})");
                            GrantWeights(sys, 1, "Weight1");
                            break;
                        case 908:
                            Plugin.Log.LogInfo($"[ITEM] AP weights: granting 5 weights (AP {apItemId})");
                            GrantWeights(sys, 5, "Weight5");
                            break;
                        case 909:
                            Plugin.Log.LogInfo($"[ITEM] AP weights: granting 10 weights (AP {apItemId})");
                            GrantWeights(sys, 10, "Weight10");
                            break;
                        case 910:
                            Plugin.Log.LogInfo($"[ITEM] AP weights: granting 20 weights (AP {apItemId})");
                            GrantWeights(sys, 20, "Weight20");
                            break;
                        default:
                            Plugin.Log.LogWarning($"[ITEM] Unhandled coin/weight AP id: {gameId} (AP {apItemId})");
                            break;
                    }

                    FinishGrant(queueIndex, now);
                    return true;
                }

                // Trap AP items (921-924). Nothing goes into the inventory; the
                // effect is queued and fired by TrapManager.Tick when it's safe.
                if (TrapManager.IsTrap(gameId))
                {
                    LastGrantUsedPopupOnly = true;
                    Plugin.Log.LogInfo($"[ITEM] AP trap: {TrapManager.Name(gameId)} (AP {apItemId}, index {queueIndex})");
                    TrapManager.EnqueueFromQueue(gameId, queueIndex, Patches.ItemDialogPatch.PendingSenderName);
                    FinishGrant(queueIndex, now);
                    return true;
                }

                // Ammo bundle AP items (911-917). IDs match ItemID.cs / ids.py:
                //   911 ShurikenBundle         -> 10 shuriken         (SUB_SYURIKEN)
                //   912 RollingShurikenBundle  -> 10 rolling shuriken (SUB_KURUMA)
                //   913 EarthSpearBundle       -> 10 earth spears     (SUB_DAICHI)
                //   914 FlareBundle            -> 10 flares           (SUB_HATUDAN)
                //   915 CaltropsBundle         -> 10 caltrops         (SUB_MAKIBI)
                //   916 ChakramBundle          ->  1 chakram          (SUB_CHAKURA)
                //   917 BombBundle             ->  3 bombs            (SUB_BOM)
                if (gameId >= 911 && gameId <= 917)
                {
                    LastGrantUsedPopupOnly = true;

                    switch (gameId)
                    {
                        case 911:
                            Plugin.Log.LogInfo($"[ITEM] AP ammo: granting 10 shuriken (AP {apItemId})");
                            GrantAmmo(sys, L2Hit.SUBWEAPON.SUB_SYURIKEN, 10);
                            break;
                        case 912:
                            Plugin.Log.LogInfo($"[ITEM] AP ammo: granting 10 rolling shuriken (AP {apItemId})");
                            GrantAmmo(sys, L2Hit.SUBWEAPON.SUB_KURUMA, 10);
                            break;
                        case 913:
                            Plugin.Log.LogInfo($"[ITEM] AP ammo: granting 10 earth spears (AP {apItemId})");
                            GrantAmmo(sys, L2Hit.SUBWEAPON.SUB_DAICHI, 10);
                            break;
                        case 914:
                            Plugin.Log.LogInfo($"[ITEM] AP ammo: granting 10 flares (AP {apItemId})");
                            GrantAmmo(sys, L2Hit.SUBWEAPON.SUB_HATUDAN, 10);
                            break;
                        case 915:
                            Plugin.Log.LogInfo($"[ITEM] AP ammo: granting 10 caltrops (AP {apItemId})");
                            GrantAmmo(sys, L2Hit.SUBWEAPON.SUB_MAKIBI, 10);
                            break;
                        case 916:
                            Plugin.Log.LogInfo($"[ITEM] AP ammo: granting 1 chakram (AP {apItemId})");
                            GrantAmmo(sys, L2Hit.SUBWEAPON.SUB_CHAKURA, 1);
                            break;
                        case 917:
                            Plugin.Log.LogInfo($"[ITEM] AP ammo: granting 3 bombs (AP {apItemId})");
                            GrantAmmo(sys, L2Hit.SUBWEAPON.SUB_BOM, 3);
                            break;
                    }

                    FinishGrant(queueIndex, now);
                    return true;
                }

                // Pot filler items. ItemID.PotFiller01 = 1001 → game ids run
                // 1001..1307, matching PotFiller01..PotFiller307 in ItemID.cs
                // and the 307 entries POT_FILLER_DISTRIBUTION produces in the
                // AP world. 
                if (gameId >= 1001 && gameId <= 1307)
                {
                    LastGrantUsedPopupOnly = true;
                    GrantPotFiller(sys, gameId, apItemId);
                    FinishGrant(queueIndex, now);
                    return true;
                }

                // Guardian Souls (610-618): AP-only, no in-game item. Record the soul
                // (drives the soul gates) and show the get-item dialog; the Ankh
                // Jewel icon stands in, and Plugin.Update's label names the soul.
                if (GuardianSoulManager.IsSoul(gameId))
                {
                    if (ShowPresentation)
                    {
                        TryPlayGetItemPresentation(sys, pl, "Ankh Jewel");

                        // Swap the Ankh Jewel stand-in for the guardian's glossary
                        // portrait: hold-up now, dialog icon when it opens.
                        var soulSprite = Patches.GuardianSoulSprite.FloorIcon(gameId);
                        var holdup = HarmonyLib.Traverse.Create(pl).Field("itemRenderer").GetValue<SpriteRenderer>();
                        if (soulSprite != null && holdup != null)
                            holdup.sprite = soulSprite;
                        Patches.GuardianSoulSprite.PendingDialogSoul = gameId;
                    }
                    GuardianSoulManager.MarkReceived(sys, gameId);
                    FinishGrant(queueIndex, now);
                    return true;
                }

                if (gameId <= 0)
                {
                    Plugin.Log.LogWarning("[ITEM] AP item id out of range (base=" + BaseApItemId + "): " + apItemId);
                    return true; // discard
                }

                // ── Dynamic Filler variant check ────────────────────────────────────
                // Filler ItemIDs: ChestWeight (191-290), FakeItem (291-390),
                // NPCMoney (391-400), FakeScan (401-415).
                if (gameId >= 191 && gameId <= 415)
                {
                    LastGrantUsedPopupOnly = true;

                    FillerRewardMap.GetReward(gameId, out int coinAmount, out int weightAmount, out string boxName);
                    if (coinAmount > 0)
                    {
                        Plugin.Log.LogInfo($"[ITEM] Filler: granting {coinAmount} coins (AP {apItemId})");
                        GrantCoins(sys, coinAmount, boxName);
                    }
                    else
                    {
                        Plugin.Log.LogInfo($"[ITEM] Filler: granting {weightAmount} weights (AP {apItemId})");
                        GrantWeights(sys, weightAmount, boxName);
                    }

                    FinishGrant(queueIndex, now);
                    return true;
                }

                // Glossary ROM items (game ids 2000+). Deliver like an enemy-dropped
                // chip: unlock the encyclopedia entry + bottom-right floating popup
                // (NOT the blocking item-get dialog). Shared with MonsterChipGlossaryPatch
                // so a chip holding our own ROM delivers identically on scan.
                if (GlossaryManager.TryGetBookFlagForItem(gameId, out int _romFlag))
                {
                    LastGrantUsedPopupOnly = true;
                    DeliverGlossaryRom(sys, gameId);
                    Plugin.Log.LogInfo($"[ITEM] Glossary ROM received (AP {apItemId}, gameId {gameId}, flag {_romFlag})");
                    FinishGrant(queueIndex, now);
                    return true;
                }

                // Collapsed AP families (Sacred Orb, Sacred Orb (Bonus), Crystal
                // Skull, Ankh Jewel) arrive under one shared AP id per family —
                // the real game id stayed behind on the apworld side. Swap in a
                // concrete member of the family so every numbered branch below
                // (unique flag, orb/skull counters, difficulty tally,
                // auto-place-skull) runs exactly as it does for an own-world
                // pickup. See CollapsedItemResolver for how the stand-in is
                // chosen and why it may never take a slot the seed reserved.
                CollapsedItemResolver.Outcome collapsed;
                ItemID collapsedInstance;
                LocationID collapsedWorldLocation;

                // A surplus copy re-granted by the shadow restore after a rewind
                // already paid with a specific own placement, and that check
                // survived the rewind. Reuse it: running the resolver again would
                // spend a SECOND placement (the first one's flag may already be
                // back via persistent-inventory replay) and report its check.
                if (CollapsedItemResolver.IsCollapsedFamily(gameId)
                    && ShadowSaveManager.TryGetSurplusClaim(queueIndex, out int claimedLoc)
                    && SeedFlagMapBuilder.LocationToItem.TryGetValue((LocationID)claimedLoc, out ItemID claimedItem)
                    && CollapsedItemResolver.IsMemberOf(gameId, claimedItem))
                {
                    var checkedLocs = Archipelago.ArchipelagoClient.ServerData?.CheckedLocations;
                    bool replayRestoresIt = PersistentInventoryManager.Enabled
                        && checkedLocs != null
                        && checkedLocs.Contains(BaseApLocationId + claimedLoc);

                    if (CollapsedItemResolver.IsClaimed(sys, claimedItem) || replayRestoresIt)
                    {
                        Plugin.Log.LogInfo($"[ITEM] Surplus AP item {apItemId} (index {queueIndex}) already "
                            + $"paid with {claimedItem} at {(LocationID)claimedLoc}; "
                            + (replayRestoresIt ? "persistent inventory restores it." : "already held."));
                        LastGrantUsedPopupOnly = true;
                        FinishGrant(queueIndex, now);
                        return true;
                    }

                    // Persistent inventory off: nothing else gives this
                    // placement back, so re-grant exactly it. Its check is
                    // already reported, so no new location is touched.
                    collapsed = CollapsedItemResolver.Outcome.Resolved;
                    collapsedInstance = claimedItem;
                    collapsedWorldLocation = LocationID.None;
                }
                else
                {
                    collapsed = CollapsedItemResolver.Resolve(
                        sys, gameId, out collapsedInstance, out collapsedWorldLocation);
                }

                if (collapsed == CollapsedItemResolver.Outcome.Resolved
                    || collapsed == CollapsedItemResolver.Outcome.ClaimedFromWorld)
                {
                    Plugin.Log.LogInfo($"[ITEM] Collapsed AP item {apItemId} (gameId {gameId}) -> {collapsedInstance}");
                    gameId = (int)collapsedInstance;
                }
                else if (collapsed == CollapsedItemResolver.Outcome.Full
                         || collapsed == CollapsedItemResolver.Outcome.NotInSeed)
                {
                    // No item to hand over, and no dialog will open — flag it as a
                    // popup-only grant so Plugin.Update clears the label it primed
                    // instead of leaking it onto the next location check. The
                    // resolver has already logged which case this is.
                    Plugin.Log.LogWarning($"[ITEM] Discarded collapsed item (AP {apItemId}, gameId {gameId}).");
                    LastGrantUsedPopupOnly = true;
                    FinishGrant(queueIndex, now);
                    return true;
                }

                ItemID itemId = (ItemID)gameId;
                if (!Enum.IsDefined(typeof(ItemID), itemId))
                {
                    Plugin.Log.LogWarning("[ITEM] Unknown ItemID enum value: " + gameId + " (AP " + apItemId + ")");
                    return true; // discard
                }

                ItemInfo info = ItemDB.GetItemInfo(itemId);
                if (info == null)
                {
                    Plugin.Log.LogWarning("[ITEM] No ItemInfo found for ItemID=" + itemId + " (AP " + apItemId + ")");
                    return true; // discard
                }

                string itemLabel = info.BoxName;

                if (string.IsNullOrEmpty(itemLabel) || itemLabel.Trim().Length == 0)
                {
                    Plugin.Log.LogWarning("[ITEM] ItemInfo.BoxName empty for ItemID=" + itemId + " (AP " + apItemId + ")");
                    return true; // discard
                }

                // Costume unlocks (costumesanity): don't route through sys.setItem.
                // Fashion availability is gated by the X-block (sheet-2 flags), which
                // the game regenerates from the clothbox on every load — CostumeManager
                // owns the AP-received set that stands in for it.
                if (CostumeManager.IsCostume(itemId))
                {
                    if (ShowPresentation)
                        TryPlayGetItemPresentation(sys, pl, itemLabel);
                    CostumeManager.MarkReceived(sys, itemId);
                    Plugin.Log.LogInfo($"[ITEM] Costume unlocked: {itemLabel} (AP {apItemId})");
                    FinishGrant(queueIndex, now);
                    return true;
                }

                Plugin.Log.LogInfo($"[ITEM] Granting AP item {apItemId} -> {itemLabel} (ItemID={itemId})");

                // Progressive Beherit: AP grants must NOT set a unique Beherit flag
                // (sheet=2, flag=170..176). All 7 share the same AP code 420175
                //
                // Increment the count flag and Beherit useitem counter only. The unique
                // flags are set exclusively by physical chest pickups via setItem("BeheritN").
                if (itemId >= ItemID.ProgressiveBeherit1 && itemId <= ItemID.ProgressiveBeherit7)
                {
                    if (ShowPresentation)
                        TryPlayGetItemPresentation(sys, pl, "Beherit");

                    short newCount;
                    using (ItemGrantRecursiveGuard.Begin())
                    {
                        USEITEM useitem = sys.exchengeUseItemNameToEnum("Beherit");
                        sys.haveUsesItem(useitem, true);
                        sys.addUseItemNum(useitem, 1);

                        short count = 0;
                        sys.getFlag(2, 3, ref count);
                        newCount = (short)(count + 1);
                        sys.setFlagData(2, 3, newCount);
                    }

                    Plugin.Log.LogInfo($"[ITEM] AP Progressive Beherit granted (count={newCount}; unique itemid flag not set)");
                    FinishGrant(queueIndex, now);
                    return true;
                }

                bool isNumberedCrystalSkull =
                    itemLabel == "Crystal S" &&
                    info.ItemSheet == 2 &&
                    info.ItemFlag >= CrystalSkullNumberedFlagMin &&
                    info.ItemFlag <= CrystalSkullNumberedFlagMax;

                if (isNumberedCrystalSkull)
                {
                    // Hard ceiling. StatusBarIF.checkCrystalIcon indexes an array by
                    // the held skull count, so a thirteenth throws
                    // IndexOutOfRangeException every time the item menu draws — the
                    // game is unrecoverable from there. The collapsed resolver
                    // already refuses a 13th, but a cheat send of a numbered name
                    // ("Crystal Skull (RoY)") is still in the datapackage and lands
                    // here directly, so gate on the count itself as well.
                    int heldSkulls = sys.getUseItemNum(USEITEM.USE_CRYSTAL_S_B);
                    if (heldSkulls >= MaxCrystalSkulls)
                    {
                        Plugin.Log.LogWarning($"[ITEM] Crystal Skull cap reached ({heldSkulls}/{MaxCrystalSkulls}); "
                            + $"discarding {itemId} (AP {apItemId}).");
                        LastGrantUsedPopupOnly = true;
                        FinishGrant(queueIndex, now);
                        return true;
                    }

                    Plugin.Log.LogInfo($"[ITEM] Crystal Skull: ItemID={itemId} sheet={info.ItemSheet} flag={info.ItemFlag}");
                }

                // The last two only survive resolution when the whole family is
                // reserved by our own seed; they carry no flag of their own, so the
                // stamp below is skipped and only the count applies.
                bool isSacredOrb =
                    (itemId >= ItemID.SacredOrb0 && itemId <= ItemID.SacredOrb9) ||
                    (itemId >= ItemID.SacredOrb10 && itemId <= ItemID.SacredOrb19) ||
                    itemId == ItemID.SacredOrb || itemId == ItemID.SacredOrbBonus;

                bool isMSX3p = itemId == ItemID.MobileSuperx3P;

                // Maps are tracked by per-area flags (sheet=2, flag=111..130).
                // The shared BoxName "Map" makes sys.setItem write to a name lookup
                // that doesn't correspond to any per-area flag, so we have to stamp
                // info.ItemFlag manually — same shape as Sacred Orbs / numbered
                // Crystal Skulls. Local chest pickups don't hit this path because
                // their itemGetFlags already stamp the right (sheet, flag) directly.
                bool isMap = itemId >= ItemID.Map1 && itemId <= ItemID.Map20;

                // Vanilla difficulty/progress tally (sheet=3, flag=30) is bumped
                // by CreateGetFlags for every Ankh Jewel and every story item.
                // Chest/event pickups apply it via itemGetFlags; sys.setItem does
                // not touch this counter, so AP grants must add it manually.
                bool isAnkhJewelItem =
                    itemId >= ItemID.AnkhJewel1 && itemId <= ItemID.AnkhJewel9;
                bool isDifficultyTallyStoryItem =
                    Array.IndexOf(DifficultyTallyStoryItems, itemId) > -1;

                if (isSacredOrb)
                {
                    Plugin.Log.LogInfo($"[ITEM] Sacred Orb: ItemID={itemId} sheet={info.ItemSheet} flag={info.ItemFlag}");
                }

                if (isMap)
                {
                    Plugin.Log.LogInfo($"[ITEM] Map: ItemID={itemId} sheet={info.ItemSheet} flag={info.ItemFlag}");
                }

                //if (!ShadowSaveManager.IsApplying || RestoreWithAnimations)
                if (ShowPresentation)
                    TryPlayGetItemPresentation(sys, pl, itemLabel);

                using (ItemGrantRecursiveGuard.Begin())
                {
             
                    if (itemId >= ItemID.AnkhJewel1 && itemId <= ItemID.AnkhJewel9)
                    {
                        int jewIdx = (int)(itemId - ItemID.AnkhJewel1) + 1;
                        itemLabel = "Ankh Jewel" + jewIdx;
                    }

                    // Progressive Whip/Shield: AP grants always carry "Whip1"/"Shield1"
                    // (every Progressive Whip shares AP code 420061; every Progressive
                    // Shield shares 420076). SetItemPatch maps those literal labels to
                    // setFlagData(num2, 190/193, 1) — the unique chest-marker flags
                    // (hdb keys "d190"/"d193") for the level-1 chest. If a local Whip1
                    // or Shield1 chest exists, that write happens inside
                    // ItemGrantRecursiveGuard.IsGranting and pre-opens the chest while
                    // suppressing its location check (same root cause as Progressive
                    // Beherit).
                    //
                    // Pass the bare "Whip"/"Shield" label instead. SetItemPatch then
                    // skips the explicit Whip1/Shield1 == branch, sets only the named
                    // count flag ("Whip"/"d196"), and runs the mainweapon/subweapon
                    // setup. The unique chest markers stay untouched and only set when
                    // the player physically opens the local chest.
                    if (itemId >= ItemID.Whip1 && itemId <= ItemID.Whip3)
                        itemLabel = "Whip";
                    else if (itemId >= ItemID.Shield1 && itemId <= ItemID.Shield3)
                        itemLabel = "Shield";

                    // Standard grant: increments the consumable UseItem counter.
                    sys.setItem(itemLabel, 1, direct: false, loadcall: false, sub_add: true);

                    if (isNumberedCrystalSkull)
                    {
                        // Stamp individual skull flag
                        sys.setFlagData(info.ItemSheet, info.ItemFlag, 1);

                        // Match vanilla randomiser persistent counters:
                        // sheet 0, flag 32 += 1
                        // sheet 3, flag 30 += 4
                        short skullCount = 0;
                        sys.getFlag(0, 32, ref skullCount);
                        sys.setFlagData(0, 32, (short)(skullCount + 1));

                        short skullTally = 0;
                        sys.getFlag(3, 30, ref skullTally);
                        sys.setFlagData(3, 30, (short)(skullTally + 4));

                        bool autoPlace = LaMulana2Archipelago.Patches.GameFlagResetsPatch.AutoPlaceSkull;
                        if (autoPlace)
                        {
                            int nibiruFlag = (int)itemId - (int)ItemID.SacredOrb4;
                            short cur = 0;
                            sys.getFlag(5, nibiruFlag, ref cur);
                            sys.setFlagData(5, nibiruFlag, (short)(cur + 1));

                            short nibiruTotal = 0;
                            sys.getFlag(5, 47, ref nibiruTotal);
                            sys.setFlagData(5, 47, (short)(nibiruTotal + 1));

                            Plugin.Log.LogInfo("[ITEM] Auto-skull placed: sheet=5 flag=" + nibiruFlag + " (ItemID=" + itemId + ")");
                        }
                    }

                    if (isSacredOrb)
                    {
                        // CALCU.ADD: persistent total orb count (sheet 0, flag 2) += 1
                        short orbCount = 0;
                        sys.getFlag(0, 2, ref orbCount);
                        sys.setFlagData(0, 2, (short)(orbCount + 1));

                        // CALCU.EQR: stamp this specific orb's flag. Skipped for an
                        // unresolved collapsed orb (ItemFlag -1), which owns none.
                        if (info.ItemFlag >= 0)
                            sys.setFlagData(info.ItemSheet, info.ItemFlag, 1);
                    }

                    if (isMap)
                    {
                        // CALCU.EQR: stamp this specific area's map flag.
                        // Matches the original randomizer's CreateGetFlags fall-through:
                        //   sheet=2, flag=111..130, data=1
                        sys.setFlagData(info.ItemSheet, info.ItemFlag, 1);
                    }

                    if (isMSX3p)
                    {
                        // Match vanilla randomiser CreateGetFlags: CALCU.EQR sheet=2 flag=15 -> 2.
                        // setItem("MSX3p",...) alone doesn't stamp the "MSX" flag the game checks
                        // (isHaveItem("MSX") == 2 for the upgraded variant).
                        sys.setFlagData(info.ItemSheet, info.ItemFlag, 2);
                    }

                    if (isAnkhJewelItem || isDifficultyTallyStoryItem)
                    {
                        // Mirror SceneRandomizer.CreateGetFlags: CALCU.ADD sheet=3 flag=30 += 4
                        // (or += 2 for GrappleClaw / HolyGrail). Drives the vanilla
                        // progress/difficulty tally that chest pickups already feed.
                        short diffData = 4;
                        if (itemId == ItemID.GrappleClaw || itemId == ItemID.HolyGrail)
                            diffData = 2;

                        short curDiff = 0;
                        sys.getFlag(3, 30, ref curDiff);
                        sys.setFlagData(3, 30, (short)(curDiff + diffData));

                        Plugin.Log.LogInfo($"[ITEM] Difficulty tally: sheet=3 flag=30 += {diffData} -> {(short)(curDiff + diffData)} (ItemID={itemId})");
                    }
                }

                Plugin.Log.LogInfo($"[ITEM] Granted via sys.setItem: {itemLabel} (AP {apItemId})");

                // A surplus collapsed item was paid for out of our own world: the
                // stamp above already took the chest/pickup out of the world, so
                // close the location out too. The flag write happened inside
                // ItemGrantRecursiveGuard and reported nothing on its own, and this
                // path primes no dialog, so the grant's own label is untouched.
                if (collapsed == CollapsedItemResolver.Outcome.ClaimedFromWorld)
                {
                    Plugin.Log.LogInfo($"[ITEM] Consumed own placement {collapsedInstance}; "
                        + $"reporting {collapsedWorldLocation}.");
                    CheckManager.NotifyLocationSilently(collapsedWorldLocation);
                    ShadowSaveManager.RecordSurplusClaim(queueIndex, (int)collapsedWorldLocation);
                }

                // Record AP id only after success
                //ShadowSaveManager.RecordApItemId(apItemId);

                FinishGrant(queueIndex, now);
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError("[ITEM] TryGrantItem exception: " + ex);

                float delay = 1.0f;
                if (NextAttemptTime.TryGetValue(queueIndex, out float prevNext))
                    delay = Math.Min(8.0f, (prevNext - now) + 1.0f);
                NextAttemptTime[queueIndex] = now + delay;
                GlobalCooldownUntil = now + 0.25f;

                return false;
            }
        }

        // ─────────────────────────────────────────────────────────────────────────
        // Filler grant helpers
        // ─────────────────────────────────────────────────────────────────────────

        private static void GrantCoins(L2System sys, int amount, string dialogKey)
        {
            try
            {
                using (ItemGrantRecursiveGuard.Begin())
                {
                    if (ShowPresentation)
                        ShowFillerPopUp(sys, ItemPopUpController.PopUpType.Coin, amount, 109);

                    sys.setItem("Gold", amount, direct: false, loadcall: false, sub_add: true);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[ITEM] GrantCoins failed: " + ex);
            }
        }

        private static void GrantWeights(L2System sys, int amount, string dialogKey)
        {
            try
            {
                using (ItemGrantRecursiveGuard.Begin())
                {
                    if (ShowPresentation)
                        ShowFillerPopUp(sys, ItemPopUpController.PopUpType.Weight, amount, 23);

                    sys.setItem("Weight", amount, direct: false, loadcall: false, sub_add: true);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[ITEM] GrantWeights failed: " + ex);
            }
        }

        /// <summary>
        /// Own filler picked up in the world, by AP item name ("30 Coins", "1 Weight",
        /// "10 Shuriken", …): straight into the inventory with the pickup popup + SFX,
        /// like a freestanding FakeItem, instead of a physical drop. Returns false when
        /// the name isn't filler (nothing granted).
        /// </summary>
        public static bool GrantFillerReward(L2System sys, string itemName)
        {
            if (sys == null || itemName == null
                || !Patches.ItemPotPatch.TryParseReward(itemName, out string rewardType, out int amount))
                return false;

            switch (rewardType)
            {
                case "Coin":      GrantCoins(sys, amount, itemName); return true;
                case "Weight":    GrantWeights(sys, amount, itemName); return true;
                case "Shuriken":  GrantAmmo(sys, SUBWEAPON.SUB_SYURIKEN, amount); return true;
                case "RShuriken": GrantAmmo(sys, SUBWEAPON.SUB_KURUMA, amount); return true;
                case "ESpear":    GrantAmmo(sys, SUBWEAPON.SUB_DAICHI, amount); return true;
                case "FlareGun":  GrantAmmo(sys, SUBWEAPON.SUB_HATUDAN, amount); return true;
                case "Caltrops":  GrantAmmo(sys, SUBWEAPON.SUB_MAKIBI, amount); return true;
                case "Chakram":   GrantAmmo(sys, SUBWEAPON.SUB_CHAKURA, amount); return true;
                case "Bomb":      GrantAmmo(sys, SUBWEAPON.SUB_BOM, amount); return true;
                default:          return false;
            }
        }

        /// <summary>
        /// Non-blocking filler notification: shows the small popup above the
        /// player (same widget CoinScript/DropItemScript use when picking up
        /// world drops) and plays the given SFX. Does NOT open the item dialog
        /// and does NOT pause the game.
        /// </summary>
        public static void ShowFillerPopUp(L2System sys, ItemPopUpController.PopUpType type, int amount, int seNo)
        {
            try
            {
                var pl = sys?.getPlayer();
                if (pl != null)
                    pl.setPopUp(type, amount);

                if (seNo > 0)
                    PlayPickupSFX(seNo);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[ITEM] ShowFillerPopUp failed: {ex.Message}");
            }
        }

        private static void PlayPickupSFX(int seNo)
        {
            try
            {
                var core = UnityEngine.Object.FindObjectOfType<L2SystemCore>();
                if (core?.seManager != null)
                {
                    int se = core.seManager.playSE(null, seNo);
                    core.seManager.releaseGameObjectFromPlayer(se);
                }
            }
            catch { }
        }

        /// <summary>
        /// Hold-up / dialog icon for a placed item label.
        ///
        /// Mantra, Research and Beherit are placed under instance labels
        /// ("Mantra01", "ProgressiveBeherit1", ...) that L2SystemCore.getItemData
        /// has no entry for, so they have to be mapped to their generic icon by
        /// hand. Callers that skipped this and used the raw label got null back
        /// and left the previous pickup's sprite on screen.
        ///
        /// Returns null only when the label genuinely has no icon; callers
        /// should leave the renderer alone in that case.
        /// </summary>
        public static ItemData ResolveGetItemIcon(string itemLabel)
        {
            if (string.IsNullOrEmpty(itemLabel))
                return null;

            if (itemLabel.Contains("Mantra"))
                return L2SystemCore.getItemData("Mantra");
            if (itemLabel.Contains("Research"))
                return L2SystemCore.getItemData("Research");
            if (itemLabel.Contains("Beherit"))
                return L2SystemCore.getItemData("Beherit");

            return L2SystemCore.getItemData(itemLabel);
        }

        private static void FinishGrant(int queueIndex, float now)
        {
            GlobalCooldownUntil = now + 0.20f;
            NextAttemptTime.Remove(queueIndex);
        }

        /// <summary>
        /// Deliver a glossary ROM: unlock its encyclopedia entry (sheet-20 book flag)
        /// + set the 00system.d55 "last book entry" tracker, then show the bottom-right
        /// floating notification — exactly the enemy-dropped "N Chip" flow. Idempotent:
        /// if the entry is already unlocked, does nothing (no duplicate popup), so it's
        /// safe to call from both MonsterChipGlossaryPatch (own ROM on a scanned chip)
        /// and the AP receipt path (a ROM another world sent us) without double-firing.
        ///
        /// The book flag is set INSIDE the grant guard so CheckManager.NotifyNumericFlag
        /// is suppressed — unlocking an entry must NOT report that entry's scan location.
        /// The entry number == the sheet-20 flagNo (verified: Elder Xelpud = 130).
        /// </summary>
        public static void DeliverGlossaryRom(L2System sys, int gameId)
        {
            if (sys == null) return;
            if (!GlossaryManager.TryGetBookFlagForItem(gameId, out int bookFlag)) return;

            short cur = 0;
            sys.getFlag(20, bookFlag, ref cur);
            if (cur != 0) return; // already unlocked → idempotent

            using (ItemGrantRecursiveGuard.Begin())
            {
                sys.setFlagData(20, bookFlag, 1);                          // unlock entry
                try { sys.setFlagData("00system", "d55", (short)bookFlag); } // last-book tracker
                catch { /* off-by-one safe: floating dialog uses the passed id anyway */ }
            }

            // Match the vanilla "N Chip" enemy-drop flow: SE 23 + floating notification.
            PlayPickupSFX(23);
            try { sys.setFloatingDialog(1, bookFlag); }
            catch (System.Exception fx) { Plugin.Log.LogWarning("[ITEM] Glossary floating dialog failed: " + fx.Message); }
        }

        // ─────────────────────────────────────────────────────────────────────────
        // Ammo grant helper
        // ─────────────────────────────────────────────────────────────────────────

        private static void GrantAmmo(L2System sys, L2Hit.SUBWEAPON sw, int amount)
        {
            try
            {
                // The non-"_B" SUBWEAPON values (SUB_SYURIKEN etc.) are the
                // "have weapon" flags — vanilla ammo pickups live in the "_B"
                // slots (SUB_SYURIKEN_B etc.), which is what addSubWeaponNum
                // and the status bar actually read from for ammo counts.
                L2Hit.SUBWEAPON ammoSw;
                switch (sw)
                {
                    case L2Hit.SUBWEAPON.SUB_SYURIKEN: ammoSw = L2Hit.SUBWEAPON.SUB_SYURIKEN_B; break;
                    case L2Hit.SUBWEAPON.SUB_KURUMA:   ammoSw = L2Hit.SUBWEAPON.SUB_KURUMA_B;   break;
                    case L2Hit.SUBWEAPON.SUB_DAICHI:   ammoSw = L2Hit.SUBWEAPON.SUB_DAICHI_B;   break;
                    case L2Hit.SUBWEAPON.SUB_HATUDAN:  ammoSw = L2Hit.SUBWEAPON.SUB_HATUDAN_B;  break;
                    case L2Hit.SUBWEAPON.SUB_MAKIBI:   ammoSw = L2Hit.SUBWEAPON.SUB_MAKIBI_B;   break;
                    case L2Hit.SUBWEAPON.SUB_CHAKURA:  ammoSw = L2Hit.SUBWEAPON.SUB_CHAKURA_B;  break;
                    case L2Hit.SUBWEAPON.SUB_BOM:      ammoSw = L2Hit.SUBWEAPON.SUB_BOM_B;      break;
                    default:                           ammoSw = sw;                            break;
                }

                using (ItemGrantRecursiveGuard.Begin())
                {
                    sys.addSubWeaponNum(ammoSw, amount);
                }

                if (ShowPresentation)
                {
                    ItemPopUpController.PopUpType popType;
                    switch (sw)
                    {
                        case L2Hit.SUBWEAPON.SUB_SYURIKEN: popType = ItemPopUpController.PopUpType.Shuriken;  break;
                        case L2Hit.SUBWEAPON.SUB_KURUMA:   popType = ItemPopUpController.PopUpType.RShuriken; break;
                        case L2Hit.SUBWEAPON.SUB_DAICHI:   popType = ItemPopUpController.PopUpType.ESpear;    break;
                        case L2Hit.SUBWEAPON.SUB_HATUDAN:  popType = ItemPopUpController.PopUpType.FlareGun;  break;
                        case L2Hit.SUBWEAPON.SUB_MAKIBI:   popType = ItemPopUpController.PopUpType.Caltrops;  break;
                        case L2Hit.SUBWEAPON.SUB_CHAKURA:  popType = ItemPopUpController.PopUpType.Chakram;   break;
                        case L2Hit.SUBWEAPON.SUB_BOM:      popType = ItemPopUpController.PopUpType.Bomb;      break;
                        default:                           popType = ItemPopUpController.PopUpType.Shuriken;  break;
                    }
                    ShowFillerPopUp(sys, popType, amount, 23);
                }

                Plugin.Log.LogInfo($"[ITEM] Granted {amount} {ammoSw} ammo");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[ITEM] GrantAmmo failed for {sw}: {ex}");
            }
        }

        // ─────────────────────────────────────────────────────────────────────────
        // Pot filler grant helper
        // ─────────────────────────────────────────────────────────────────────────

        // Mirrors POT_FILLER_DISTRIBUTION in worlds/lamulana2/items.py. Order
        // and counts must stay in lockstep with Python — the AP world hands out
        // PotFillerNN ids by walking this same list, and we map them back here,
        // so a stale count here does not just miss rewards, it hands out the
        // WRONG ones: every id past the drifted boundary resolves to the next
        // reward along.
        // Sum = 307 pots → uses PotFiller01..PotFiller307 (gameId 1001..1307).
        private static readonly string[] PotFillerRewards =
        {
            "Weight1", "Coin10", "Coin30", "Coin50", "Coin80", "Coin100",
            "Shuriken", "RShuriken", "ESpear", "FlareGun", "Caltrops",
            "Chakram", "Bomb",
        };
        private static readonly int[] PotFillerCounts =
        {
            39, 74, 31, 8, 7, 9,
            23, 16, 23, 24, 17,
            10, 26,
        };

        /// <summary>
        /// Grants pot filler rewards. PotFiller01 = gameId 1001, so idx = gameId - 1001.
        /// Distribution must match POT_FILLER_DISTRIBUTION in items.py exactly.
        /// </summary>
        private static void GrantPotFiller(L2System sys, int gameId, long apItemId)
        {
            int idx = gameId - 1001;

            int cumulative = 0;
            for (int i = 0; i < PotFillerRewards.Length; i++)
            {
                int count = PotFillerCounts[i];
                if (count <= 0) continue;

                if (idx < cumulative + count)
                {
                    DispensePotReward(sys, PotFillerRewards[i], apItemId);
                    return;
                }
                cumulative += count;
            }

            Plugin.Log.LogWarning($"[ITEM] Pot filler index out of range: idx={idx} (AP {apItemId})");
        }

        private static void DispensePotReward(L2System sys, string reward, long apItemId)
        {
            switch (reward)
            {
                case "Coin1":
                    Plugin.Log.LogInfo($"[ITEM] Pot filler: granting 1 coin (AP {apItemId})");
                    GrantCoins(sys, 1, "Coin1");
                    break;
                case "Coin10":
                    Plugin.Log.LogInfo($"[ITEM] Pot filler: granting 10 coins (AP {apItemId})");
                    GrantCoins(sys, 10, "Coin10");
                    break;
                case "Coin30":
                    Plugin.Log.LogInfo($"[ITEM] Pot filler: granting 30 coins (AP {apItemId})");
                    GrantCoins(sys, 30, "Coin30");
                    break;
                case "Coin50":
                    Plugin.Log.LogInfo($"[ITEM] Pot filler: granting 50 coins (AP {apItemId})");
                    GrantCoins(sys, 50, "Coin50");
                    break;
                case "Coin80":
                    Plugin.Log.LogInfo($"[ITEM] Pot filler: granting 80 coins (AP {apItemId})");
                    GrantCoins(sys, 80, "Coin80");
                    break;
                case "Coin100":
                    Plugin.Log.LogInfo($"[ITEM] Pot filler: granting 100 coins (AP {apItemId})");
                    GrantCoins(sys, 100, "Coin100");
                    break;
                case "Weight1":
                    Plugin.Log.LogInfo($"[ITEM] Pot filler: granting 1 weight (AP {apItemId})");
                    GrantWeights(sys, 1, "Weight1");
                    break;
                case "Weight5":
                    Plugin.Log.LogInfo($"[ITEM] Pot filler: granting 5 weights (AP {apItemId})");
                    GrantWeights(sys, 5, "Weight5");
                    break;
                case "Weight10":
                    Plugin.Log.LogInfo($"[ITEM] Pot filler: granting 10 weights (AP {apItemId})");
                    GrantWeights(sys, 10, "Weight10");
                    break;
                case "Weight20":
                    Plugin.Log.LogInfo($"[ITEM] Pot filler: granting 20 weights (AP {apItemId})");
                    GrantWeights(sys, 20, "Weight20");
                    break;
                case "Shuriken":
                    Plugin.Log.LogInfo($"[ITEM] Pot filler: granting 10 shuriken (AP {apItemId})");
                    GrantAmmo(sys, L2Hit.SUBWEAPON.SUB_SYURIKEN, 10);
                    break;
                case "RShuriken":
                    Plugin.Log.LogInfo($"[ITEM] Pot filler: granting 10 rolling shuriken (AP {apItemId})");
                    GrantAmmo(sys, L2Hit.SUBWEAPON.SUB_KURUMA, 10);
                    break;
                case "ESpear":
                    Plugin.Log.LogInfo($"[ITEM] Pot filler: granting 10 earth spears (AP {apItemId})");
                    GrantAmmo(sys, L2Hit.SUBWEAPON.SUB_DAICHI, 10);
                    break;
                case "FlareGun":
                    Plugin.Log.LogInfo($"[ITEM] Pot filler: granting 10 flares (AP {apItemId})");
                    GrantAmmo(sys, L2Hit.SUBWEAPON.SUB_HATUDAN, 10);
                    break;
                case "Caltrops":
                    Plugin.Log.LogInfo($"[ITEM] Pot filler: granting 10 caltrops (AP {apItemId})");
                    GrantAmmo(sys, L2Hit.SUBWEAPON.SUB_MAKIBI, 10);
                    break;
                case "Chakram":
                    Plugin.Log.LogInfo($"[ITEM] Pot filler: granting 1 chakram (AP {apItemId})");
                    GrantAmmo(sys, L2Hit.SUBWEAPON.SUB_CHAKURA, 1);
                    break;
                case "Bomb":
                    Plugin.Log.LogInfo($"[ITEM] Pot filler: granting 3 bombs (AP {apItemId})");
                    GrantAmmo(sys, L2Hit.SUBWEAPON.SUB_BOM, 3);
                    break;
                default:
                    Plugin.Log.LogWarning($"[ITEM] Unknown pot filler reward '{reward}' (AP {apItemId})");
                    break;
            }
        }

        // ─────────────────────────────────────────────────────────────────────────
        // GETITEM animation
        // ─────────────────────────────────────────────────────────────────────────

        private static void TryPlayGetItemPresentation(L2System sys, NewPlayer pl, string itemLabel)
        {
            try
            {
                // Extra safety: never present during restore
                //if (ShadowSaveManager.IsApplying && !RestoreWithAnimations)
                //    return;

                PlayPickupSFX(39);

                // The order is applied on the player's next update, so state
                // still reads normal this frame (see ScriptedPlayerControlPatch).
                LastPresentationFrame = Time.frameCount;
                pl.setActionOder(PLAYERACTIONODER.getitem);

                if (itemLabel.Contains("Whip"))
                {
                    short data = 0;
                    string show = string.Empty;
                    sys.getFlag(2, "Whip", ref data);

                    if (data == 0) show = "Whip";
                    else if (data == 1) show = "Whip2";
                    else show = "Whip3";

                    pl.setGetItem(ref show);
                    var d = L2SystemCore.getItemData(show);
                    if (d != null) pl.setGetItemIcon(d);
                    return;
                }

                if (itemLabel.Contains("Shield"))
                {
                    short data = 0;
                    string show = string.Empty;
                    sys.getFlag(2, 196, ref data);

                    if (data == 0) show = "Shield";
                    else if (data == 1) show = "Shield2";
                    else show = "Shield3";

                    pl.setGetItem(ref show);
                    var d = L2SystemCore.getItemData(show);
                    if (d != null) pl.setGetItemIcon(d);
                    return;
                }

                string shown = itemLabel;
                pl.setGetItem(ref shown);

                var dataDefault = ResolveGetItemIcon(itemLabel);
                if (dataDefault != null)
                    pl.setGetItemIcon(dataDefault);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[ITEM] TryPlayGetItemPresentation failed: " + ex);
            }
        }
    }
}