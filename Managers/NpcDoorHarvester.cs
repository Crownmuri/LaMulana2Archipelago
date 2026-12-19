using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace LaMulana2Archipelago.Managers
{
    /// <summary>
    /// NPC door shuffle: captures every NPC door (ShopGateScript) and NPC glossary chip
    /// from all NPC fields, so a moved NPC keeps its portrait, room background, story
    /// variants and chip in any host field.
    ///
    /// Runs silently on the title screen after connecting to a seed with npc_entrances.
    /// Each field is loaded ADDITIVELY; in sceneLoaded (after Awake/OnEnable, before
    /// Start) its audio is stopped and all roots are deactivated, so no field script
    /// ever starts. Field scenes contain no Awake/OnEnable game scripts. The doors and
    /// chips are cloned under an inactive DontDestroyOnLoad holder, which keeps their
    /// Anime_Main/Anime_Sub portrait prefabs and shdowtask startflags loaded after the
    /// field unloads. Then the field is unloaded again.
    ///
    /// Seed-independent: done once per process. Leaving the title mid-harvest aborts it;
    /// the next visit to the title resumes with the remaining fields.
    /// </summary>
    public class NpcDoorHarvester : MonoBehaviour
    {
        // Keyed "fieldName|gameObjectName".
        public static readonly Dictionary<string, ShopGateScript> Gates = new Dictionary<string, ShopGateScript>();
        public static readonly Dictionary<string, MonsterChipScript> Chips = new Dictionary<string, MonsterChipScript>();
        // Keyed by field name: the fairy guild's one-time "fairy appears" event star
        // (eventMode FairyStarScript gated on the guild's purchase flag (3,40..42)).
        public static readonly Dictionary<string, FairyStarScript> FairyEventStars = new Dictionary<string, FairyStarScript>();
        // GotD Wedjat gate seal quads (F4/gatecloseN/gateclose mesh children), index k-1.
        // A Gate of the Dead start draws them on Aten-Ra's door (GateOfTheDeadStart).
        public static readonly GameObject[] WedjatSeals = new GameObject[4];

        // Fields this process still has to harvest: all NPC fields for npc_entrances,
        // plus any single fields a starting area needs (see RequestIfNeeded).
        private static readonly HashSet<string> _wantedFields = new HashSet<string>();

        public static bool IsDone => _doneFields.IsSupersetOf(_wantedFields);

        /// <summary>True from the moment a harvest is requested until its run finishes or pauses.</summary>
        public static bool IsRunning => _instance != null;

        /// <summary>True while a harvest scene is being loaded/held additively.</summary>
        public static bool Busy { get; private set; }

        /// <summary>Title-screen status suffix, or null when there's nothing to show.</summary>
        public static string StatusText
        {
            get
            {
                if (_instance == null) return null;
                int wanted = System.Math.Max(1, _wantedFields.Count);
                int done = 0;
                foreach (string f in _wantedFields)
                    if (_doneFields.Contains(f)) done++;
                int pct = done * 100 / wanted;
                return $"Initializing NPC doors... {pct}%";
            }
        }

        private static readonly string[] Fields =
        {
            "field00", "field01", "field02", "field03", "field04", "field05",
            "field06", "field07", "field08", "field09", "field10", "field11",
            "field12", "field13", "field14", "field15", "fieldL00", "fieldL08",
        };

        private static readonly HashSet<string> _doneFields = new HashSet<string>();
        private static NpcDoorHarvester _instance;
        private static GameObject _holder;

        private string _pendingScene;
        private bool _pendingCaptured;

        /// <summary>Starts (or resumes) the harvest if the seed needs it. Call from the title.</summary>
        /// <param name="extraFields">Fields some other feature needs captured even
        /// without npc_entrances (GotD start: field07 seals; Prison starts: field04 BTK shop).</param>
        public static void RequestIfNeeded(bool npcEntrances, params string[] extraFields)
        {
            if (npcEntrances)
                _wantedFields.UnionWith(Fields);
            if (extraFields != null)
                _wantedFields.UnionWith(extraFields);

            if (_wantedFields.Count == 0 || IsDone || _instance != null)
                return;

            GameObject go = new GameObject("AP_NpcDoorHarvester");
            DontDestroyOnLoad(go);
            _instance = go.AddComponent<NpcDoorHarvester>();
        }

        private void OnEnable() => SceneManager.sceneLoaded += OnSceneLoaded;
        private void OnDisable() => SceneManager.sceneLoaded -= OnSceneLoaded;

        private void Start() => StartCoroutine(Run());

        private IEnumerator Run()
        {
            if (_holder == null)
            {
                _holder = new GameObject("AP_NpcHarvest");
                _holder.SetActive(false); // clones stay dormant: no Start, no task registration
                DontDestroyOnLoad(_holder);
            }

            foreach (string field in Fields)
            {
                if (_doneFields.Contains(field) || !_wantedFields.Contains(field))
                    continue;
                if (!OnTitle())
                    break;

                _pendingScene = field;
                _pendingCaptured = false;
                Busy = true;

                AsyncOperation load = SceneManager.LoadSceneAsync(field, LoadSceneMode.Additive);
                if (load == null)
                {
                    Plugin.Log.LogWarning($"[NpcHarvest] Could not load {field}");
                    Busy = false;
                    continue;
                }
                while (!load.isDone)
                    yield return null;

                Scene scene = SceneManager.GetSceneByName(field);
                if (scene.isLoaded)
                {
                    AsyncOperation unload = SceneManager.UnloadSceneAsync(scene);
                    while (unload != null && !unload.isDone)
                        yield return null;
                }

                Busy = false;
                _pendingScene = null;
                if (_pendingCaptured)
                    _doneFields.Add(field);

                yield return null; // spread the work over frames
            }

            Plugin.Log.LogInfo($"[NpcHarvest] {(IsDone ? "Complete" : "Paused")}: " +
                $"{_doneFields.Count}/{_wantedFields.Count} fields, {Gates.Count} doors, {Chips.Count} chips");
            _instance = null;
            Destroy(gameObject);
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            if (mode != LoadSceneMode.Additive || scene.name != _pendingScene)
                return;

            // Silence and freeze the field before anything in it can Start.
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                foreach (AudioSource src in root.GetComponentsInChildren<AudioSource>(true))
                    src.Stop();
            }

            // Capture first (clones are made while the source is still in its
            // authored active state), then deactivate the roots.
            int gates = 0, chips = 0;
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                foreach (ShopGateScript gate in root.GetComponentsInChildren<ShopGateScript>(true))
                {
                    string key = scene.name + "|" + gate.gameObject.name;
                    if (Gates.ContainsKey(key)) continue;
                    Gates[key] = Clone(gate.gameObject).GetComponent<ShopGateScript>();
                    gates++;
                }
                foreach (MonsterChipScript chip in root.GetComponentsInChildren<MonsterChipScript>(true))
                {
                    if (!IsNpcRoomChip(chip.gameObject.name)) continue;
                    string key = scene.name + "|" + chip.gameObject.name;
                    if (Chips.ContainsKey(key)) continue;
                    Chips[key] = Clone(chip.gameObject).GetComponent<MonsterChipScript>();
                    chips++;
                }
                foreach (FairyStarScript star in root.GetComponentsInChildren<FairyStarScript>(true))
                {
                    if (!IsFairyEventStar(star) || FairyEventStars.ContainsKey(scene.name)) continue;
                    FairyEventStars[scene.name] = Clone(star.gameObject).GetComponent<FairyStarScript>();
                }
            }

            if (scene.name == WedjatSealField)
                CaptureWedjatSeals(scene);

            foreach (GameObject root in scene.GetRootGameObjects())
                root.SetActive(false);

            _pendingCaptured = true;
            Plugin.Log.LogInfo($"[NpcHarvest] {scene.name}: {gates} doors, {chips} chips");
        }

        // NPC glossary chips, plus the non-talk chips that belong to a shuffled room
        // (Aten-Ra's guardian glossary drops at his C-6 empty room, room AtenRaB).
        private static bool IsNpcRoomChip(string name)
            => name.StartsWith("chipN-Talk") || name == "chipSymSR-Guardian03";

        /// <summary>
        /// The one-time "a fairy appears" event stars: Freyr's Eir event in field02
        /// ((3,29)>=1 AND (3,39)>=1 AND (3,53)==0, set by handing over the Fairy Pendant)
        /// and the fairy guilds' field06 (3,40), field11 (3,41) and field14 (3,42), each
        /// "purchase flag >= 1 AND seen flag (3,54..56) == 0".
        /// The fields' ordinary fairy spots are not eventMode.
        /// </summary>
        internal static bool IsFairyEventStar(FairyStarScript star)
        {
            if (star == null || !star.eventMode || star.awakeFlags == null) return false;
            foreach (L2Flag.L2FlagBoxParent p in star.awakeFlags)
            {
                if (p?.BOX == null) continue;
                foreach (L2Flag.L2FlagBox b in p.BOX)
                    if (b != null && b.seet_no1 == 3 && b.flag_no1 >= 39 && b.flag_no1 <= 42) return true;
            }
            return false;
        }

        public const string WedjatSealField = "field07";

        // Only the mesh child is kept: the gatecloseN parent is an AnimatorController
        // task on (11,36+k), which has no business ticking in another field.
        private static void CaptureWedjatSeals(Scene scene)
        {
            int found = 0;
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                Transform room = root.transform.Find("MainScrollLayer/Move Objects/F4");
                if (room == null) continue;
                for (int k = 1; k <= 4; k++)
                {
                    if (WedjatSeals[k - 1] != null) { found++; continue; }
                    Transform quad = room.Find($"gateclose{k}/gateclose");
                    if (quad == null) continue;
                    WedjatSeals[k - 1] = Clone(quad.gameObject);
                    WedjatSeals[k - 1].name = $"gateclose{k}";
                    found++;
                }
            }
            Plugin.Log.LogInfo($"[NpcHarvest] field07: {found}/4 Wedjat seals");
        }

        private static GameObject Clone(GameObject source)
        {
            // Parenting under the inactive holder at Instantiate time means the clone
            // is never active in hierarchy, so Start/setSceneTask never run on it.
            GameObject obj = Instantiate(source, _holder.transform);
            obj.name = source.name;
            return obj;
        }

        private static bool OnTitle()
        {
            string name = SceneManager.GetActiveScene().name;
            return name == "title" || name == "Title";
        }
    }
}
