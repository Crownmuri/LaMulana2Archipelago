using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using LaMulana2Archipelago.Archipelago;
using LaMulana2Archipelago.Managers;
using LaMulana2Archipelago.Utils;
using UnityEngine;
using UnityEngine.SceneManagement;
using L2Base;
using System.Collections;

namespace LaMulana2Archipelago
{
    [BepInPlugin(PluginGUID, PluginName, PluginVersion)]
    public class Plugin : BaseUnityPlugin
    {
        public const string PluginGUID = "com.Crownmuri.Archipelago.LaMulana2";
        public const string PluginName = "LaMulana2Archipelago";
        public const string PluginVersion = "1.2.0";

        public const string ModDisplayInfo = $"{PluginName} v{PluginVersion}";
        private const string APDisplayInfo = $"Archipelago v{ArchipelagoClient.APVersion}";

        private Font guiFont;
        private GUIStyle guiStyle;
        private bool onTitle;

        internal static ManualLogSource Log;
        internal static ArchipelagoClient ArchipelagoClient;

        // Persisted connection fields — written on successful Connect click,
        // reloaded into the GUI on the next launch. Password is intentionally
        // not persisted (kept in memory only).
        private static ConfigEntry<string> _cfgHost;
        private static ConfigEntry<string> _cfgSlotName;

        // Quality-of-life: LB+RB (Previous Weapon + Next Weapon) toggles the
        // Claydoll Suit in place. See Patches/ClaydollQuickTogglePatch.cs.
        private static ConfigEntry<bool> _cfgClaydollQuickToggle;

        // Quality-of-life: Gale Fibula shortcut. Off / Toggle (sub-weapon chord) /
        // Trigger (triple-tap a direction). See Patches/QuickToggleGaleFibulaPatch.cs.
        private static ConfigEntry<Patches.QuickGaleMode> _cfgGaleFibulaMode;

        // Quality-of-life: a sub-weapon starting weapon never uses up ammo.
        // See Patches/InfiniteStartingAmmoPatch.cs.
        private static ConfigEntry<bool> _cfgInfiniteStartingAmmo;
        private static ConfigEntry<bool> _cfgPotHints;
        private static ConfigEntry<bool> _cfgGlossaryHints;

        private Harmony _harmony;
        private L2System _cachedSys;
        private DevUI _devUI;

        // ============================================================
        // Receive/grant gating (computed, not scene-name based)
        // ============================================================

        /// <summary>
        /// True while we are in an actual loaded run (player exists, not Title).
        /// This will turn off again if we return to Title / lose player context.
        /// </summary>
        private bool gameplayActive = false;

        /// <summary>
        /// Realtime timestamp recorded when gameplay first becomes active.
        /// Item grants are gated behind a short startup delay so that all
        /// game objects have fully initialised before we attempt any grants.
        /// </summary>
        private float gameplayActivationTime = float.MaxValue;

        /// <summary>
        /// Seconds to wait after gameplay becomes active before granting items.
        /// Gives the game time to finish its initialisation sequence.
        /// </summary>
        private const float GameplayStartupDelay = 2.5f;

        private const string GoalSceneName = "Ending1";
        private const int GoalSceneBuildIndex = 48;

        // Backup trigger: if the CLIENT_GOAL send at Ending1 failed (e.g.
        // socket silently closed), retry on Ending2 — kicking a reconnect
        // if we're no longer authenticated.
        private const string GoalSceneFallback = "Ending2";
        private const int GoalSceneFallbackBuildIndex = 49;

        // Internal field number of fieldP02 (the ending-approach field whose own
        // trigger fires Congratulations → Ending1). From L2System's SceaneNo→name
        // map: fieldP00=24, fieldP01=24, fieldP02=25, fieldBlood=26.
        private const int FieldP02Number = 25;

        // Ending trigger location: room (3,8) of field 28 with (3,95) set.
        private const int IntermediateFieldNumber = 28;
        private const int Field28ViewX = 2;
        private const int Field28ViewY = 8;
        private const int Field28PlayerChipX = 25; 
        private const int Field28PlayerChipY = 2; 

        // Safety timeout (seconds) for the FieldLast prime warp: normally we advance
        // as soon as FieldLast's ScrollSystem finishes loading (frame-accurate, PC-
        // speed independent — same signal L2DebugWarpMenu waits on), but if that
        // never happens we force the next warp after this long so we can't hang.
        // changeFieldSceane nulls ScrollSystem synchronously, so a non-null value on
        // a later frame reliably means the new field (FieldLast) has come up.
        private const float FieldLastLoadTimeout = 8.0f;

        // Glossary-hunt credits transition. Calling loadDemoSceane straight from a
        // live field needs two things the game normally does for us: (1) fade the
        // screen to opaque black first (like Title→Opening in Title.Farst) so the
        // demo isn't revealed before its texture has drawn, and (2) quiesce the
        // reparented player so its task doesn't NRE in the demo scene. We drive
        // this as a two-phase state machine: phase 1 = fading, phase 2 = loaded.
        private const int FadeToCreditsFrames = 60;      // gameScreenFadeOut duration (~1s @ 60fps)
        private const float FadeToCreditsSeconds = 1.2f; // real-time wait before loading (fade + margin)
        private int _creditsPhase = 0;
        private float _creditsFadeCompleteTime = float.MaxValue;
        private float _secondWarpTime = float.MaxValue;

        // Frames spent in FieldLast after it finishes loading, before warping on to
        // fieldP02 — gives its escape trigger time to actually arm (ScrollSystem
        // becoming non-null is only the moment the field goes live). Sim runs at a
        // fixed step so a frame count is PC-speed independent.
        private int _framesInFieldLast = 0;
        private const int PrimeArmFrames = 90;

        // True while an Ending (credits) scene is loaded. Suppresses our
        // gameplay-active bookkeeping and item grants — the reparented player
        // is present there but the scene is not a playable field.
        private bool _inEndingScene = false;

        private bool _bootstrapStarted = false;

        private void Start()
        {
            if (_bootstrapStarted)
                return;

            _bootstrapStarted = true;
            StartCoroutine(BootstrapRoutine());
        }

        private IEnumerator BootstrapRoutine()
        {
            // Wait until the real first playable bootstrap scene appears.
            while (SceneManager.GetActiveScene().name != "Opening")
                yield return null;

            // Give Opening one extra frame to finish settling.
            yield return null;

            var sys = UnityEngine.Object.FindObjectOfType<L2Base.L2System>();
            if (sys != null)
            {
                Managers.PrefabHarvester.StartHarvest(sys);

                // Wait until the harvester finishes before connecting.
                while (!Managers.PrefabHarvester.HasHarvested)
                    yield return null;
            }

            // Connection is player-initiated from the title screen — no auto-connect
            // on startup. This avoids a spurious localhost:38281 attempt (and its
            // noisy retry logs) for players who are launching into offline play or
            // who host their server somewhere other than the default.
        }

        private void Awake()
        {
            Log = Logger;
            Log.LogInfo($"{ModDisplayInfo} initializing");

            // net35's default SecurityProtocol is Ssl3|Tls (TLS 1.0). Modern wss://
            // servers (Let's Encrypt, Cloudflare, nginx defaults) require TLS 1.2+.
            // SecurityProtocolType.Tls12 doesn't exist as a named member in net35,
            // so the numeric value 3072 is used directly.
            try { System.Net.ServicePointManager.SecurityProtocol = (System.Net.SecurityProtocolType)3072; }
            catch (System.Exception e) { Log.LogWarning($"[AP] Could not enable TLS 1.2: {e.Message}"); }

            _cfgHost = Config.Bind("Connection", "Host", "localhost:38281",
                "Archipelago server host and port. Remembered between sessions.");
            _cfgSlotName = Config.Bind("Connection", "SlotName", "Lumisa",
                "Slot (player) name used when connecting. Remembered between sessions.");
            ArchipelagoClient.AutoReconnectEnabled = Config.Bind("Connection", "AutoReconnect", true,
                "If the connection drops mid-run, keep retrying the same server in the background "
                + "until it comes back. Off: use the Reconnect button on the in-game console.").Value;

            _cfgClaydollQuickToggle = Config.Bind("Gameplay", "ClaydollQuickToggle", true,
                "Press Previous Weapon + Next Weapon together to equip/remove the Claydoll "
                + "Suit without opening the equipment menu. The chord does not cycle weapons, "
                + "and it refuses in any state the equipment menu would (sealed, mid-attack, "
                + "swimming, dashing, on a ladder).");
            Patches.QuickToggleClaydollSuitPatch.Enabled = _cfgClaydollQuickToggle.Value;

            _cfgGaleFibulaMode = Config.Bind("Gameplay", "GaleFibulaShortcut",
                Patches.QuickGaleMode.Toggle,
                "Gale Fibula shortcut. Off: none, equip it from the menu. Toggle: press "
                + "Previous Sub-Weapon + Next Sub-Weapon together to equip/remove the "
                + "Fibula in place and leave it that way (the chord does not cycle "
                + "sub-weapons). Trigger: tap Left or Right three times in quick "
                + "succession to start a single dash, with the Fibula worn only long "
                + "enough for the dash to engage and then taken back off, exactly as "
                + "doing it by hand would.");
            Patches.QuickToggleGaleFibulaPatch.Mode = _cfgGaleFibulaMode.Value;

            // Master switches behind the title-screen "Pot Hints" / "Glossary Hints"
            // buttons. The YAML options unchecked_pot_indicators /
            // unchecked_glossary_indicators replace them on connect (HintIndicators).
            _cfgPotHints = Config.Bind("Gameplay", "PotHints", true,
                "Potsanity: mark pots whose location hasn't been checked yet (red tint + outline). "
                + "The seed's unchecked_pot_indicators option overrides this on connect; the "
                + "title-screen Pot Hints button can flip it again.");
            Managers.HintIndicators.PotHints = _cfgPotHints.Value;
            _cfgGlossaryHints = Config.Bind("Gameplay", "GlossaryHints", true,
                "Glossanity: show a small AP logo over enemies and in NPC doors whose glossary "
                + "entry hasn't been checked yet. The seed's unchecked_glossary_indicators option "
                + "overrides this on connect; the title-screen Glossary Hints button can flip it again.");
            Managers.HintIndicators.GlossaryHints = _cfgGlossaryHints.Value;

            Patches.PotMarkerPatch.TintEnabled = Config.Bind("Gameplay", "TintUncheckedPots", true,
                "Potsanity: tint pots red while their location hasn't been checked yet.").Value;
            Patches.PotMarkerPatch.OutlineEnabled = Config.Bind("Gameplay", "OutlineUncheckedPots", true,
                "Potsanity: draw a red outline on pots whose location hasn't been checked yet.").Value;
            Patches.GlossaryEnemyMarkerPatch.Enabled = Config.Bind("Gameplay", "MarkGlossaryEnemies", true,
                "Glossanity: show a small AP logo above enemies whose glossary drop hasn't been checked yet.").Value;
            Patches.NpcDoorGlossaryMarkerPatch.Enabled = Config.Bind("Gameplay", "MarkGlossaryNpcDoors", true,
                "Glossanity: show a small AP logo in NPC/shop doors whose glossary entry hasn't been checked yet.").Value;

            _cfgInfiniteStartingAmmo = Config.Bind("Gameplay", "InfiniteStartingAmmo", false,
                "If the starting weapon is a sub-weapon, firing it never uses up its ammo "
                + "(Pistol: never needs reloading). The ammo still has to be picked up once. "
                + "Other sub-weapons use ammo as normal.");
            Patches.InfiniteStartingAmmoPatch.Enabled = _cfgInfiniteStartingAmmo.Value;

            ArchipelagoClient = new ArchipelagoClient();
            ArchipelagoClient.ServerData.Uri = _cfgHost.Value;
            ArchipelagoClient.ServerData.SlotName = _cfgSlotName.Value;
            ArchipelagoClientProvider.Client = ArchipelagoClient;

            ArchipelagoConsole.Awake();
            ArchipelagoConsole.LogMessage($"{ModDisplayInfo} loaded");

            var wsType = System.Type.GetType("WebSocketSharp.WebSocket, websocket-sharp");
            Plugin.Log.LogInfo($"[AP] websocket-sharp loaded from: {wsType?.Assembly.Location ?? "NOT FOUND"}");

            ApSpriteLoader.Load(System.IO.Path.GetDirectoryName(Info.Location));

            _harmony = new Harmony(PluginGUID);
            _harmony.PatchAll();
            Log.LogInfo("Harmony patches applied");

            // Flag map is populated on demand — from AP slot_data on successful
            // Connect, or from seed.lm2r when the player clicks "Load seed.lm2r
            // (offline)". AP-only players never need to touch seed.lm2r at all.

            UnityEngine.SceneManagement.SceneManager.sceneLoaded += OnSceneLoaded;
        }

        private void OnDestroy()
        {
            UnityEngine.SceneManagement.SceneManager.sceneLoaded -= OnSceneLoaded;

            Log.LogInfo("Unpatching Harmony");
            _harmony?.UnpatchSelf();
        }

        private static bool IsTitleContext(L2System sys)
        {
            if (sys == null) return true;

            var core = sys.getL2SystemCore();
            if (core == null) return true;

            // L2System.getNowSceneName
            return core.SceaneNo == 44;
        }

        private bool UpdateGameplayActive(L2System sys)
        {
            bool nowActive = sys != null && sys.getPlayer() != null && !IsTitleContext(sys) && !_inEndingScene;

            if (nowActive && !gameplayActive)
            {
                gameplayActive = true;
                gameplayActivationTime = Time.realtimeSinceStartup;
                CheckManager.MarkGameplayReady();
                Log.LogInfo($"[AP] Gameplay activated (player present, not Title). Item grants begin in {GameplayStartupDelay}s.");
            }
            else if (!nowActive && gameplayActive)
            {
                gameplayActive = false;
                gameplayActivationTime = float.MaxValue;
                Log.LogInfo("[AP] Gameplay deactivated (Title/menu context).");
            }

            return gameplayActive;
        }

        private void Update()
        {
            // Drain whatever the networking threads handed back: a completed
            // login handshake, a finished location scout. Must run before the
            // L2System gate below, because the player connects from the title
            // screen, and everything these handlers touch (GameObjects,
            // prefabs, the shop/moji script databases) is main-thread-only.
            ArchipelagoClientProvider.Client?.PumpMainThreadWork();
            ArchipelagoClientProvider.Client?.UpdateAutoReconnect(allowed: !onTitle);

            // Re-scan only if cache is stale (scene transitions null it out).
            if (_cachedSys == null)
                _cachedSys = UnityEngine.Object.FindObjectOfType<L2System>();
            if (_cachedSys == null)
                return;

            // Create DevUI once we have L2System — independent of AP auth so it
            // works in offline (seed.lm2r) play and pure vanilla too.
            if (_devUI == null)
            {
                _devUI = gameObject.AddComponent<DevUI>();
                _devUI.Initialise(_cachedSys);
            }

            // A committed glossary-hunt credits sequence (phase 1/3 below) has
            // already blocked input and faded to black; it must finish even if the
            // socket drops, or the player is left on a black screen with no input.
            bool apActive = ArchipelagoClient.SeedLoaded;
            bool creditsCommitted = _creditsPhase == 1 || _creditsPhase == 3;
            if (!apActive && !creditsCommitted)
                return;

            // Mini-boss kills / fairy unlocks → tracker (datastorage + UAT).
            // Flag-polled, so it needs no gameplay-safe window.
            if (apActive && !onTitle)
                Managers.EventFlagTracker.Tick(_cachedSys);

            if (apActive && Patches.GuardianSpecificAnkhPatch.SlotRefresh)
            {
                Patches.GuardianSpecificAnkhPatch.SlotRefresh = false;

                var ankhScripts = UnityEngine.Object.FindObjectsOfType<AnchScript>();
                if (ankhScripts != null)
                {
                    foreach (var ankh in ankhScripts)
                    {
                        // Pass true to force a full state reset and inventory re-check
                        try { ankh.resetActionCharacter(true); }
                        catch { /* Ignore if a specific script fails to reset */ }
                    }
                }
                Log.LogInfo("[AP] Guardian Specific Ankhs setting received. Refreshed active Ankh scripts.");
            }

            // Must have system before we can compute gameplayActive safely
            var sys = _cachedSys;

            if (apActive)
                Managers.CostumeManager.TryApplyPending(sys);

            // Glossary-hunt credits, phase 1: the screen has been fading to black
            // since we consumed the credits request (below). Once the fade has
            // finished, set the escape state and warp — SCREEN KEPT BLACK — to the
            // ending trigger room (3,8) in FieldLast (field 28), which primes the
            // ending. Uses the same view-coordinate warp the mod's DevUI uses
            // (DoDebugWarp): setJumpPosition(viewX,viewY,posX,posY,z) then
            // changeFieldSceane(field,true,false). Handled here, before the
            // gameplay-active gate, so nothing stalls the sequence once committed.
            if (_creditsPhase == 1)
            {
                if (Time.realtimeSinceStartup >= _creditsFadeCompleteTime)
                {
                    _creditsPhase = 3; // → prime-in-FieldLast, then warp to fieldP02
                    Log.LogInfo($"[GlossaryGoal] Fade complete — setting escape state, warping (black) to FieldLast room ({Field28ViewX},{Field28ViewY}).");
                    try
                    {
                        sys.setFlagData(3, 95, 1); // "Escape" — 脱出状態 escape state 

                        var core = sys.getL2SystemCore();
                        core.setJumpPosition(Field28ViewX, Field28ViewY, Field28PlayerChipX, Field28PlayerChipY, 0f);
                        core.setFadeInFlag(false); // keep it black — this is only to prime the trigger

                        _framesInFieldLast = 0; // reset the arm-frame counter

                        core.changeFieldSceane(IntermediateFieldNumber, true, false);

                        // Advance when FieldLast's ScrollSystem comes up (see phase 3);
                        // this is only a safety cap in case that never happens.
                        _secondWarpTime = Time.realtimeSinceStartup + FieldLastLoadTimeout;
                    }
                    catch (System.Exception ex)
                    {
                        Log.LogError($"[GlossaryGoal] Failed warp to FieldLast room ({Field28ViewX},{Field28ViewY}): {ex}");
                        try { sys.getL2SystemCore().loadDemoSceane(GoalSceneFallback); } catch { }
                        _creditsPhase = 2;
                        gameplayActive = false;
                        gameplayActivationTime = float.MaxValue;
                    }
                }
                return;
            }

            // Phase 3: primed in FieldLast (still black) — now warp on to fieldP02
            // with the normal transition fade-in, where the ending should play.
            // Wait until FieldLast has actually finished loading (its ScrollSystem is
            // up) rather than a wall-clock delay, so it's robust to PC speed — the
            // same "loaded" signal L2DebugWarpMenu keys off. _secondWarpTime is only
            // a safety cap so we can't hang if the load never completes.
            if (_creditsPhase == 3)
            {
                bool loadTimedOut = Time.realtimeSinceStartup >= _secondWarpTime;
                if (!loadTimedOut)
                {
                    // Wait for FieldLast to finish loading (ScrollSystem up)...
                    if (sys.getL2SystemCore()?.ScrollSystem == null)
                        return;

                    // ...then let it run a fixed number of frames so its escape
                    // trigger actually arms before we warp away.
                    _framesInFieldLast++;
                    if (_framesInFieldLast < PrimeArmFrames)
                        return;
                }

                {
                    _creditsPhase = 2; // done
                    Log.LogInfo($"[GlossaryGoal] Warping to fieldP02 (field {FieldP02Number}) for the ending (after {_framesInFieldLast} frames in FieldLast).");
                    try
                    {
                        var core = sys.getL2SystemCore();
                        // Normal transition fade-in onto fieldP02, where the ending
                        // trigger fires. (FieldLast pops briefly during the fieldP02
                        // load — accepted; trying to hold black through it broke the
                        // ending trigger.)
                        core.setFadeInFlag(true);
                        core.setJumpPosition(FieldP02Number, "PlayerStart", true, false);

                        // Release the phase-1 input block.
                        sys.setKeyBlock(false);
                    }
                    catch (System.Exception ex)
                    {
                        Log.LogError($"[GlossaryGoal] Failed warp to fieldP02: {ex}");
                        try { sys.getL2SystemCore().loadDemoSceane(GoalSceneFallback); } catch { }
                    }
                    gameplayActive = false;
                    gameplayActivationTime = float.MaxValue;
                }
                return;
            }

            // Compute/transition gameplayActive based on actual run state
            if (!UpdateGameplayActive(sys))
                return;

            // Wait for the startup grace period to elapse before granting anything.
            if (Time.realtimeSinceStartup < gameplayActivationTime + GameplayStartupDelay)
                return;

            var pl = sys.getPlayer();
            if (pl == null)
                return;

            // Comprehensive guard: dialog, menus, pause, transitions, death, etc.
            bool safe = ItemGrantStateGuard.IsSafe(sys, pl);

            // AP traps: armed effects (Gale Fumbula dash, Stinky Shoes trip) are
            // maintained every frame; new traps only go off when safe.
            Managers.TrapManager.Tick(sys, pl, safe);

            if (!safe)
                return;

            // Glossary-hunt goal: once the target entry count is reached, roll the
            // credits from a safe (non-dialog/non-transition) point. The goal
            // packet was already sent in GlossaryGoalTracker; Ending1's own
            // OnSceneLoaded handler re-reports it idempotently.
            if (Managers.GlossaryGoalTracker.TryConsumeCreditsRequest())
            {
                Log.LogInfo("[GlossaryGoal] Target reached — fading out before the ending.");
                try
                {
                    var core = sys.getL2SystemCore();
                    // Phase 1: fade the game screen to opaque black and fade the
                    // music down, then block input. We DON'T load the demo yet —
                    // the phase-2 handler above loads it once the fade finishes.
                    // This mirrors the Title→Opening demo entry exactly and is
                    // what stops Ending1 from rendering as a black screen.
                    core.gameScreenFadeOut(FadeToCreditsFrames);
                    core.musicManager.masterMusicVolumeFade(0f, 100);
                    sys.setKeyBlock(true);
                    _creditsFadeCompleteTime = Time.realtimeSinceStartup + FadeToCreditsSeconds;
                    _creditsPhase = 1;
                }
                catch (System.Exception ex)
                {
                    Log.LogError($"[GlossaryGoal] Failed to start credits fade: {ex}");
                    // Fall back to an immediate load so the run still ends.
                    try { sys.getL2SystemCore().loadDemoSceane(GoalSceneName); } catch { }
                    gameplayActive = false;
                    gameplayActivationTime = float.MaxValue;
                }
                return;
            }

            // Force the post-kill memSave once the kill is confirmed and the player is
            // back, safe, AND alive. The HP check is what IsSafe misses: it blocks on
            // player STATE == DEAD, but a suppressed death can leave HP at 0 while the
            // state still reads non-DEAD — saving then would loop on Continue. While
            // HP<=0 we hold the request and let game-over fire (refight, not a loop;
            // NotifyGameOver clears it). Runs before DeathLinkHandler so the save
            // commits before any queued kill.
            if (Managers.BossKillTracker.IsMemSavePending)
            {
                if (sys.getPlayerHP() > 0)
                {
                    Managers.BossKillTracker.TryConsumeMemSaveRequest();
                    var savePos = pl.getPlayerPositon();
                    if (sys.memSave(savePos.x, savePos.y, -1))
                        Log.LogInfo("[BossKillTracker] Forced post-kill memSave committed.");
                    else
                        Log.LogWarning("[BossKillTracker] Forced post-kill memSave returned false.");
                }
                else
                {
                    Log.LogWarning("[BossKillTracker] Post-kill save deferred: player HP<=0 (death beat the save); falling back to pre-fight checkpoint.");
                }
            }

            // DeathLink — kill player if a death is queued.
            ArchipelagoClient.DeathLinkHandler?.Update();

            // After IsSafe check, before queue processing — restore takes priority:
            if (ShadowSaveManager.TryRestore())
                return; // let queue settle for one frame after re-injection

            // Persistent Inventory: re-grant own-world items the save state lost.
            // Runs ahead of the AP queue so the player's own finds are back
            // before any foreign item opens its dialog, and one item per frame
            // so a large replay doesn't stall the frame.
            if (Managers.PersistentInventoryManager.Update(sys, pl))
                return;

            // Shuffle Guardian Souls: hand over the own item at an Obliterated
            // check (nothing physically drops) and restore souls a rewind lost.
            if (Managers.GuardianSoulManager.Update(sys, pl))
                return;

            // One item at a time; dequeue only if successful. Peek/Dequeue are
            // individually locked, and only this thread ever dequeues, so an
            // item the socket enqueues in between just lands behind this one.
            if (!ArchipelagoClient.TryPeekItem(out var q))
                return;

            // Prime the dialog patch with AP display info BEFORE granting.
            // ItemDialogPatch.setItemDialogOption Prefix will read these and
            // substitute the item name / sender suffix in the acquisition dialog.
            Patches.ItemDialogPatch.PendingDisplayLabel = q.ItemName;
            Patches.ItemDialogPatch.PendingSenderName = q.SenderName;

            bool granted = ItemGrantManager.TryGrantItem(sys, pl, q.Index, q.ItemId);

            if (granted)
            {
                // Popup-only grants (coins, weights, ammo, pot filler) never open
                // the item dialog, so the prime we just set won't be consumed by
                // ItemDialogPatch.StartSwitch. Clear it now or it will overwrite
                // the next location-check's dialog label.
                if (ItemGrantManager.LastGrantUsedPopupOnly)
                {
                    Patches.ItemDialogPatch.PendingDisplayLabel = null;
                    Patches.ItemDialogPatch.PendingSenderName = null;
                    Patches.ItemDialogPatch.PendingRecipientName = null;
                    Patches.ItemDialogPatch.PendingRecipientColorHex = null;
                    Patches.ItemDialogPatch.PendingRecipientIconClass = null;
                }

                ArchipelagoClient.TryDequeueItem(out _);
                ArchipelagoClient.MarkItemProcessed(q.Index);

                // Idempotent by Index: a restored item is already in master and
                // no-ops, a live one is appended. No restore/live counter to drift.
                ShadowSaveManager.RecordGranted(q);
            }
            else
            {
                // Grant didn't happen this frame (guard blocked it, etc.).
                // Clear pending so a vanilla dialog can't accidentally pick them up.
                Patches.ItemDialogPatch.PendingDisplayLabel = null;
                Patches.ItemDialogPatch.PendingSenderName = null;
                Patches.ItemDialogPatch.PendingRecipientName = null;
                Patches.ItemDialogPatch.PendingRecipientColorHex = null;
                Patches.ItemDialogPatch.PendingRecipientIconClass = null;
            }
        }

        private static string WithHarvestStatus(string status)
        {
            string harvest = Managers.NpcDoorHarvester.StatusText;
            return harvest == null ? status : status + " - " + harvest;
        }

        private void OnGUI()
        {
            if (guiFont == null)
            {
                guiFont = Font.CreateDynamicFontFromOSFont("Consolas", 14);
            }

            if (guiStyle == null)
            {
                guiStyle = new GUIStyle(GUI.skin.label);
                guiStyle.normal.textColor = Color.white;
                guiStyle.font = guiFont;
                guiStyle.fontStyle = FontStyle.Bold;
            }

            if (!onTitle)
            {
                // During gameplay, only draw the console (toggle with F11)
                ArchipelagoConsole.OnGUI();
                return;
            }

            // Make cursor visible on the title screen so the user can click text fields
            Cursor.visible = true;
            Cursor.lockState = CursorLockMode.None;

            ArchipelagoConsole.OnGUI();

            // Scale the AP title UI (designed for 960x540) to current resolution.
            Matrix4x4 prevMatrix = GUI.matrix;
            float sx = Screen.width / 960f;
            float sy = Screen.height / 540f;
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(sx, sy, 1f));

            GUI.Label(new Rect(150, 510, 300, 20), ModDisplayInfo, guiStyle);

            // Client-side QoL toggles. Drawn outside the connection-state branches
            // below because they are pure gameplay tweaks — they apply whether the
            // run is AP-connected, offline or not started yet.
            DrawQolToggles();

            if (ArchipelagoClient.Authenticated)
            {
                GUI.Label(new Rect(150, 522, 640, 20), WithHarvestStatus("Status: Connected"), guiStyle); // APDisplayInfo + " Status: Connected"
                Rect disconnectRect = new Rect(16, 510, 125, 20);

                if (GUI.Button(disconnectRect, "Disconnect"))
                {
                    Log.LogInfo("[AP] Manual disconnect requested");
                    ArchipelagoClient.DisconnectAndRevert();
                }

                // ===== KnockbackLink toggle button (directly above Disconnect) =====
                var kbLink = Archipelago.ArchipelagoClient.KnockbackLink;
                if (kbLink != null)
                {
                    Rect kbLinkRect = new Rect(disconnectRect.x, disconnectRect.yMin - 20, 125, 20);

                    bool kbEnabled = kbLink.IsEnabled;

                    Color oldColor = GUI.color;
                    GUI.color = kbEnabled ? Color.red : Color.green;

                    if (GUI.Button(kbLinkRect, kbEnabled ? "KBLink ON" : "KBLink OFF"))
                        kbLink.ToggleEnabled();

                    GUI.color = oldColor;
                }

                // ===== DeathLink toggle button =====
                if (ArchipelagoClient.DeathLinkHandler != null)
                {
                    Rect deathLinkRect = new Rect(disconnectRect.x, disconnectRect.yMin - 40, 125, 20);

                    bool enabled = ArchipelagoClient.DeathLinkHandler.IsEnabled;

                    Color oldColor = GUI.color;
                    GUI.color = enabled ? Color.red : Color.green;

                    string label = enabled ? "DeathLink ON" : "DeathLink OFF";

                    if (GUI.Button(deathLinkRect, label))
                    {
                        ArchipelagoClient.DeathLinkHandler.ToggleDeathLink();
                    }

                    GUI.color = oldColor;
                }

                // Difficulty toggle button: Normal ↔ Hard.
                // Initial state from the seed's game_difficulty slot value.
                var diffHandler = Archipelago.ArchipelagoClient.GameDifficultyHandler;
                if (diffHandler != null)
                {
                    Rect hardModeRect = new Rect(disconnectRect.x, disconnectRect.yMin - 60, 125, 20);
                    var diffState = diffHandler.State;

                    Color oldColor = GUI.color;
                    GUI.color = diffState switch
                    {
                        Archipelago.GameDifficultyHandler.DifficultyState.Hard => Color.red,
                        _                                                      => Color.green,
                    };

                    if (GUI.Button(hardModeRect, $"Difficulty: {diffState}"))
                        diffHandler.ToggleHardMode();

                    GUI.color = oldColor;
                }
            }
            else if (ArchipelagoClient.OfflineMode)
            {
                GUI.Label(new Rect(150, 522, 640, 20), WithHarvestStatus("Status: Offline Mode (seed.lm2r)"), guiStyle);

                DrawOfflineToggles();

                Rect offlineRect = new Rect(960 - 16 - 160, 510, 160, 20);
                Color oldColor = GUI.color;
                GUI.color = Color.green;
                if (GUI.Button(offlineRect, "Loaded seed.lm2r (offline)"))
                {
                    Log.LogInfo("[AP] Offline mode toggle OFF requested");
                    ArchipelagoClient.DeactivateOffline();
                }
                GUI.color = oldColor;
            }
            else
            {
                GUI.Label(new Rect(16, 450, 150, 20), "Host:", guiStyle);
                GUI.Label(new Rect(16, 470, 150, 20), "Player Name:", guiStyle);
                GUI.Label(new Rect(16, 490, 150, 20), "Password:", guiStyle);

                ArchipelagoClient.ServerData.Uri =
                    GUI.TextField(new Rect(150, 450, 150, 20), ArchipelagoClient.ServerData.Uri);

                ArchipelagoClient.ServerData.SlotName =
                    GUI.TextField(new Rect(150, 470, 150, 20), ArchipelagoClient.ServerData.SlotName);

                ArchipelagoClient.ServerData.Password =
                    GUI.TextField(new Rect(150, 490, 150, 20), ArchipelagoClient.ServerData.Password);

                Rect connectRect = new Rect(16, 510, 125, 20);

                if (GUI.Button(connectRect, "Connect") &&
                    !string.IsNullOrEmpty(ArchipelagoClient.ServerData.SlotName))
                {
                    // Persist host + slot name so the next launch pre-fills them.
                    // (Password is deliberately not persisted.)
                    _cfgHost.Value = ArchipelagoClient.ServerData.Uri ?? "";
                    _cfgSlotName.Value = ArchipelagoClient.ServerData.SlotName ?? "";

                    Log.LogInfo("[AP] Manual connect requested");
                    ArchipelagoClient.Connect();
                }

                // Live connection-process indicator, right of the Connect button.
                // Shows each stage (Connecting / Loading data package /
                // Authenticating / Scouting) and the reason on failure.
                {
                    var phase = ArchipelagoClient.Phase;
                    string statusText = phase == ArchipelagoClient.ConnectionPhase.Idle
                        ? "Status: Disconnected"
                        : "Status: " + ArchipelagoClient.PhaseText();

                    Color oldStatusColor = GUI.color;
                    GUI.color = phase switch
                    {
                        ArchipelagoClient.ConnectionPhase.Failed    => Color.red,
                        ArchipelagoClient.ConnectionPhase.Connected => Color.green,
                        ArchipelagoClient.ConnectionPhase.Idle      => Color.white,
                        _                                           => Color.yellow,
                    };
                    GUI.Label(new Rect(150, 522, 640, 20), statusText, guiStyle);
                    GUI.color = oldStatusColor;
                }

                // Offline mode toggle — activates immediately from seed.lm2r so
                // the user gets fast failure feedback if the file is missing.
                Rect offlineRect = new Rect(960 - 16 - 160, 510, 160, 20);
                Color oldColor = GUI.color;
                GUI.color = Color.red;
                if (GUI.Button(offlineRect, "Load seed.lm2r (offline)"))
                {
                    Log.LogInfo("[AP] Offline mode requested");
                    ArchipelagoClient.ActivateOffline();
                }
                GUI.color = oldColor;
            }

            GUI.matrix = prevMatrix;
        }

        /// <summary>
        /// The QoL toggles (infinite starting ammo + two input shortcuts), in the left-hand button column above the
        /// Difficulty button.
        ///
        /// Flips are written straight back to the BepInEx config so they survive a
        /// relaunch, and to the patch's own switch so they take effect immediately —
        /// both patches re-read it per input, so there is nothing to restart. The
        /// title screen is also the only place this UI draws, so neither toggle can
        /// be flipped mid-dash or mid-costume-change.
        /// </summary>
        private static void DrawQolToggles()
        {
            Color oldColor = GUI.color;

            Rect ammoRect = new Rect(16, 390, 125, 20);
            bool ammoOn = Patches.InfiniteStartingAmmoPatch.Enabled;
            GUI.color = ammoOn ? Color.green : Color.red;
            if (GUI.Button(ammoRect, ammoOn ? "∞ Start Ammo: ON" : "∞ Start Ammo: OFF"))
            {
                ammoOn = !ammoOn;
                Patches.InfiniteStartingAmmoPatch.Enabled = ammoOn;
                if (_cfgInfiniteStartingAmmo != null) _cfgInfiniteStartingAmmo.Value = ammoOn;
                Log.LogInfo($"[QOL] Infinite Starting Ammo -> {ammoOn}");
            }

            Rect claydollRect = new Rect(16, 410, 125, 20);
            bool claydollOn = Patches.QuickToggleClaydollSuitPatch.Enabled;
            GUI.color = claydollOn ? Color.green : Color.red;
            if (GUI.Button(claydollRect, claydollOn ? "Quick Claydoll: ON" : "Quick Claydoll: OFF"))
            {
                claydollOn = !claydollOn;
                Patches.QuickToggleClaydollSuitPatch.Enabled = claydollOn;
                if (_cfgClaydollQuickToggle != null) _cfgClaydollQuickToggle.Value = claydollOn;
                Log.LogInfo($"[QOL] Quick Claydoll -> {claydollOn}");
            }

            // Three-state, so it cycles rather than flips: Off -> Toggle -> Trigger
            // -> Off. The two ON states drive different patches and different inputs,
            // so the label has to name which one is live, not just that one is.
            Rect galeRect = new Rect(16, 430, 125, 20);
            var galeMode = Patches.QuickToggleGaleFibulaPatch.Mode;
            GUI.color = galeMode == Patches.QuickGaleMode.Off ? Color.red : Color.green;
            string galeLabel = galeMode switch
            {
                Patches.QuickGaleMode.Toggle  => "Quick Gale: Toggle",
                Patches.QuickGaleMode.Trigger => "Quick Gale: Trigger",
                _                             => "Quick Gale: OFF",
            };
            if (GUI.Button(galeRect, galeLabel))
            {
                galeMode = galeMode switch
                {
                    Patches.QuickGaleMode.Off    => Patches.QuickGaleMode.Toggle,
                    Patches.QuickGaleMode.Toggle => Patches.QuickGaleMode.Trigger,
                    _                            => Patches.QuickGaleMode.Off,
                };
                Patches.QuickToggleGaleFibulaPatch.Mode = galeMode;
                if (_cfgGaleFibulaMode != null) _cfgGaleFibulaMode.Value = galeMode;
                Log.LogInfo($"[QOL] Quick Gale -> {galeMode}");
            }

            // Unchecked-location indicators (Turok 2 style "hints" buttons). On
            // connect the seed's YAML options set these (HintIndicators.ApplySlotData);
            // a flip here wins for the session and is remembered for offline play
            // and for seeds whose apworld predates the options.
            Rect potRect = new Rect(16, 350, 125, 20);
            bool potOn = Managers.HintIndicators.PotHints;
            GUI.color = potOn ? Color.green : Color.red;
            if (GUI.Button(potRect, potOn ? "Pot Hints: ON" : "Pot Hints: OFF"))
            {
                potOn = !potOn;
                Managers.HintIndicators.PotHints = potOn;
                if (_cfgPotHints != null) _cfgPotHints.Value = potOn;
                Log.LogInfo($"[QOL] Pot Hints -> {potOn}");
            }

            Rect glossRect = new Rect(16, 370, 125, 20);
            bool glossOn = Managers.HintIndicators.GlossaryHints;
            GUI.color = glossOn ? Color.green : Color.red;
            if (GUI.Button(glossRect, glossOn ? "Glossary Hints: ON" : "Glossary Hints: OFF"))
            {
                glossOn = !glossOn;
                Managers.HintIndicators.GlossaryHints = glossOn;
                if (_cfgGlossaryHints != null) _cfgGlossaryHints.Value = glossOn;
                Log.LogInfo($"[QOL] Glossary Hints -> {glossOn}");
            }

            GUI.color = oldColor;
        }

        /// <summary>
        /// Two offline-mode preference toggles rendered above the Load seed.lm2r
        /// button on the right side of the title screen. Visible both pre- and
        /// post-activation; post-activation flips sync live via
        /// <see cref="Patches.GuardianSpecificAnkhPatch.GuardianSpecificAnkhsEnabled"/>
        /// (which triggers its own scene refresh) and via <see cref="ArchipelagoClient.ApFillerActive"/>.
        /// </summary>
        private static void DrawOfflineToggles()
        {
            // Only visible once the player has clicked "Load seed.lm2r".
            if (!ArchipelagoClient.OfflineMode)
                return;

            Color oldColor = GUI.color;

            Rect apFillerRect = new Rect(960 - 16 - 160, 470, 160, 20);
            bool apFillerOn = ArchipelagoClient.OfflineApFillerEnabled;
            GUI.color = apFillerOn ? Color.green : Color.red;
            string apFillerLabel = apFillerOn ? "AP Filler: ON" : "AP Filler: OFF";
            if (GUI.Button(apFillerRect, apFillerLabel))
            {
                ArchipelagoClient.OfflineApFillerEnabled = !apFillerOn;
                Log.LogInfo($"[AP] OfflineApFillerEnabled -> {ArchipelagoClient.OfflineApFillerEnabled}");
            }

            // UAT hosts a listening socket for PopTracker's offline variant.
            // Opt-in, and not started at launch: PopTracker probes 65399 on its
            // own, so an always-on server means it connects the moment the pack
            // is opened whether or not the player wanted autotracking.
            Rect uatRect = new Rect(960 - 16 - 160, 490, 160, 20);
            bool uatOn = ArchipelagoClient.UatEnabled;
            GUI.color = uatOn ? Color.green : Color.red;
            string uatLabel = uatOn ? "UAT Tracker: ON" : "UAT Tracker: OFF";
            if (GUI.Button(uatRect, uatLabel))
            {
                if (uatOn)
                {
                    ArchipelagoClient.UatEnabled = false;
                    UAT.UATServer.Stop();
                    Log.LogInfo("[UAT] Disabled by player");
                }
                else
                {
                    // Publish immediately when offline mode is already live;
                    // otherwise ActivateOffline picks it up from UatEnabled.
                    ArchipelagoClient.UatEnabled =
                        !ArchipelagoClient.OfflineMode || ArchipelagoClient.PublishUat();
                    Log.LogInfo($"[UAT] Enabled by player -> {ArchipelagoClient.UatEnabled}");
                }
            }

            GUI.color = oldColor;
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            // NPC door harvest loads fields additively on the title and freezes them
            // at once; none of the per-scene gameplay bookkeeping below applies.
            if (mode == LoadSceneMode.Additive && Managers.NpcDoorHarvester.Busy)
                return;

            onTitle = scene.name.Equals("title");

            // A talk script cannot outlive its scene. If it hit [@exit] and the
            // player then died/warped/changed field before [@out], the flag would
            // otherwise block every AP grant until some later NPC talk ended.
            if (ItemGrantStateGuard.IsPostExitTalkActive)
            {
                ItemGrantStateGuard.IsPostExitTalkActive = false;
                Log.LogInfo("[GRANT] Cleared stale post-[@exit] talk state on scene load.");
            }

            // Keep tracing (useful forever, cheap)
            Log.LogInfo($"[Scene] Loaded '{scene.name}' (buildIndex={scene.buildIndex}) mode={mode}");

            // Difficulty diagnostic — confirms what mobs in this scene will
            // observe when they run resetParameter. If this disagrees with
            // the title-screen toggle, something is rewriting G_Difficulty
            // between the GameFlagResetsPatch / GameStat hooks and scene
            // activation. Cheap log; remove later if it ever gets noisy.
            try
            {
                var sysProbe = _cachedSys ?? UnityEngine.Object.FindObjectOfType<L2System>();
                if (sysProbe != null)
                {
                    int gl = sysProbe.getGameLevel();
                    Log.LogInfo($"[Difficulty] scene='{scene.name}' getGameLevel={gl}");
                }
            }
            catch (System.Exception ex)
            {
                Log.LogWarning($"[Difficulty] probe failed on scene '{scene.name}': {ex.Message}");
            }

            // Drives the guardian-kill state machine; safe to call always.
            Managers.BossKillTracker.NotifySceneLoaded(scene.name);

            // Mirror current flag[2,3] (natural dissonance count) to AP
            // datastorage so PopTracker picks up the value after save loads
            // and reconnects, where setFlagData isn't replayed by the engine.
            Managers.DissonanceTracker.NotifySceneLoaded();

            // Mini-boss kills and fairy unlocks restored from the save.
            Managers.EventFlagTracker.NotifySceneLoaded(scene.name);
            Managers.HarpShopPriceTracker.NotifySceneLoaded();

            // Journal counter recovery: papers held from a prior session are
            // restored without a setFlagData call, so recount them here.
            Managers.ResearchReportSync.NotifySceneLoaded();

            // DLC-boss goal recovery: if the boss was beaten in a prior session,
            // the flag is restored on load without a setFlagData call, so re-check
            // it here. No-op unless the seed's goal is the DLC boss.
            Managers.DlcBossGoalTracker.NotifySceneLoaded();

            // Glossary-hunt goal recovery: recount shuffled entries unlocked in a
            // prior session (flags restored on load without setFlagData). No-op
            // unless the seed's goal is glossary_hunt.
            Managers.GlossaryGoalTracker.NotifySceneLoaded();

            // DLC Ixtab rematch recovery: if Heimdall was killed in a prior
            // session the (25,0) ladder write is never replayed, so re-check it
            // here and stamp (25,2)=1 if it is still missing.
            Managers.IxtabRespawnSync.NotifySceneLoaded();

            // Nidhogg / Cetus: the kill leaves their room state at 1, and only
            // watchers on the screen past the exit write 2. A randomized exit
            // skips that screen, so commit it here or the boss respawns.
            Managers.MinibossStateCommitSync.NotifySceneLoaded();

            // NPC door shuffle: Voluspa's Kujata-ankh talk is unlocked by two
            // Annwfn room watchers; apply them from anywhere.
            Managers.VoluspaStorySync.NotifySceneLoaded();

            // NPC door shuffle: Alsedana's item talk is unlocked by a field01-only
            // watcher ((3,11)>=4 → (3,36)=2); apply it from anywhere.
            Managers.AlsedanaStorySync.NotifySceneLoaded();

            // Tracker auto-tab: tell PopTracker which field the player entered.
            Managers.CurrentFieldReporter.NotifySceneLoaded(scene.name);

            // Post-Ragnarok altar: vanilla only flips (7,93) from a watcher that
            // lives in Immortal Battlefield. Do it on any scene load once Heimdall
            // is down and Indra has called Jormungand's Ankh. This runs before the
            // scene's objects Start(), so the altar loads in the right version.
            Managers.RagnarokAltarSync.NotifySceneLoaded(scene.name);

            // Souls / Obliterated items live in the save state; after a load or
            // death rewind, re-check what the completed checks still owe us.
            Managers.GuardianSoulManager.RequestScan();

            if (ArchipelagoClient == null) return;

            // Clear DeathLink edge state on the freshly loaded field. DeathLinkHandler.Update()
            // is gated off during death/transitions, so it can't reliably reset its own flags
            // after a received-DeathLink kill; doing it here stops a stale suppression flag from
            // swallowing the player's next genuine death.
            ArchipelagoClient.DeathLinkHandler?.NotifySceneLoaded();

            bool isEnding1 = scene.name == GoalSceneName || scene.buildIndex == GoalSceneBuildIndex;
            bool isEnding2 = scene.name == GoalSceneFallback || scene.buildIndex == GoalSceneFallbackBuildIndex;

            // Track ending scenes so gameplay bookkeeping / grants stay quiet
            // there (the reparented player lingers but this is not a field).
            _inEndingScene = isEnding1 || isEnding2;

            // Goal scene handling runs even if the socket has dropped — we
            // need to record intent (GoalPending) and possibly kick a reconnect
            // so the deferred CLIENT_GOAL can land.
            // When the seed's goal is the DLC boss, reaching the normal credits
            // does NOT complete the AP goal — DlcBossGoalTracker owns it instead.
            if ((isEnding1 || isEnding2) && !Managers.DlcBossGoalTracker.IsDlcBossGoal)
            {
                Log.LogInfo($"[AP] {(isEnding1 ? "Credits" : "Post-credits")} scene reached ('{scene.name}'), reporting goal.");
                ArchipelagoClient.ReportGoalOnce();

                // If we still owe the server a goal packet and we're not
                // currently connected, kick a reconnect. HandleConnectResult
                // will retry ReportGoalOnce on success.
                if (ArchipelagoClient.GoalPending && !ArchipelagoClient.Authenticated && !ArchipelagoClient.OfflineMode)
                {
                    Log.LogInfo("[AP] Goal still pending and not authenticated — kicking reconnect.");
                    ArchipelagoClient.Connect();
                }

                // Stop processing items once the run is over.
                gameplayActive = false;
                gameplayActivationTime = float.MaxValue;
            }

            if (!ArchipelagoClient.SeedLoaded)
                return;

            // Standalone scene randomization (chests, entrances, NPCs, etc.)
            if (Managers.SceneRandomizer.Instance != null)
                Managers.SceneRandomizer.Instance.OnSceneLoaded(scene);
        }

        [HarmonyPatch(typeof(NewPlayer), "hitCallBack")]
        internal static class DeathLinkSendPatch
        {
            static void Postfix(NewPlayer __instance)
            {
                // We don't want to trigger the logic here anymore because hitCallBack 
                // fires too frequently. Instead, we let the DeathLinkHandler.Update() 
                // monitor the HP state naturally.

                // However, if you want to ensure it feels instant, we just notify the handler.
                // The handler's static 'wasDeadLastFrame' will prevent the 6x spam.
                var sys = UnityEngine.Object.FindObjectOfType<L2Base.L2System>();
                if (sys == null) return;

                bool isDead = sys.getPlayerHP() <= 0;
                ArchipelagoClient?.DeathLinkHandler?.SendDeathLink(isDead);
            }
        }
    }
}