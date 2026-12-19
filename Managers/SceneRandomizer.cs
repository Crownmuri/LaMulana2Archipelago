using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using L2Base;
using L2Flag;
using L2Hit;
using L2MobTask;
using L2Word;
using LaMulana2Archipelago.Archipelago;
using LaMulana2RandomizerShared;
using LM2RandomiserMod;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace LaMulana2Archipelago.Managers
{
    /// <summary>
    /// Handles all per-scene randomization that the original L2Rando did at scene load.
    /// This replaces the MonoMod-patched L2Rando MonoBehaviour with pure Harmony + Unity calls.
    ///
    /// Activation: after AP connection provides slot_data with item_placements.
    /// </summary>
    public class SceneRandomizer : MonoBehaviour
    {
        public static SceneRandomizer Instance { get; private set; }

        // Placement data (loaded from slot_data)
        private Dictionary<LocationID, ItemID> locationToItemMap = new();
        private Dictionary<LocationID, ShopItem> shopToItemMap = new();
        private List<LocationID> cursedChests = new();
        private Dictionary<ExitID, ExitID> exitToExitMap = new();
        private Dictionary<ExitID, int> soulGateValueMap = new();
        private readonly HashSet<int> processedClosets = new();
        private readonly HashSet<int> processedGates = new();
        // Gate instance id -> the shuffled exit it was rewritten from. Read by
        // EntranceVisitPatch when the gate's transition actually fires.
        private readonly Dictionary<int, ExitID> gateSourceExits = new();
        // Per-location display name. Populated by AP slot_data["location_labels"]
        // (online) or seed.lm2ap (offline). Used to label items in places where
        // the vanilla BoxName doesn't carry the AP-specific suffix, e.g.
        // "Ankh Jewel (Vritra)".
        private Dictionary<LocationID, string> locationLabelMap = new();

        // Settings
        private bool randomSoulGates;
        private bool randomDissonance;

        /// <summary>random_dissonance slot option (dissonances are chest checks, not Beherit absorbs).</summary>
        public bool RandomDissonance => randomDissonance;
        private bool autoPlaceSkull;
        private bool greedyCharon;
        private int echidna;
        private int itemChestColour;
        private int weightChestColour;
        private int apChestColour;
        private ItemID startingWeapon;
        private AreaID startingArea;
        public AreaID StartingArea => startingArea;
        private string startFieldName;
        public bool StartingGame;
        public bool IsRandomising { get; private set; }

        // Prefab cache
        private Dictionary<string, GameObject> objects = new();

        // Game references
        private L2System sys;
        internal L2System System => sys;
        private L2ShopDataBase shopDataBase;
        private L2TalkDataBase talkDataBase;

        // Exposed so the teardown can hand them to WorldDataRestore without
        // re-resolving them off L2System.
        internal L2ShopDataBase ShopDataBase => shopDataBase;
        internal L2TalkDataBase TalkDataBase => talkDataBase;

        // One-time initialization flag for shop/dialogue rewrites
        private bool shopDialogueInitialized;

        // Snapshot of original thank-script cells (sheet,row) → original string.
        // Captured on first ChangeThanksStrings call so we can restore + reapply
        // on reconnect (those cells use += which would otherwise double-stamp).
        // Key: "sheet:row"
        // Static: a disconnect destroys this component, and a fresh instance
        // re-capturing "originals" from already-appended cells would stack the
        // previous seed's get-flags onto the next seed's thank scripts.
        private static readonly Dictionary<string, string> _shopThanksOriginals = new();

        /// <summary>
        /// Tear down the current instance. Instance is cleared immediately:
        /// Object.Destroy only takes effect at the end of the frame, so a
        /// Create() later in the same frame (teardown → apply a new seed) would
        /// otherwise reuse the doomed instance and end the frame with none.
        /// </summary>
        public static void DestroyInstance()
        {
            if (Instance == null) return;
            GameObject go = Instance.gameObject;
            Instance = null;
            Destroy(go);
        }

        public static void Create()
        {
            if (Instance != null) return;
            var go = new GameObject("AP_SceneRandomizer");
            Instance = go.AddComponent<SceneRandomizer>();
            DontDestroyOnLoad(go);
        }

        /// <summary>
        /// Load all placement/settings data from AP slot_data.
        /// Call after successful AP connection.
        /// </summary>
        public void LoadFromSlotData(Dictionary<string, object> slotData, Archipelago.ArchipelagoData serverData)
        {
            locationToItemMap.Clear();
            shopToItemMap.Clear();
            cursedChests.Clear();
            exitToExitMap.Clear();
            EntranceVisitReporter.Reset();
            soulGateValueMap.Clear();
            locationLabelMap.Clear();

            // Item placements
            if (slotData.TryGetValue("item_placements", out object rawPl) && rawPl is JArray placements)
            {
                foreach (var entry in placements)
                {
                    var loc = (LocationID)(int)entry["location"];
                    var item = (ItemID)(int)entry["item"];
                    locationToItemMap[loc] = item;
                }
            }

            // Costumesanity (X-block + closet conversion). Prefer the explicit
            // slot_data flag; fall back to deriving it from the placements (a
            // costume LocationID present ⇒ costumesanity was on) so the offline
            // seed.lm2ap path works without a format bump.
            CostumeManager.Reset();
            bool costumesanity = slotData.TryGetValue("costumesanity", out object csRaw)
                                 && Convert.ToInt32(csRaw) != 0;
            if (!costumesanity)
            {
                foreach (LocationID k in locationToItemMap.Keys)
                {
                    if (k >= LocationID.CostumeChestKimono && k <= LocationID.CostumeChestFishSuit)
                    {
                        costumesanity = true;
                        break;
                    }
                }
            }
            CostumeManager.Enabled = costumesanity;

            // Oannesanity (the DLC) gates whether the Fish Suit is under AP control.
            // Without it the apworld never places the Fish Suit item or its closet,
            // so it must fall back to the vanilla profile clothbox — a player who
            // unlocked it naturally keeps it. Prefer the explicit slot_data flag;
            // fall back to the Fish Suit closet's presence (only emitted when
            // oannesanity is on) so the offline lm2ap path works without a bump.
            bool oannesanity = slotData.TryGetValue("oannesanity", out object oanRaw)
                               ? Convert.ToInt32(oanRaw) != 0
                               : locationToItemMap.ContainsKey(LocationID.CostumeChestFishSuit);
            CostumeManager.OannesanityEnabled = oannesanity;
            Plugin.Log.LogInfo($"[SceneRando] Costumesanity {(costumesanity ? "enabled" : "disabled")}"
                               + $", Oannesanity {(oannesanity ? "enabled" : "disabled")}");

            // Pot placements (offline lm2ap path — online sends pots inside
            // item_placements, but SeedToSlotData splits them into a separate
            // key so the legacy seed.lm2r reader stays unchanged).
            if (slotData.TryGetValue("pot_placements", out object rawPot) && rawPot is JArray potPlacements)
            {
                foreach (var entry in potPlacements)
                {
                    var loc = (LocationID)(int)entry["location"];
                    var item = (ItemID)(int)entry["item"];
                    locationToItemMap[loc] = item;
                }
            }

            // Per-location display labels — accept both the online JObject form
            // (string keys, JValue/string values) and the offline Dictionary
            // form produced by SeedToSlotData.
            if (slotData.TryGetValue("location_labels", out object rawLabels))
            {
                if (rawLabels is JObject labelObj)
                {
                    foreach (var prop in labelObj.Properties())
                    {
                        if (int.TryParse(prop.Name, out int locInt))
                            locationLabelMap[(LocationID)locInt] = (string)prop.Value;
                    }
                }
                else if (rawLabels is IDictionary<int, string> labelDict)
                {
                    foreach (var kvp in labelDict)
                        locationLabelMap[(LocationID)kvp.Key] = kvp.Value;
                }
            }

            // Shop placements
            if (slotData.TryGetValue("shop_placements", out object rawSh) && rawSh is JArray shops)
            {
                foreach (var entry in shops)
                {
                    var loc = (LocationID)(int)entry["location"];
                    var item = (ItemID)(int)entry["item"];
                    int price = (int)entry["price"];
                    shopToItemMap[loc] = new ShopItem(item, price);
                }
            }

            // Cursed locations
            if (slotData.TryGetValue("cursed_locations", out object rawCursed) && rawCursed is JArray cursedArr)
            {
                foreach (var token in cursedArr)
                    cursedChests.Add((LocationID)(int)token);
            }

            // Entrance pairs. Coupled (default): one entry per pair, mirrored both
            // ways. Decoupled ("insanity", full_random_entrances=2): each [a, b] is
            // one-way -- taking a lands at b's anchor -- and every shuffled exit
            // already appears once as a source, so the reverse must NOT be inserted.
            bool decoupledEntrances = serverData.GetSlotBool("decoupled_entrances", false);
            int entrancePairCount = 0;
            if (slotData.TryGetValue("entrance_pairs", out object rawEntr) && rawEntr is JArray entrArr)
            {
                foreach (var pair in entrArr)
                {
                    var arr = pair as JArray;
                    if (arr != null && arr.Count >= 2)
                    {
                        ExitID e1 = (ExitID)(int)arr[0];
                        ExitID e2 = (ExitID)(int)arr[1];
                        exitToExitMap[e1] = e2;
                        if (!decoupledEntrances)
                            exitToExitMap[e2] = e1;
                        entrancePairCount++;
                    }
                }
            }

            // NPC door shuffle: npc_door_map. Gate->gate entries land in exitToExitMap.
            NpcDoorManager.Load(slotData, serverData, exitToExitMap);

            // Soul gate pairs
            if (slotData.TryGetValue("soul_gate_pairs", out object rawSG) && rawSG is JArray sgArr)
            {
                randomSoulGates = sgArr.Count > 0;
                foreach (var pair in sgArr)
                {
                    var arr = pair as JArray;
                    if (arr != null && arr.Count >= 3)
                    {
                        ExitID g1 = (ExitID)(int)arr[0];
                        ExitID g2 = (ExitID)(int)arr[1];
                        int soulVal = (int)arr[2];
                        exitToExitMap[g1] = g2;
                        exitToExitMap[g2] = g1;
                        soulGateValueMap[g1] = soulVal;
                        soulGateValueMap[g2] = soulVal;
                    }
                }
            }

            // Settings
            startingWeapon = (ItemID)serverData.GetSlotInt("starting_weapon", 0);
            startingArea = (AreaID)serverData.GetSlotInt("starting_area", 0);
            randomDissonance = serverData.GetSlotBool("random_dissonance", true);
            // The apworld forces this off without random_dissonance; mirror that.
            GuardianSoulManager.Enabled = randomDissonance
                && serverData.GetSlotBool("shuffle_guardian_souls", false);
            Plugin.Log.LogInfo($"[SceneRando] Shuffle Guardian Souls {(GuardianSoulManager.Enabled ? "enabled" : "disabled")}");
            echidna = serverData.GetSlotInt("echidna", 4);
            autoPlaceSkull = serverData.GetSlotBool("auto_place_skull", true);
            greedyCharon = serverData.GetSlotBool("greedy_charon", true);
            itemChestColour = serverData.GetSlotInt("item_chest_color", 0);
            weightChestColour = serverData.GetSlotInt("filler_chest_color", 4);
            apChestColour = serverData.GetSlotInt("ap_chest_color", 1);

            SetStartFieldName();

            Plugin.Log.LogInfo($"[SceneRando] Loaded: {locationToItemMap.Count} items, {shopToItemMap.Count} shops, " +
                $"{cursedChests.Count} cursed, {entrancePairCount} " +
                $"{(decoupledEntrances ? "one-way entrances (decoupled)" : "entrance pairs")}, " +
                $"{soulGateValueMap.Count / 2} soul gates, randomDissonance={randomDissonance}");

            IsRandomising = true;

            // Force shop/dialogue cellData to be rewritten with new seed data.
            // ChangeShopThanks restores from _shopThanksOriginals before re-appending,
            // so rerunning is safe.
            shopDialogueInitialized = false;
        }

        private void SetStartFieldName()
        {
            startFieldName = startingArea switch
            {
                AreaID.RoY => "field00",
                AreaID.VoD => "field01",
                AreaID.AnnwfnMain => "field02",
                AreaID.IBMain => "field03",
                AreaID.ITLeft => "field04",
                AreaID.DFMain => "field05",
                AreaID.SotFGGrail => "field06",
                AreaID.GotD => "field07",
                AreaID.TSLeft => "field08",
                AreaID.HL => "field09",
                AreaID.ValhallaMain => "field10",
                AreaID.DSLMMain => "field11",
                AreaID.ACTablet => "field12",
                AreaID.HoMTop => "field13",
                AreaID.EPG => "field14",
                AreaID.EPDHel => "field15",
                _ => string.Empty,
            };
        }

        /// <summary>
        /// Called from Plugin.OnSceneLoaded when in standalone mode.
        /// Applies all per-scene randomization.
        /// </summary>
        public void OnSceneLoaded(Scene scene)
        {
            if (!IsRandomising) return;
            if (scene.name == "title") return;

            // Cache sys reference
            if (sys == null)
                sys = FindObjectOfType<L2System>();
            if (sys == null) return;

            // Flag-watcher rewrites run on every field, fieldLast included, and in
            // their own try so a throw elsewhere can't skip them. Otherwise the
            // vanilla funeral trigger ((3,30) story progress >= 140) and the
            // unguarded ragnarok watcher stay live in that scene.
            try
            {
                ChangeFlagWatchers(scene.name);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[SceneRando] ChangeFlagWatchers failed in {scene.name}: {ex}");
            }

            // fieldLast (Spiral Hell) gets nothing else, same as the original randomizer.
            if (scene.name == "fieldLast") return;

            try
            {
                // One-time shop/dialogue database rewrites (global, not per-scene)
                if (!shopDialogueInitialized)
                    TryInitShopDialogue();

                processedClosets.Clear();
                processedGates.Clear();
                gateSourceExits.Clear();

                List<GameObject> objectsToDeactivate = new List<GameObject>();

                ClearOrpheusShopSwitchFlag();
                CreateStartingFieldObjects(scene.name);
                AddAnchorPoints(scene.name);
                objectsToDeactivate.AddRange(ChangeEntrances(scene.name));
                objectsToDeactivate.AddRange(ChangeTreasureChests());
                ChangeEventItems();
                Plugin.Log.LogDebug($"[SceneRando] About to call DissonanceChests for {scene.name}");
                DissonanceChests(scene.name);
                FieldSpecificChanges(scene.name);
                ObjectChanges();
                NpcDoorManager.ApplyScene(scene.name, sys);
                StartCoroutine(DeactivateObjects(objectsToDeactivate));
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[SceneRando] Error in {scene.name}: {ex}");
            }
        }

        // Vanilla flag that swaps BTK's shop gate from "f04-1" to "f04-1e";
        private const int OrpheusEventSheet = 13;
        private const int OrpheusEventFlag = 26;

        /// <summary>
        /// Drops (13,26) if the save already carries it -- a seed continued from
        /// before the MojiScriptFixes redirect, or a save that met Orpheus with
        /// the Harp in hand under an older build. Orpheus tracks his own
        /// progress on (13,199) now and nothing else reads (13,26), so clearing
        /// it only puts BTK's shop back on the vanilla sheet.
        /// </summary>
        private void ClearOrpheusShopSwitchFlag()
        {
            L2FlagSystem flagSys = sys.getFlagSys();
            if (flagSys == null) return;

            short cur = 0;
            flagSys.getFlag(OrpheusEventSheet, OrpheusEventFlag, ref cur);
            if (cur == 0) return;

            flagSys.setFlagData(OrpheusEventSheet, OrpheusEventFlag, 0);
            Plugin.Log.LogInfo($"[SceneRando] Cleared Orpheus BTK shop-switch flag " +
                $"({OrpheusEventSheet},{OrpheusEventFlag})={cur} -> 0; BTK stays on \"f04-1\".");
        }

        private IEnumerator DeactivateObjects(List<GameObject> objs)
        {
            yield return new WaitForEndOfFrame();
            foreach (GameObject obj in objs)
                obj.SetActive(false);
        }

        // ================================================================
        // Item/Location helpers
        // ================================================================

        public ItemID GetItemIDForLocation(LocationID locationID)
        {
            locationToItemMap.TryGetValue(locationID, out ItemID id);
            return id;
        }

        /// <summary>
        /// AP-supplied display name for the item at this location, or null if
        /// the slot_data / lm2ap file didn't carry a label for it. Prefer this
        /// over ItemDB.GetItemInfo().BoxName when you need to show the player
        /// the AP-specific name (e.g. "Ankh Jewel (Vritra)" rather than the
        /// vanilla "Ankh Jewel").
        /// </summary>
        public string GetLabelForLocation(LocationID locationID)
        {
            locationLabelMap.TryGetValue(locationID, out string name);
            return name;
        }

        private LocationID GetLocationID(string objName)
        {
            if (objName.Contains("ItemSym "))
            {
                string name = objName.Substring(8);
                if (name.Contains("SacredOrb"))
                    name = name.Insert(6, " ");
                else if (name == "MSX3p")
                    name = "MSX";
                else if (name == "B Mirror2")
                    return LocationID.None;

                return (LocationID)L2SystemCore.getItemData(name).getItemName();
            }
            return LocationID.None;
        }

        public LocationID GetLocationIDForMural(SnapShotTargetScript snapTarget)
        {
            if (snapTarget.itemName == ItemDatabaseSystem.ItemNames.BeoEgLana)
                return LocationID.BeoEglanaMural;
            else if (snapTarget.itemName == ItemDatabaseSystem.ItemNames.Mantra)
            {
                return snapTarget.cellName switch
                {
                    "" => LocationID.MantraMural,
                    "mantra1" => LocationID.HeavenMantraMural,
                    "mantra2" => LocationID.EarthMantraMural,
                    "mantra3" => LocationID.SunMantraMural,
                    "mantra4" => LocationID.MoonMantraMural,
                    "mantra5" => LocationID.SeaMantraMural,
                    "mantra6" => LocationID.FireMantraMural,
                    "mantra7" => LocationID.WindMantraMural,
                    "mantra8" => LocationID.MotherMantraMural,
                    "mantra9" => LocationID.ChildMantraMural,
                    "mantra10" => LocationID.NightMantraMural,
                    _ => LocationID.None,
                };
            }
            return LocationID.None;
        }

        private LocationID GetLocationIDForResearch(L2FlagBoxParent[] flags)
        {
            foreach (L2FlagBoxParent flagBoxParent in flags)
            {
                foreach (L2FlagBox flagBox in flagBoxParent.BOX)
                {
                    if (flagBox.seet_no1 == 6 && flagBox.flag_no1 == 43) return LocationID.ResearchAnnwfn;
                    else if (flagBox.seet_no1 == 8 && flagBox.flag_no1 == 45) return LocationID.ResearchIT;
                    else if (flagBox.seet_no1 == 7 && flagBox.flag_no1 == 78) return LocationID.ResearchIBTopLeft;
                    else if (flagBox.seet_no1 == 7 && flagBox.flag_no1 == 79) return LocationID.ResearchIBTopRight;
                    else if (flagBox.seet_no1 == 7 && flagBox.flag_no1 == 80) return LocationID.ResearchIBTent1;
                    else if (flagBox.seet_no1 == 7 && flagBox.flag_no1 == 81) return LocationID.ResearchIBPit;
                    else if (flagBox.seet_no1 == 7 && flagBox.flag_no1 == 83) return LocationID.ResearchIBLeft;
                    else if (flagBox.seet_no1 == 7 && flagBox.flag_no1 == 85) return LocationID.ResearchIBTent2;
                    else if (flagBox.seet_no1 == 7 && flagBox.flag_no1 == 86) return LocationID.ResearchIBTent3;
                    else if (flagBox.seet_no1 == 15 && flagBox.flag_no1 == 44) return LocationID.ResearchDSLM;
                }
            }
            return LocationID.None;
        }

        private bool IsLocationCursed(LocationID locationID)
        {
            return cursedChests.Contains(locationID);
        }

        /// <summary>
        /// Creates a chest from cached prefabs. Matches the original L2Rando.CreateChest
        /// exactly: bare Instantiate, no field resets, no animation pre-play.
        /// The cached prefab carries taskinit_flg=true from the harvest source,
        /// which means Start() does nothing — the chest renders purely from
        /// its inherited prefab visual state, as the original intended.
        /// </summary>
        /// <summary>
        /// Chest color by item type. Own glossary ROMs / pot filler / guardian souls are written
        /// as AP placeholders (≥410000) so the location machinery fires their check, but they are
        /// OUR items — show them in the item color when progression, else the filler color,
        /// never the AP (other-world) color. A genuine
        /// foreign item is also a placeholder but scouts as NOT-own → AP color. Offline the
        /// seed's own_placeholder_items resolves the same distinction, so both modes agree;
        /// only a pre-own_placeholder_items seed still falls back to the AP color.
        /// </summary>
        private int ChestColourForItem(LocationID locationID, ItemID itemID)
        {
            if ((int)itemID >= 410000)
            {
                var scouted = ArchipelagoClientProvider.Client?.GetItemAtLocation(430000L + (int)locationID);
                if (scouted == null || !scouted.IsOwnItem) return apChestColour;
                return IsOwnPlaceholderProgression(scouted) ? itemChestColour : weightChestColour;
            }
            if (itemID >= ItemID.ChestWeight01)
                return weightChestColour;
            return itemChestColour;
        }

        /// <summary>
        /// Own item behind a placeholder that the logic needs (guardian souls, glossary ROMs
        /// under the glossary-hunt goal) takes the item colour, not the filler colour. Online
        /// the scout's Advancement flag decides; offline scouts carry no classification, so
        /// fall back to the item id.
        /// </summary>
        private static bool IsOwnPlaceholderProgression(ArchipelagoClient.ScoutedItem scouted)
        {
            if (scouted.IsProgression) return true;
            if (GuardianSoulManager.IsSoul((int)(scouted.ItemId - 420000L))) return true;
            return GlossaryGoalTracker.IsGlossaryHuntGoal && GlossaryManager.IsGlossaryRomId(scouted.ItemId);
        }

        private TreasureBoxScript CreateChest(int colour, Vector3 position, Quaternion rotation)
        {
            string key = colour switch
            {
                0 => "blueChest",
                1 => "turquiseChest",
                2 => "redChest",
                3 => "pinkChest",
                4 => "yellowChest",
                _ => "blueChest"
            };

            if (!PrefabHarvester.CachedPrefabs.TryGetValue(key, out GameObject prefab))
                return null;

            return Instantiate(prefab, position, rotation).GetComponent<TreasureBoxScript>();
        }

        // ================================================================
        // CreateGetFlags — same as L2Rando.CreateGetFlags
        // ================================================================

        public L2FlagBoxEnd[] CreateGetFlags(ItemID itemID, ItemInfo itemInfo)
        {
            ItemID[] storyItems = {ItemID.DjedPillar, ItemID.Mjolnir, ItemID.AncientBattery, ItemID.LampofTime, ItemID.PochetteKey,
                ItemID.PyramidCrystal, ItemID.Vessel, ItemID.EggofCreation, ItemID.GiantsFlute, ItemID.CogofAntiquity, ItemID.MulanaTalisman,
                ItemID.HolyGrail, ItemID.Gloves, ItemID.DinosaurFigure, ItemID.GaleFibula, ItemID.FlameTorc, ItemID.PowerBand, ItemID.GrappleClaw,
                ItemID.GaneshaTalisman, ItemID.MaatsFeather, ItemID.Feather, ItemID.FreysShip, ItemID.Harp, ItemID.DestinyTablet, ItemID.SecretTreasureofLife,
                ItemID.OriginSigil, ItemID.BirthSigil, ItemID.LifeSigil, ItemID.DeathSigil, ItemID.ClaydollSuit};
            List<L2FlagBoxEnd> getFlags = new List<L2FlagBoxEnd>();

            // AP-delivered items (glossary ROMs, pot filler) carry NO local flags. Delivery is
            // by AP item id, not by these flags: a FOREIGN one is sent by the server to its
            // owner, and an OWN one is handed over directly the moment its check reports
            // (CheckManager.TryDeliverOwnGlossaryRom / MonsterChipGlossaryPatch / ItemPotPatch)
            // — never by an echo, since ItemsHandlingFlags.RemoteItems means the server never
            // sends our own items back. Returning empty keeps them decoupled: a glossary ROM at
            // a shop/chest/talk must NOT set its own book flag locally (that would unlock the
            // entry without receiving the ROM).
            if ((itemID >= ItemID.PotFiller01 && itemID <= ItemID.PotFiller307)
                || (itemID >= ItemID.Glossary000 && itemID <= ItemID.Glossary251))
                return getFlags.ToArray();

            short data;
            if ((itemID >= ItemID.SacredOrb0 && itemID <= ItemID.SacredOrb9)
                || (itemID >= ItemID.SacredOrb10 && itemID <= ItemID.SacredOrb19))
            {
                getFlags.Add(new L2FlagBoxEnd { calcu = CALCU.ADD, seet_no1 = 0, flag_no1 = 2, data = 1 });
                getFlags.Add(new L2FlagBoxEnd { calcu = CALCU.EQR, seet_no1 = itemInfo.ItemSheet, flag_no1 = itemInfo.ItemFlag, data = 1 });
            }
            else if (itemID >= ItemID.CrystalSkull1 && itemID <= ItemID.CrystalSkull12)
            {
                getFlags.Add(new L2FlagBoxEnd { calcu = CALCU.ADD, seet_no1 = 0, flag_no1 = 32, data = 1 });
                getFlags.Add(new L2FlagBoxEnd { calcu = CALCU.ADD, seet_no1 = 3, flag_no1 = 30, data = 4 });
                if (autoPlaceSkull)
                {
                    getFlags.Add(new L2FlagBoxEnd { calcu = CALCU.ADD, seet_no1 = 5, flag_no1 = (int)itemID - 108, data = 1 });
                    getFlags.Add(new L2FlagBoxEnd { calcu = CALCU.ADD, seet_no1 = 5, flag_no1 = 47, data = 1 });
                }
                getFlags.Add(new L2FlagBoxEnd { calcu = CALCU.EQR, seet_no1 = itemInfo.ItemSheet, flag_no1 = itemInfo.ItemFlag, data = 1 });
            }
            else if ((itemID >= ItemID.AnkhJewel1 && itemID <= ItemID.AnkhJewel9) || Array.IndexOf(storyItems, itemID) > -1)
            {
                data = 4;
                if (itemID == ItemID.GrappleClaw || itemID == ItemID.HolyGrail)
                    data = 2;
                getFlags.Add(new L2FlagBoxEnd { calcu = CALCU.ADD, seet_no1 = 3, flag_no1 = 30, data = data });

                data = 1;
                if (itemID == ItemID.LampofTime)
                    data = 2;
                getFlags.Add(new L2FlagBoxEnd { calcu = CALCU.EQR, seet_no1 = itemInfo.ItemSheet, flag_no1 = itemInfo.ItemFlag, data = data });
            }
            else if (itemID >= ItemID.ProgressiveBeherit1 && itemID <= ItemID.ProgressiveBeherit7)
            {
                getFlags.Add(new L2FlagBoxEnd { calcu = CALCU.EQR, seet_no1 = itemInfo.ItemSheet, flag_no1 = itemInfo.ItemFlag, data = 1 });
            }
            else
            {
                data = 1;
                if (itemID == ItemID.MobileSuperx3P)
                    data = 2;
                getFlags.Add(new L2FlagBoxEnd { calcu = CALCU.EQR, seet_no1 = itemInfo.ItemSheet, flag_no1 = itemInfo.ItemFlag, data = data });
            }

            return getFlags.ToArray();
        }

        // ================================================================
        // Sprite helpers
        // ================================================================

        internal Sprite GetItemSprite(string itemName, ItemID itemID)
        {
            if (itemID == ItemID.Whip1 || itemID == ItemID.Whip2 || itemID == ItemID.Whip3)
            {
                short data = 0;
                string name;
                sys.getFlag(2, "Whip", ref data);
                if (data == 0) name = "Whip";
                else if (data == 1) name = "Whip2";
                else name = "Whip3";
                return L2SystemCore.getMapIconSprite(L2SystemCore.getItemData(name));
            }
            else if (itemID == ItemID.Shield1 || itemID == ItemID.Shield2 || itemID == ItemID.Shield3)
            {
                short data = 0;
                string name;
                sys.getFlag(2, 196, ref data);
                if (data == 0) name = "Shield";
                else if (data == 1) name = "Shield2";
                else name = "Shield3";
                return L2SystemCore.getMapIconSprite(L2SystemCore.getItemData(name));
            }
            else if (itemID >= ItemID.Research1 && itemID <= ItemID.Research10)
                return L2SystemCore.getMapIconSprite(L2SystemCore.getItemData("Research"));
            else if (itemID >= ItemID.ProgressiveBeherit1 && itemID <= ItemID.ProgressiveBeherit7)
                return L2SystemCore.getMapIconSprite(L2SystemCore.getItemData("Beherit"));
            else if (itemID >= ItemID.Heaven && itemID <= ItemID.Night)
                return L2SystemCore.getMapIconSprite(L2SystemCore.getItemData("Mantra"));
            else
                return L2SystemCore.getMapIconSprite(L2SystemCore.getItemData(itemName));
        }

        internal Sprite GetRandomSprite()
        {
            ItemID itemID = (ItemID)UnityEngine.Random.Range(1, (int)ItemID.Research10);
            ItemInfo itemInfo = ItemDB.GetItemInfo(itemID);
            return GetItemSprite(itemInfo.BoxName, itemID);
        }

        // ================================================================
        // ChangeTreasureChests
        // ================================================================

        private List<GameObject> ChangeTreasureChests()
        {
            List<GameObject> objectsToDeactivate = new List<GameObject>();
            foreach (TreasureBoxScript oldChest in FindObjectsOfType<TreasureBoxScript>())
            {
                if (oldChest.closetMode)
                {
                    ConvertCostumeCloset(oldChest, objectsToDeactivate);
                    continue;
                }
                if (oldChest.itemObj == null) continue;
                LocationID locationID = GetLocationID(oldChest.itemObj.name);
                if (locationID == LocationID.None) continue;
                if (!locationToItemMap.TryGetValue(locationID, out ItemID newItemID)) continue;

                // Determine correct color based on item type (AP items use AP color)
                int colorToUse = ChestColourForItem(locationID, newItemID);

                // Swap the chest prefab
                TreasureBoxScript newChest = CreateChest(colorToUse, oldChest.transform.position, oldChest.transform.rotation);
                if (newChest == null) continue;

                if (IsLocationCursed(locationID) && PrefabHarvester.CachedPrefabs.TryGetValue("curse", out GameObject cursePrefab))
                {
                    GameObject curse = Instantiate(cursePrefab, oldChest.transform.position, oldChest.transform.rotation);
                    curse.SetActive(true);
                    curse.transform.SetParent(newChest.transform);
                    newChest.curseAnime = curse.GetComponent<Animator>();
                    newChest.curseParticle = curse.GetComponent<ParticleSystem>();
                    newChest.curseMode = true;
                }
                else
                {
                    newChest.curseMode = false;
                }

                newChest.closetMode = false;
                newChest.forceOpenFlags = oldChest.forceOpenFlags;
                newChest.itemFlags = oldChest.itemFlags;
                newChest.openActionFlags = oldChest.openActionFlags;
                newChest.openFlags = oldChest.openFlags;
                newChest.unlockFlags = oldChest.unlockFlags;
                newChest.itemObj = oldChest.itemObj;
                newChest.transform.SetParent(oldChest.transform.parent);
                newChest.gameObject.SetActive(true);

                ChangeChestItemFlags(newChest, newItemID);

                // LEAKED-FILLER WORKAROUND (067) — pre-0.6.7 seeds drop AP-trash ids (901-917)
                // here; ChangeChestItemFlags bails on their null ItemInfo, so inject a
                // synthetic get-flag to at least report the check on open (reward via echo).
                LaMulana2Archipelago.Patches.Filler067Workaround.MaybeInjectChestFlag(newChest, newItemID, locationID);

                // Even if SetActive(false) loses a race
                // (dynamic re-spawns, parent re-enables, late-init chests like
                // Maat's Feather), sta=7 + null itemObj keeps it non-interactive,
                // and HideGameObject strips every visual/audible component so the
                // ghost chest can never bleed through behind the prefab.
                Traverse.Create(oldChest).Field("sta").SetValue(7);
                oldChest.itemObj = null;
                oldChest.curseMode = false;
                HideGameObject(oldChest.gameObject);
                objectsToDeactivate.Add(oldChest.gameObject);
            }
            return objectsToDeactivate;
        }

        // ================================================================
        // ConvertCostumeCloset (costumesanity)
        // ================================================================
        // Costume closets are TreasureBoxScripts with closetMode=true + a
        // costumeId (0-4). Vanilla, they require a Clothes Key and persist via
        // the profile-global clothbox (getClothBox), so they have no usable
        // openFlags/unlockFlags. When costumesanity is on, the apworld emits a
        // location (LocationID 57-61, keyed by costumeId) for each closet; we
        // turn it into a normal AP chest that opens from the start (no key).
        //
        // We synthesize the flags the same way DissonanceChests does (a fresh
        // openFlags sentinel that ChangeChestItemFlags rewrites for own items;
        // AP/foreign items persist via the sheet-31 collection system) rather
        // than copying the closet's empty flag arrays.
        private void ConvertCostumeCloset(TreasureBoxScript oldChest, List<GameObject> objectsToDeactivate)
        {
            if (oldChest == null) return;
            // Handle each closet instance at most once. The late-spawn patch may
            // call this every frame once a boss-gated closet finally activates.
            if (!processedClosets.Add(oldChest.GetInstanceID())) return;

            int costumeId = oldChest.costumeId;
            if (costumeId < 0 || costumeId > 4) return;

            LocationID costumeLoc = (LocationID)((int)LocationID.CostumeChestKimono + costumeId);

            // Not in the placement map → costumesanity off (or this costume not
            // placed, e.g. Fish Suit without oannesanity). Leave the closet vanilla.
            if (!locationToItemMap.TryGetValue(costumeLoc, out ItemID costumeItem))
                return;

            int colorToUse = ChestColourForItem(costumeLoc, costumeItem);
            TreasureBoxScript newChest = CreateChest(colorToUse, oldChest.transform.position, oldChest.transform.rotation);
            if (newChest == null) return;

            if (IsLocationCursed(costumeLoc) && PrefabHarvester.CachedPrefabs.TryGetValue("curse", out GameObject cursePrefab))
            {
                GameObject curse = Instantiate(cursePrefab, oldChest.transform.position, oldChest.transform.rotation);
                curse.SetActive(true);
                curse.transform.SetParent(newChest.transform);
                newChest.curseAnime = curse.GetComponent<Animator>();
                newChest.curseParticle = curse.GetComponent<ParticleSystem>();
                newChest.curseMode = true;
            }
            else
            {
                newChest.curseMode = false;
            }

            newChest.closetMode = false;
            // Openable from the start: no Clothes Key, no unlock gate.
            newChest.unlockFlags = new L2FlagBoxParent[0];
            // Sentinel openFlags (seet 2): ChangeChestItemFlags rewrites the
            // flag_no1 for own items so the chest stays open after collection.
            newChest.openFlags = new L2FlagBoxParent[]
            {
                new L2FlagBoxParent()
                {
                    BOX = new L2FlagBox[]
                    {
                        new L2FlagBox()
                        {
                            seet_no1 = 2, flag_no1 = -1, seet_no2 = -1, flag_no2 = 1,
                            logic = LOGIC.NON, comp = COMPARISON.GreaterEq
                        }
                    }
                }
            };
            newChest.transform.SetParent(oldChest.transform.parent);
            newChest.gameObject.SetActive(true);

            ChangeChestItemFlags(newChest, costumeItem);

            // Suppress the original closet (same treatment as superseded chests).
            Traverse.Create(oldChest).Field("sta").SetValue(7);
            oldChest.itemObj = null;
            oldChest.curseMode = false;
            HideGameObject(oldChest.gameObject);
            objectsToDeactivate.Add(oldChest.gameObject);
        }

        /// <summary>
        /// Convert a costume closet that wasn't present/active during the initial
        /// OnSceneLoaded pass — e.g. the Fish Suit closet in Tower of Oannes, which
        /// the game only spawns/activates after its miniboss is defeated (so it
        /// appears after the one-shot ChangeTreasureChests scan). Driven by
        /// CostumeClosetLateSpawnPatch (TreasureBoxScript.groundFirst). Idempotent
        /// via processedClosets, so polling every frame is safe.
        /// </summary>
        public void TryConvertCostumeClosetLate(TreasureBoxScript closet)
        {
            if (!IsRandomising || closet == null || !closet.closetMode) return;
            if (processedClosets.Contains(closet.GetInstanceID())) return;

            var toDeactivate = new List<GameObject>();
            ConvertCostumeCloset(closet, toDeactivate);
            if (toDeactivate.Count > 0)
                StartCoroutine(DeactivateObjects(toDeactivate));
        }

        /// <summary>
        /// Makes a GameObject completely invisible/inaudible without destroying it.
        /// Used on superseded vanilla chests: if SetActive(false) loses a race or
        /// the parent re-enables them, the open animation/shine particles must not
        /// render behind our replacement prefab.
        /// </summary>
        private static void HideGameObject(GameObject go)
        {
            if (go == null) return;

            foreach (Renderer r in go.GetComponentsInChildren<Renderer>(true))
                r.enabled = false;

            foreach (ParticleSystem ps in go.GetComponentsInChildren<ParticleSystem>(true))
            {
                ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                ParticleSystem.EmissionModule emission = ps.emission;
                emission.enabled = false;
            }

            foreach (Animator a in go.GetComponentsInChildren<Animator>(true))
                a.enabled = false;

            foreach (Light l in go.GetComponentsInChildren<Light>(true))
                l.enabled = false;
        }

        private void ChangeChestItemFlags(TreasureBoxScript chest, ItemID itemID)
        {
            ItemInfo itemInfo = ItemDB.GetItemInfo(itemID);
            if (itemInfo == null) return;

            // Update open flags
            foreach (L2FlagBoxParent flagBoxParent in chest.openFlags)
            {
                foreach (L2FlagBox flagBox in flagBoxParent.BOX)
                {
                    if (flagBox.seet_no1 == 2)
                    {
                        flagBox.seet_no1 = itemInfo.ItemSheet;
                        flagBox.flag_no1 = itemInfo.ItemFlag;
                        flagBox.flag_no2 = 1;
                        if (itemID == ItemID.MobileSuperx3P)
                            flagBox.flag_no2 = 2;
                    }
                }
            }

            EventItemScript item = chest.itemObj.GetComponent<EventItemScript>();
            if (item == null) return;

            // itemObj is the chest's item *prefab*, not a scene child, so these
            // writes outlive the scene and must be undone on disconnect.
            WorldDataRestore.CaptureItemPrefab(item);

            // Update active flags
            item.itemActiveFlag = new L2FlagBoxParent[]
            {
                new L2FlagBoxParent
                {
                    BOX = new L2FlagBox[] {
                        new L2FlagBox()
                        {
                            seet_no1 = itemInfo.ItemSheet,
                            flag_no1 = itemInfo.ItemFlag,
                            seet_no2 = -1,
                            flag_no2 = itemID == ItemID.MobileSuperx3P ? 1 : 0,
                            comp = itemID == ItemID.MobileSuperx3P ? COMPARISON.LessEq : COMPARISON.Equal,
                            logic = LOGIC.NON,
                        }
                    }
                }
            };

            // Update get flags
            item.itemGetFlags = CreateGetFlags(itemID, itemInfo);
            item.itemLabel = itemInfo.BoxName;

            if (itemID >= ItemID.ChestWeight01)
                item.itemValue = itemInfo.ItemFlag;

            bool hasExistingSprite = itemID < ItemID.ChestWeight01
                                 || (itemID >= ItemID.RebirthSigil && itemID <= ItemID.SacredOrb19);
            if (hasExistingSprite)
            {
                Sprite sprite = GetItemSprite(itemInfo.BoxName, itemID);
                if (sprite != null)
                    item.gameObject.GetComponent<SpriteRenderer>().sprite = sprite;
            }
        }

        // ================================================================
        // ChangeEventItems
        // ================================================================

        private void ChangeEventItems()
        {
            foreach (EventItemScript item in FindObjectsOfType<EventItemScript>())
            {
                LocationID locationID;
                if (item.name.Contains("Research"))
                    locationID = GetLocationIDForResearch(item.itemActiveFlag);
                else
                {
                    locationID = GetLocationID(item.name);
                    if (locationID == LocationID.None) continue;
                }

                if (!locationToItemMap.TryGetValue(locationID, out ItemID newItemID)) continue;

                ItemInfo newItemInfo = ItemDB.GetItemInfo(newItemID);
                if (newItemInfo == null)
                {
                    // LEAKED-FILLER WORKAROUND (067) — pre-0.6.7 seeds drop AP-trash ids
                    // (901-917) at freestanding/event locations; inject a synthetic get-flag
                    // so picking it up reports the check (reward via echo).
                    LaMulana2Archipelago.Patches.Filler067Workaround.MaybeInjectEventItemFlag(item, newItemID, locationID);
                    continue;
                }

                if (locationID >= LocationID.ResearchAnnwfn && locationID <= LocationID.ResearchDSLM)
                {
                    List<L2FlagBox> flags = new List<L2FlagBox>();
                    L2FlagBox flagBox = new L2FlagBox()
                    {
                        seet_no1 = newItemInfo.ItemSheet,
                        flag_no1 = newItemInfo.ItemFlag,
                        seet_no2 = -1,
                        flag_no2 = 0,
                        comp = COMPARISON.Equal,
                        logic = LOGIC.AND
                    };

                    if (newItemID == ItemID.MobileSuperx3P)
                    {
                        flagBox.flag_no2 = 1;
                        flagBox.comp = COMPARISON.LessEq;
                    }
                    flags.Add(flagBox);

                    if (locationID == LocationID.ResearchIBTent2)
                    {
                        flags.Add(new L2FlagBox()
                        {
                            seet_no1 = GuardianSoulManager.GateCountSheet,
                            flag_no1 = GuardianSoulManager.GateCountFlag,
                            seet_no2 = -1, flag_no2 = 7,
                            comp = COMPARISON.GreaterEq, logic = LOGIC.AND
                        });
                    }
                    else if (locationID == LocationID.ResearchIBTent3)
                    {
                        flags.Add(new L2FlagBox()
                        {
                            seet_no1 = 3, flag_no1 = 86, seet_no2 = -1, flag_no2 = 1,
                            comp = COMPARISON.Equal, logic = LOGIC.AND
                        });
                    }
                    else if (locationID == LocationID.ResearchIBPit)
                    {
                        item.gameObject.transform.position += new Vector3(0, 70, 0);
                    }

                    item.itemActiveFlag[0].BOX = flags.ToArray();
                }
                else
                {
                    foreach (L2FlagBoxParent flagBoxParent in item.itemActiveFlag)
                    {
                        foreach (L2FlagBox flagBox in flagBoxParent.BOX)
                        {
                            if (flagBox.seet_no1 == 2)
                            {
                                flagBox.seet_no1 = newItemInfo.ItemSheet;
                                flagBox.flag_no1 = newItemInfo.ItemFlag;
                                flagBox.comp = COMPARISON.Equal;
                                flagBox.flag_no2 = 0;
                                if (newItemID == ItemID.MobileSuperx3P)
                                {
                                    flagBox.flag_no2 = 1;
                                    flagBox.comp = COMPARISON.LessEq;
                                }
                            }
                        }
                    }
                }

                bool isApItem = (int)newItemID >= 410000;

                // DLC / extra-orb items (RebirthSigil..SacredOrb19) have game ids ABOVE
                // the filler ranges, so a plain "< ChestWeight01" test misroutes them into
                // the fake-weight branch below — a real item (e.g. an own-world Fish Suit)
                // would then play the evil-tune FakeItem and grant nothing. Treat them as
                // real items, matching ChangeTreasureChests' hasExistingSprite guard.
                // An own-world trap rides the AP placeholder, but is dressed up as a
                // vanilla FakeItem: a random item sprite whose pickup writes the
                // placeholder's sheet-31 flag (reports the check → TrapManager) and
                // (1,12) "conch wrong" (the evil horn).
                bool isOwnTrap = isApItem && TrapManager.IsOwnTrapAt(locationID);

                bool isExistingItem = !isOwnTrap
                                  && (newItemID < ItemID.ChestWeight01
                                      || (newItemID >= ItemID.RebirthSigil && newItemID <= ItemID.SacredOrb19)
                                      || isApItem);

                if (isExistingItem)
                {
                    item.itemGetFlags = CreateGetFlags(newItemID, newItemInfo);
                    item.itemLabel = newItemInfo.BoxName;

                    // Assign correct sprite
                    if (isApItem)
                    {
                        ApIconClass iconClass = CheckManager.GetApIconClassAt(locationID);
                        item.gameObject.GetComponent<SpriteRenderer>().sprite = ApSpriteLoader.IsLoaded
                            ? ApSpriteLoader.GetMapSprite(iconClass)
                            : L2SystemCore.getMapIconSprite(L2SystemCore.getItemData("Holy Grail"));
                    }
                    else
                    {
                        item.gameObject.GetComponent<SpriteRenderer>().sprite = GetItemSprite(newItemInfo.BoxName, newItemID);
                    }
                }
                else
                {
                    // Create fake weight item
                    GameObject obj = new GameObject(newItemID.ToString());
                    obj.transform.position = item.transform.position;
                    obj.transform.SetParent(item.transform.parent);

                    FakeItem fakeItem = obj.AddComponent<FakeItem>();
                    fakeItem.Init(sys, item.itemActiveFlag, newItemInfo.ItemFlag);

                    SpriteRenderer renderer = obj.AddComponent<SpriteRenderer>();
                    renderer.sprite = GetRandomSprite();
                    renderer.enabled = false;

                    item.gameObject.SetActive(false);
                }
            }
        }

        // ================================================================
        // DissonanceChests
        // ================================================================

        private void DissonanceChests(string field)
        {
            Plugin.Log.LogInfo($"[SceneRando] DissonanceChests entered: field={field} randomDissonance={randomDissonance}");

            if (!randomDissonance || field == "lastBoss")
                return;

            // Destroy dissonance use-item targets but keep effectFlags
            GameObject toDestroy = null;
            L2FlagBoxEnd[] beheritEffects = null;
            foreach (var useItem in FindObjectsOfType<UsingItemTargetScript>())
            {
                if (useItem == null)
                    continue;

                foreach (var target in useItem.itemTargets)
                {
                    if (target.targetItem != L2Hit.USEITEM.USE_BEHERIT)
                        continue;

                    foreach (var flags in target.effectFlags)
                    {
                        if (flags.seet_no1 == 2 && flags.flag_no1 == 3)
                        {
                            toDestroy = useItem.gameObject;
                            beheritEffects = target.effectFlags;
                            break;
                        }
                    }

                    if (toDestroy != null)
                        break;
                }

                if (toDestroy != null)
                    break;
            }

            if (toDestroy != null)
                Destroy(toDestroy);

            // Turn off dissonance smoke effects
            foreach (var animator in FindObjectsOfType<Animator>())
            {
                if (animator != null && animator.name == "MinusSmoke")
                {
                    animator.gameObject.SetActive(false);
                    break;
                }
            }

            // Determine chest location based on field
            LocationID locationID = LocationID.None;
            Vector3 position = Vector3.zero;
            int sheet = 0, flag = 0;

            switch (field)
            {
                case "fieldL02":
                    locationID = LocationID.DissonanceMoG;
                    position = new Vector3(926, -166, 8);
                    sheet = 5;
                    flag = 59;
                    break;

                case "field09":
                    locationID = LocationID.DissonanceHL;
                    position = new Vector3(-55, -270, 8);
                    sheet = 13;
                    flag = 39;
                    break;

                case "field10":
                    locationID = LocationID.DissonanceValhalla;
                    position = new Vector3(1000, -6, 8);
                    sheet = 14;
                    flag = 42;
                    break;

                case "field11":
                    locationID = LocationID.DissonanceDSLM;
                    position = new Vector3(175, -870, 8);
                    sheet = 15;
                    flag = 45;
                    break;

                case "field15":
                    locationID = LocationID.DissonanceEPG;
                    position = new Vector3(-990, 138, 8);
                    sheet = 18;
                    flag = 55;
                    break;

                case "fieldSpace":
                    locationID = LocationID.DissonanceNibiru;
                    position = new Vector3(50, 138, 8);
                    sheet = 5;
                    flag = 60;
                    break;
            }

            Plugin.Log.LogInfo($"[SceneRando] DissonanceChests: field={field} → locationID={locationID} (int={(int)locationID})");

            if (locationID == LocationID.None)
                return;

            if (!locationToItemMap.TryGetValue(locationID, out ItemID itemID))
            {
                Plugin.Log.LogWarning($"[SceneRando] DissonanceChests: {locationID} (int={(int)locationID}) not in locationToItemMap (field={field}, map has {locationToItemMap.Count} entries)");
                return;
            }

            Plugin.Log.LogInfo($"[SceneRando] DissonanceChests: creating chest for {locationID} → item {itemID} (int={(int)itemID})");

            // Choose chest color by item type (own glossary/pot-filler placeholders use the
            // filler color, not the AP color — they are our own items, not another world's).
            int colorToUse = ChestColourForItem(locationID, itemID);

            // Original L2Rando uses the blue chest prefab's rotation for dissonance chests.
            Quaternion rot = PrefabHarvester.CachedPrefabs.TryGetValue("blueChest", out GameObject blueRef)
                ? blueRef.transform.rotation : Quaternion.identity;
            TreasureBoxScript chest = CreateChest(colorToUse, position, rot);
            if (chest == null)
            {
                Plugin.Log.LogWarning($"[SceneRando] DissonanceChests: CreateChest returned null for color={colorToUse}");
                return;
            }

            if (IsLocationCursed(locationID) && PrefabHarvester.CachedPrefabs.TryGetValue("curse", out GameObject cursePrefab))
            {
                GameObject curse = Instantiate(cursePrefab, chest.transform.position, chest.transform.rotation);
                curse.SetActive(true);
                curse.transform.SetParent(chest.transform);
                chest.curseAnime = curse.GetComponent<Animator>();
                chest.curseParticle = curse.GetComponent<ParticleSystem>();
                chest.curseMode = true;
            }
            else
            {
                chest.curseMode = false;
            }

            chest.closetMode = false;
            chest.unlockFlags = new L2FlagBoxParent[]
            {
        new L2FlagBoxParent()
        {
            logoc = LOGIC.AND,
            BOX = new L2FlagBox[]
            {
                new L2FlagBox()
                {
                    seet_no1 = sheet,
                    flag_no1 = flag,
                    seet_no2 = -1,
                    flag_no2 = 1,
                    logic = LOGIC.AND,
                    comp = COMPARISON.GreaterEq
                },
                new L2FlagBox()
                {
                    seet_no1 = 2,
                    flag_no1 = 3,
                    seet_no2 = -1,
                    flag_no2 = 0,
                    logic = LOGIC.AND,
                    comp = COMPARISON.Greater
                }
            }
        }
            };

            chest.openFlags = new L2FlagBoxParent[]
            {
        new L2FlagBoxParent()
        {
            BOX = new L2FlagBox[]
            {
                new L2FlagBox()
                {
                    seet_no1 = 2,
                    flag_no1 = -1,
                    seet_no2 = -1,
                    flag_no2 = 1,
                    logic = LOGIC.NON,
                    comp = COMPARISON.GreaterEq
                }
            }
        }
            };

            ChangeChestItemFlags(chest, itemID);
            L2FlagBoxEnd[] captureFlags = BuildDissonanceCaptureFlags(beheritEffects, sheet, flag);
            chest.openActionFlags = captureFlags;
            ReapplyDissonanceCaptureFlags(locationID, sheet, flag, captureFlags);

            chest.gameObject.SetActive(true);

            Plugin.Log.LogInfo($"[SceneRando] DissonanceChests: chest spawned — " +
                $"active={chest.gameObject.activeInHierarchy} " +
                $"pos={chest.transform.position} " +
                $"parent={chest.transform.parent?.name ?? "ROOT"}");
        }

        /// <summary>
        /// Vanilla absorbs a dissonance through the field's UsingItemTargetScript: using a
        /// Beherit on it runs that target's effectFlags, which bump the Beherit counter
        /// (2,3)+1 AND stamp the field's dissonance flag (sheet,flag)=2 
        /// minusGus, minusSmoke, C7_minus, minusGusL02, minusGusSP
        /// 1 = released, which is what the chest's unlockFlags already gate on; 
        /// 2 = absorbed, which is what the re-scan dialog wants before it hands over the glossary entry. 
        /// DSLM and EPG also carry an unnamed scratch flag ((1,19)=0, (18,93)=1) for their own presentation.
        /// DissonanceChests destroys that object, so the writes have to move onto the chest.
        /// Everything except the (2,3) counter carries over: the dissonance is an AP item
        /// now, and its counter is driven by Progressive Beherit grants instead.
        /// </summary>
        private static L2FlagBoxEnd[] BuildDissonanceCaptureFlags(L2FlagBoxEnd[] beheritEffects, int sheet, int flag)
        {
            List<L2FlagBoxEnd> carried = new List<L2FlagBoxEnd>();

            if (beheritEffects != null)
            {
                foreach (L2FlagBoxEnd effect in beheritEffects)
                {
                    if (effect == null)
                        continue;
                    if (effect.seet_no1 == 2 && effect.flag_no1 == 3)
                        continue; // Beherit counter — AP owns it now

                    // Clone: the source array belongs to the object we just destroyed.
                    carried.Add(new L2FlagBoxEnd
                    {
                        seet_no1 = effect.seet_no1,
                        flag_no1 = effect.flag_no1,
                        calcu = effect.calcu,
                        data = effect.data
                    });
                }
            }

            if (carried.Count == 0)
            {
                Plugin.Log.LogWarning("[SceneRando] DissonanceChests: no Beherit effect flags harvested — " +
                    $"falling back to ({sheet},{flag})=2");
                carried.Add(new L2FlagBoxEnd { seet_no1 = sheet, flag_no1 = flag, calcu = CALCU.EQR, data = 2 });
            }

            Plugin.Log.LogInfo("[SceneRando] DissonanceChests: capture flags → " +
                string.Join(", ", carried.Select(f => $"({f.seet_no1},{f.flag_no1}) {f.calcu} {f.data}").ToArray()));

            return carried.ToArray();
        }

        /// <summary>
        /// A dissonance chest opened before the carry-over existed (or on a save whose checks
        /// were re-synced from the server) leaves the dissonance flag stuck at 1 — released,
        /// never absorbed — because openActionFlags only fire on the frame the chest opens.
        /// Re-stamp on scene load once the check is banked.
        ///
        /// Only the dissonance flag is repaired, never the scratch flags DSLM and EPG carry:
        /// those sit in slots shared with other events, so replaying them every scene load
        /// could stomp unrelated state. The write is EQR, so re-stamping is idempotent.
        /// </summary>
        private void ReapplyDissonanceCaptureFlags(LocationID locationID, int sheet, int flag, L2FlagBoxEnd[] captureFlags)
        {
            if (sys == null || captureFlags == null || captureFlags.Length == 0)
                return;

            long apLocation = 430000L + (int)locationID;
            bool banked = CheckManager.IsLocationReported(apLocation)
                || (ArchipelagoClient.ServerData?.CheckedLocations?.Contains(apLocation) ?? false);
            if (!banked)
                return;

            L2FlagBoxEnd[] stateOnly = captureFlags
                .Where(f => f != null && f.seet_no1 == sheet && f.flag_no1 == flag)
                .ToArray();
            if (stateOnly.Length == 0)
                return;

            short released = 0;
            sys.getFlag(sheet, flag, ref released);
            if (released < 1)
                return;

            Plugin.Log.LogInfo($"[SceneRando] DissonanceChests: {locationID} already checked — " +
                $"re-stamping dissonance flag (({sheet},{flag})={released})");
            sys.setEffectFlag(stateOnly);
        }

        // ================================================================
        // ChangeFlagWatchers
        // ================================================================

        private void ChangeFlagWatchers(string fieldName)
        {
            foreach (FlagWatcherScript flagWatcher in FindObjectsOfType<FlagWatcherScript>())
            {
                if (flagWatcher.name == "hardWatcher3")
                {
                    flagWatcher.gameObject.SetActive(false);
                }
                else if (flagWatcher.name == "sougiOn")
                {
                    foreach (L2FlagBoxParent flagBoxParent in flagWatcher.CheckFlags)
                    {
                        foreach (L2FlagBox flagBox in flagBoxParent.BOX)
                        {
                            // Funeral → Alsedana/Giltoriyo items: logic GuardianKills(6),
                            // so it counts souls under shuffle_guardian_souls.
                            if (flagBox.seet_no1 == 3 && flagBox.flag_no1 == 30)
                            {
                                flagBox.seet_no1 = GuardianSoulManager.GateCountSheet;
                                flagBox.flag_no1 = GuardianSoulManager.GateCountFlag;
                                flagBox.flag_no2 = 6;
                                flagBox.comp = COMPARISON.GreaterEq;
                            }
                        }
                    }
                    flagWatcher.actionWaitFrames = 60;
                }
                else if (flagWatcher.name == "ragnarok")
                {
                    // Only live in field03 (fieldChecker/f03/On). The rando guarded it on
                    // (3,14)>=2 so the post-Ragnarok altar can't lock out Jormungand's Ankh.
                    // Gate on Indra's Ankh call (7,61)>=1 instead: from then on IB's "ankh"
                    // watcher spawns the Ankh whatever (7,93) is. Matches RagnarokAltarSync,
                    // which applies the same rule outside IB.
                    foreach (L2FlagBoxParent flagBoxParent in flagWatcher.CheckFlags)
                    {
                        L2FlagBox[] flagBoxes = new L2FlagBox[3];
                        flagBoxes[0] = flagBoxParent.BOX[0];
                        flagBoxes[1] = flagBoxParent.BOX[1];
                        flagBoxes[2] = new L2FlagBox()
                        {
                            seet_no1 = 7, flag_no1 = 61, seet_no2 = -1, flag_no2 = 1,
                            comp = COMPARISON.GreaterEq, logic = LOGIC.AND
                        };
                        flagBoxParent.BOX = flagBoxes;
                    }
                }
                else if (fieldName == "field02" && flagWatcher.name == "Ex_ladder")
                {
                    // (6,26)>=1 & (25,0)==0 → (25,0)=1: the post-Heimdall DLC ladder, which
                    // IxtabRespawnSync also keys off. Vanilla authors it as a VIEW task in
                    // room C2 (the grail room), so it only ticks while the player stands in
                    // C2, not in Heimdall's room C4. Switch it to ANYWHERE so it fires as soon
                    // as Heimdall dies. Safe here: baseInitialization reads startAreaMode
                    // in Start(), which runs after sceneLoaded.
                    flagWatcher.startAreaMode = MoveCharacterBase.ActionstartAreaMode.ANYWHERE;
                }

                if (fieldName == "fieldL00")
                {
                    foreach (L2FlagBoxParent flagBoxParent in flagWatcher.CheckFlags)
                    {
                        foreach (L2FlagBox flagBox in flagBoxParent.BOX)
                        {
                            if (flagBox.seet_no1 == 5 && flagBox.flag_no1 == 3 && flagBox.flag_no2 == 2)
                            {
                                flagBox.flag_no2 = 1;
                                flagBox.comp = COMPARISON.GreaterEq;
                            }
                            // Hiner restock (5,96) watcher: (3,0)>=3. Logic is GuardianKills(3)
                            // (Hiner Shop 4), so count souls under shuffle_guardian_souls.
                            else if (flagBox.seet_no1 == 3 && flagBox.flag_no1 == 0)
                            {
                                flagBox.seet_no1 = GuardianSoulManager.GateCountSheet;
                                flagBox.flag_no1 = GuardianSoulManager.GateCountFlag;
                            }
                            else if (flagBox.seet_no1 == 2 && flagBox.flag_no1 == 131)
                            {
                                if (shopToItemMap.TryGetValue(LocationID.HinerShop3, out ShopItem item))
                                {
                                    ItemInfo info = ItemDB.GetItemInfo(item.ID);
                                    flagBox.seet_no1 = info.ItemSheet;
                                    flagBox.flag_no1 = info.ItemFlag;
                                    flagBox.flag_no2 = 1;
                                    if (item.ID == ItemID.MobileSuperx3P)
                                        flagBox.flag_no2 = 2;
                                }
                            }
                        }
                    }
                }
                else if (fieldName == "field02")
                {
                    foreach (L2FlagBoxParent flagBoxParent in flagWatcher.CheckFlags)
                    {
                        foreach (L2FlagBox flagBox in flagBoxParent.BOX)
                        {
                            if (flagBox.seet_no1 == 3 && flagBox.flag_no1 == 30 && flagBox.flag_no2 == 80)
                                flagBox.flag_no2 = 255;
                        }
                    }
                }
                else if (fieldName == "fieldL08")
                {
                    if (flagWatcher.name == "FlagWatcher (8)")
                        flagWatcher.gameObject.SetActive(false);
                }
                else if (fieldName == "field13")
                {
                    if (echidna != 5 && (flagWatcher.name == "FlagWatcherTime2" || flagWatcher.name == "FlagWatcherTime3"))
                        flagWatcher.gameObject.SetActive(false);

                    if (flagWatcher.name == "FlagWatcherTime1")
                    {
                        switch (echidna)
                        {
                            case 0:
                                flagWatcher.gameObject.SetActive(false);
                                break;
                            case 1: case 2: case 3:
                                foreach (L2FlagBoxParent flagBoxParent in flagWatcher.CheckFlags)
                                    foreach (L2FlagBox flagBox in flagBoxParent.BOX)
                                        if (flagBox.seet_no1 == 0 && flagBox.flag_no1 == 35)
                                            flagBox.flag_no2 = 0;
                                foreach (L2FlagBoxEnd flagBoxEnd in flagWatcher.ActionFlags)
                                    flagBoxEnd.data = (short)echidna;
                                break;
                        }
                    }

                    RemoveCorridorSealers(flagWatcher);
                }
                else if (fieldName == "field06-2" || fieldName == "field10" || fieldName == "field11" ||
                         fieldName == "field12" || fieldName == "field15")
                {
                    RemoveCorridorSealers(flagWatcher);
                }
            }

            ChangeXelpudMails();
            GuardianSoulManager.RewriteSceneSoulGates();
        }

        /// <summary>
        /// The "fL04open" Xelpud mail (object "skyTower 081", placed in every field) is what
        /// opens Spring in the Sky: its effect (5,21)=1 ("fL04keepout") removes the Gate of
        /// Guidance fence (sharedassets19 "fL00keepouttofL04", startflag (5,21)==0).
        /// Vanilla awakes it on storyChecker (3,30) >= 180, which item pickups feed (+4 per
        /// skull/jewel/story item), so randomized runs crossed it long before Heimdall.
        /// Rekey it to the Heimdall kill (6,26) "B4_roomguarder" to match the apworld's
        /// IsDead(Heimdall) gate on GateofGuidanceRightLadder.
        /// </summary>
        private void ChangeXelpudMails()
        {
            foreach (XeleputterSetterScript mail in FindObjectsOfType<XeleputterSetterScript>())
            {
                if (mail.sheetName == null || mail.sheetName.Trim() != "fL04open" || mail.awakeFlags == null)
                    continue;

                foreach (L2FlagBoxParent flagBoxParent in mail.awakeFlags)
                {
                    foreach (L2FlagBox flagBox in flagBoxParent.BOX)
                    {
                        if (flagBox.seet_no1 == 3 && flagBox.flag_no1 == 30)
                        {
                            flagBox.seet_no1 = 6;
                            flagBox.flag_no1 = 26;
                            flagBox.seet_no2 = -1;
                            flagBox.flag_no2 = 1;
                            flagBox.comp = COMPARISON.GreaterEq;
                        }
                    }
                }
            }
        }

        private void RemoveCorridorSealers(FlagWatcherScript flagWatcher)
        {
            bool isCorridorSealer = false;
            foreach (L2FlagBoxParent flagBoxParent in flagWatcher.CheckFlags)
            {
                foreach (L2FlagBox flagBox in flagBoxParent.BOX)
                {
                    if (flagBox.seet_no1 == 5 && flagBox.flag_no1 == 48 && flagBox.flag_no2 == 1)
                    {
                        isCorridorSealer = true;
                        break;
                    }
                }
            }
            if (isCorridorSealer)
                Destroy(flagWatcher.gameObject);
        }

        // ================================================================
        // FieldSpecificChanges
        // ================================================================

        private void FieldSpecificChanges(string fieldName)
        {
            // GotD start: the Wedjat seals follow Aten-Ra A's room wherever it is.
            // After ChangeEntrances, which registers NPC rooms placed on gates.
            if (startingArea == AreaID.GotD)
                GateOfTheDeadStart.ApplySeals(fieldName, sys);

            if (fieldName == "field01-2")
            {
                foreach (ItemPotScript pot in FindObjectsOfType<ItemPotScript>())
                    pot.transform.position = new Vector3(pot.transform.position.x - 100, pot.transform.position.y, pot.transform.position.z);
            }
            else if (fieldName == "field00")
            {
                GameObject obj = GameObject.Find("endPiller");
                if (obj != null) obj.SetActive(false);
            }
            else if (fieldName == "field04")
            {
                foreach (ShopGateScript shopGate in FindObjectsOfType<ShopGateScript>())
                {
                    if (shopGate.name == "ShopGate (1)")
                        shopGate.shdowtask = null;
                    else if (shopGate.name == "ShopGate (2)")
                        shopGate.gameObject.SetActive(false);
                }
            }
            else if (fieldName == "field07")
            {
                if (startingArea == AreaID.GotD)
                    GateOfTheDeadStart.ApplyGotdScene();
            }
            else if (fieldName == "field09")
            {
                if (startingArea == AreaID.HL)
                    HeavensLabyrinthStart.ApplyScene(sys);
            }
            else if (fieldName == "field15")
            {
                if (startingArea == AreaID.EPDHel)
                    EternalPrisonStart.ApplyDoomScene();
            }
            else if (fieldName == "field10")
            {
                CorridorSealerFlagWatcher(new Vector3(48, 208, 0));
            }
            else if (fieldName == "field11")
            {
                CorridorSealerFlagWatcher(new Vector3(28, 504, 0));

                foreach (var stepController in FindObjectsOfType<StepAnimationController>())
                {
                    if (stepController.name == "Pyramid")
                    {
                        foreach (var flagBoxParent in stepController.animeSteps[2].nextFlag)
                            foreach (var flagBox in flagBoxParent.BOX)
                                if (flagBox.seet_no1 == 3 && flagBox.flag_no1 == 95)
                                {
                                    flagBox.flag_no2 = 100;
                                    flagBox.comp = COMPARISON.Greater;
                                }
                        foreach (var flagBoxParent in stepController.animeSteps[3].stateFlag)
                            foreach (var flagBox in flagBoxParent.BOX)
                                if (flagBox.seet_no1 == 3 && flagBox.flag_no1 == 95)
                                {
                                    flagBox.flag_no2 = 100;
                                    flagBox.comp = COMPARISON.Greater;
                                }
                    }
                }
            }
            else if (fieldName == "field12")
                CorridorSealerFlagWatcher(new Vector3(210, 168, 0));
            else if (fieldName == "field13")
                CorridorSealerFlagWatcher(new Vector3(824, -544, 0));
            else if (fieldName == "field14")
                CorridorSealerFlagWatcher(new Vector3(-8, 48, 0));
            else if (fieldName == "field06-2")
                CorridorSealerFlagWatcher(new Vector3(572, -16, 0));
            else if (fieldName == "fieldSpace")
            {
                foreach (HolyGrailCancellerScript grailCanceller in FindObjectsOfType<HolyGrailCancellerScript>())
                    grailCanceller.gameObject.SetActive(false);
            }
            else if (fieldName == "fieldL00")
            {
                WidenHinerTalkGate();
            }
            else if (fieldName == "fieldL08")
            {
                foreach (ShopGateScript talkGate in FindObjectsOfType<ShopGateScript>())
                {
                    if (talkGate.shdowtask != null)
                    {
                        foreach (L2FlagBoxParent flagBoxParent in talkGate.shdowtask.startflag)
                        {
                            foreach (L2FlagBox flagBox in flagBoxParent.BOX)
                            {
                                ItemID itemID = GetItemIDForLocation(LocationID.FreyasItem);
                                ItemInfo itemInfo = ItemDB.GetItemInfo(itemID);
                                if (itemInfo != null)
                                {
                                    flagBox.comp = COMPARISON.Less;
                                    flagBox.seet_no1 = itemInfo.ItemSheet;
                                    flagBox.flag_no1 = itemInfo.ItemFlag;
                                    flagBox.flag_no2 = 1;
                                    if (itemID == ItemID.MobileSuperx3P)
                                        flagBox.flag_no2 = 2;
                                }
                            }
                        }
                    }
                }
            }
            else if (fieldName == "lastBoss")
            {
                foreach (var useItem in FindObjectsOfType<UsingItemTargetScript>())
                {
                    foreach (var target in useItem.itemTargets)
                    {
                        if (target.targetItem == L2Hit.USEITEM.USE_BEHERIT)
                        {
                            foreach (var flags in target.effectFlags)
                            {
                                if (flags.seet_no1 == 2 && flags.flag_no1 == 3)
                                    flags.data = 2;
                            }
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Keeps Hiner reachable in the vanilla gate hole.
        ///
        /// Three ShopGateScripts share Hiner's spot in fieldL00, each enabled by its own
        /// L2TaskShadow.startflag (assets in sharedassets19):
        ///     TalkGate      "fL11 openGate not"  (5,17)==0 AND (3,0)>=2   - talk sheet f01shop
        ///     ShopGate      "fL11 openGate"      (5,17)>=1 AND (5,96)==0  - shop sheet fL00-1
        ///     ShopGateNext  "fL11 nextShop"      (5,96)>=1                - shop sheet fL00-2
        /// (5,17) = 11C0_gate, opened by Fobos; (3,0) = guardian kills;
        /// (5,96) = ankshopNext, set Shop Slot 3 is purchased with 3+ guardians.
        ///
        /// Vanilla assumes Fobos is met long before the third guardian, so nobody hits
        /// (5,17)==0 AND (3,0)>=3 AND (5,96)==0 — where all three gates are dead and Hiner
        /// cannot be talked to at all. Randomised items make that ordering ordinary, and it
        /// also costs the glossary chip, whose only spawn trigger (1,31) is written by
        /// f01shop/firstTalk and the two shops' s-welcome rows.
        ///
        /// Swapping TalkGate's guardian box for (5,96)==0 makes its condition
        /// (5,17)==0 AND (5,96)==0 — a strict superset of the original ((5,96) can only be
        /// set with 3+ guardians) that still never overlaps the two shop gates.
        /// </summary>
        private void WidenHinerTalkGate()
        {
            foreach (ShopGateScript gate in FindObjectsOfType<ShopGateScript>())
            {
                if (gate.name != "TalkGate" || gate.shdowtask == null || gate.shdowtask.startflag == null)
                    continue;

                foreach (L2FlagBoxParent flagBoxParent in gate.shdowtask.startflag)
                {
                    if (flagBoxParent == null || flagBoxParent.BOX == null)
                        continue;

                    foreach (L2FlagBox flagBox in flagBoxParent.BOX)
                    {
                        // The guardian-count box only; leave (5,17)==0 alone.
                        if (flagBox == null || flagBox.seet_no1 != 3 || flagBox.flag_no1 != 0)
                            continue;

                        flagBox.seet_no1 = 5;
                        flagBox.flag_no1 = 96;
                        flagBox.comp = COMPARISON.Equal;
                        flagBox.seet_no2 = -1;
                        flagBox.flag_no2 = 0;
                        Plugin.Log.LogInfo("[SceneRando] Hiner TalkGate re-gated: (5,17)==0 AND (5,96)==0");
                    }
                }
            }
        }

        /// <summary>
        /// The Endless Corridor Freyja's door condition: present until the item placed at
        /// Freyas Item has been received (vanilla gates her on story progress (3,30)&lt;80).
        /// Used for her vanilla door (fieldL08) and for her NPC-door-shuffle room.
        /// Null when the placed item has no flag.
        /// </summary>
        public L2FlagBoxParent[] FreyasItemOfferCondition()
        {
            ItemID itemID = GetItemIDForLocation(LocationID.FreyasItem);
            ItemInfo itemInfo = ItemDB.GetItemInfo(itemID);
            if (itemInfo == null)
                return null;
            return new L2FlagBoxParent[]
            {
                new L2FlagBoxParent
                {
                    BOX = new L2FlagBox[]
                    {
                        new L2FlagBox
                        {
                            seet_no1 = itemInfo.ItemSheet,
                            flag_no1 = itemInfo.ItemFlag,
                            comp = COMPARISON.Less,
                            seet_no2 = -1,
                            flag_no2 = itemID == ItemID.MobileSuperx3P ? 2 : 1,
                            logic = LOGIC.AND,
                        }
                    }
                }
            };
        }

        private void CorridorSealerFlagWatcher(Vector3 position)
        {
            GameObject obj = new GameObject("CorridorSealerFlagWatcher");
            obj.transform.position = position;
            FlagWatcherScript flagWatcher = obj.AddComponent<FlagWatcherScript>();
            flagWatcher.setTaskSystemName(L2Base.TASKSYSNAME.SCENE);
            flagWatcher.actionWaitFrames = 90;
            flagWatcher.autoFinish = false;
            flagWatcher.characterEfxType = MoveCharacterBase.CharacterEffectType.NONE;
            flagWatcher.startAreaMode = MoveCharacterBase.ActionstartAreaMode.VIEW;
            flagWatcher.taskLayerNo = 2;
            flagWatcher.AnimeData = new GameObject[0];
            flagWatcher.ResetFlags = new L2FlagBoxEnd[0];

            List<L2FlagBox> flagBoxes = new List<L2FlagBox>
            {
                new L2FlagBox() { seet_no1 = 3, flag_no1 = 93, seet_no2 = -1, flag_no2 = 0, logic = LOGIC.AND, comp = COMPARISON.Equal },
                new L2FlagBox() { seet_no1 = 2, flag_no1 = 3, seet_no2 = -1, flag_no2 = 7, logic = LOGIC.AND, comp = COMPARISON.Equal }
            };

            // Random dissonance seals on the dissonance alone: RequiredGuardians is
            // enforced by the Spiral Boat soul gate, which the apworld sets to exactly
            // that cost. Vanilla dissonance keeps the base game's Anu requirement.
            if (!randomDissonance)
            {
                flagBoxes.Add(new L2FlagBox()
                {
                    seet_no1 = 3, flag_no1 = 15, seet_no2 = -1, flag_no2 = 4,
                    logic = LOGIC.AND, comp = COMPARISON.GreaterEq
                });
            }

            flagWatcher.CheckFlags = new L2FlagBoxParent[] { new L2FlagBoxParent { BOX = flagBoxes.ToArray() } };
            flagWatcher.ActionFlags = new L2FlagBoxEnd[]
            {
                new L2FlagBoxEnd() { seet_no1 = 3, flag_no1 = 93, data = 2, calcu = CALCU.EQR },
            };
            flagWatcher.finishFlags = new L2FlagBoxParent[]
            {
                new L2FlagBoxParent
                {
                    BOX = new L2FlagBox[]
                    {
                        new L2FlagBox() { seet_no1 = 3, flag_no1 = 93, seet_no2 = -1, flag_no2 = 2, logic = LOGIC.NON, comp = COMPARISON.Equal }
                    }
                }
            };
            obj.SetActive(true);
        }

        // ================================================================
        // ObjectChanges
        // ================================================================

        private void ObjectChanges()
        {
            foreach (FlagDialogueScript flagDialogue in FindObjectsOfType<FlagDialogueScript>())
            {
                if (flagDialogue.cellName.Contains("mantraDialog"))
                    flagDialogue.gameObject.SetActive(false);
            }

            foreach (SnapShotTargetScript snapTarget in FindObjectsOfType<SnapShotTargetScript>())
            {
                LocationID locationID = GetLocationIDForMural(snapTarget);
                if (locationID != LocationID.None)
                    snapTarget.mode = SnapShotTargetScript.SnapShotMode.SOFTWARE;
            }

            foreach (AnchorGateZ anchorGate in FindObjectsOfType<AnchorGateZ>())
            {
                if (anchorGate.shdowtask != null)
                {
                    foreach (L2FlagBoxParent flagBoxParent in anchorGate.shdowtask.startflag)
                    {
                        foreach (L2FlagBox flagBox in flagBoxParent.BOX)
                        {
                            if (flagBox.seet_no1 == 3 && flagBox.flag_no1 == 93 && flagBox.flag_no2 == 0)
                                flagBox.comp = COMPARISON.GreaterEq;
                        }
                    }
                }
            }

            foreach (AnimatorController animatorController in FindObjectsOfType<AnimatorController>())
            {
                if (animatorController.name == "WrongCall")
                {
                    foreach (L2FlagBoxParent flagBoxParent in animatorController.CheckFlags)
                    {
                        foreach (L2FlagBox flagBox in flagBoxParent.BOX)
                        {
                            if (flagBox.seet_no1 == 2 && flagBox.flag_no1 == 16 && flagBox.flag_no2 == 1)
                            {
                                flagBox.flag_no2 = 0;
                                flagBox.comp = COMPARISON.GreaterEq;
                            }
                        }
                    }
                }
            }

            foreach (Animator animator in FindObjectsOfType<Animator>())
            {
                if (animator.name == "6starDemo")
                    animator.gameObject.SetActive(false);
            }
        }

        // ================================================================
        // Soul gate values without a vanilla prefab (0, 4, 6, 7, 8)
        // ================================================================

        // Pip discs in f00map_e: one 24x24 disc per value 1-9, stacked 28px apart.
        private const float SoulDiscPitchV = 28f / 512f;
        private static readonly Dictionary<int, Mesh> soulDiscMeshes = new();

        // soulBox-local soul positions sitting on each borrowed disc's pips (1 unit =
        // 1 atlas px, origin = disc centre). The borrowed prefab's souls are laid out for
        // its own disc, so without this the kept souls trace the 5/9 pattern. 8 is the
        // unused 8-soul layout shipped in field04; 4/6/7 were read off the atlas pips.
        private static readonly Dictionary<int, Vector2[]> soulPipLayouts = new()
        {
            [4] = new[] { new Vector2(-2.5f, 8.5f), new Vector2(7.5f, 3.5f), new Vector2(-6.5f, -1.5f), new Vector2(2.5f, -6.5f) },
            [6] = new[] { new Vector2(1.5f, 9.5f), new Vector2(7.5f, 6.5f), new Vector2(1.5f, 2.5f), new Vector2(7.5f, -0.5f), new Vector2(-5.5f, -5.5f), new Vector2(1.5f, -5.5f) },
            [7] = new[] { new Vector2(-3.5f, 8.5f), new Vector2(6.5f, 6.5f), new Vector2(-8.5f, 1.5f), new Vector2(-1.5f, 1.5f), new Vector2(9.5f, 0.5f), new Vector2(5.5f, -5.5f), new Vector2(-1.5f, -6.5f) },
            [8] = new[] { new Vector2(0.5f, 9.5f), new Vector2(3.5f, 3.5f), new Vector2(-3.5f, 6.5f), new Vector2(8.5f, 0.5f), new Vector2(-8.5f, 2.5f), new Vector2(-1.5f, -0.5f), new Vector2(4.5f, -3.5f), new Vector2(0.5f, -7.5f) },
        };

        // Vanilla only ships 1/2/3/5/9 gates. Anything else borrows the nearest
        // prefab with at least as many souls, so there are souls to switch off.
        private static int GetSoulGateBaseValue(int soulValue)
        {
            if (soulValue <= 1) return 1;
            if (soulValue <= 3) return soulValue;
            if (soulValue <= 5) return 5;
            return 9;
        }

        private void ApplySoulGateValue(AnimatorController soulGateDoor, AnimatorController soul, int soulValue, int baseValue)
        {
            if (soulGateDoor != null)
            {
                // soul_gC/soul_g1 is the pip disc above the door; its mesh is a quad
                // UV-mapped onto the baseValue disc.
                Transform disc = soulGateDoor.transform.Find("soul_gC");
                if (soulValue <= 0)
                {
                    if (disc != null)
                        disc.gameObject.SetActive(false);
                }
                else
                {
                    MeshFilter discFilter = disc != null ? disc.Find("soul_g1")?.GetComponent<MeshFilter>() : null;
                    Mesh mesh = discFilter != null ? GetSoulDiscMesh(discFilter.sharedMesh, soulValue, baseValue) : null;
                    if (mesh != null)
                        discFilter.sharedMesh = mesh;
                    else
                        Plugin.Log.LogWarning($"[SceneRando] Soul gate [{soulValue}]: could not retarget disc, showing [{baseValue}]");
                }
            }

            if (soul != null)
            {
                Transform soulBox = soul.transform.Find("soulBox");
                if (soulBox != null)
                {
                    soulPipLayouts.TryGetValue(soulValue, out Vector2[] layout);
                    for (int i = 0; i < soulBox.childCount; i++)
                    {
                        Transform s = soulBox.GetChild(i);
                        if (i >= soulValue)
                        {
                            s.gameObject.SetActive(false);
                        }
                        else if (layout != null && i < layout.Length)
                        {
                            // The soul_cont clips only animate soulBox itself, so per-soul
                            // positions stick. Keep z: it orders the souls over the disc.
                            s.localPosition = new Vector3(layout[i].x, layout[i].y, s.localPosition.z);
                        }
                    }
                }
            }
        }

        private static Mesh GetSoulDiscMesh(Mesh baseMesh, int soulValue, int baseValue)
        {
            if (soulDiscMeshes.TryGetValue(soulValue, out Mesh cached) && cached != null)
                return cached;
            if (baseMesh == null || !baseMesh.isReadable)
                return null;

            // Disc n sits (n - 1) pitches below disc 1 in the atlas, i.e. lower V.
            Mesh mesh = Instantiate(baseMesh);
            mesh.name = "soul_g" + soulValue;
            Vector2[] uv = mesh.uv;
            float shift = (soulValue - baseValue) * SoulDiscPitchV;
            for (int i = 0; i < uv.Length; i++)
                uv[i].y -= shift;
            mesh.uv = uv;

            soulDiscMeshes[soulValue] = mesh;
            return mesh;
        }

        // ================================================================
        // ChangeEntrances — full parity with L2Rando including
        // YugGate doors, soul gate prefab instantiation, and fLGate watcher
        // ================================================================

        private List<GameObject> ChangeEntrances(string field)
        {
            List<GameObject> objectsToDeactivate = new List<GameObject>();

            if (StartingGame && field == "field01-2")
            {
                var gate = FindObjectOfType<AnchorGateZ>();
                var startInfo = StartDB.GetStartInfo(startingArea);
                if (gate != null && startInfo != null)
                {
                    gate.AnchorName = startInfo.AnchorName;
                    gate.FieldNo = startInfo.FieldNo;
                    gate.AnchorID = -1;
                }
                StartingGame = false;
                return objectsToDeactivate;
            }

            // When soul gates are randomized, remove all existing soul gate visuals
            // so we can replace them with the correct soul-value prefabs.
            if (randomSoulGates)
            {
                foreach (AnimatorController controller in FindObjectsOfType<AnimatorController>())
                {
                    if (controller.name == "soul_gate" || controller.name == "soul_cont")
                        objectsToDeactivate.Add(controller.gameObject);
                }
            }

            // Collect YugGateDoor animators for regular gate visual updates
            List<AnimatorController> yugGates = new List<AnimatorController>();
            foreach (AnimatorController animator in FindObjectsOfType<AnimatorController>())
            {
                if (animator.name == "YugGateDoor")
                    yugGates.Add(animator);
            }

            foreach (AnchorGateZ gate in FindObjectsOfType<AnchorGateZ>())
            {
                // Claim every gate the load-time sweep sees — including ones we skip — so
                // the late-spawn patch only ever touches gates that appeared afterwards.
                processedGates.Add(gate.GetInstanceID());

                ExitID exitID = GetExitIDFromAnchorName(gate.AnchorName, field);
                if (exitID == ExitID.None) continue;

                // NPC door shuffle: gate leads to a door spot or into an NPC room.
                if (NpcDoorManager.TryGetExitTarget(exitID, out string npcTarget))
                {
                    L2FlagBoxParent[] openCondition = ApplyYugGateOpenFlags(gate, exitID, yugGates);
                    NpcDoorManager.HandleGateSource(gate, exitID, npcTarget, openCondition, field);
                    continue;
                }

                if (exitToExitMap.TryGetValue(exitID, out ExitID destinationID))
                {
                    ExitInfo destinationInfo = ExitDB.GetExitInfo(destinationID);
                    if (destinationInfo == null) continue;

                    gate.AnchorName = destinationInfo.AnchorName;
                    gate.FieldNo = destinationInfo.FieldNo;
                    gate.AnchorID = -1;
                    gateSourceExits[gate.GetInstanceID()] = exitID;

                    ExitInfo exitInfo = ExitDB.GetExitInfo(exitID);

                    gate.bgmFadeOut = false;

                    // Regular (Yug) gates — update door visuals and shadow task flags
                    if (exitID >= ExitID.f00GateY0 && exitID <= ExitID.fL11GateN)
                    {
                        ApplyYugGateOpenFlags(gate, exitID, yugGates);
                    }
                    // Soul gates — instantiate the correct soul gate/soul prefabs
                    else if (exitID >= ExitID.f00GateN1 && exitID <= ExitID.f14GateN6)
                    {
                        if (soulGateValueMap.TryGetValue(exitID, out int soulValue))
                        {
                            L2FlagBoxParent[] boxParents = new L2FlagBoxParent[] { new L2FlagBoxParent() };
                            List<L2FlagBox> flagBoxes = new List<L2FlagBox>();

                            AnimatorController soulGateDoor = null;
                            AnimatorController soul = null;

                            int baseValue = GetSoulGateBaseValue(soulValue);
                            string gateKey = null, soulKey = null;
                            switch (baseValue)
                            {
                                case 1: gateKey = "oneSoulGate"; soulKey = "oneSoul"; break;
                                case 2: gateKey = "twoSoulGate"; soulKey = "twoSoul"; break;
                                case 3: gateKey = "threeSoulGate"; soulKey = "threeSoul"; break;
                                case 5: gateKey = "fiveSoulGate"; soulKey = "fiveSoul"; break;
                                case 9: gateKey = "nineSoulGate"; soulKey = "nineSoul"; break;
                            }
                            // A [0] gate has no souls to show.
                            if (soulValue <= 0)
                                soulKey = null;

                            if (gateKey != null && PrefabHarvester.CachedPrefabs.TryGetValue(gateKey, out GameObject gatePrefab))
                                soulGateDoor = Instantiate(gatePrefab, gate.transform.position, Quaternion.identity).GetComponent<AnimatorController>();

                            if (soulKey != null && PrefabHarvester.CachedPrefabs.TryGetValue(soulKey, out GameObject soulPrefab))
                                soul = Instantiate(soulPrefab, gate.transform.position, Quaternion.identity).GetComponent<AnimatorController>();

                            if (soulGateDoor != null)
                                soulGateDoor.transform.SetParent(gate.transform.parent);
                            if (soul != null)
                                soul.transform.SetParent(gate.transform.parent);

                            // Guardian kills (3,0), or souls received when
                            // shuffle_guardian_souls is on (GuardianSoulManager).
                            flagBoxes.Add(new L2FlagBox()
                            {
                                seet_no1 = GuardianSoulManager.GateCountSheet,
                                flag_no1 = GuardianSoulManager.GateCountFlag,
                                seet_no2 = -1,
                                flag_no2 = soulValue,
                                logic = LOGIC.AND,
                                comp = COMPARISON.GreaterEq
                            });

                            boxParents[0].BOX = flagBoxes.ToArray();
                            if (gate.shdowtask != null)
                                gate.shdowtask.startflag = boxParents;

                            // Values without a vanilla prefab ride the nearest one above.
                            if (soulValue != baseValue)
                                ApplySoulGateValue(soulGateDoor, soul, soulValue, baseValue);

                            if (soulGateDoor != null)
                            {
                                soulGateDoor.gameObject.SetActive(true);
                                soulGateDoor.CheckFlags = boxParents;
                            }

                            if (soul != null)
                            {
                                soul.gameObject.SetActive(true);
                                soul.CheckFlags = boxParents;
                            }
                        }
                    }

                    // Gate flags for specific destinations
                    List<L2FlagBoxEnd> gateFlags = new List<L2FlagBoxEnd>();
                    if (destinationID == ExitID.fL02Left || destinationID == ExitID.fL02Up)
                    {
                        gateFlags.Add(new L2FlagBoxEnd() { seet_no1 = 5, flag_no1 = 73, data = 2, calcu = CALCU.EQR });
                        gateFlags.Add(new L2FlagBoxEnd() { seet_no1 = 5, flag_no1 = 22, data = 1, calcu = CALCU.EQR });
                    }

                    if (gateFlags.Count > 0)
                    {
                        if (gate.gateFlags != null)
                            gateFlags.AddRange(gate.gateFlags.ToList());
                        gate.gateFlags = gateFlags.ToArray();
                    }

                    // f14GateN6 (EPG soul gate): grail seal, as on the vanilla soul gate.
                    AddPrisonEntryFlag(gate, field, destinationInfo.FieldNo);

                    // fLGate destination — create corridor sealer FlagWatcher
                    if (destinationID == ExitID.fLGate)
                    {
                        GameObject obj = new GameObject();
                        obj.transform.position = gate.transform.position;
                        FlagWatcherScript flagWatcher = obj.AddComponent<FlagWatcherScript>();
                        flagWatcher.actionWaitFrames = 60;
                        flagWatcher.autoFinish = false;
                        flagWatcher.characterEfxType = MoveCharacterBase.CharacterEffectType.NONE;
                        flagWatcher.startAreaMode = MoveCharacterBase.ActionstartAreaMode.VIEW;
                        flagWatcher.taskLayerNo = 2;
                        flagWatcher.AnimeData = new GameObject[0];
                        flagWatcher.ResetFlags = new L2FlagBoxEnd[0];
                        flagWatcher.CheckFlags = new L2FlagBoxParent[]
                        {
                            new L2FlagBoxParent
                            {
                                BOX = new L2FlagBox[]
                                {
                                    new L2FlagBox()
                                    {
                                        seet_no1 = 5, flag_no1 = 73, seet_no2 = -1, flag_no2 = 2,
                                        logic = LOGIC.NON, comp = COMPARISON.Equal
                                    }
                                }
                            }
                        };
                        flagWatcher.ActionFlags = new L2FlagBoxEnd[]
                        {
                            new L2FlagBoxEnd() { seet_no1 = 5, flag_no1 = 73, data = 1, calcu = CALCU.EQR }
                        };
                        flagWatcher.finishFlags = new L2FlagBoxParent[]
                        {
                            new L2FlagBoxParent
                            {
                                BOX = new L2FlagBox[]
                                {
                                    new L2FlagBox()
                                    {
                                        seet_no1 = 5, flag_no1 = 73, seet_no2 = -1, flag_no2 = 1,
                                        logic = LOGIC.NON, comp = COMPARISON.Equal
                                    }
                                }
                            }
                        };
                    }
                }
                else if (exitID == ExitID.fLDown)
                {
                    List<L2FlagBoxEnd> gateFlags = new List<L2FlagBoxEnd>
                    {
                        new L2FlagBoxEnd() { seet_no1 = 5, flag_no1 = 73, data = 2, calcu = CALCU.EQR },
                        new L2FlagBoxEnd() { seet_no1 = 5, flag_no1 = 22, data = 1, calcu = CALCU.EQR }
                    };
                    if (gate.gateFlags != null)
                        gateFlags.AddRange(gate.gateFlags.ToList());
                    gate.gateFlags = gateFlags.ToArray();
                }
            }

            return objectsToDeactivate;
        }

        /// <summary>
        /// Vanilla entries into the Eternal Prison write (18,0) "gateRoot" = 1. These are the
        /// f04 soul gate into EPG ("PlayerStart f14GateN") and the corridor gate into EPD
        /// ("PlayerStart f15GateB"). EternalPrisonEquipSealScript (EPG and EPD) watches that
        /// counter and applies one of its 7 seals per step. Step 0 locks the Holy Grail,
        /// and each Hell Gate adds 1 after that.
        /// Shuffled transitions that land in EPG/EPD get the same write. Transitions that
        /// start inside the prison are skipped: resetting the counter mid-run would leave
        /// the EPD (18,0)==7 watcher short of its count.
        /// </summary>
        public static void AddPrisonEntryFlag(AnchorGateZ gate, string sourceField, int destinationFieldNo)
        {
            if (gate == null) return;
            if (destinationFieldNo != 14 && destinationFieldNo != 15) return;
            if (sourceField == "field14" || sourceField == "field15") return;

            var flags = new List<L2FlagBoxEnd>
            {
                new L2FlagBoxEnd() { seet_no1 = 18, flag_no1 = 0, data = 1, calcu = CALCU.EQR }
            };
            if (gate.gateFlags != null)
                flags.AddRange(gate.gateFlags);
            gate.gateFlags = flags.ToArray();
        }

        /// <summary>
        /// Rewires a regular (Yug) gate's open condition to the source exit's flag and
        /// mirrors it onto the nearby YugGateDoor visual. Returns the condition, or null
        /// when <paramref name="exitID"/> isn't a regular gate.
        /// </summary>
        private L2FlagBoxParent[] ApplyYugGateOpenFlags(AnchorGateZ gate, ExitID exitID, List<AnimatorController> yugGates)
        {
            if (exitID < ExitID.f00GateY0 || exitID > ExitID.fL11GateN)
                return null;
            ExitInfo exitInfo = ExitDB.GetExitInfo(exitID);
            if (exitInfo == null)
                return null;

            L2FlagBoxParent[] boxParents = new L2FlagBoxParent[] { new L2FlagBoxParent() };
            List<L2FlagBox> flagBoxes = new List<L2FlagBox>();

            // Find the nearby YugGateDoor animator for this gate
            AnimatorController gateDoor = null;
            foreach (var door in yugGates)
            {
                Vector3 position = gate.transform.position;
                if (position.x - 30 < door.transform.position.x && position.x + 30 > door.transform.position.x &&
                    position.y - 30 < door.transform.position.y && position.y + 30 > door.transform.position.y)
                {
                    gateDoor = door;
                    break;
                }
            }

            flagBoxes.Add(new L2FlagBox()
            {
                seet_no1 = exitInfo.SheetNo,
                flag_no1 = exitInfo.FlagNo,
                seet_no2 = -1,
                flag_no2 = exitInfo.SheetNo == 0 ? -1 : 0,
                logic = LOGIC.AND,
                comp = COMPARISON.Greater
            });

            if (exitID == ExitID.f07GateP0)
            {
                flagBoxes.Add(new L2FlagBox()
                {
                    seet_no1 = 11, flag_no1 = 24, seet_no2 = -1, flag_no2 = 0,
                    logic = LOGIC.AND, comp = COMPARISON.Equal
                });
            }

            boxParents[0].BOX = flagBoxes.ToArray();
            if (gate.shdowtask != null)
                gate.shdowtask.startflag = boxParents;

            if (gateDoor != null)
                gateDoor.CheckFlags = boxParents;
            return boxParents;
        }

        /// <summary>
        /// Rewrites NPC warps that instantiated after the one-shot scene scan. 
        /// [Dark Fish Crystal] and [Fish-Slime Zero] escapes are not caught by
        /// ChangeEntrances' FindObjectsOfType.
        /// </summary>
        public void TryRewriteGateLate(AnchorGateZ gate)
        {
            if (gate == null) return;

            string field = SceneManager.GetActiveScene().name;
            if (field != "fieldEx1" && field != "fieldEx2") return;

            if (!processedGates.Add(gate.GetInstanceID())) return;

            ExitID exitID = GetExitIDFromAnchorName(gate.AnchorName, field);
            if (exitID == ExitID.None) return;

            // NPC door shuffle: a late-spawned unique transition (ToO escape
            // warp) may lead to a door spot.
            if (NpcDoorManager.TryGetExitTarget(exitID, out string npcTarget))
            {
                NpcDoorManager.HandleGateSource(gate, exitID, npcTarget, null, field);
                return;
            }

            if (!exitToExitMap.TryGetValue(exitID, out ExitID destinationID)) return;

            ExitInfo destinationInfo = ExitDB.GetExitInfo(destinationID);
            if (destinationInfo == null) return;

            gate.AnchorName = destinationInfo.AnchorName;
            gate.FieldNo = destinationInfo.FieldNo;
            gate.AnchorID = -1;
            gate.bgmFadeOut = false;
            gateSourceExits[gate.GetInstanceID()] = exitID;
            AddPrisonEntryFlag(gate, field, destinationInfo.FieldNo);

            Plugin.Log.LogInfo($"[SceneRando] Rewrote late-spawned gate '{gate.gameObject.name}' " +
                $"({exitID} -> {destinationID}) on {field}");
        }

        /// <summary>
        /// Called by EntranceVisitPatch once a gate's transition has committed.
        /// Reports (source exit -> destination) for gates this class rewrote;
        /// unshuffled gates were never recorded and report nothing.
        /// </summary>
        public void OnGateTransitionFired(AnchorGateZ gate)
        {
            if (gate == null) return;
            if (!gateSourceExits.TryGetValue(gate.GetInstanceID(), out ExitID from)) return;
            if (!exitToExitMap.TryGetValue(from, out ExitID to)) return;
            EntranceVisitReporter.Report(from, to);
        }

        private ExitID GetExitIDFromAnchorName(string anchorName, string field)
        {
            if (anchorName == "PlayerStart")
            {
                if (field == "fieldL02") return ExitID.fL02Left;
                else if (field == "field03") return ExitID.f03Right;
                else if (field == "fieldP00") return ExitID.fP00Right;
                else if (field == "field01") return ExitID.f01Down;
                else if (field == "field11") return ExitID.f11Pyramid;
                else if (field == "fieldL00") return ExitID.fLUp;    // DLC: Gate of Guidance up-ladder -> Spring in the Sky
                else if (field == "fieldL04") return ExitID.fL04Up;  // DLC: Spring in the Sky up-ladder -> Tower of Oannes
            }
            else if (anchorName == "PlayerStart0")
                return ExitID.f03GateP0;
            else if (anchorName == "PlayerStart1")
                return ExitID.f03GateP1;
            else if (field == "field01-2" && anchorName == "PlayerStart f01Right")
                return ExitID.fStart;
            else if (field == "field01" && anchorName == "PlayerStart f01Right")
                return ExitID.f01Start;

            // --- DLC fields (Spring in the Sky/19, Tower of Oannes/30, Bailey/31) ---
            switch (field)
            {
                case "fieldL04": // Spring in the Sky — "PlayerStart" handled above (fL04Up)
                    if (anchorName == "PlayerStart fLUp") return ExitID.fL04Down; // -> Gate of Guidance
                    break;
                case "fieldEx1": // Tower of Oannes
                    switch (anchorName)
                    {
                        case "PlayerStart2":   return ExitID.fEx1Down; // -> Spring in the Sky
                        case "PlayerStart_L0": return ExitID.fEx1_L0;
                        case "PlayerStart_L1": return ExitID.fEx1_L1;
                        case "PlayerStart_L2": return ExitID.fEx1_L2;
                        case "PlayerStart_L3": return ExitID.fEx1_L3;
                        case "PlayerStart_L4": return ExitID.fEx1_L4;
                        case "PlayerStart_L5": return ExitID.fEx1_L5;
                        case "PlayerStart_R":  return ExitID.fEx1_R;
                        case "PlayerStart_Rout":  return ExitID.fEx1_Rout;
                        case "PlayerStart_Rout2": return ExitID.fEx1_Rout2;
                        case "PlayerStart_Lout":  return ExitID.fEx1_Lout;
                    }
                    break;
                case "fieldEx2": // Bailey
                    switch (anchorName)
                    {
                        case "PlayerStart_L0": return ExitID.fEx2_L0;
                        case "PlayerStart_L1": return ExitID.fEx2_L1;
                        case "PlayerStart_L2": return ExitID.fEx2_L2;
                        case "PlayerStart_L3": return ExitID.fEx2_L3;
                        case "PlayerStart_L4": return ExitID.fEx2_L4;
                        case "PlayerStart_L5": return ExitID.fEx2_L5;
                        case "PlayerStart_R":  return ExitID.fEx2_R;
                    }
                    break;
            }

            return ExitDB.AnchorNameToExitID(anchorName);
        }

        // ================================================================
        // AddAnchorPoints
        // ================================================================

        private void AddAnchorPoints(string fieldName)
        {
            BGScrollSystem bgScroll = FindObjectOfType<BGScrollSystem>();
            if (bgScroll == null) return;

            string anchorName = null;
            Vector3 anchorPos = Vector3.zero;

            if (fieldName == "field02") { anchorName = "PlayerStart f02Bifrost"; anchorPos = new Vector3(-480, -460, 0); }
            else if (fieldName == "field03") { anchorName = "PlayerStart f03Up"; anchorPos = new Vector3(488, 756, 0); }
            else if (fieldName == "field04") { anchorName = "PlayerStart f04Up3"; anchorPos = new Vector3(840, 640, 0); }
            else if (fieldName == "field08") { anchorName = "PlayerStart f08Neck"; anchorPos = new Vector3(910, 170, 0); }

            if (anchorName != null)
            {
                GameObject obj = new GameObject(anchorName);
                obj.transform.SetParent(bgScroll.transform);
                PlayerAnchor2 playerAnchor = obj.AddComponent<PlayerAnchor2>();
                playerAnchor.transform.position = anchorPos;
                bgScroll.WarpAnchors.Add(playerAnchor);
            }

            // DLC: Tower of Oannes (fieldEx1) one-way exits fEx1_Rout / fEx1_Rout2 /
            // fEx1_Lout warp to anchors (PlayerStart_Rout / _Rout2 / _Lout) that don't
            // exist in the vanilla scene. 
            if (fieldName == "fieldEx1")
            {
                AddWorldAnchor(bgScroll, "PlayerStart_Rout", new Vector3(24f, -504f, 0f));
                AddWorldAnchor(bgScroll, "PlayerStart_Rout2", new Vector3(520f, 360f, 0f));
                AddWorldAnchor(bgScroll, "PlayerStart_Lout", new Vector3(-320f, 1360f, 0f));
                AddEscapeDoor("PlayerStart_Rout2", ExitID.fEx1_Rout2, new Vector3(520f, 360f, 0f));
                AddEscapeDoor("PlayerStart_Lout",  ExitID.fEx1_Lout, new Vector3(-320f, 1360f, 0f));
            }
        }

        // Builds a permanent stand-in for a DLC escape that vanilla only spawns from a
        // one-shot conversation. AnchorGateZ_R is used as template (gateMode=GATE)
        private void AddEscapeDoor(string vanillaAnchor, ExitID exitID, Vector3 worldPos)
        {
            // Only build it when this exit is actually in the shuffle, otherwise the door
            // is a free unshuffled shortcut into Bailey that vanilla never offers.
            if (!exitToExitMap.ContainsKey(exitID)) return;

            AnchorGateZ template = null;
            foreach (AnchorGateZ g in FindObjectsOfType<AnchorGateZ>())
            {
                if (g.gameObject.name == "AnchorGateZ_R") { template = g; break; }
            }

            if (template == null)
            {
                Plugin.Log.LogWarning("[SceneRando] No AnchorGateZ_R template on fieldEx1 — " +
                    $"cannot build escape door for {exitID}; that exit stays vanilla.");
                return;
            }

            GameObject door = Instantiate(template.gameObject, worldPos, Quaternion.identity, template.transform.parent);
            door.name = "AP Escape Door " + vanillaAnchor;
            door.SetActive(true);

            AnchorGateZ gate = door.GetComponent<AnchorGateZ>();
            gate.AnchorName = vanillaAnchor;
            gate.FieldNo = 31;   // Bailey — the vanilla destination; ChangeEntrances overwrites it
            gate.AnchorID = -1;
            gate.gateFlags = new L2FlagBoxEnd[0];
            gate.shdowtask = null;

            AddDoorMarker(worldPos);

            Plugin.Log.LogInfo($"[SceneRando] Built escape door for {exitID} at " +
                $"({worldPos.x},{worldPos.y}) anchor '{vanillaAnchor}'");
        }

        // Same marker as CreateStartingFieldObjects Starting Shop Entrance but black.
        private void AddDoorMarker(Vector3 doorPos)
        {
            GameObject doorVisual = new GameObject("AP Escape Door Entrance");
            doorVisual.transform.position = new Vector3(doorPos.x - 10, doorPos.y, 1);
            doorVisual.transform.localScale = new Vector3(5, 7, 1);
            doorVisual.SetActive(true);
            SpriteRenderer spriteRenderer = doorVisual.AddComponent<SpriteRenderer>();
            spriteRenderer.sprite = Sprite.Create(Texture2D.whiteTexture,
                new Rect(0, 0, Texture2D.whiteTexture.width, Texture2D.whiteTexture.height),
                new Vector2(0, 0), 1);
            spriteRenderer.color = Color.black;
        }

        // Creates a warp anchor at a fixed world position. getAnchorPosition(name)
        // returns this transform directly, so the value is the raw world (X,Y) the
        // DevUI F11 overlay reports for the player at the desired spawn spot.
        private void AddWorldAnchor(BGScrollSystem bgScroll, string name, Vector3 worldPos)
        {
            GameObject obj = new GameObject(name);
            obj.transform.SetParent(bgScroll.transform);
            PlayerAnchor2 anchor = obj.AddComponent<PlayerAnchor2>();
            anchor.transform.position = worldPos;
            bgScroll.WarpAnchors.Add(anchor);
        }

        // ================================================================
        // CreateStartingFieldObjects
        // ================================================================

        private void CreateStartingFieldObjects(string field)
        {
            if (!field.Equals(startFieldName))
                return;

            Vector3 tabletPosition = Vector3.zero;
            foreach (HolyTabretScript holyTablet in FindObjectsOfType<HolyTabretScript>())
            {
                if (holyTablet.name == "TabletH" || (holyTablet.name == "TabletHB" && startingArea >= AreaID.ValhallaMain))
                {
                    tabletPosition = holyTablet.transform.position;
                    var hotSpring = holyTablet.gameObject.AddComponent<HotSpring>();
                    hotSpring.Init(sys);
                }
            }

            // VoD already has its native shops nearby — skip the "Start Shop" placement.
            if (startingArea == AreaID.VoD)
                return;

            StartInfo startInfo = StartDB.GetStartInfo(startingArea);
            if (startInfo == null) return;

            // Template: this field's own ShopGate. The Eternal Prison has none, so
            // those starts use BTK's harvested gate (field04, already f04-1e).
            ShopGateScript template = null;
            foreach (ShopGateScript g in FindObjectsOfType<ShopGateScript>())
            {
                if (g.name == "ShopGate") { template = g; break; }
            }
            if (template == null && (startingArea == AreaID.EPG || startingArea == AreaID.EPDHel))
            {
                template = EternalPrisonStart.GetShopTemplate();
                if (template == null)
                    Plugin.Log.LogWarning("[SceneRando] BTK shop gate not harvested yet; no start shop in the Prison this load.");
            }

            if (template == null) return;

            Vector3 shopPosition = tabletPosition + startInfo.ShopOffset;
            shopPosition.z = 0;
            // FindObjectsOfType only returns active objects, so an inactive template is
            // the harvested one, parked under the dormant harvest holder: make it a
            // scene root rather than a sibling.
            bool harvested = !template.gameObject.activeInHierarchy;
            GameObject shop = harvested
                ? Instantiate(template.gameObject, shopPosition, Quaternion.identity)
                : Instantiate(template.gameObject, shopPosition, Quaternion.identity, template.transform.parent);
            shop.name = "Start Shop";
            shop.SetActive(true);
            ShopGateScript gateScript = shop.GetComponent<ShopGateScript>();
            gateScript.sheetName = "f04-1e";
            gateScript.shdowtask = null;
            if (harvested)
                gateScript.fieldEventMode = false;

            GameObject shopVisual = new GameObject("Start Shop Entrance");
            shopVisual.transform.position = new Vector3(shopPosition.x - 10, shopPosition.y, 1);
            shopVisual.transform.localScale = new Vector3(5, 7, 1);
            shopVisual.SetActive(true);
            SpriteRenderer spriteRenderer = shopVisual.AddComponent<SpriteRenderer>();
            spriteRenderer.sprite = Sprite.Create(Texture2D.whiteTexture,
                new Rect(0, 0, Texture2D.whiteTexture.width, Texture2D.whiteTexture.height),
                new Vector2(0, 0), 1);
            spriteRenderer.color = Color.white;

            if (startingArea == AreaID.GotD)
                GateOfTheDeadStart.HideWhenFlipped(shopVisual);
        }
        // ================================================================
        // Shop & Dialogue Database Rewrites (one-time after connection)
        // ================================================================

        private void TryInitShopDialogue()
        {
            if (shopDataBase == null || talkDataBase == null)
            {
                var sys = FindObjectOfType<L2System>();
                if (sys != null)
                {
                    if (shopDataBase == null)
                        shopDataBase = Traverse.Create(sys).Field("l2sdb").GetValue<L2ShopDataBase>();
                    if (talkDataBase == null)
                        talkDataBase = Traverse.Create(sys).Field("l2tdb").GetValue<L2TalkDataBase>();
                }
            }

            if (shopDataBase == null || talkDataBase == null)
                return;

            // Snapshot the vanilla scripts before the first write so a disconnect
            // can put them back (these databases live for the whole process).
            WorldDataRestore.EnsureShopBaseline(shopDataBase);
            WorldDataRestore.EnsureTalkBaseline(talkDataBase);

            ChangeShopItems();
            ChangeShopThanks();
            ChangeDialogueItems();
            MojiScriptFixes();

            shopDialogueInitialized = true;
            Plugin.Log.LogInfo("[SceneRando] Shop/dialogue databases rewritten.");
        }

        // ================================================================
        // ChangeShopItems — rewrite shop item listings
        // ================================================================

        private void ChangeShopItems()
        {
            shopDataBase.cellData[0][25][1][0] = CreateShopItemsString(LocationID.SidroShop1, LocationID.SidroShop2, LocationID.SidroShop3);
            shopDataBase.cellData[1][26][1][0] = CreateShopItemsString(LocationID.ModroShop1, LocationID.ModroShop2, LocationID.ModroShop3);
            shopDataBase.cellData[2][24][1][0] = CreateShopItemsString(LocationID.NeburShop1, LocationID.NeburShop2, LocationID.NeburShop3);
            shopDataBase.cellData[3][25][1][0] = CreateShopItemsString(LocationID.HinerShop1, LocationID.HinerShop2, LocationID.HinerShop3);
            shopDataBase.cellData[4][24][1][0] = CreateShopItemsString(LocationID.HinerShop1, LocationID.HinerShop2, LocationID.HinerShop4);
            shopDataBase.cellData[5][24][1][0] = CreateShopItemsString(LocationID.KorobockShop1, LocationID.KorobockShop2, LocationID.KorobockShop3);
            shopDataBase.cellData[6][24][1][0] = CreateShopItemsString(LocationID.PymShop1, LocationID.PymShop2, LocationID.PymShop3);
            shopDataBase.cellData[7][24][1][0] = CreateShopItemsString(LocationID.PeibalusaShop1, LocationID.PeibalusaShop2, LocationID.PeibalusaShop3);
            shopDataBase.cellData[8][24][1][0] = CreateShopItemsString(LocationID.HiroRoderickShop1, LocationID.HiroRoderickShop2, LocationID.HiroRoderickShop3);
            shopDataBase.cellData[9][24][1][0] = CreateShopItemsString(LocationID.BTKShop1, LocationID.BTKShop2, LocationID.BTKShop3);
            shopDataBase.cellData[10][24][1][0] = CreateShopItemsString(LocationID.StartingShop1, LocationID.StartingShop2, LocationID.StartingShop3);
            shopDataBase.cellData[11][24][1][0] = CreateShopItemsString(LocationID.MinoShop1, LocationID.MinoShop2, LocationID.MinoShop3);
            shopDataBase.cellData[12][24][1][0] = CreateShopItemsString(LocationID.ShuhokaShop1, LocationID.ShuhokaShop2, LocationID.ShuhokaShop3);
            shopDataBase.cellData[13][24][1][0] = CreateShopItemsString(LocationID.HydlitShop1, LocationID.HydlitShop2, LocationID.HydlitShop3);
            shopDataBase.cellData[14][24][1][0] = CreateShopItemsString(LocationID.AytumShop1, LocationID.AytumShop2, LocationID.AytumShop3);
            shopDataBase.cellData[15][24][1][0] = CreateShopItemsString(LocationID.AshGeenShop1, LocationID.AshGeenShop2, LocationID.AshGeenShop3);
            shopDataBase.cellData[16][24][1][0] = CreateShopItemsString(LocationID.MegarockShop1, LocationID.MegarockShop2, LocationID.MegarockShop3);
            shopDataBase.cellData[17][24][1][0] = CreateShopItemsString(LocationID.BargainDuckShop1, LocationID.BargainDuckShop2, LocationID.BargainDuckShop3);
            shopDataBase.cellData[18][24][1][0] = CreateShopItemsString(LocationID.KeroShop1, LocationID.KeroShop2, LocationID.KeroShop3);
            shopDataBase.cellData[19][24][1][0] = CreateShopItemsString(LocationID.VenumShop1, LocationID.VenumShop2, LocationID.VenumShop3);
            shopDataBase.cellData[20][24][1][0] = CreateShopItemsString(LocationID.FairylanShop1, LocationID.FairylanShop2, LocationID.FairylanShop3);
        }

        // ================================================================
        // Expensive shop slot ("Include Expensive Item In Shop")
        // ================================================================

        // Sentinel multiplier written by the apworld for the one 1000-coin
        // slot (randomizer.py: EXPENSIVE_SHOP_PRICE // 10). Rank-scaled items
        // use 5-10 and ammo uses 10, so this value cannot collide.
        // Ammo prices are ItemDB.ShopPrice x this, matching vanilla.
        internal const int VanillaAmmoMultiplier = 10;

        internal const int ExpensiveShopMultiplier = 100;
        internal const int ExpensiveShopPrice = 1000;
        internal const int ExpensiveShopDiscountPrice = 50;

        // Harp: ItemDB lists it as itemSheet 2, itemFlag 46.
        private const int HarpSheet = 2;
        private const int HarpFlag = 46;

        internal bool HasHarp()
        {
            var sys = this.sys != null ? this.sys : FindObjectOfType<L2System>();
            if (sys == null) return false;
            short v = 0;
            try { sys.getFlag(HarpSheet, HarpFlag, ref v); }
            catch { return false; }
            return v > 0;
        }

        /// <summary>
        /// Re-stamp the shop database so the expensive slot picks up the Harp
        /// discount. ChangeShopItems() bakes prices into shopDataBase.cellData
        /// once after connection, so acquiring the Harp later has no effect
        /// until the strings are rebuilt.
        /// </summary>
        internal void RefreshShopPrices()
        {
            if (shopDataBase == null || !shopDialogueInitialized)
                return;
            try
            {
                ChangeShopItems();
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError("[SHOP] RefreshShopPrices failed: " + ex);
            }
        }

        private string CreateShopItemsString(LocationID first, LocationID second, LocationID third)
        {
            return $"{CreateSetItemString(first)}\n{CreateSetItemString(second)}\n{CreateSetItemString(third)}";
        }

        private string CreateSetItemString(LocationID locationID)
        {
            if (shopToItemMap.TryGetValue(locationID, out ShopItem shopItem))
            {
                ItemInfo info = ItemDB.GetItemInfo(shopItem.ID);
                int itemIdRaw = (int)shopItem.ID;
                bool isApPlaceholder = itemIdRaw >= 410000;
                bool isFiller = itemIdRaw >= 191 && itemIdRaw <= 415;
                // LEAKED-FILLER WORKAROUND (067) — pre-0.6.7 leaked AP-trash filler (901-917)
                // is sold as a free slot keyed on the synthesized per-location flag.
                bool isOwnTrashFiller = LaMulana2Archipelago.Patches.Filler067Workaround.IsLeakedFiller(itemIdRaw);

                // AP placeholders have no ItemDB entry — use defaults
                string shopType = info?.ShopType ?? "item";
                string itemName = info?.ShopName ?? "AP Item";
                int shopPrice = info?.ShopPrice ?? 10;
                int shopAmount = info?.ShopAmount ?? 1;
                int maxShopAmount = info?.MaxShopAmount ?? 1;
                int flagIndex = -1;

                // Append the tracking flag index directly into the item string for the Shop UI
                if (isApPlaceholder)
                {
                    flagIndex = ApItemIDs.ToFlagIndex(itemIdRaw);
                    itemName = $"AP Item {flagIndex}";
                }
                else if (isOwnTrashFiller)
                {
                    // LEAKED-FILLER WORKAROUND (067) — ride the AP-Item shop pipeline keyed on
                    // the synthetic per-location flag (registered in SeedFlagMapBuilder).
                    flagIndex = LaMulana2Archipelago.Patches.Filler067Workaround.SyntheticFlag((int)locationID);
                    itemName = $"AP Item {flagIndex}";
                }
                else if (isFiller)
                {
                    // ChestWeight01-100 (IDs 191-290) -> Flags 0-99
                    if (itemIdRaw >= 191 && itemIdRaw <= 290)
                        flagIndex = itemIdRaw - 191;

                    // FakeItem01-100 (IDs 291-390) -> Flags 100-199
                    else if (itemIdRaw >= 291 && itemIdRaw <= 390)
                        flagIndex = itemIdRaw - 291 + 100;

                    // NPCMoney01-10 (IDs 391-400) -> Flags 200-209
                    else if (itemIdRaw >= 391 && itemIdRaw <= 400)
                        flagIndex = itemIdRaw - 391 + 200;

                    // FakeScan01-15 (IDs 401-415) -> Flags 210-224
                    else
                        flagIndex = itemIdRaw - 401 + 210;

                    itemName = $"{info?.BoxName ?? "Weight"} {flagIndex}";
                }

                bool freeAmmo = IsStartWeaponAmmo(shopItem.ID);
                bool isWeight = info != null && info.BoxName == "Weight";
                bool isAmmo = info != null && info.ShopName != null && info.ShopName.EndsWith("-b");

                // Pricing:
                //   Regular items & AP items: ShopPrice * Multiplier
                //   Filler (Coin/Weight in shops): free
                //   Weight shop item: static 10
                //   Ammo: ShopPrice * Multiplier (vanilla)
                //   Starting weapon ammo: free
                int price;
                if (freeAmmo)
                    price = 0;
                else if (isFiller || isOwnTrashFiller)
                    price = 0;
                else if (isWeight)
                    price = 10;
                else if (isAmmo)
                    // Ammo is a static vanilla price, never sphere-scaled: the
                    // apworld pins its multiplier to 10, and applying that here
                    // rather than trusting shopItem.Multiplier keeps the tag
                    // right even if a stray multiplier reaches this slot.
                    price = shopPrice * VanillaAmmoMultiplier;
                else if (shopItem.Multiplier == ExpensiveShopMultiplier)
                    // "Include Expensive Item In Shop": the apworld marks one
                    // slot with this sentinel multiplier. Price it absolutely
                    // rather than ShopPrice * Multiplier, so the tag is exactly
                    // 1000 whatever item landed there. Follows the vanilla Enga
                    // Musica shape: expensive until the Harp, 50 afterwards.
                    price = HasHarp() ? ExpensiveShopDiscountPrice : ExpensiveShopPrice;
                else
                    price = shopPrice * shopItem.Multiplier;

                int amount = freeAmmo ? maxShopAmount : shopAmount;

                return $"[@sitm,{shopType},{itemName},{price},{amount}]";
            }
            return string.Empty;
        }

        private bool IsStartWeaponAmmo(ItemID ammoID)
        {
            return ammoID switch
            {
                ItemID.ShurikenAmmo => startingWeapon == ItemID.Shuriken,
                ItemID.RollingShurikenAmmo => startingWeapon == ItemID.RollingShuriken,
                ItemID.EarthSpearAmmo => startingWeapon == ItemID.EarthSpear,
                ItemID.FlareAmmo => startingWeapon == ItemID.Flare,
                ItemID.CaltropsAmmo => startingWeapon == ItemID.Caltrops,
                ItemID.ChakramAmmo => startingWeapon == ItemID.Chakram,
                ItemID.BombAmmo => startingWeapon == ItemID.Bomb,
                ItemID.PistolAmmo => startingWeapon == ItemID.Pistol,
                _ => false,
            };
        }

        // ================================================================
        // ChangeShopThanks — append get-flag strings to thank scripts
        // ================================================================

        private void ChangeShopThanks()
        {
            // Fix specific thank strings that do unwanted things
            shopDataBase.cellData[1][9][1][0] = "[@anim,thank,1]\n[@animp,buyF0121,1]";   // Modro thank1 (remove shield check)
            shopDataBase.cellData[3][11][1][0] = "[@anim,thank,1]\n[@animp,buyF0142,1]";  // Hiner thank3
            shopDataBase.cellData[4][10][1][0] = "[@anim,thank,1]\n[@animp,buyF0142,1]";  // Hiner thank4
            shopDataBase.cellData[8][10][1][0] = "[@anim,thank,1]\n[@animp,buyF032,1]";   // Hiro Roderick thank3
            shopDataBase.cellData[13][10][1][0] = "[@anim,wait,1]\n[@animp,buyF06,1]";    // Hydlit thank3

            ChangeThanksStrings(LocationID.SidroShop1, LocationID.SidroShop2, LocationID.SidroShop3, 0, 9);
            ChangeThanksStrings(LocationID.ModroShop1, LocationID.ModroShop2, LocationID.ModroShop3, 1, 9, 2, 3);
            ChangeThanksStrings(LocationID.NeburShop1, LocationID.NeburShop2, LocationID.NeburShop3, 2, 8);
            ChangeThanksStrings(LocationID.HinerShop1, LocationID.HinerShop2, LocationID.HinerShop3, 3, 9);
            ChangeThanksStrings(LocationID.HinerShop1, LocationID.HinerShop2, LocationID.HinerShop4, 4, 8);
            ChangeThanksStrings(LocationID.KorobockShop1, LocationID.KorobockShop2, LocationID.KorobockShop3, 5, 8);
            ChangeThanksStrings(LocationID.PymShop1, LocationID.PymShop2, LocationID.PymShop3, 6, 8);
            ChangeThanksStrings(LocationID.PeibalusaShop1, LocationID.PeibalusaShop2, LocationID.PeibalusaShop3, 7, 8);
            ChangeThanksStrings(LocationID.HiroRoderickShop1, LocationID.HiroRoderickShop2, LocationID.HiroRoderickShop3, 8, 8);
            ChangeThanksStrings(LocationID.BTKShop1, LocationID.BTKShop2, LocationID.BTKShop3, 9, 8);
            ChangeThanksStrings(LocationID.StartingShop1, LocationID.StartingShop2, LocationID.StartingShop3, 10, 8);
            ChangeThanksStrings(LocationID.MinoShop1, LocationID.MinoShop2, LocationID.MinoShop3, 11, 8);
            ChangeThanksStrings(LocationID.ShuhokaShop1, LocationID.ShuhokaShop2, LocationID.ShuhokaShop3, 12, 8);
            ChangeThanksStrings(LocationID.HydlitShop1, LocationID.HydlitShop2, LocationID.HydlitShop3, 13, 8);
            ChangeThanksStrings(LocationID.AytumShop1, LocationID.AytumShop2, LocationID.AytumShop3, 14, 8);
            ChangeThanksStrings(LocationID.AshGeenShop1, LocationID.AshGeenShop2, LocationID.AshGeenShop3, 15, 8);
            ChangeThanksStrings(LocationID.MegarockShop1, LocationID.MegarockShop2, LocationID.MegarockShop3, 16, 8);
            ChangeThanksStrings(LocationID.BargainDuckShop1, LocationID.BargainDuckShop2, LocationID.BargainDuckShop3, 17, 8);
            ChangeThanksStrings(LocationID.KeroShop1, LocationID.KeroShop2, LocationID.KeroShop3, 18, 8);
            ChangeThanksStrings(LocationID.VenumShop1, LocationID.VenumShop2, LocationID.VenumShop3, 19, 8);
            ChangeThanksStrings(LocationID.FairylanShop1, LocationID.FairylanShop2, LocationID.FairylanShop3, 20, 8);
        }

        private void ChangeThanksStrings(LocationID first, LocationID second, LocationID third, int sheet, int firstRow, int secondOffset = 1, int thirdOffset = 2)
        {
            AppendThank(sheet, firstRow, first);
            AppendThank(sheet, firstRow + secondOffset, second);
            AppendThank(sheet, firstRow + thirdOffset, third);
        }

        private void AppendThank(int sheet, int row, LocationID loc)
        {
            string key = sheet + ":" + row;
            if (!_shopThanksOriginals.TryGetValue(key, out string original))
            {
                original = shopDataBase.cellData[sheet][row][1][0];
                _shopThanksOriginals[key] = original;
            }
            shopDataBase.cellData[sheet][row][1][0] = original + CreateGetFlagString(loc);
        }

        private string CreateGetFlagString(LocationID locationID)
        {
            string flagString = string.Empty;

            if (shopToItemMap.TryGetValue(locationID, out ShopItem shopItem))
            {
                ItemInfo info = ItemDB.GetItemInfo(shopItem.ID);

                // LEAKED-FILLER WORKAROUND (067) — leaked AP-trash filler shop slot: set the
                // synthetic per-location flag on buy so the purchase reports the check.
                if (LaMulana2Archipelago.Patches.Filler067Workaround.IsLeakedFiller((int)shopItem.ID))
                    return $"\n[@setf,31,{LaMulana2Archipelago.Patches.Filler067Workaround.SyntheticFlag((int)locationID)},=,1]";

                // AP placeholders, glossary ROMs and other items with no ItemDB entry
                // are delivered by the AP check/echo, not by the shop's local get-flag
                // string — so emit nothing (and avoid an NRE on info.BoxName).
                if (info == null)
                    return flagString;

                if (info.BoxName.Equals("Crystal S"))
                    flagString = "\n[@take,Crystal S,02item,1]";

                foreach (L2FlagBoxEnd flag in CreateGetFlags(shopItem.ID, info))
                {
                    if (flag.calcu == CALCU.ADD)
                        flagString += $"\n[@setf,{flag.seet_no1},{flag.flag_no1},+,{flag.data}]";
                    else if (flag.calcu == CALCU.EQR)
                        flagString += $"\n[@setf,{flag.seet_no1},{flag.flag_no1},=,{flag.data}]";
                }
            }
            return flagString;
        }

        // ================================================================
        // ChangeDialogueItems — rewrite NPC dialogue scripts
        // ================================================================

        private void ChangeDialogueItems()
        {
            // Xelpud's item
            talkDataBase.cellData[1][10][1][0] = ChangeTalkString(LocationID.XelpudItem,
                "{0}[@setf,3,31,=,1]\n[@setf,5,2,=,1]\n[@setf,5,20,=,2]\n[@p,lastC]");

            // Nebur's item
            talkDataBase.cellData[0][11][1][0] = ChangeTalkString(LocationID.NeburItem,
                "[@anim,thanks,1]\n{0}[@setf,2,127,=,1]\n[@setf,2,128,=,1]\n[@setf,2,129,=,1]\n[@setf,2,130,=,1]\n[@setf,5,3,=,1]\n[@out]");

            // Prevent Xelpud from giving Nebur's item 
            talkDataBase.cellData[1][3][1][0] = talkDataBase.cellData[1][3][1][0]
                .Replace("[@iff,5,4,=,1,xelpud,maps]\n", string.Empty);

            // Alsedana's item
            talkDataBase.cellData[2][13][1][0] = ChangeTalkString(LocationID.AlsedanaItem,
                "{0}[@anim,talk,1]\n[@setf,1,54,=,1]\n[@p,2nd-6]");

            // Giltoriyo's item
            talkDataBase.cellData[3][5][1][0] = ChangeTalkString(LocationID.GiltoriyoItem,
                "{0}[@setf,1,54,=,1]\n[@anim,talk,1]\n[@p,1st-3]");

            // Check if you can get Giltoriyo's item
            talkDataBase.cellData[3][4][1][0] = ChangeTalkFlagCheck(LocationID.GiltoriyoItem, COMPARISON.Greater,
                "[@iff,{0},{1},&gt;,{2},giltoriyo,1st-3]\n[@anim,talk,1]\n[@p,1st-2]");

            // Alsedana's item from Giltoriyo
            talkDataBase.cellData[3][7][1][0] = ChangeTalkStringAndFlagCheck(LocationID.AlsedanaItem,
                "[@iff,{0},{1},&gt;,{2},giltoriyo,2nd]\n[@exit]\n{3}[@anim,talk,1]\n[@p,1st-5]");

            // Fobos' 1st item
            talkDataBase.cellData[6][9][1][0] = ChangeTalkString(LocationID.FobosItem,
                "[@setf,5,16,=,5]\n[@anim,talk,1]\n{0}[@p,3rd-2]");

            // Fobos' 1st item check
            talkDataBase.cellData[5][3][1][0] = ChangeTalkFlagCheck(LocationID.FobosItem, COMPARISON.Less,
                "[@iff,5,16,=,0,fobos,1st]\n[@iff,{0},{1},&lt;,{2},fobos,2nd]\n[@p,gS1]");

            // Fobos' 1st item (alternate)
            talkDataBase.cellData[5][16][1][0] = ChangeTalkString(LocationID.FobosItem,
                "[@exit]\n[@anim,talk,1]\n[@setf,5,17,=,1]\n{0}[@p,lastC]");

            // Fobos' 2nd item check
            talkDataBase.cellData[5][22][1][0] = ChangeTalkFlagCheck(LocationID.FobosItem2, COMPARISON.Less,
                "[@setf,5,17,=,1]\n[@iff,{0},{1},&lt;,{2},fobos,gS2]\n[@anim,stalk2,1]\n[@setf,23,15,=,2]\n[@anifla,mnext,swait]\n[@out]");

            // Fobos' 2nd item
            talkDataBase.cellData[5][24][1][0] = ChangeTalkString(LocationID.FobosItem2,
                "[@exit]\n[@anim,talk,1]\n[@setf,23,15,=,4]\n{0}[@p,lastC]");

            // Freya's item
            talkDataBase.cellData[7][7][1][0] = ChangeTalkString(LocationID.FreyasItem,
                "[@anim,talk,1]\n{0}[@setf,5,67,=,1]\n[@p,lastC]");

            // Freya starting mojiscript check
            talkDataBase.cellData[7][3][1][0] = ChangeTalkFlagCheck(LocationID.FreyasItem, COMPARISON.Less,
                "[@anifla,mfanim,wait2]\n[@iff,{0},{1},&lt;,{2},freyja,1st-1]\n[@iff,3,95,&gt;,0,freyja,escape]\n" +
                "[@anifla,mfanim,wait]\n[@iff,3,35,&gt;,7,freyja,8th]\n[@iff,3,35,=,6,freyja,7th3]\n[@iff,3,35,&gt;,3,freyja,7th2]\n[@iff,3,35,=,3,freyja,ragna]\n[@iff,3,35,=,2,freyja,4th]\n" +
                "[@iff,3,35,=,1,freyja,3rd]\n[@iff,5,67,=,1,freyja,2nd]\n[@exit]\n[@anim,talk,1]\n[@p,2nd]");

            // Mulbruk's item
            talkDataBase.cellData[10][48][1][0] = ChangeTalkString(LocationID.MulbrukItem,
                "{0}[@setf,5,101,=,2]\n[@anim,talk,1]\n[@p,3rd-2]");

            // Mulbruk check
            talkDataBase.cellData[10][3][1][0] = ChangeTalkFlagCheck(LocationID.MulbrukItem, COMPARISON.Less,
                "[@iff,{0},{1},&lt;,{2},mulbruk2,3rd]\n[@iff,5,61,=,1,mulbruk2,mirror]\n" +
                "[@iff,5,86,=,1,mulbruk2,hint2]\n[@iff,5,87,=,1,mulbruk2,hint3]\n[@iff,5,88,=,1,mulbruk2,hint4]\n[@iff,5,89,=,1,mulbruk2,hint5]\n[@iff,5,90,=,1,mulbruk2,hint6]\n" +
                "[@iff,5,91,=,1,mulbruk2,hint7]\n[@iff,5,92,=,1,mulbruk2,hint8]\n[@iff,5,93,=,1,mulbruk2,hint9]\n[@iff,5,94,=,1,mulbruk2,hint10]\n[@iff,5,95,=,1,mulbruk2,hint11]\n" +
                "[@iff,3,33,&gt;,10,mulbruk2,5th]\n[@iff,5,0,=,2,mulbruk2,4th]\n[@anifla,mfanim,wait]\n[@iff,5,78,=,5,mulbruk2,hint1]\n[@anifla,mfanim,wait4]\n" +
                "[@iff,3,33,=,10,mulbruk2,3rdRnd]\n[@anifla,mfanim,wait]\n[@iff,5,78,=,5,mulbruk2,hint1]\n[@anifla,mfanim,wait3]\n[@iff,3,33,=,6,mulbruk2,rTalk2]\n" +
                "[@anifla,mfanim,wait2]\n[@iff,3,33,=,5,mulbruk2,rTalk1]\n[@anifla,mfanim,nochar]\n[@iff,3,33,=,4,mulbruk2,1st-8]\n[@iff,3,33,=,8,mulbruk2,1st-8]\n" +
                "[@anifla,mfanim,wait]\n[@iff,3,33,&lt;,7,mulbruk2,1st]\n[@iff,3,33,=,7,mulbruk2,2nd]\n");

            // Osiris' item
            talkDataBase.cellData[78][7][1][0] = ChangeTalkStringAndFlagCheck(LocationID.OsirisItem,
                "[@iff,{0},{1},&gt;,{2},f15-3,2nd]\n{3}[@anim,talk,1]\n[@p,lastC]");

            // GotD start: Aten-Ra / Amen read the pedestal count, not the (pre-opened) Wedjat gate.
            if (startingArea == AreaID.GotD)
                GateOfTheDeadStart.RewriteTalkScripts(talkDataBase);
        }

        // ================================================================
        // MojiScriptFixes — miscellaneous dialogue script corrections
        // ================================================================

        private void MojiScriptFixes()
        {
            // Nebur stays until you take her item or leave the surface
            shopDataBase.cellData[2][4][1][0] = "[@anim,smile,1]\n[@setf,5,27,+,1]";
            talkDataBase.cellData[0][10][1][0] = "[@anim,nejiru,1]\n[@out]";

            // Fobos's 2nd item check if you have a skull
            talkDataBase.cellData[5][23][1][0] = "[@iff,0,32,&gt;,0,fobos,gS3]\n[@anim,stalk,1]\n[@anifla,mnext,swait]";

            // Fobos dialogue
            talkDataBase.cellData[5][3][3][1] = "Hmmm.";
            talkDataBase.cellData[5][16][3][1] = "Here take this.";

            // Fairy King opens endless even with pendant
            talkDataBase.cellData[8][10][1][0] = "[@exit]\n[@anim,talk,1]\n[@setf,3,34,=,2]\n[@setf,5,12,=,1]\n[@p,2nd-2]";

            // Fairy King check on Freya's Pendant
            talkDataBase.cellData[8][3][1][0] = "[@iff,3,34,&gt;,3,freyr,5th]\n[@iff,3,34,=,3,freyr,4th]\n[@iff,3,34,=,2,freyr,3rd]\n[@iff,2,31,&gt;,0,freyr,2nd]\n" +
                "[@iff,3,34,=,1,freyr,1stEnd]\n[@iff,3,34,=,0,freyr,1st]";

            // Freya opens left door in Mausoleum of Giants
            talkDataBase.cellData[7][14][1][0] = "[@anim,talk,1]\n[@setf,5,12,=,1]\n[@setf,3,29,=,1]\n[@setf,3,39,=,1]\n[@setf,9,38,=,1]";

            // Mulbruk 4-guardian check for item
            // (souls received under shuffle_guardian_souls — logic is GuardianKills(4))
            talkDataBase.cellData[10][47][1][0] = "[@exit]\n[@anim,talk,1]\n[@setf,3,33,=,10]\n" +
                $"[@iff,{GuardianSoulManager.GateCountSheet},{GuardianSoulManager.GateCountFlag},&gt;,3,mulbruk2,3rd-1]\n[@p,lastC]";

            // Remove Giltoriyo check on his item
            talkDataBase.cellData[3][3][1][0] = "[@iff,5,62,=,7,giltoriyo,9th]\n[@iff,5,62,=,6,giltoriyo,7th]\n[@iff,5,62,=,5,giltoriyo,6th]\n" +
                "[@iff,5,62,=,4,giltoriyo,5th]\n[@iff,5,62,=,3,giltoriyo,4th]\n[@iff,5,62,=,2,giltoriyo,2nd]\n[@exit]\n[@anim,talk,1]\n[@p,1st]";

            // Fix Giltoriyo early dialogue exit
            talkDataBase.cellData[3][6][1][0] = "[@setf,5,62,=,2]\n[@setf,1,7,=,0]\n[@anim,talk,1]\n[@p,1st-4]";

            // Disable Orpheus adjusting BTK shop with the Harp.
            // Use unused d199 to continue dialogue.
            talkDataBase.cellData[49][3][1][0] = "[@setf,22,145,=,1]\n[@iff,13,199,&gt;,0,f09-3,4th]\n[@iff,2,46,&gt;,0,f09-3,3rd]\n" +
                "[@iff,3,28,&gt;,0,f09-3,Hell]\n[@anim,talk,1]";
            talkDataBase.cellData[49][6][1][0] = "[@setf,13,199,=,1]\n[@anim,talk,1]\n[@p,lastC]";
            talkDataBase.cellData[49][7][1][0] = "[@iff,13,199,=,2,f09-3,5th]\n[@setf,13,199,=,2]\n[@anim,talk,1]\n[@p,lastC]";
            talkDataBase.cellData[49][8][1][0] = "[@setf,13,199,=,1]\n[@anim,talk,1]\n[@p,lastC]";

            // Starting shop reuses BTK's "f04-1e" sheet. Its s-welcome sets BTK's talker
            // flag (22,117), which is what spawns BTK's glossary chip in Icefire Treetop
            // (field04 shadow startflag (22,117)==1) — so visiting the starting shop
            // "met" BTK. Keep the greeting animation, drop the flag write. BTK's real
            // shop (sheet 9 "f04-1") still sets it.
            shopDataBase.cellData[10][4][1][0] = "[@anim,talk,1]";

            // Charon will always accept all your money (opt-in via greedy_charon)
            if (greedyCharon)
            {
                talkDataBase.cellData[73][6][1][0] = "[@setf,0,1,=,0]\n[@setf,1,9,=,1]\n[@anim,talk,1]\n[@nobu]";
            }
        }

        // ================================================================
        // Dialogue helper methods
        // ================================================================

        private string ChangeTalkString(LocationID locationID, string original)
        {
            if (locationToItemMap.TryGetValue(locationID, out ItemID newItemID))
            {
                ItemInfo info = ItemDB.GetItemInfo(newItemID);

                // LEAKED-FILLER WORKAROUND (067) — pre-0.6.7 seeds drop AP-trash ids
                // (901-910) at NPC locations; their null ItemInfo would NRE below. Emit a
                // talk-script that just reports the check via the synthetic flag.
                if (info == null)
                    return LaMulana2Archipelago.Patches.Filler067Workaround
                        .BuildNpcTalkString(locationID, newItemID, original) ?? string.Empty;

                string itemString;
                if (info.BoxName.Equals("Crystal S") || info.BoxName.Equals("Sacred Orb") || info.BoxName.Equals("MSX3p"))
                    itemString = $"[@take,{info.BoxName},02item,1]\n";
                else if (info.BoxName.Equals("Money"))
                    itemString = "[@setfd,0,1,+,30]\n";
                else
                    itemString = $"[@take,{info.ShopName},02item,1]\n";

                foreach (L2FlagBoxEnd flag in CreateGetFlags(newItemID, info))
                {
                    if (flag.calcu == CALCU.ADD)
                        itemString += $"[@setf,{flag.seet_no1},{flag.flag_no1},+,{flag.data}]\n";
                    else if (flag.calcu == CALCU.EQR)
                        itemString += $"[@setf,{flag.seet_no1},{flag.flag_no1},=,{flag.data}]\n";
                }

                return string.Format(original, itemString);
            }
            return string.Empty;
        }

        private string ChangeTalkFlagCheck(LocationID locationID, COMPARISON comp, string original)
        {
            if (locationToItemMap.TryGetValue(locationID, out ItemID newItemID))
            {
                ItemInfo info = ItemDB.GetItemInfo(newItemID);

                // LEAKED-FILLER WORKAROUND (067) — gate-only NPC check; point it at the
                // synthetic flag (and avoid the null-ItemInfo NRE on info.ItemSheet).
                if (info == null)
                    return LaMulana2Archipelago.Patches.Filler067Workaround
                        .BuildNpcFlagCheckString(locationID, newItemID, comp, original) ?? string.Empty;

                int flagValue = comp == COMPARISON.Less ? 1 : 0;
                if (newItemID == ItemID.MobileSuperx3P)
                    flagValue++;

                return string.Format(original, info.ItemSheet, info.ItemFlag, flagValue);
            }
            return string.Empty;
        }

        private string ChangeTalkStringAndFlagCheck(LocationID locationID, string original)
        {
            if (locationToItemMap.TryGetValue(locationID, out ItemID newItemID))
            {
                ItemInfo info = ItemDB.GetItemInfo(newItemID);

                // LEAKED-FILLER WORKAROUND (067) — see ChangeTalkString; gated-NPC variant.
                if (info == null)
                    return LaMulana2Archipelago.Patches.Filler067Workaround
                        .BuildNpcTalkFlagCheckString(locationID, newItemID, original) ?? string.Empty;

                int flagValue = newItemID == ItemID.MobileSuperx3P ? 1 : 0;

                string itemString;
                if (info.BoxName.Equals("Crystal S") || info.BoxName.Equals("Sacred Orb") || info.BoxName.Equals("MSX3p"))
                    itemString = $"[@take,{info.BoxName},02item,1]\n";
                else if (info.BoxName.Equals("Money"))
                    itemString = "[@setfd,0,1,+,30]\n";
                else
                    itemString = $"[@take,{info.ShopName},02item,1]\n";

                foreach (L2FlagBoxEnd flag in CreateGetFlags(newItemID, info))
                {
                    if (flag.calcu == CALCU.ADD)
                        itemString += $"[@setf,{flag.seet_no1},{flag.flag_no1},+,{flag.data}]\n";
                    else if (flag.calcu == CALCU.EQR)
                        itemString += $"[@setf,{flag.seet_no1},{flag.flag_no1},=,{flag.data}]\n";
                }

                return string.Format(original, info.ItemSheet, info.ItemFlag, flagValue, itemString);
            }
            return string.Empty;
        }
    }
}
