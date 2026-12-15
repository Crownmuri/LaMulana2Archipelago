using LaMulana2Archipelago.Archipelago;
using LaMulana2Archipelago.Patches;
using LaMulana2RandomizerShared;
using System.Collections.Generic;

namespace LaMulana2Archipelago.Managers
{
    public static class CheckManager
    {
        // Must match your AP world base location id (LocationTable used 430000)
        private const long BaseApLocationId = 430000;

        // Own AP items are BASE_ITEM_ID + game_id (see GlossaryManager.ApBaseItemId).
        private const long BaseApItemId = 420000;

        private static bool gameplayReady = false;

        // Dedup by AP location id (works even if multiple LM2 flags map to same location)
        private static readonly HashSet<long> reportedLocations = new HashSet<long>();

        // Lazily built from ShopCellMap on first use, cleared on Reset().
        private static HashSet<long> _shopApLocationIds;

        // Track which numbered ankh jewel is at the current pickup location.
        // Read by ItemDialogPatch to resolve "Ankh Jewel (BossName)" for in-game pickups.
        public static string PendingAnkhJewelName { get; internal set; }

        // =====================================================================
        // Gameplay gate
        // =====================================================================

        public static void MarkGameplayReady()
        {
            if (gameplayReady) return;
            gameplayReady = true;
            Plugin.Log.LogInfo("[CHECK] Gameplay is now active");
        }

        // =====================================================================
        // Flag notification entry points
        // =====================================================================

        public static void NotifyStringFlag(int seet, string name, int value)
        {
            if (ItemGrantRecursiveGuard.IsGranting) return;

            if (!gameplayReady)
            {
                Plugin.Log.LogDebug("[CHECK] Ignored string flag outside gameplay: " + name + " = " + value);
                return;
            }

            LocationID location;
            if (LocationFlagMap.TryGetString(seet, name, out location))
                ReportLocation(location);
        }

        public static void NotifyNumericFlag(int seet, int flag, short value)
        {
            if (ItemGrantRecursiveGuard.IsGranting) return;

            if (!gameplayReady)
            {
                Plugin.Log.LogDebug("[CHECK] Ignored numeric flag outside gameplay");
                return;
            }

            LocationID location;
            if (LocationFlagMap.TryGetNumeric(seet, flag, value, out location))
                ReportLocation(location);
        }

        public static void NotifyLocation(LocationID location)
        {
            if (!gameplayReady)
            {
                Plugin.Log.LogDebug("[CHECK] Ignored direct location outside gameplay: " + location);
                return;
            }

            ReportLocation(location);
        }

        /// <summary>
        /// Silent shop auto-collect: send the AP location check without dialog
        /// priming or local item grants.
        ///
        /// Nothing is granted here, and — contrary to what this comment used to
        /// claim — no echo arrives to do it either: we connect with
        /// ItemsHandlingFlags.RemoteItems, so the server never sends our own
        /// items back (see the note on TryDeliverOwnGlossaryRom below). What
        /// actually happens per owner:
        ///   • Foreign item → the server delivers it to its owner. Correct that
        ///     we grant nothing locally.
        ///   • Own ammo/weight refill (ItemID 182-190, the only ids routed here
        ///     by ShopDialogPatch's auto-collect) → nothing to deliver; the shop
        ///     slot stays purchasable, so the check is all this location owes.
        ///   • Own glossary ROM → delivered directly, below.
        /// </summary>
        /// <summary>
        /// Reports a location's check without priming any dialog or granting
        /// anything locally — <see cref="NotifyApLocationId"/> by LocationID.
        ///
        /// Used when a collapsed AP item (Sacred Orb / Crystal Skull / Ankh Jewel)
        /// arrives beyond what the seed placed in other worlds: the grant consumes
        /// one of OUR placements instead, stamping its unique flag so the chest or
        /// pickup stops spawning. That flag is this location's trigger, but the
        /// write happens inside ItemGrantRecursiveGuard and so never reports on its
        /// own — hence this direct call, which keeps the location from being
        /// orphaned once its item is gone from the world.
        /// </summary>
        public static void NotifyLocationSilently(LocationID location)
        {
            NotifyApLocationId(ToApLocationId(location));
        }

        public static void NotifyApLocationId(long apLocationId)
        {
            if (!gameplayReady)
            {
                Plugin.Log.LogDebug("[CHECK] Ignored shop auto-collect outside gameplay: AP " + apLocationId);
                return;
            }

            if (reportedLocations.Contains(apLocationId))
                return;

            if (!ArchipelagoClient.Authenticated && !ArchipelagoClient.OfflineMode && !ShadowSaveManager.HasDetachedSession)
                return;

            var client = ArchipelagoClientProvider.Client;
            if (client == null) return;

            // Already-checked on the server: dedupe locally and bail.
            if (ArchipelagoClient.ServerData.CheckedLocations.Contains(apLocationId))
            {
                reportedLocations.Add(apLocationId);
                return;
            }

            reportedLocations.Add(apLocationId);
            Plugin.Log.LogInfo("[CHECK] Reporting location: AP " + apLocationId + " (shop auto-collect)");
            client.SendLocationCheck(apLocationId);
            TryDeliverOwnGlossaryRom(apLocationId);
            TryDeliverOwnCostume(apLocationId);
            GuardianSoulManager.TryDeliverOwnSoulOnCheck(apLocationId);
        }

        /// <summary>
        /// Re-run the direct own-item deliveries (glossary ROM, costume, guardian soul) for a
        /// location whose check was already reported. These items exist only through the
        /// report (no grant flags on the pickup), so without this a pot, chest, shop slot or
        /// chip picked again after a death/load rewound the item would give nothing. All
        /// three are idempotent — a no-op when the save still has the item.
        ///
        /// Deliberately NOT called from NotifyApLocationId: its callers (shop refill
        /// auto-collect on display, collapsed-item claims) never hold these item classes,
        /// and the shop one fires without a purchase.
        /// </summary>
        private static void RedeliverOwnDirectItems(long apLocation)
        {
            TryDeliverOwnGlossaryRom(apLocation);
            TryDeliverOwnCostume(apLocation);
            GuardianSoulManager.TryDeliverOwnSoulOnCheck(apLocation);
        }

        /// <summary>
        /// Own-world traps ride the per-location AP placeholder (randomizer.py
        /// _is_glosspot_own), and our own items are never echoed back
        /// (ItemsHandlingFlags.RemoteItems), so fire them here on the first report.
        /// Only called past ReportLocation's dedup, so a re-pickup after a rewind
        /// doesn't re-trigger.
        /// </summary>
        private static void TryDeliverOwnTrap(long apLocation)
        {
            try
            {
                var scouted = ArchipelagoClientProvider.Client?.GetItemAtLocation(apLocation);
                if (scouted == null || !scouted.IsOwnItem) return;
                int gameId = (int)(scouted.ItemId - BaseApItemId);
                if (!TrapManager.IsTrap(gameId)) return;
                Plugin.Log.LogInfo("[TRAP] Own-world " + TrapManager.Name(gameId) + " found at AP " + apLocation);
                // Evil horn for every location type (freestanding FakeItems set it
                // themselves too; a repeat write is harmless).
                TrapManager.PlayEvilHorn(UnityEngine.Object.FindObjectOfType<L2Base.L2System>());
                TrapManager.EnqueueOwn(gameId);
            }
            catch (System.Exception ex)
            {
                Plugin.Log.LogWarning("[TRAP] own trap delivery on check failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Glossary ROMs at NON-chip locations (shops, chests, NPC/Kataribe item-gives, puzzle
        /// rewards) suppress the local grant and would otherwise rely on the AP echo of our own
        /// item — which doesn't arrive for own-world finds, because ArchipelagoClient connects
        /// with ItemsHandlingFlags.RemoteItems (other worlds' items only; the IncludeOwnItems
        /// bit is not set). So deliver the entry directly here, the moment its check is reported
        /// (idempotent with MonsterChipGlossaryPatch, which already delivers chip-based glossary
        /// directly). Foreign items are ignored (they go to their owner via the normal echo).
        /// </summary>
        private static void TryDeliverOwnGlossaryRom(long apLocation)
        {
            try
            {
                var client = ArchipelagoClientProvider.Client;
                if (client == null) return;
                var scouted = client.GetItemAtLocation(apLocation);
                if (!GlossaryManager.IsOwnGlossaryRom(scouted)) return;

                var sys = UnityEngine.Object.FindObjectOfType<L2Base.L2System>();
                if (sys == null) return;

                ItemGrantManager.DeliverGlossaryRom(sys, GlossaryManager.RomGameId(scouted.ItemId));
            }
            catch (System.Exception ex)
            {
                Plugin.Log.LogWarning("[GLOSSARY] direct delivery on check failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Persist an own-world costume the moment its location check is reported.
        /// Similar implementation to <see cref="TryDeliverOwnGlossaryRom"/>.
        ///
        /// Costumes (costumesanity) live in <see cref="CostumeManager"/>'s received
        /// bitmask, not the vanilla clothbox — <see cref="Patches.ClothBoxPatch"/>
        /// regenerates the sheet-2 cloth flags from that mask on every load. The AP
        /// receive path calls <see cref="CostumeManager.MarkReceived"/>, but an
        /// OWN-world costume (solo seed, or self-placed) never rides that path: we
        /// connect with ItemsHandlingFlags.RemoteItems instead.
        /// </summary>
        private static void TryDeliverOwnCostume(long apLocation)
        {
            try
            {
                if (!CostumeManager.Enabled) return;
                if (!TryResolveOwnCostume(apLocation, out ItemID costumeId)) return;

                var sys = UnityEngine.Object.FindObjectOfType<L2Base.L2System>();
                if (sys == null) return;

                // Also runs on repeat reports (dedup re-delivery); skip quietly if already held.
                if (CostumeManager.IsReceived(sys, System.Array.IndexOf(CostumeManager.Costumes, costumeId)))
                    return;

                CostumeManager.MarkReceived(sys, costumeId);
                Plugin.Log.LogInfo("[COSTUME] Own costume persisted on check: " + costumeId
                    + " (AP loc " + apLocation + ")");
            }
            catch (System.Exception ex)
            {
                Plugin.Log.LogWarning("[COSTUME] own-costume persistence on check failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Resolves the own-world costume at an AP location, if any. Prefers the
        /// online scout cache (an own item whose id maps to a costume); falls back
        /// to the seed's placement map for offline seeds, where every placed item is
        /// own-world. Returns false for foreign costumes and non-costume items.
        /// </summary>
        private static bool TryResolveOwnCostume(long apLocation, out ItemID costumeId)
        {
            costumeId = default(ItemID);

            var scouted = ArchipelagoClientProvider.Client?.GetItemAtLocation(apLocation);
            if (scouted != null)
            {
                if (!scouted.IsOwnItem) return false;
                var id = (ItemID)(scouted.ItemId - BaseApItemId);
                if (!CostumeManager.IsCostume(id)) return false;
                costumeId = id;
                return true;
            }

            // Offline / pre-scout race: everything in a solo seed is own-world, so
            // the seed placement map is authoritative for ownership.
            LocationID loc = (LocationID)(apLocation - BaseApLocationId);
            if (SeedFlagMapBuilder.LocationToItem.TryGetValue(loc, out ItemID seedItem)
                && CostumeManager.IsCostume(seedItem))
            {
                costumeId = seedItem;
                return true;
            }

            return false;
        }

        // =====================================================================
        // Core report
        // =====================================================================

        private static void ReportLocation(LocationID location)
        {
            long apLocation = ToApLocationId(location);

            if (reportedLocations.Contains(apLocation))
            {
                Plugin.Log.LogDebug("[CHECK] Already reported: " + location);
                // A repeat pickup after a death/load: the check is already sent, but the
                // rewind may have taken away an item only the first report delivered.
                RedeliverOwnDirectItems(apLocation);
                return;
            }

            if (!ArchipelagoClient.Authenticated && !ArchipelagoClient.OfflineMode && !ShadowSaveManager.HasDetachedSession)
            {
                Plugin.Log.LogDebug("[CHECK] No AP session, skipping report");
                return;
            }

            var client = ArchipelagoClientProvider.Client;
            if (client == null)
            {
                Plugin.Log.LogDebug("[CHECK] Client is null, skipping report");
                return;
            }

            reportedLocations.Add(apLocation);
            Plugin.Log.LogInfo("[CHECK] Reporting location: " + location + " (AP " + apLocation + ")");

            bool isFillerItem = false;
            ItemID itemAtLocation;
            if (SeedFlagMapBuilder.LocationToItem.TryGetValue(location, out itemAtLocation))
            {
                int raw = (int)itemAtLocation;
                // Filler ranges: ChestWeight (191-290), FakeItem (291-390), NPCMoney (391-400), FakeScan (401-415)
                // FakeItem freestanding filler shows only a pop-up + SFX (no dialog), so skip dialog priming.
                isFillerItem = (raw >= 191 && raw <= 390);
                // Our own glossary ROMs (2000-2251) deliver via the floating popup
                // (DeliverGlossaryRom), not the get-item dialog — skip the prime too.
                if (raw >= 2000 && raw <= 2251)
                    isFillerItem = true;
            }

            if (!IsShopLocation(apLocation, client))
            {
                bool kataribeHandled = (apLocation == KataribeDialogPatch.LastPrimedApLocationId);
                KataribeDialogPatch.LastPrimedApLocationId = -1L; // consume it

                bool chestFillerHandled = Managers.SetItemApPatch.ChestFillerDialog;
                Managers.SetItemApPatch.ChestFillerDialog = false;

                bool potFillerHandled = ItemPotPatch.PotFillerDialog;
                ItemPotPatch.PotFillerDialog = false;

                // A guardian kill is an event-only check — no item, no dialog of its
                // own. Leave any pending label completely alone: item grants are held
                // across the death fanfare, so a label primed for a queued AP item
                // routinely outlives the frame it was primed on and its dialog only
                // opens after the auto-return. Treating it as stale here would eat it.
                // Same for the Obliterated check sent alongside it: nothing drops.
                // GuardianSoulManager primes its own label when it grants the item.
                if (BossKillTracker.IsGuardianLocation(location)
                    || GuardianSoulManager.IsObliteratedLocation(location))
                {
                    Plugin.Log.LogDebug("[CHECK] Skipping dialog prime — guardian kill");
                }

                else if (isFillerItem)
                {
                    Plugin.Log.LogDebug("[CHECK] Skipping dialog prime — filler item");
                }

                // Don't overwrite a dialog label that was already primed this frame
                // (e.g. two pickups on the same frame — show the first, skip the second).
                // A prime from a *previous* frame is stale: the dialog never opened
                // to consume it (e.g. AP placeholder chest whose item dialog was
                // skipped), so we discard it and prime fresh for this pickup.
                else if (ItemDialogPatch.PendingDisplayLabel != null
                         && ItemDialogPatch.LastPrimedFrame == UnityEngine.Time.frameCount)
                {
                    Plugin.Log.LogInfo("[CHECK] Skipping dialog prime — another label already pending");
                }

                else if (!kataribeHandled && !chestFillerHandled && !potFillerHandled)
                {
                    // If a stale prime from a previous frame survived (dialog
                    // never opened to consume it), wipe all of its sidecar
                    // state so it can't leak into this pickup's dialog.
                    if (ItemDialogPatch.PendingDisplayLabel != null)
                        DiscardStaleDialogPrime();

                    // Tell the dialog which location it is for, so own glossary ROMs /
                    // Guardian Souls get their icon. Chip and NPC glossary checks open a
                    // bare "AP Item" dialog with no sheet-31 suffix to resolve from.
                    ItemDialogApItemPatch.PendingApLocationId = apLocation;

                    var scouted = client.GetItemAtLocation(apLocation);

                    if (scouted != null)
                    {
                        bool isForOtherPlayer = !scouted.IsOwnItem;

                        ItemDialogPatch.PendingDisplayLabel = scouted.ItemName;

                        if (isForOtherPlayer)
                        {
                            ItemDialogPatch.PendingRecipientName = scouted.PlayerName;
                            ItemDialogPatch.PendingRecipientColorHex = scouted.ClassificationColorHex;
                            ItemDialogPatch.PendingRecipientIconClass = scouted.IconClass;
                        }

                        string label = isForOtherPlayer
                            ? scouted.ItemName + " (" + scouted.PlayerName + ")"
                            : scouted.ItemName;
                        Plugin.Log.LogInfo("[CHECK] Dialog label primed: \"" + label + "\"");
                    }
                    else if (SceneRandomizer.Instance != null)
                    {
                        // No scout cache (offline mode or pre-scout race): fall back
                        // to the seed.lm2ap location_labels so AP-specific names like
                        // "Ankh Jewel (Vritra)" still show in the dialog. Display-only;
                        // the engine's itemLabel keeps its vanilla flag-safe value.
                        string apLabel = SceneRandomizer.Instance.GetLabelForLocation(location);
                        if (!string.IsNullOrEmpty(apLabel))
                        {
                            ItemDialogPatch.PendingDisplayLabel = apLabel;
                            Plugin.Log.LogInfo("[CHECK] Dialog label primed from seed.lm2ap: \"" + apLabel + "\"");
                        }
                    }

                    PendingAnkhJewelName = null;
                    if (itemAtLocation >= ItemID.AnkhJewel1 && itemAtLocation <= ItemID.AnkhJewel9)
                    {
                        int jewIdx = (int)(itemAtLocation - ItemID.AnkhJewel1) + 1;
                        PendingAnkhJewelName = "Ankh Jewel" + jewIdx;
                        Plugin.Log.LogInfo("[CHECK] Pending ankh jewel for dialog: " + PendingAnkhJewelName);
                    }
                }
                else
                {
                    Plugin.Log.LogDebug("[CHECK] Skipping dialog prime — "
                        + (chestFillerHandled ? "chest filler drop" : "kataribe handled it"));
                }
            }

            client.SendLocationCheck(apLocation);
            TryDeliverOwnTrap(apLocation);
            TryDeliverOwnGlossaryRom(apLocation);
            TryDeliverOwnCostume(apLocation);
            GuardianSoulManager.TryDeliverOwnSoulOnCheck(apLocation);
        }

        /// <summary>
        /// Wipes a dialog prime (and all of its sidecar state) that survived from an
        /// earlier frame without a dialog opening to consume it, so it can't leak
        /// into an unrelated pickup's dialog.
        /// </summary>
        private static void DiscardStaleDialogPrime()
        {
            Plugin.Log.LogWarning("[CHECK] Discarding stale dialog label: \""
                + ItemDialogPatch.PendingDisplayLabel + "\"");
            ItemDialogPatch.PendingDisplayLabel = null;
            ItemDialogPatch.PendingSenderName = null;
            ItemDialogPatch.PendingRecipientName = null;
            ItemDialogPatch.PendingRecipientColorHex = null;
            ItemDialogPatch.PendingRecipientIconClass = null;
            ItemDialogApItemPatch.PendingApLocationId = -1L;
        }

        // =====================================================================
        // Shop location detection
        // =====================================================================

        private static bool IsShopLocation(long apLocationId, ArchipelagoClient client)
        {
            if (_shopApLocationIds == null)
                BuildShopLocationIds(client);

            return _shopApLocationIds != null && _shopApLocationIds.Contains(apLocationId);
        }

        private static void BuildShopLocationIds(ArchipelagoClient client)
        {
            _shopApLocationIds = new HashSet<long>();

            // CellToLocation values may contain duplicates (e.g. Hiner/BTK have two ShopIds
            // pointing at the same location name), so track seen names to avoid double-resolving.
            var seen = new HashSet<string>();
            foreach (var locName in ShopCellMap.CellToLocation.Values)
            {
                if (!seen.Add(locName)) continue;

                long? id = client == null ? null : client.GetLocationIdByName(locName);
                if (id.HasValue)
                {
                    _shopApLocationIds.Add(id.Value);
                    continue;
                }

                // Offline there is no session to resolve names against, so the
                // set came out empty and IsShopLocation answered false for
                // everything -- which is why shop purchases still primed an
                // item dialog. The seed's own name->LocationID map works
                // without a server.
                LocationID resolved = ShopCellMap.ResolveLocationId(locName);
                if (resolved != LocationID.None)
                    _shopApLocationIds.Add(ToApLocationId(resolved));
            }

            Plugin.Log.LogInfo("[CHECK] Built shop location id set: " + _shopApLocationIds.Count + " entries");
        }

        // =====================================================================
        // Helpers
        // =====================================================================

        /// <summary>
        /// Returns true if this AP location ID was already reported in the current session
        /// (local dedup cache). Used by SnapMenuPatch to prevent duplicate mural grants.
        /// </summary>
        public static bool IsLocationReported(long apLocationId)
        {
            return reportedLocations.Contains(apLocationId);
        }

        private static long ToApLocationId(LocationID location)
        {
            // AP IDs are contiguous: AP = 430000 + (int)LocationID
            return BaseApLocationId + (int)location;
        }

        /// <summary>
        /// Returns true when the AP item at the world location identified by
        /// (<paramref name="sheet"/>, <paramref name="flag"/>) carries the AP
        /// progression (Advancement) flag. Used by world-drop sprite patches to
        /// choose the "up arrow" progressive icon. Returns false when unknown —
        /// offline, the flag isn't mapped to a location, or the location hasn't
        /// been scouted yet — so callers fall back to the plain icon.
        /// </summary>
        public static bool IsApItemProgression(int sheet, int flag)
        {
            if (!LocationFlagMap.TryGetNumeric(sheet, flag, out LocationID location))
                return false;

            return IsApItemProgressionAt(location);
        }

        /// <summary>
        /// Same as <see cref="IsApItemProgression"/> but for callers that already
        /// hold the resolved <see cref="LocationID"/> (pots, free-standing items).
        /// </summary>
        public static bool IsApItemProgressionAt(LocationID location)
        {
            var client = ArchipelagoClientProvider.Client;
            if (client == null) return false;

            var scouted = client.GetItemAtLocation(ToApLocationId(location));
            return scouted != null && scouted.IsProgression;
        }

        /// <summary>
        /// Visual icon class (progression / trap / plain) for the AP item at the
        /// world location (<paramref name="sheet"/>, <paramref name="flag"/>). Returns
        /// <see cref="ApIconClass.Plain"/> when unknown — offline, unmapped flag, or
        /// unscouted — so callers fall back to the plain AP icon.
        /// </summary>
        public static ApIconClass GetApIconClass(int sheet, int flag)
        {
            if (!LocationFlagMap.TryGetNumeric(sheet, flag, out LocationID location))
                return ApIconClass.Plain;

            return GetApIconClassAt(location);
        }

        /// <summary>
        /// Same as <see cref="GetApIconClass"/> but for callers that already hold the
        /// resolved <see cref="LocationID"/> (pots, free-standing items, dialogs).
        /// </summary>
        public static ApIconClass GetApIconClassAt(LocationID location)
        {
            var client = ArchipelagoClientProvider.Client;
            if (client == null) return ApIconClass.Plain;

            var scouted = client.GetItemAtLocation(ToApLocationId(location));
            return scouted != null ? scouted.IconClass : ApIconClass.Plain;
        }

        // =====================================================================
        // Reset
        // =====================================================================

        public static void Reset()
        {
            // Socket drop mid-run: the player is still in gameplay and their checks
            // are queued for the next connect, so keep reporting live.
            gameplayReady = gameplayReady && ShadowSaveManager.HasDetachedSession;
            reportedLocations.Clear();
            _shopApLocationIds = null;
            PendingAnkhJewelName = null;
            ItemGrantStateGuard.IsPostExitTalkActive = false;
            ItemGrantStateGuard.PostTalkGraceUntil = 0f;
            BossKillTracker.Reset();
            DissonanceTracker.Reset();
            EventFlagTracker.Reset();
            HarpShopPriceTracker.Reset();
            DlcBossGoalTracker.Reset();
            GlossaryGoalTracker.Reset();
            GuardianSoulManager.Reset();
            Plugin.Log.LogInfo("[CHECK] CheckManager reset");
        }
    }
}