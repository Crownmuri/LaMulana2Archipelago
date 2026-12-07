using System;
using System.Collections.Generic;
using HarmonyLib;
using L2Base;
using L2Base.Charcter;
using L2Hit;
using LaMulana2Archipelago.Archipelago;
using LaMulana2RandomizerShared;
using UnityEngine;

namespace LaMulana2Archipelago.Managers
{
    /// <summary>
    /// AP trap items (game ids 921-924, apworld ids.py). Each one re-uses a vanilla
    /// player reaction rather than inventing a new one:
    ///
    ///   921 Divine Retribution — the Eye of Divine Retribution zap. A hit with
    ///       ATK_THUNDER | TRAP_DAMAGE (the element PanishThunder.setTargetPoint uses)
    ///       goes straight into NewPlayer.hitCallBack, so the thunder damage anim, SE,
    ///       Mjolnir charge interaction and trap i-frames all behave as vanilla.
    ///       It cannot kill: the HP change it causes is capped at HP-1
    ///       (<see cref="Patches.TrapHpClampPatch"/>).
    ///   922 Gale Fumbula — once grounded, drops her into a top-speed fibula dash
    ///       in the facing direction (dash SE, no wind-up) and holds that direction
    ///       until the dash stops or bonks a wall, then restores dashOn.
    ///   923 Stinky Shoes — the Gale Fibula ice tumble. Once grounded, the floor
    ///       reads as ice (<see cref="Patches.TrapForceIceFloorPatch"/>), dashOn is
    ///       forced (Snow Shoes' grip off) and the facing direction is held
    ///       (<see cref="Patches.TrapForcedWalkKeysPatch"/>). NewPlayer's own ice-dash
    ///       branch then squeaks (slipRun, SE 227) and tumbles (slipDown) by itself.
    ///   924 Knockback Trap — a maximum-strength hit (damageVect clamped to its
    ///       ±4 / ±2 limits, like heavy hits such as Zhulong's) aimed at the player's
    ///       front, with its HP change zeroed by the same clamp patch.
    ///
    /// Remote traps arrive through ItemGrantManager. Own-world traps ride the
    /// per-location AP placeholder and are fired from CheckManager on the check.
    /// Rewind replays (ShadowSaveManager re-queues received items after a death) are
    /// deduped by queue index, and persistent-inventory/soul replays (negative
    /// indices) never fire traps.
    /// </summary>
    public static class TrapManager
    {
        public const int DivineRetributionId = 921;
        public const int GaleFumbulaId = 922;
        public const int StinkyShoesId = 923;
        public const int KnockbackId = 924;

        public static bool IsTrap(int gameId) => gameId >= DivineRetributionId && gameId <= KnockbackId;

        /// <summary>Share of max HP the zap takes (before the HP-1 cap).</summary>
        private const float DivineRetributionMaxHpShare = 0.20f;

        /// <summary>Time between two traps going off, so a burst doesn't chain-stun.</summary>
        private const float SecondsBetweenTraps = 1.5f;

        /// <summary>Frames the HP clamp stays armed after a hit is injected.</summary>
        private const int ClampWindowFrames = 10;

        /// <summary>Give up on an armed ice trip that never resolves (frames).</summary>
        private const int IceTimeoutFrames = 300;

        private enum HpClampMode { None, NonLethal, NoDamage }

        /// <summary>A queued trap; Sender is set for traps from other players.</summary>
        private struct PendingTrap
        {
            public int GameId;
            public bool Remote;
            public string Sender;
            public float LinkX, LinkY; // KnockbackLink only: received velocity change (link units)
        }

        /// <summary>Internal queue id for a received KnockbackLink shove (not an AP item).</summary>
        private const int LinkKnockbackId = -1;

        private static readonly Queue<PendingTrap> _pending = new Queue<PendingTrap>();
        private static readonly HashSet<int> _firedQueueIndices = new HashSet<int>();
        private static float _nextFireTime;

        // HP clamp (read by TrapHpClampPatch).
        private static HpClampMode _clampMode;
        private static int _clampUntilFrame = -1;

        // Gale Fumbula.
        private static bool _dashArmed;
        private static bool _dashStarted;
        private static bool _dashOriginal;

        // Stinky Shoes.
        private static bool _iceArmed;   // waiting to touch ground
        private static bool _iceWalking; // forced walk on ice before the trip
        private static bool _iceActive;  // trip in progress
        private static int _iceFrames;
        private static int _iceWalkDir;  // -1 left, +1 right
        private static bool _iceWalkInputOn; // false while unsafe (menus, events)

        private static readonly AccessTools.FieldRef<NewPlayer, NewPlayer.PLAYER_MST> Sta =
            AccessTools.FieldRefAccess<NewPlayer, NewPlayer.PLAYER_MST>("sta");
        private static readonly AccessTools.FieldRef<NewPlayer, bool> DashOn =
            AccessTools.FieldRefAccess<NewPlayer, bool>("dashOn");
        private static readonly AccessTools.FieldRef<NewPlayer, bool> FiburaEqpFlg =
            AccessTools.FieldRefAccess<NewPlayer, bool>("fiburaEqpFlg");
        private static readonly AccessTools.FieldRef<NewPlayer, byte> DashMode =
            AccessTools.FieldRefAccess<NewPlayer, byte>("dashMode");
        private static readonly AccessTools.FieldRef<NewPlayer, float> IcePow =
            AccessTools.FieldRefAccess<NewPlayer, float>("icepow");
        private static readonly AccessTools.FieldRef<NewPlayer, float> CurrentWalkSpd =
            AccessTools.FieldRefAccess<NewPlayer, float>("currentWalkSpd");
        private static readonly AccessTools.FieldRef<NewPlayer, Vector3> Rakka =
            AccessTools.FieldRefAccess<NewPlayer, Vector3>("rakka");
        private static readonly AccessTools.FieldRef<NewPlayer, Vector3> MoveNormal =
            AccessTools.FieldRefAccess<NewPlayer, Vector3>("move_normal");
        private static readonly AccessTools.FieldRef<NewPlayer, NewPlayer.LOOK_MODE> LookType =
            AccessTools.FieldRefAccess<NewPlayer, NewPlayer.LOOK_MODE>("look_type");
        private static readonly AccessTools.FieldRef<NewPlayer, PlayerAnimetion> Pani =
            AccessTools.FieldRefAccess<NewPlayer, PlayerAnimetion>("pani");
        private static readonly AccessTools.FieldRef<NewPlayer, L2SystemCore> SysMain =
            AccessTools.FieldRefAccess<NewPlayer, L2SystemCore>("sysMain");
        private static readonly AccessTools.FieldRef<NewPlayer, int> DropdownCounter =
            AccessTools.FieldRefAccess<NewPlayer, int>("dropdownCounter");
        private static readonly AccessTools.FieldRef<NewPlayer, int> MutekiTime =
            AccessTools.FieldRefAccess<NewPlayer, int>("mutekitime");
        private static readonly AccessTools.FieldRef<NewPlayer, int> TrapMutekiTime =
            AccessTools.FieldRefAccess<NewPlayer, int>("trapMutekiTime");
        private static readonly AccessTools.FieldRef<NewPlayer, int> HitDamage =
            AccessTools.FieldRefAccess<NewPlayer, int>("hitdamege");
        private static readonly System.Reflection.MethodInfo RecoverShield =
            AccessTools.Method(typeof(NewPlayer), "recoverShield");
        private static readonly AccessTools.FieldRef<NewPlayer, bool> SnowShoesOn =
            AccessTools.FieldRefAccess<NewPlayer, bool>("snowShoesOn");
        private static readonly AccessTools.FieldRef<NewPlayer, bool> DashSeStart =
            AccessTools.FieldRefAccess<NewPlayer, bool>("dashSeStart");
        private static readonly AccessTools.FieldRef<NewPlayer, bool> DogooOn =
            AccessTools.FieldRefAccess<NewPlayer, bool>("dogooOn");

        // footCon's type is the protected nested enum NewPlayer.FOOT_CONDITION.
        private static readonly System.Reflection.FieldInfo FootConField =
            AccessTools.Field(typeof(NewPlayer), "footCon");
        private static readonly object FootIce =
            Enum.ToObject(FootConField.FieldType, 1); // FOOT_CONDITION.ICE

        // ── Entry points ─────────────────────────────────────────────────

        /// <summary>
        /// Queue a trap received through the AP item queue. Indices &lt; 0 are
        /// replays (persistent inventory, soul restore) and are ignored, as is any
        /// index already fired (death-rewind re-delivery).
        /// </summary>
        /// <returns>True if the trap was queued (not a replay/duplicate).</returns>
        public static bool EnqueueFromQueue(int gameId, int queueIndex, string sender = null)
        {
            if (!IsTrap(gameId)) return false;
            if (queueIndex < 0)
            {
                Plugin.Log.LogInfo($"[TRAP] Skipping replayed trap {gameId} (index {queueIndex})");
                return false;
            }
            if (!_firedQueueIndices.Add(queueIndex))
            {
                Plugin.Log.LogInfo($"[TRAP] Trap {gameId} at index {queueIndex} already fired; not re-firing");
                return false;
            }
            Enqueue(new PendingTrap { GameId = gameId, Remote = true, Sender = sender });
            return true;
        }

        /// <summary>Queue an own-world trap found at a location check.</summary>
        public static void EnqueueOwn(int gameId)
        {
            if (IsTrap(gameId)) Enqueue(new PendingTrap { GameId = gameId });
        }

        private static void Enqueue(PendingTrap trap)
        {
            _pending.Enqueue(trap);
            Plugin.Log.LogInfo($"[TRAP] Queued {Name(trap.GameId)}"
                + (trap.Remote ? $" from {trap.Sender ?? "?"}" : "") + $" ({_pending.Count} pending)");
        }

        /// <summary>
        /// True when this location holds one of OUR traps (scout cache; offline
        /// seeds synthesise it from own_placeholder_items). Used to dress the
        /// placeholder up as a vanilla FakeItem (freestanding) or a random item
        /// sprite (chest/pot drops).
        /// </summary>
        public static bool IsOwnTrapAt(LocationID location)
        {
            if (location == LocationID.None) return false;
            try
            {
                var scouted = ArchipelagoClientProvider.Client?.GetItemAtLocation(430000L + (int)location);
                return scouted != null && scouted.IsOwnItem && IsTrap((int)(scouted.ItemId - 420000L));
            }
            catch { return false; }
        }

        /// <summary>Game id of OUR trap at this location, or 0.</summary>
        public static int OwnTrapIdAt(LocationID location)
        {
            if (location == LocationID.None) return 0;
            try
            {
                var scouted = ArchipelagoClientProvider.Client?.GetItemAtLocation(430000L + (int)location);
                if (scouted == null || !scouted.IsOwnItem) return 0;
                int gid = (int)(scouted.ItemId - 420000L);
                return IsTrap(gid) ? gid : 0;
            }
            catch { return 0; }
        }

        /// <summary>
        /// The real item each trap impersonates in shops and item dialogs
        /// (ItemDB box names): Gale Fumbula → Gale Fibula, Stinky Shoes → Snow Shoes,
        /// Knockback Trap → Alert, Divine Retribution → Snapshot.
        /// </summary>
        public static string DisguiseItemName(int gameId)
        {
            switch (gameId)
            {
                case GaleFumbulaId: return "G Band";
                case StinkyShoesId: return "Snow Shoes";
                case KnockbackId: return "Alarm";
                case DivineRetributionId: return "Snapshots";
                default: return null;
            }
        }

        /// <summary>Shop-slot icon of the impersonated item, or null.</summary>
        public static Sprite DisguiseShopIcon(int gameId)
        {
            string name = DisguiseItemName(gameId);
            if (name == null) return null;
            try
            {
                var data = L2SystemCore.getItemData(name);
                return data != null ? L2SystemCore.getShopIconSprite(data) : null;
            }
            catch { return null; }
        }

        /// <summary>
        /// Item-dialog icon of the impersonated item, or null. Same source the
        /// vanilla ItemDialog uses (Textures/icons_itemmenu by name), falling back to
        /// the menu / software icon of its ItemData.
        /// </summary>
        public static Sprite DisguiseDialogIcon(int gameId)
        {
            string name = DisguiseItemName(gameId);
            if (name == null) return null;
            try
            {
                var sprite = L2Math.Load("Textures/icons_itemmenu", name);
                if (sprite != null) return sprite;
                var data = L2SystemCore.getItemData(name);
                if (data == null) return null;
                return L2SystemCore.getMenuIconSprite(data) ?? L2SystemCore.getSoftIconSprite(data);
            }
            catch { return null; }
        }

        /// <summary>
        /// (1,12) "012-ほら貝不正解" — the conch's wrong-answer horn, the same flag
        /// LM2RandomiserMod.FakeItem sets on pickup. A global watcher plays it (after
        /// any open item dialog closes).
        /// </summary>
        public static void PlayEvilHorn(L2System sys)
        {
            // The flag is only answered by a per-room "CallShellhorn/WrongCall"
            // AnimatorController, so many rooms stay silent. Play the clip from its
            // "XSE Shellhorn X" EnvSEPlayer directly instead, cached once seen.
            TryCacheHorn();
            if (_hornSource != null && _hornSource.clip != null)
            {
                _hornSource.PlayOneShot(_hornSource.clip, _hornVolume);
                _hornFrame = Time.frameCount;
                return;
            }
            try { sys?.setFlagData(1, 12, 1); }
            catch (Exception ex) { Plugin.Log.LogWarning("[TRAP] evil horn flag failed: " + ex.Message); }
        }

        private const string HornObjectName = "XSE Shellhorn X";
        private static AudioSource _hornSource;
        private static float _hornVolume = 1f;
        private static int _hornFrame = -1;
        private static float _nextHornScan;

        /// <summary>
        /// True for the FakeItem's own (1,12)=1 write in the frame we already played
        /// the horn ourselves, so a room that has a WrongCall doesn't play it twice.
        /// </summary>
        internal static bool SuppressHornFlag(int sheet, int flag, short data)
            => sheet == 1 && flag == 12 && data == 1 && Time.frameCount - _hornFrame <= 1;

        /// <summary>
        /// Finds a loaded Shellhorn "wrong" SE player and copies its clip and mixer
        /// group onto a persistent AudioSource. The serialized reference on a
        /// DontDestroyOnLoad component keeps the clip loaded across scenes.
        /// </summary>
        /// <summary>
        /// Startup harvest hook (PrefabHarvester loads field04 etc. on the title
        /// screen): grab the horn before gameplay, so traps received or found before
        /// the player ever enters a room with a WrongCall still have their sound.
        /// No-op once cached.
        /// </summary>
        internal static void HarvestHorn()
        {
            if (_hornSource != null) return;
            _nextHornScan = 0f;
            TryCacheHorn();
        }

        private static void TryCacheHorn()
        {
            if (_hornSource != null || Time.realtimeSinceStartup < _nextHornScan) return;
            _nextHornScan = Time.realtimeSinceStartup + 2f;
            try
            {
                foreach (var p in Resources.FindObjectsOfTypeAll<EnvSEPlayer>())
                {
                    if (p == null || p.name != HornObjectName || p.BGM == null) continue;
                    var go = new GameObject("AP_TrapHorn");
                    UnityEngine.Object.DontDestroyOnLoad(go);
                    var src = go.AddComponent<AudioSource>();
                    src.playOnAwake = false;
                    src.clip = p.BGM;
                    var orig = p.GetComponent<AudioSource>();
                    if (orig != null)
                    {
                        src.outputAudioMixerGroup = orig.outputAudioMixerGroup;
                        if (orig.volume > 0f) _hornVolume = orig.volume;
                    }
                    _hornSource = src;
                    Plugin.Log.LogInfo($"[TRAP] Cached evil horn clip '{p.BGM.name}'");
                    return;
                }
            }
            catch (Exception ex) { Plugin.Log.LogWarning("[TRAP] horn cache failed: " + ex.Message); }
        }

        // ── Own-trap drop visuals ────────────────────────────────────────

        /// <summary>
        /// A vanilla FakeItem is a bare sprite; item drops carry glow particles and
        /// lights. Switch those off on an own-trap drop so it reads like a FakeItem.
        /// </summary>
        internal static void StripGlow(Component item)
        {
            if (item == null) return;
            bool first = _strippedItems.Add(item.GetInstanceID());
            int ps = 0, lights = 0, renderers = 0;

            foreach (var p in item.GetComponentsInChildren<ParticleSystem>(true))
            {
                if (p.isPlaying || p.particleCount > 0)
                    p.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                var r = p.GetComponent<Renderer>();
                if (r != null && r.enabled) { r.enabled = false; ps++; }
            }
            foreach (var l in item.GetComponentsInChildren<Light>(true))
                if (l.enabled) { l.enabled = false; lights++; }

            // The remaining glow is the item's SpriteStudio aura (SSContainers, which
            // showItemSymbol un-hides) or another renderer. Keep only the root sprite.
            try
            {
                var containers = Traverse.Create(item).Field("SSContainers").GetValue() as System.Array;
                if (containers != null)
                    foreach (var c in containers)
                        if (c != null) Traverse.Create(c).Method("setForceHide", true).GetValue();
            }
            catch { }
            // Same lookup TreasureBoxSpritePatch uses for the sprite it swaps.
            var root = item.GetComponent<SpriteRenderer>()
                       ?? item.GetComponentInChildren<SpriteRenderer>(true);
            foreach (var r in item.GetComponentsInChildren<Renderer>(true))
                if (r != root && r.enabled) { r.enabled = false; renderers++; }

            // The drop prefab's own sprite renderer carries the game's item-glow
            // material; a vanilla FakeItem is a fresh SpriteRenderer on Unity's
            // default sprite material. Give the trap that plain material.
            string oldMat = null;
            if (root != null && PlainSpriteMaterial != null && root.sharedMaterial != PlainSpriteMaterial)
            {
                oldMat = root.sharedMaterial != null
                    ? root.sharedMaterial.name + " / " + (root.sharedMaterial.shader != null ? root.sharedMaterial.shader.name : "?")
                    : "null";
                root.sharedMaterial = PlainSpriteMaterial;
            }

            // Diagnostics: first strip logs what it found; later strips only log when
            // something had been switched back on (i.e. the glow was re-enabled).
            // The chest/pot item prefab ("ItemSym MapN", sharedassets7) has an
            // Animator on the root that pulses the sprite — the faint glow. It runs
            // after scripts' Update, so it has to be switched off rather than
            // overwritten. A vanilla FakeItem has no Animator: a static sprite.
            string animInfo = null;
            var anim = item.GetComponent<Animator>();
            if (anim != null && anim.enabled)
            {
                animInfo = anim.runtimeAnimatorController != null ? anim.runtimeAnimatorController.name : "?";
                anim.enabled = false;
                // The Animator also faded the drop in from alpha 0. Take that over
                // (see the fade step below) so the spawn still fades in.
                var sprite = item.GetComponent<SpriteRenderer>()
                             ?? item.GetComponentInChildren<SpriteRenderer>(true);
                if (sprite != null) sprite.color = new Color(1f, 1f, 1f, 0f);
                _fadingItems.Add(item.GetInstanceID());
            }

            // Match the rest of a fresh FakeItem sprite too: white tint (keep alpha,
            // AbstractItemBase fades it in), and the GameObject layer + sorting a new
            // object gets, in case the drop's layer is drawn by a glow/bloom camera.
            string look = null;
            if (root != null)
            {
                Color c = root.color;
                if (first)
                    look = $"color={c} layer={LayerMask.LayerToName(root.gameObject.layer)}({root.gameObject.layer}) "
                         + $"sorting={root.sortingLayerName}/{root.sortingOrder} "
                         + $"mat='{(root.sharedMaterial != null ? root.sharedMaterial.name : "null")}' "
                         + $"plain='{(PlainSpriteMaterial != null ? PlainSpriteMaterial.name : "null")}'";
                if (c.r != 1f || c.g != 1f || c.b != 1f)
                    root.color = new Color(1f, 1f, 1f, c.a);
                if (root.gameObject.layer != 0)
                    root.gameObject.layer = 0;
            }

            // Fade-in, at AbstractItemBase's own enterColor rate (+0.02 alpha a frame).
            // StripGlow runs every frame for these drops (TrapDropKeepStrippedPatch).
            if (root != null && _fadingItems.Contains(item.GetInstanceID()))
            {
                Color fc = root.color;
                fc.a = Mathf.Min(1f, fc.a + FadeInStep);
                root.color = fc;
                if (fc.a >= 1f) _fadingItems.Remove(item.GetInstanceID());
            }

            if (first || ps + lights + renderers > 0 || oldMat != null || animInfo != null)
                Plugin.Log.LogInfo($"[TRAP] Glow strip on '{item.name}'{(first ? "" : " (re-enabled!)")}: "
                    + $"sprite='{(root != null && root.sprite != null ? root.sprite.name : "?")}' "
                    + $"particles={ps} lights={lights} renderers={renderers}"
                    + (oldMat != null ? $" material '{oldMat}' -> default" : "")
                    + (animInfo != null ? $" animator '{animInfo}' off" : "")
                    + (look != null ? " | before: " + look : ""));
        }

        private static readonly HashSet<int> _strippedItems = new HashSet<int>();
        private static readonly HashSet<int> _fadingItems = new HashSet<int>();

        /// <summary>Alpha per frame, as AbstractItemBase's enterColor fade.</summary>
        private const float FadeInStep = 0.02f;

        private static Material _plainSpriteMaterial;

        /// <summary>
        /// The material a freshly added SpriteRenderer gets (what the vanilla
        /// FakeItem renders with), taken from a throwaway renderer so it is exactly
        /// Unity's built-in default rather than a guessed shader.
        /// </summary>
        private static Material PlainSpriteMaterial
        {
            get
            {
                if (_plainSpriteMaterial != null) return _plainSpriteMaterial;
                try
                {
                    var probe = new GameObject("AP_SpriteMatProbe");
                    _plainSpriteMaterial = probe.AddComponent<SpriteRenderer>().sharedMaterial;
                    UnityEngine.Object.Destroy(probe);
                }
                catch { }
                return _plainSpriteMaterial;
            }
        }

        /// <summary>True for an item StripGlow has handled (re-stripped every frame).</summary>
        internal static bool IsStripped(Component item) => item != null && _strippedItems.Contains(item.GetInstanceID());

        // ── Remote-trap notice (bottom-right popup) ──────────────────────

        private static string _pendingNotice;

        /// <summary>
        /// Shows "&lt;trap&gt; from &lt;sender&gt;" in the bottom-right PopUpDialog with the
        /// environment-alert icon (type 2). The text is swapped in by
        /// <see cref="Patches.TrapNoticePopUpPatch"/>.
        /// </summary>
        public static void ShowRemoteNotice(L2System sys, int gameId, string sender)
        {
            if (sys == null) return;
            try
            {
                ShowNotice(sys, string.IsNullOrEmpty(sender)
                    ? Name(gameId) + "!"
                    : Name(gameId) + " from " + sender);
            }
            catch (Exception ex)
            {
                _pendingNotice = null;
                Plugin.Log.LogWarning("[TRAP] remote notice failed: " + ex.Message);
            }
        }

        /// <summary>Bottom-right PopUpDialog line with the environment-alert icon.</summary>
        public static void ShowNotice(L2System sys, string text)
        {
            if (sys == null || string.IsNullOrEmpty(text)) return;
            try
            {
                _pendingNotice = text;
                // Alerts are rate-limited per PopUpDialog; ours must always show.
                var pop = sys.getMenuObjectNF(3);
                if (pop != null) Traverse.Create(pop).Field("AreatIntervalTimeCount").SetValue(0);
                sys.setFloatingDialog(2, 0);
            }
            catch (Exception ex)
            {
                _pendingNotice = null;
                Plugin.Log.LogWarning("[TRAP] remote notice failed: " + ex.Message);
            }
        }

        internal static string TakePendingNotice()
        {
            var n = _pendingNotice;
            _pendingNotice = null;
            return n;
        }

        public static string Name(int gameId)
        {
            switch (gameId)
            {
                case DivineRetributionId: return "Divine Retribution";
                case GaleFumbulaId: return "Gale Fumbula";
                case StinkyShoesId: return "Stinky Shoes";
                case KnockbackId: return "Knockback Trap";
                case LinkKnockbackId: return "KnockbackLink";
                default: return "Trap " + gameId;
            }
        }

        /// <summary>Drop everything pending/armed (title, disconnect, new seed).</summary>
        public static void Reset(NewPlayer pl = null)
        {
            _pending.Clear();
            _firedQueueIndices.Clear();
            if (_dashArmed)
            {
                if (pl == null)
                {
                    try { pl = UnityEngine.Object.FindObjectOfType<L2System>()?.getPlayer(); } catch { }
                }
                if (pl != null) EndDash(pl);
            }
            _dashArmed = _dashStarted = false;
            if (_iceWalking)
            {
                if (pl == null)
                {
                    try { pl = UnityEngine.Object.FindObjectOfType<L2System>()?.getPlayer(); } catch { }
                }
                if (pl != null) EndIceDash(pl);
            }
            _iceArmed = _iceActive = _iceWalking = false;
            _clampMode = HpClampMode.None;
        }

        // ── Per-frame driver (Plugin.Update) ─────────────────────────────

        /// <summary>
        /// Called every gameplay frame. Armed effects (dash, ice) are maintained
        /// even when unsafe; new traps only go off when <paramref name="safe"/>.
        /// </summary>
        public static void Tick(L2System sys, NewPlayer pl, bool safe)
        {
            if (sys == null || pl == null) return;
            _lastPlayer = pl;
            try
            {
                TryCacheHorn();
                TickKnockbackLink(sys, pl);
                TickDash(sys, pl, safe);
                TickIce(sys, pl, safe);

                if (!safe || _pending.Count == 0) return;
                if (Time.realtimeSinceStartup < _nextFireTime) return;
                if (_dashArmed || _iceArmed || _iceWalking || _iceActive) return; // one at a time

                PendingTrap next = _pending.Peek();
                if (next.GameId == LinkKnockbackId ? FireLinkKnockback(sys, pl, next.LinkX, next.LinkY) : TryFire(sys, pl, next.GameId))
                {
                    _pending.Dequeue();
                    _nextFireTime = Time.realtimeSinceStartup + SecondsBetweenTraps;
                    Plugin.Log.LogInfo($"[TRAP] Fired {Name(next.GameId)}");

                    // Traps from other players announce themselves as they go off, so
                    // a burst on connect stays spaced out (SecondsBetweenTraps) instead
                    // of stacking horns at the 0.2 s grant rate. Own traps already
                    // played the horn at pickup (CheckManager.TryDeliverOwnTrap).
                    if (next.GameId == LinkKnockbackId)
                        ShowNotice(sys, "Knocked back by " + (string.IsNullOrEmpty(next.Sender) ? "someone" : next.Sender));
                    else if (next.Remote)
                    {
                        PlayEvilHorn(sys);
                        ShowRemoteNotice(sys, next.GameId, next.Sender);
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError("[TRAP] Tick failed: " + ex);
                // Don't let a broken trap jam the queue forever.
                if (_pending.Count > 0) _pending.Dequeue();
                if (_iceWalking) { try { EndIceDash(pl); } catch { } }
                _iceArmed = _iceActive = _iceWalking = false;
            }
        }

        private static bool TryFire(L2System sys, NewPlayer pl, int gameId)
        {
            switch (gameId)
            {
                case DivineRetributionId: return FireDivineRetribution(sys, pl);
                case KnockbackId: return FireKnockback(sys, pl);
                case GaleFumbulaId: ArmDash(pl); return true;
                case StinkyShoesId: _iceArmed = true; _iceFrames = 0; return true;
                default: return true;
            }
        }

        /// <summary>States where an injected hit is either ignored or unsafe.</summary>
        private static bool CanTakeHit(NewPlayer pl)
        {
            switch (Sta(pl))
            {
                case NewPlayer.PLAYER_MST.DEAD:
                case NewPlayer.PLAYER_MST.DMG:
                case NewPlayer.PLAYER_MST.GATE:
                case NewPlayer.PLAYER_MST.SCROLL:
                case NewPlayer.PLAYER_MST.GETITEM:
                case NewPlayer.PLAYER_MST.GETITEM_J:
                case NewPlayer.PLAYER_MST.GRAILWARP:
                case NewPlayer.PLAYER_MST.HANGMAN:
                case NewPlayer.PLAYER_MST.ANIME_MODE:
                case NewPlayer.PLAYER_MST.UNITY_MODE:
                case NewPlayer.PLAYER_MST.EVENTWAIT:
                    return false;
            }
            return MutekiTime(pl) == 0;
        }

        // ── 921 Divine Retribution ───────────────────────────────────────

        private static bool FireDivineRetribution(L2System sys, NewPlayer pl)
        {
            if (!CanTakeHit(pl) || TrapMutekiTime(pl) > 0) return false;

            // getPlayerMaxHP() is the raw Status.max_hp (x100: 6400 = 64 HP), while
            // hit damage / setPLayerHP work in displayed HP — same scaling PanishEye
            // does with its 0.25-style ratio (maxHP * damage * 0.01).
            int dmg = Mathf.Max(1, Mathf.RoundToInt(sys.getPlayerMaxHP() * 0.01f * DivineRetributionMaxHpShare));
            // Bolt comes from above (the eye fires from its own position toward the
            // player, PanishEye aims 10 units above the player's feet).
            // Slightly in front of her rather than dead overhead: dmgKaku comes out
            // ~67° (facing right) / ~113° (facing left) — still the "hit from above"
            // thunder anime (45..135 → damageUt), but off 90° so the damage update
            // applies its base push of 0.6 x walk speed backwards. vec stays zero, so
            // no damageVect boost: a small knockback, not the Knockback Trap's.
            float dir = LookType(pl) == NewPlayer.LOOK_MODE.LEFT ? -1f : 1f;
            Vector3 p = pl.getPlayerPositon();
            var hitPoint = new Vector2(p.x + 10f * dir, p.y + 40f);
            uint element = HITELEMENT.ENEMY | HITELEMENT.ATK_THUNDER | HITELEMENT.TRAP_DAMAGE;

            _trapHitCause = Name(DivineRetributionId);
            _trapHitUntilFrame = Time.frameCount + 10;
            if (!InjectHit(sys, pl, dmg, element, hitPoint, Vector3.zero, HpClampMode.NonLethal))
                return false;

            // PanishEye's thunder SE (non-beam mode).
            try { SysMain(pl).seManager.playSE(pl.gameObject, 49, 1f, 1f); } catch { }
            return true;
        }

        // ── KnockbackLink ────────────────────────────────────────────────

        private static NewPlayer.PLAYER_MST _prevSta;
        private static int _linkHitUntilFrame = -1;   // our injected link shove → don't echo
        private static int _trapHitUntilFrame = -1;   // our own trap hit → name it in "cause"
        private static string _trapHitCause;

        /// <summary>Link units for a regular hit: ~40 horizontal (PixelDraw/Silksong scale).</summary>
        private const float LinkRegularHitX = 40f;
        /// <summary>Link units for a regular hit's hop: a small upward part.</summary>
        private const float LinkRegularHitY = 10f;

        private static void TickKnockbackLink(L2System sys, NewPlayer pl)
        {
            var link = ArchipelagoClient.KnockbackLink;
            NewPlayer.PLAYER_MST st = Sta(pl);

            // SEND: entering DMG is every hit knockback the engine does: enemy hits,
            // spikes, projectiles, our trap hits, and a full-speed fibula wall bonk
            // (which sets DMG directly). Ladder/stairs hits don't push and don't enter DMG.
            if (link != null && link.IsEnabled && st == NewPlayer.PLAYER_MST.DMG && _prevSta != NewPlayer.PLAYER_MST.DMG
                && Time.frameCount > _linkHitUntilFrame)
            {
                // rakka is in px/frame. Normalise to a regular hit (0.6 x base walk
                // speed sideways, JUMP_POW/2 up) and scale that to the link's ~40.
                Vector3 r = Rakka(pl);
                float x = r.x / (0.6f * pl.WALKSPEEDBASE) * LinkRegularHitX;
                float y = r.y / (pl.JUMP_POW * 0.5f) * LinkRegularHitY;

                string what;
                if (Time.frameCount <= _trapHitUntilFrame && _trapHitCause != null) what = "got hit by " + _trapHitCause;
                else if (DashMode(pl) != 0) what = "bonked into a wall";
                else what = "took a hit";
                link.ReportKnockback(x, y, what);
            }
            _prevSta = st;

            // A received shove: once the injected hit has put her in DMG, replace the
            // engine's fixed regular-hit push with the received velocity.
            if (_linkVelPending)
            {
                if (st == NewPlayer.PLAYER_MST.DMG)
                {
                    Vector3 r = Rakka(pl);
                    r.x = _linkVel.x;
                    r.y = _linkVel.y;
                    Rakka(pl) = r;
                    _linkVelPending = false;
                }
                else if (Time.frameCount > _linkHitUntilFrame) _linkVelPending = false;
            }

            // RECEIVE: one pending shove at a time; the rest of a burst is dropped.
            if (KnockbackLinkHandler.TryDequeue(out var inc))
            {
                foreach (var p in _pending)
                    if (p.GameId == LinkKnockbackId) return;
                // Ignore near-nothing (well under a tenth of a regular hit).
                if (Mathf.Abs(inc.X) < LinkMinComponent && Mathf.Abs(inc.Y) < LinkMinComponent) return;
                _pending.Enqueue(new PendingTrap { GameId = LinkKnockbackId, Remote = true, Sender = inc.Source, LinkX = inc.X, LinkY = inc.Y });
            }
        }

        private static bool _linkVelPending;
        private static Vector2 _linkVel;

        /// <summary>Received components below this (link units) are ignored.</summary>
        private const float LinkMinComponent = 2f;
        /// <summary>Clamp on received x: 3x a regular hit's push.</summary>
        private const float LinkMaxX = 120f;
        /// <summary>Clamp on received y: 20 = one full jump of lift (26 would be about double-jump height).</summary>
        private const float LinkMaxY = 20f;

        /// <summary>
        /// A received KnockbackLink, scaled: link units back to px/frame with the
        /// same mapping the send side uses (40 ↔ a regular hit's 0.6 x base walk
        /// speed sideways, 10 ↔ its JUMP_POW/2 hop), clamped so a Noita bomb can't
        /// fling her across the map. A dmg-1 no-damage hit provides the DMG state,
        /// anime and i-frames; the velocity is then swapped in once she is in DMG
        /// (TickKnockbackLink). The hit comes from the side opposite +x.
        /// </summary>
        private static bool FireLinkKnockback(L2System sys, NewPlayer pl, float linkX, float linkY)
        {
            if (!CanTakeHit(pl)) return false;

            float x = Mathf.Clamp(linkX, -LinkMaxX, LinkMaxX);
            float y = Mathf.Clamp(linkY, -LinkMaxY, LinkMaxY);
            var vel = new Vector2(
                x / LinkRegularHitX * 0.6f * pl.WALKSPEEDBASE,
                y / LinkRegularHitY * pl.JUMP_POW * 0.5f);

            float push = Mathf.Abs(x) >= LinkMinComponent ? Mathf.Sign(x)
                : (LookType(pl) == NewPlayer.LOOK_MODE.LEFT ? 1f : -1f);
            Vector3 p = pl.getPlayerPositon();
            var hitPoint = new Vector2(p.x - 12f * push, p.y + 16f);

            _linkHitUntilFrame = Time.frameCount + 10; // the DMG this causes must not be re-sent
            bool ok = InjectHit(sys, pl, 1, HITELEMENT.ENEMY | HITELEMENT.ATK_NORMAL, hitPoint, Vector3.zero, HpClampMode.NoDamage);
            if (!ok) { _linkHitUntilFrame = -1; return false; }

            _linkVel = vel;
            _linkVelPending = true;
            Plugin.Log.LogInfo($"[KBLINK] Applying x={x:0.##} y={y:0.##} → velocity ({vel.x:0.##}, {vel.y:0.##}) px/frame");
            return true;
        }

        // ── 924 Knockback ────────────────────────────────────────────────

        private static bool FireKnockback(L2System sys, NewPlayer pl)
        {
            if (!CanTakeHit(pl)) return false;

            // Hit from the front so she's thrown backwards. hitCallBack builds
            // damageVect from vec * 0.04 * dmg (x, clamp ±4) and vec * 0.02 * dmg
            // (y, clamp ±2); dmg 100 with a unit vec saturates both — the largest
            // knockback the engine produces. The HP loss is zeroed by the clamp.
            float dir = LookType(pl) == NewPlayer.LOOK_MODE.LEFT ? -1f : 1f;
            Vector3 p = pl.getPlayerPositon();
            var hitPoint = new Vector2(p.x + 12f * dir, p.y + 16f);
            var vec = new Vector3(-dir, 1f, 0f);
            uint element = HITELEMENT.ENEMY | HITELEMENT.ATK_NORMAL;

            _trapHitCause = Name(KnockbackId);
            _trapHitUntilFrame = Time.frameCount + 10;
            return InjectHit(sys, pl, 100, element, hitPoint, vec, HpClampMode.NoDamage);
        }

        /// <summary>
        /// Feed a hit straight into NewPlayer.hitCallBack, exactly as L2Hits would
        /// for an enemy attack box overlapping the player. Both rects are a 2x2 box
        /// at <paramref name="hitPoint"/> so getHitPosition resolves to that point,
        /// which drives dmgKaku (damage direction/anime). Returns false if the
        /// player ignored it (i-frames, system flag), so the trap retries later.
        /// </summary>
        private static bool InjectHit(L2System sys, NewPlayer pl, int dmg, uint element, Vector2 hitPoint,
            Vector3 vec, HpClampMode clamp)
        {
            var rect = new Rect(hitPoint.x - 1f, hitPoint.y - 1f, 2f, 2f);
            var data = new HITRET
            {
                dmg = dmg,
                element = element,
                vec = vec,
                go = pl.gameObject,
                tac = L2HITTACTICS.DEFENDER,
                Myrect = rect,
                Opphit = rect,
                debugtext = "AP trap"
            };

            int before = HitDamage(pl);

            // Arm before the call: Mjolnir absorption and the HP application both
            // happen after hitCallBack returns, on the player's own update.
            _clampMode = clamp;
            _clampUntilFrame = Time.frameCount + ClampWindowFrames;

            pl.hitCallBack(ref data);

            if (HitDamage(pl) > before)
                return true;

            // Mjolnir swallowed the zap as a charge: still counts as the trap firing.
            if ((element & HITELEMENT.ATK_THUNDER) != 0U
                && sys.getUseItem() == USEITEM.USE_MJOLNIR)
                return true;

            _clampMode = HpClampMode.None;
            return false;
        }

        /// <summary>
        /// Called from the L2System.setPLayerHP prefix. Rewrites a negative HP
        /// change while a trap hit is pending, then disarms.
        /// </summary>
        internal static void ClampHpChange(L2System sys, ref int add)
        {
            if (_clampMode == HpClampMode.None || add >= 0) return;
            if (Time.frameCount > _clampUntilFrame) { _clampMode = HpClampMode.None; return; }

            int original = add;
            if (_clampMode == HpClampMode.NoDamage)
            {
                add = 0;
            }
            else
            {
                int hp = sys.getPlayerHP();
                int maxLoss = Mathf.Max(0, hp - 1);
                if (-add > maxLoss) add = -maxLoss;
            }

            if (add != original)
                Plugin.Log.LogInfo($"[TRAP] HP change clamped {original} -> {add}");
            _clampMode = HpClampMode.None;
        }

        // ── 922 Gale Fumbula ─────────────────────────────────────────────

        private static void ArmDash(NewPlayer pl)
        {
            _dashArmed = true;
            _dashStarted = false;
            _dashOriginal = DashOn(pl);
            Plugin.Log.LogInfo($"[TRAP] Gale Fumbula armed (fibula was {(_dashOriginal ? "on" : "off")})");
        }

        private static NewPlayer _lastPlayer;

        /// <summary>
        /// The Claydoll suit's sprite set (player_lumisa2*) names a dash animation but
        /// has no frames for it, so a dash in the suit (only ever our Gale Fumbula —
        /// vanilla never starts one) renders her invisible. Swap the request for the
        /// walk animation, played faster to match dash speed. Called from the
        /// PlayerAnimetion.setAnime prefix (TrapSuitDashAnimePatch).
        /// </summary>
        internal static void SuitDashToWalk(ref PLAYERANIME a, ref float speed)
        {
            if (a != PLAYERANIME.dash) return;
            var pl = _lastPlayer;
            if (pl == null || !pl.isDogooOn()) return;
            a = PLAYERANIME.walk;
            float walk = CurrentWalkSpd(pl);
            speed *= walk > 0.01f ? Mathf.Clamp(pl.dashSpeed / walk, 1f, 4f) : 2.2f;
        }

        private static int _dashDir;
        private static int _dashFrames;
        private static bool _dashInputOn;

        /// <summary>Hard stop for a dash that never bonks or stops (frames).</summary>
        private const int DashTimeoutFrames = 300;

        private static void TickDash(L2System sys, NewPlayer pl, bool safe)
        {
            if (!_dashArmed) return;

            bool blocked = sys.getSysFlag(SYSTEMFLAG.DUMMYINPUT) != 0 || sys.isKeyBlock();

            if (!_dashStarted)
            {
                // Wait for plain ground (the floor she lands on if airborne). The
                // Claydoll suit is fine: vanilla only blocks STARTING a dash in the suit
                // (dashOn && !dogooOn); we set dashMode directly, and the suit's sprite
                // set (player_lumisa2*) has the dash / slip animations.
                if (!safe || blocked || Sta(pl) != NewPlayer.PLAYER_MST.WALK)
                    return;
                StartFullDash(pl);
                return;
            }

            // Hold the facing direction for the whole dash so she can't stop or
            // steer out of it, only while normal gameplay has input.
            _dashInputOn = safe && !blocked;
            if (!blocked)
                DashOn(pl) = true; // scene loads re-run checkEquipItem
            _dashFrames++;

            // The dash is over when it stops, or when she bonks a wall at speed:
            // that bonk puts her in DMG but leaves dashMode set, so without this the
            // "one dash" carries on after landing for as long as the key is held.
            if (DashMode(pl) == 0 || Sta(pl) == NewPlayer.PLAYER_MST.DMG || _dashFrames > DashTimeoutFrames)
                EndDash(pl);
        }

        /// <summary>
        /// Drops her straight into a top-speed fibula dash in the facing direction:
        /// the state the walk update reaches after its acceleration (dashMode set,
        /// rakka.x = ±dashSpeed, dash anime). dashSeStart makes the walk update play
        /// the dash SE (280) + turn smoke on its next pass, as at a normal dash start.
        /// Starting at full speed means a wall right in front still gets the
        /// full-speed bonk (rakka.x beyond walk speed → DMG + SE 190).
        /// </summary>
        private static void StartFullDash(NewPlayer pl)
        {
            _dashDir = LookType(pl) == NewPlayer.LOOK_MODE.LEFT ? -1 : 1;
            VECTOR_TYPE v = _dashDir < 0 ? VECTOR_TYPE.LEFT : VECTOR_TYPE.RIGHT;

            DashOn(pl) = true;
            DashMode(pl) = (byte)(_dashDir > 0 ? 1 : 2);
            Vector3 r = Rakka(pl);
            r.x = _dashDir * pl.dashSpeed;
            Rakka(pl) = r;
            DashSeStart(pl) = true;
            Pani(pl).setAnime(PLAYERANIME.dash, v, 0, true, MoveNormal(pl), true, true, true,
                PLAYER_ANIMETION_LEVEL.NON, 1f);

            _dashStarted = true;
            _dashFrames = 0;
            _dashInputOn = true;
            Plugin.Log.LogInfo("[TRAP] Gale Fumbula: full-speed dash " + (_dashDir > 0 ? "right" : "left"));
        }

        private static void EndDash(NewPlayer pl)
        {
            DashOn(pl) = _dashOriginal;
            // dashMode drives the dash acceleration on its own (no dashOn check), so a
            // leftover value would keep her dashing without the fibula.
            if (!_dashOriginal && DashMode(pl) != 0)
            {
                DashMode(pl) = 0;
                try { RecoverShield?.Invoke(pl, null); } catch { }
            }
            // An event that started mid-trap saved our forced value as the
            // "equipped" one and would restore it when the event ends.
            if (FiburaEqpFlg(pl) && !_dashOriginal)
                FiburaEqpFlg(pl) = false;
            _dashArmed = _dashStarted = false;
            _dashInputOn = false;
            Plugin.Log.LogInfo("[TRAP] Gale Fumbula finished");
        }

        // ── 923 Stinky Shoes ─────────────────────────────────────────────

        /// <summary>True while footCon must read ICE (TrapForceIceFloorPatch).</summary>
        internal static bool ForceIce => _iceWalking || _iceActive;

        /// <summary>
        /// Direction the Stinky Shoes walk holds (-1 left, +1 right), or 0. Read by
        /// <see cref="Patches.TrapForcedWalkKeysPatch"/>, which makes getL2Keys
        /// report that direction held and the other one released.
        /// </summary>
        internal static int ForcedWalkDir =>
            _dashArmed && _dashStarted && _dashInputOn ? _dashDir
            : _iceWalking && _iceWalkInputOn ? _iceWalkDir : 0;

        /// <summary>True only on the first frame of the forced walk (KEYSTATE.DOWN).</summary>
        internal static bool ForcedWalkFirstFrame => _iceWalking && _iceFrames <= 1;

        internal static void ApplyIceFloor(NewPlayer pl)
        {
            FootConField.SetValue(pl, FootIce);
        }

        private static void TickIce(L2System sys, NewPlayer pl, bool safe)
        {
            if (_iceActive)
            {
                _iceFrames++;
                if (Sta(pl) != NewPlayer.PLAYER_MST.SLIP || _iceFrames > IceTimeoutFrames)
                {
                    _iceActive = false;
                    Plugin.Log.LogInfo("[TRAP] Stinky Shoes finished");
                }
                return;
            }

            bool blocked = sys.getSysFlag(SYSTEMFLAG.DUMMYINPUT) != 0 || sys.isKeyBlock();

            if (_iceWalking)
            {
                // Hold the key only while normal gameplay has input, so a menu or
                // event opening mid-run never sees a phantom left/right.
                _iceWalkInputOn = safe && !blocked;
                if (!_iceWalkInputOn) return;

                NewPlayer.PLAYER_MST st = Sta(pl);

                // The vanilla ice-dash branch tripped her: hand over to the slip.
                if (st == NewPlayer.PLAYER_MST.SLIP)
                {
                    EndIceDash(pl);
                    _iceActive = true;
                    _iceFrames = 0;
                    Plugin.Log.LogInfo("[TRAP] Stinky Shoes: tumbled");
                    return;
                }

                if (st == NewPlayer.PLAYER_MST.WALK)
                {
                    // What equipping the Gale Fibula does, minus Snow Shoes' grip, on
                    // an IceFloor: NewPlayer's walk update then plays slipRun with the
                    // squeak (SE 227 every 8 frames) until |icepow| >= walk speed, and
                    // tumbles (slipDown) on its own.
                    DashOn(pl) = true;
                    SnowShoesOn(pl) = false;
                    DashSeStart(pl) = false; // never the dash-start SE, only squeaks
                    _iceFrames++;
                    if (_iceFrames < IceDashTimeoutFrames) return;

                    // Never built up speed (e.g. pressed against a wall): tumble anyway.
                    Plugin.Log.LogInfo("[TRAP] Stinky Shoes: no slide built up; forcing the tumble");
                    EndIceDash(pl);
                    BeginTrip(pl);
                    return;
                }

                // Jumped / fell / got hit mid-run: start over on the next floor.
                EndIceDash(pl);
                _iceArmed = true;
                Plugin.Log.LogInfo($"[TRAP] Stinky Shoes run interrupted ({st}); retrying on landing");
                return;
            }

            if (!_iceArmed) return;

            // "The floor they're standing on, or the next one if airborne":
            // wait for a plain grounded state (ladders etc. wait). Works in the Claydoll
            // suit too: the ice dash is started by setting dashMode, not the gated start.
            if (Sta(pl) != NewPlayer.PLAYER_MST.WALK || blocked || !safe) return;

            _iceArmed = false;
            _iceWalking = true;
            _iceWalkInputOn = true;
            _iceFrames = 0;
            _iceWalkDir = LookType(pl) == NewPlayer.LOOK_MODE.LEFT ? -1 : 1;
            _iceDashOrig = DashOn(pl);
            _iceSnowOrig = SnowShoesOn(pl);
            ApplyIceFloor(pl);
            DashOn(pl) = true;
            SnowShoesOn(pl) = false;

            // Skid length = time for the dash to accelerate to walk speed (rakka.x
            // gains dashAccel * (1 - ice_ratio) a frame; |icepow| >= walk → tumble).
            // A slower dashAccel stretches it; restored in EndIceDash.
            _iceAccelOrig = pl.dashAccel;
            pl.dashAccel = _iceAccelOrig / IceSkidLengthScale;

            // Start the dash already under way instead of letting the walk update
            // start it: its start branch sets dashSeStart, which plays the Gale
            // Fibula dash-start SE (280). With dashMode set and a first step of
            // momentum, the update goes straight to the skid (slipRun + SE 227).
            DashMode(pl) = (byte)(_iceWalkDir > 0 ? 1 : 2);
            DashSeStart(pl) = false;
            float step = _iceWalkDir * pl.dashAccel;
            Vector3 r = Rakka(pl);
            r.x = step;
            Rakka(pl) = r;
            IcePow(pl) = step;
            Plugin.Log.LogInfo("[TRAP] Stinky Shoes: ice dash started");
        }

        private static bool _iceDashOrig;
        private static bool _iceSnowOrig;
        private static float _iceAccelOrig = -1f;

        /// <summary>How much longer than a vanilla ice-dash skid the squeaking lasts.</summary>
        private const float IceSkidLengthScale = 1.5f;

        /// <summary>Give up waiting for the vanilla tumble after this many frames.</summary>
        private const int IceDashTimeoutFrames = 300;

        /// <summary>Stop holding the key and give back the fibula / Snow Shoes state.</summary>
        private static void EndIceDash(NewPlayer pl)
        {
            _iceWalking = false;
            _iceWalkInputOn = false;
            if (_iceAccelOrig > 0f)
            {
                pl.dashAccel = _iceAccelOrig;
                _iceAccelOrig = -1f;
            }
            DashOn(pl) = _iceDashOrig;
            SnowShoesOn(pl) = _iceSnowOrig;
            // An event that started mid-run saved our forced dashOn as "equipped".
            if (FiburaEqpFlg(pl) && !_iceDashOrig)
                FiburaEqpFlg(pl) = false;
            // Outside a SLIP the leftover dashMode would keep driving a dash; the
            // SLIP handler clears it itself when the tumble ends.
            if (!_iceDashOrig && DashMode(pl) != 0 && Sta(pl) != NewPlayer.PLAYER_MST.SLIP)
            {
                DashMode(pl) = 0;
                try { RecoverShield?.Invoke(pl, null); } catch { }
            }
        }

        private static void BeginTrip(NewPlayer pl)
        {
            StartSlip(pl);
            _iceActive = true;
            _iceFrames = 0;
        }

        /// <summary>
        /// Same state change as the ice branch of NewPlayer's walk update
        /// (dashMode != 0 &amp;&amp; |icepow| >= walk speed on an IceFloor).
        /// </summary>
        private static void StartSlip(NewPlayer pl)
        {
            var pani = Pani(pl);
            float dir = LookType(pl) == NewPlayer.LOOK_MODE.LEFT ? -1f : 1f;
            VECTOR_TYPE v = dir < 0f ? VECTOR_TYPE.LEFT : VECTOR_TYPE.RIGHT;

            ApplyIceFloor(pl);
            // Vanilla scales the built-up ice momentum by 0.1 as the trip starts;
            // fall back to a full-speed ice run (walk * 1.25) if there is none.
            float built = IcePow(pl);
            float pow = (built != 0f ? built : dir * CurrentWalkSpd(pl) * 1.25f) * 0.1f;
            IcePow(pl) = pow;
            Vector3 r = Rakka(pl);
            r.x = pow;
            Rakka(pl) = r;

            pani.setBlock(PLAYER_ANIMETION_LEVEL.NON);
            Sta(pl) = NewPlayer.PLAYER_MST.SLIP;
            pani.setSQW(false);
            pani.setAnime(PLAYERANIME.slipDown, v, 1, true, MoveNormal(pl), true, true, true,
                PLAYER_ANIMETION_LEVEL.NON, 1f);
            DropdownCounter(pl) = 0;

            // slipSeFunc's slide SE.
            try { SysMain(pl).seManager.playSE(pl.gameObject, 281, 0.7f, 1.1f); } catch { }
            Plugin.Log.LogInfo("[TRAP] Stinky Shoes: tripped");
        }
    }
}
