using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using L2Base;
using L2Flag;
using L2Task;
using LaMulana2Archipelago.Data;
using LaMulana2RandomizerShared;
using LM2RandomiserMod;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace LaMulana2Archipelago.Managers
{
    /// <summary>
    /// NPC door entrance shuffle (slot_data npc_entrances / npc_door_map).
    ///
    /// npc_door_map is read one way per entry: source → target.
    ///   source: a Gate-type ExitID name, or a door spot ID (NpcDoorDB.Doors)
    ///   target: an ExitID name (arrive at that exit), a door spot ID (arrive
    ///           standing at that door), or "room:&lt;RoomID&gt;" (open that NPC)
    /// A door spot missing from the map is vanilla and is never touched.
    ///
    /// Per field (ApplyScene):
    ///   * every door spot gets a synthetic arrival anchor "AP NpcDoor &lt;id&gt;";
    ///   * a remapped door spot loses its vanilla ShopGateScripts, then gets either a
    ///     cloned NPC room or an AnchorGateZ transport to the target;
    ///   * gates rewired by SceneRandomizer.ChangeEntrances to a room get the room
    ///     cloned onto them (the gate itself is disabled with GateWidth 0);
    ///   * moved NPCs' glossary chips are removed from their home field and spawned
    ///     next to whichever door or gate the NPC now sits behind.
    ///
    /// A placed room is ONE ShopGateScript clone driven by NpcRoomGate, which picks
    /// whichever story variant's start condition currently passes (the vanilla
    /// stacked gates at the home spot, e.g. Hiner's talk/shop/next-shop) and swaps
    /// the sheet, BGM and portrait in. Portraits come from NpcDoorHarvester; if that
    /// hasn't captured the NPC, the clone keeps whatever art its template had.
    /// </summary>
    internal static class NpcDoorManager
    {
        public const string AnchorPrefix = "AP NpcDoor ";
        private const string FreyjaL08Room = "FreyjaL08";
        private const int FreyjaL08Bgm = 8; // fieldL08 (level23) BaseBGMSetter's only track
        private const string RoomPrefix = "room:";
        private const string AlsedanaGiltoriyoRoom = "AlsedanaGiltoriyo";
        private const string AlsedanaGate = "TalkGateAlse";

        // Fairy event rooms → offset of their home field's one-time event FairyStar from
        // the vanilla door (level4/8/13/16 dumps). Standing there after handing Freyr the
        // Fairy Pendant (Eir) or buying from a guild plays the "a fairy appears" event,
        // so the star travels with the room.
        private static readonly Dictionary<string, Vector2> FairyStarOffsets = new Dictionary<string, Vector2>
        {
            { "Freyr",           new Vector2(0f, 8f) },  // field02 door (-1010,248), Eir star (-1010,256)
            { "FairyGeneral",    new Vector2(0f, 16f) }, // field06 door (159,22),    star (159,38)
            { "FairyLieutenant", new Vector2(1f, 12f) }, // field11 door (-434,-434), star (-433,-422)
            { "FairyCorporal",   new Vector2(0f, 14f) }, // field14 door (116,-426),  star (116,-412)
        };

        // The star only spawns the fairy and sets (0,45..48)=1; the dialog is a separate
        // fieldEventMode TalkGateFairyN that its L2TaskShadow (fairyNFirst) wakes on
        // "(3,53..56)==0 AND (0,45..48)==1". All four sit on the vanilla door spot.
        private sealed class FairyTalk
        {
            public string Gate;
            public Vector2 Offset;
            public int SeenFlag, EventFlag;
        }

        private static readonly Dictionary<string, FairyTalk> FairyTalks = new Dictionary<string, FairyTalk>
        {
            { "Freyr",           new FairyTalk { Gate = "TalkGateFairy1", Offset = new Vector2(0f, -2f), SeenFlag = 53, EventFlag = 45 } }, // (-1010,246)
            { "FairyGeneral",    new FairyTalk { Gate = "TalkGateFairy2", Offset = new Vector2(0f, 0f),  SeenFlag = 54, EventFlag = 46 } }, // (159,22)
            { "FairyLieutenant", new FairyTalk { Gate = "TalkGateFairy3", Offset = new Vector2(0f, 0f),  SeenFlag = 55, EventFlag = 47 } }, // (-434,-434)
            { "FairyCorporal",   new FairyTalk { Gate = "TalkGateFairy4", Offset = new Vector2(0f, 0f),  SeenFlag = 56, EventFlag = 48 } }, // (116,-426)
        };

        public static bool Enabled { get; private set; }

        // Insanity: arriving through a door spot says nothing about where it leads.
        private static bool _decoupled;

        private static readonly Dictionary<string, string> _doorTargets = new Dictionary<string, string>();
        private static readonly Dictionary<ExitID, string> _exitTargets = new Dictionary<ExitID, string>();
        // Rooms that do not sit behind their own vanilla door this seed.
        private static readonly HashSet<string> _movedRooms = new HashSet<string>();
        // Rooms ChangeEntrances placed on gates in the current scene, spawned in ApplyScene.
        private static readonly List<KeyValuePair<string, PendingRoom>> _pendingGateRooms = new List<KeyValuePair<string, PendingRoom>>();

        private struct PendingRoom
        {
            public Vector3 Position;
            public L2FlagBoxParent[] Spot;
            public string Key;
        }

        // ---- "?" mystery markers -------------------------------------------------
        // Every shuffled door spot shows a "?" until it has been entered once, and the
        // glossary AP logo stays hidden on it (and on rooms placed on gates) until then:
        // otherwise the logo alone would reveal which doors hold an NPC.
        // Visits are kept per seed+slot in the shadow master file
        // (ShadowSaveManager, LM2AP_Shadow_<slot>_<seed>_master.json).
        private static readonly List<Mystery> _sceneMysteries = new List<Mystery>();
        private static readonly Dictionary<int, string> _transportKeys = new Dictionary<int, string>();
        // Tracker reporting (datastorage lamulana2_npc_doors_*): instance → (source, target).
        private static readonly Dictionary<int, KeyValuePair<string, string>> _edgeByGate = new Dictionary<int, KeyValuePair<string, string>>();
        private static readonly HashSet<string> _reported = new HashSet<string>();

        private class Mystery
        {
            public string Key;
            public Vector3 Pos;
        }

        // ---- EPD E-4 poison ------------------------------------------------------
        // Anubis and Osiris stand in EPD E-4, which is one lethal POISON_GUS volume
        // ("Move Object/E4/inDamage", 400x220 at (832,-225), -50 HP every 5 frames),
        // and the grail is sealed in EPD. A shuffled spot there can be arrived at
        // from anywhere, so the area around those two spots is exempted from the
        // poison (NpcDoorPoisonSafeZonePatch); otherwise landing there is a death loop.
        private static readonly HashSet<string> PoisonSafeDoors = new HashSet<string> { "AnubisDoor", "OsirisDoor" };
        private const float PoisonSafeHalfWidth = 24f;
        private const float PoisonSafeBelow = 16f;
        private const float PoisonSafeAbove = 32f;
        private static readonly List<Vector3> _poisonSafeSpots = new List<Vector3>();

        // Spots whose condition belongs to their own NPC's story, not the doorway:
        // OsirisDoor's (18,48)>=2 (talked to Anubis). Leading anywhere else, the spot
        // is open from the start, so a player who lands there can always leave again.
        private static readonly HashSet<string> RoomOnlySpotDoors = new HashSet<string> { "OsirisDoor" };

        public static void Reset()
        {
            Enabled = false;
            _doorTargets.Clear();
            _exitTargets.Clear();
            _movedRooms.Clear();
            _pendingGateRooms.Clear();
            _sceneMysteries.Clear();
            _transportKeys.Clear();
            _edgeByGate.Clear();
            _reported.Clear();
            _poisonSafeSpots.Clear();
        }

        /// <summary>
        /// Parses npc_door_map. Exit→exit entries go straight into the shared exit map
        /// (ChangeEntrances handles those as ordinary gate rewrites).
        /// </summary>
        public static void Load(Dictionary<string, object> slotData, Archipelago.ArchipelagoData serverData,
                                Dictionary<ExitID, ExitID> exitToExitMap)
        {
            Reset();
            Enabled = serverData.GetSlotBool("npc_entrances", false);
            _decoupled = serverData.GetSlotBool("decoupled_entrances", false);
            if (!Enabled)
                return;

            if (!slotData.TryGetValue("npc_door_map", out object raw) || !(raw is JObject map))
            {
                Plugin.Log.LogWarning("[NpcDoors] npc_entrances is on but slot_data has no npc_door_map");
                return;
            }

            int doors = 0, exits = 0;
            foreach (JProperty prop in map.Properties())
            {
                string source = prop.Name;
                string target = (string)prop.Value;
                if (string.IsNullOrEmpty(target))
                    continue;

                if (NpcDoorDB.Doors.ContainsKey(source))
                {
                    _doorTargets[source] = target;
                    doors++;
                }
                else if (TryParseExit(source, out ExitID src))
                {
                    if (TryParseExit(target, out ExitID dst))
                        exitToExitMap[src] = dst;
                    else
                        _exitTargets[src] = target;
                    exits++;
                }
                else
                {
                    Plugin.Log.LogWarning($"[NpcDoors] Unknown npc_door_map source '{source}'");
                }
            }

            foreach (NpcDoorDB.Door door in NpcDoorDB.Doors.Values)
            {
                // Split spots are always re-placed as clones (see ApplyScene), so their
                // vanilla chips must go too, even when the NPC stayed home.
                if (_doorTargets.TryGetValue(door.Id, out string t) && (t != RoomPrefix + door.Room || door.Spot != null))
                    _movedRooms.Add(door.Room);
            }

            Plugin.Log.LogInfo($"[NpcDoors] Loaded {doors} door spots, {exits} gate sources, " +
                $"{_movedRooms.Count} moved NPCs");
        }

        public static bool IsVisited(string key) => ShadowSaveManager.IsNpcDoorVisited(key);

        public static void MarkVisited(string key)
        {
            if (ShadowSaveManager.AddVisitedNpcDoor(key))
                Plugin.Log.LogInfo($"[NpcDoors] Visited {key}");
        }

        /// <summary>
        /// Reports a walked edge (source → target, npc_door_map tokens) to the tracker once
        /// per seed. Unsent edges (not connected) are retried the next time they're walked.
        /// The tracker owns coupling, so the reverse direction is never added here.
        /// </summary>
        public static void ReportEdge(string from, string to)
        {
            if (!Enabled || from == null || to == null || _reported.Contains(from))
                return;
            Plugin.Log.LogInfo($"[NpcDoors] Walked {from} -> {to}");
            if (ArchipelagoClientProvider.Client?.RecordNpcDoorVisit(from, to) == true)
                _reported.Add(from);
        }

        /// <summary>
        /// True when an unvisited shuffled door/gate room sits at this position in the
        /// current scene; NpcDoorGlossaryMarker hides its logo there.
        /// </summary>
        public static bool IsUnvisitedMysteryAt(Vector3 pos)
        {
            if (!Enabled) return false;
            foreach (Mystery m in _sceneMysteries)
            {
                if (IsVisited(m.Key)) continue;
                if (Mathf.Abs(m.Pos.x - pos.x) <= 8f && Mathf.Abs(m.Pos.y - pos.y) <= 8f)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// True when <paramref name="pos"/> (the isWater probe point, player feet + 4)
        /// is inside the poison-free pocket around a shuffled EPD E-4 door spot.
        /// </summary>
        public static bool IsPoisonSafe(Vector3 pos)
        {
            foreach (Vector3 s in _poisonSafeSpots)
            {
                if (Mathf.Abs(pos.x - s.x) <= PoisonSafeHalfWidth &&
                    pos.y >= s.y - PoisonSafeBelow && pos.y <= s.y + PoisonSafeAbove)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// EntranceVisitPatch: a transition just fired. Entering a door-spot transport
        /// marks that spot; in coupled modes, landing at a door spot marks it too, since
        /// going back through it returns you where you came from.
        /// </summary>
        public static void OnGateFired(AnchorGateZ gate)
        {
            if (!Enabled || gate == null) return;
            if (_transportKeys.TryGetValue(gate.GetInstanceID(), out string key))
                MarkVisited(key);
            if (_edgeByGate.TryGetValue(gate.GetInstanceID(), out var edge))
                ReportEdge(edge.Key, edge.Value);
            if (!_decoupled && gate.AnchorName != null && gate.AnchorName.StartsWith(AnchorPrefix))
                MarkVisited(gate.AnchorName.Substring(AnchorPrefix.Length));
        }

        private static bool TryParseExit(string name, out ExitID id)
        {
            id = ExitID.None;
            if (string.IsNullOrEmpty(name) || name.StartsWith(RoomPrefix) || NpcDoorDB.Doors.ContainsKey(name))
                return false;
            try
            {
                id = (ExitID)Enum.Parse(typeof(ExitID), name);
                return id != ExitID.None;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        /// <summary>A gate's npc_door_map target when it leads to a door spot or a room.</summary>
        public static bool TryGetExitTarget(ExitID exit, out string target)
        {
            target = null;
            return Enabled && _exitTargets.TryGetValue(exit, out target);
        }

        /// <summary>
        /// World positions in <paramref name="field"/> that lead into NPC room
        /// <paramref name="roomId"/> this seed: door spots targeting it (or its own
        /// vanilla door when unshuffled) plus gates ChangeEntrances turned into it.
        /// Gate rooms are only known once ChangeEntrances has run for the scene.
        /// </summary>
        public static List<Vector3> GetRoomEntrances(string roomId, string field)
        {
            var result = new List<Vector3>();
            string roomTarget = RoomPrefix + roomId;

            foreach (NpcDoorDB.Door door in NpcDoorDB.Doors.Values)
            {
                if (door.Field != field) continue;
                bool leads = Enabled && _doorTargets.TryGetValue(door.Id, out string target)
                    ? target == roomTarget
                    : door.Room == roomId;
                if (leads)
                    result.Add(new Vector3(door.X, door.Y, 0f));
            }

            if (Enabled)
            {
                foreach (var pending in _pendingGateRooms)
                    if (pending.Key == roomId)
                        result.Add(pending.Value.Position);
            }
            return result;
        }

        /// <summary>
        /// Called from ChangeEntrances for a gate whose target is a door spot or a room.
        /// <paramref name="openCondition"/> is the gate's (rewritten) open condition, or null.
        /// <paramref name="field"/> is the scene the gate stands in.
        /// </summary>
        public static void HandleGateSource(AnchorGateZ gate, ExitID exit, string target, L2FlagBoxParent[] openCondition, string field)
        {
            if (target.StartsWith(RoomPrefix))
            {
                string room = target.Substring(RoomPrefix.Length);
                gate.GateWidth = 0f; // the gate itself can no longer be entered
                _pendingGateRooms.Add(new KeyValuePair<string, PendingRoom>(room,
                    new PendingRoom { Position = gate.transform.position, Spot = openCondition, Key = exit.ToString() }));
                Plugin.Log.LogInfo($"[NpcDoors] {exit} -> room {room}");
                return;
            }

            if (NpcDoorDB.Doors.TryGetValue(target, out NpcDoorDB.Door door))
            {
                gate.AnchorName = AnchorPrefix + door.Id;
                gate.FieldNo = FieldNo(door.Field);
                gate.AnchorID = -1;
                gate.bgmFadeOut = false;
                SceneRandomizer.AddPrisonEntryFlag(gate, field, gate.FieldNo);
                _edgeByGate[gate.GetInstanceID()] = new KeyValuePair<string, string>(exit.ToString(), door.Id);
                Plugin.Log.LogInfo($"[NpcDoors] {exit} -> door {door.Id}");
                return;
            }

            Plugin.Log.LogWarning($"[NpcDoors] {exit}: unknown target '{target}'");
        }

        // ================================================================
        // Per-scene
        // ================================================================

        public static void ApplyScene(string field, L2System sys)
        {
            _poisonSafeSpots.Clear();
            if (!Enabled)
            {
                _pendingGateRooms.Clear();
                return;
            }

            _sceneMysteries.Clear();
            _transportKeys.Clear();

            try
            {
                BGScrollSystem bgScroll = UnityEngine.Object.FindObjectOfType<BGScrollSystem>();
                Scene scene = SceneManager.GetActiveScene();

                // Must run before anything is spawned: it matches chips by name, and a
                // moved NPC re-placed inside its own home field gets a same-named clone.
                RemoveMovedHomeObjects(field, scene);

                // Vanilla NPC doors / chips in this scene, inactive (shadowed) ones included.
                var sceneGates = new Dictionary<string, List<ShopGateScript>>();
                foreach (ShopGateScript g in Resources.FindObjectsOfTypeAll<ShopGateScript>())
                {
                    if (g == null || g.gameObject.scene != scene) continue;
                    if (!sceneGates.TryGetValue(g.gameObject.name, out var list))
                        sceneGates[g.gameObject.name] = list = new List<ShopGateScript>();
                    list.Add(g);
                }

                foreach (NpcDoorDB.Door door in NpcDoorDB.Doors.Values)
                {
                    if (door.Field != field) continue;

                    Vector3 pos = new Vector3(door.X, door.Y, 0f);
                    if (bgScroll != null)
                        AddWorldAnchor(bgScroll, AnchorPrefix + door.Id, pos);

                    if (!_doorTargets.TryGetValue(door.Id, out string target))
                        continue; // vanilla

                    _sceneMysteries.Add(new Mystery { Key = door.Id, Pos = pos });
                    if (PoisonSafeDoors.Contains(door.Id))
                        _poisonSafeSpots.Add(pos);

                    // Its own NPC: leave the vanilla gates alone, just watch for the visit.
                    // Split spots (a Spot condition: Brokkr/Eitri, Nekhbet by flip state)
                    // share one physical door, so they always get clones instead.
                    if (target == RoomPrefix + door.Room && door.Spot == null)
                    {
                        var own = new List<ShopGateScript>();
                        foreach (string name in door.Gates)
                        {
                            if (!sceneGates.TryGetValue(name, out var list)) continue;
                            foreach (ShopGateScript g in list)
                            {
                                if (!AtDoorSpot(g, door))
                                    continue;
                                g.gameObject.AddComponent<NpcVisitWatcher>().Init(g, door.Id, RoomPrefix + door.Room);
                                own.Add(g);
                            }
                        }
                        AddQuestionMark(door.Id, pos, 20f, () =>
                        {
                            foreach (ShopGateScript g in own)
                                if (g != null && g.gameObject.activeInHierarchy) return true;
                            return false;
                        });
                        continue;
                    }

                    float w = 20f, h = 20f;
                    foreach (string name in door.Gates)
                    {
                        if (!sceneGates.TryGetValue(name, out var list)) continue;
                        foreach (ShopGateScript g in list)
                        {
                            if (!AtDoorSpot(g, door))
                                continue; // same-named gate elsewhere in the field
                            w = g.GateWidth; h = g.GateHeight;
                            UnityEngine.Object.Destroy(g.gameObject);
                        }
                    }

                    L2FlagBoxParent[] spot = target != RoomPrefix + door.Room && RoomOnlySpotDoors.Contains(door.Id)
                        ? null
                        : ToParents(door.Spot);
                    if (target.StartsWith(RoomPrefix))
                    {
                        NpcRoomGate room = SpawnRoom(target.Substring(RoomPrefix.Length), pos, spot, sys, door.Id);
                        if (room != null)
                            AddQuestionMark(door.Id, pos, h, () => room != null && room.IsOpen);
                    }
                    else if (NpcDoorDB.Doors.TryGetValue(target, out NpcDoorDB.Door dst))
                    {
                        SpawnTransport(door.Id, pos, w, h, AnchorPrefix + dst.Id, FieldNo(dst.Field), spot, sys, dst.Id);
                        AddQuestionMark(door.Id, pos, h, () => Check(sys, spot));
                    }
                    else if (TryParseExit(target, out ExitID exit) && ExitDB.GetExitInfo(exit) is ExitInfo info)
                    {
                        SpawnTransport(door.Id, pos, w, h, info.AnchorName, info.FieldNo, spot, sys, exit.ToString());
                        AddQuestionMark(door.Id, pos, h, () => Check(sys, spot));
                    }
                    else
                    {
                        Plugin.Log.LogWarning($"[NpcDoors] {door.Id}: unknown target '{target}'");
                    }
                }

                foreach (var pending in _pendingGateRooms)
                {
                    // Gates get no "?" (regular gates show nothing either), but the
                    // glossary logo stays hidden until the gate has been entered.
                    _sceneMysteries.Add(new Mystery { Key = pending.Value.Key, Pos = pending.Value.Position });
                    SpawnRoom(pending.Key, pending.Value.Position, pending.Value.Spot, sys, pending.Value.Key);
                }
                _pendingGateRooms.Clear();
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[NpcDoors] ApplyScene({field}) failed: {ex}");
            }
        }

        /// <summary>
        /// Removes the glossary chips (and the fairy guild event star) that moved NPCs
        /// left behind in their home field. Matching is by name and runs on everything
        /// in the scene, so it must happen before this scene's clones are spawned.
        /// </summary>
        private static void RemoveMovedHomeObjects(string field, Scene scene)
        {
            var doomed = new HashSet<string>();
            bool fairyMoved = false;
            foreach (string roomId in _movedRooms)
            {
                if (!NpcDoorDB.Rooms.TryGetValue(roomId, out NpcDoorDB.Room room) || room.HomeField != field)
                    continue;
                foreach (NpcDoorDB.Chip chip in room.Chips)
                    doomed.Add(chip.Name);
                if (FairyStarOffsets.ContainsKey(roomId))
                    fairyMoved = true;
            }

            if (doomed.Count > 0)
            {
                foreach (MonsterChipScript chip in Resources.FindObjectsOfTypeAll<MonsterChipScript>())
                {
                    if (chip == null || chip.gameObject.scene != scene || !doomed.Contains(chip.gameObject.name))
                        continue;
                    UnityEngine.Object.Destroy(chip.gameObject);
                }
            }

            if (fairyMoved)
            {
                foreach (FairyStarScript star in Resources.FindObjectsOfTypeAll<FairyStarScript>())
                {
                    if (star == null || star.gameObject.scene != scene || !NpcDoorHarvester.IsFairyEventStar(star))
                        continue;
                    UnityEngine.Object.Destroy(star.gameObject);
                }
            }
        }

        // ================================================================
        // Spawning
        // ================================================================

        private static NpcRoomGate SpawnRoom(string roomId, Vector3 pos, L2FlagBoxParent[] spot, L2System sys, string visitKey)
        {
            if (!NpcDoorDB.Rooms.TryGetValue(roomId, out NpcDoorDB.Room room))
            {
                Plugin.Log.LogWarning($"[NpcDoors] Unknown room '{roomId}'");
                return null;
            }

            // Template: the NPC's own harvested gate (right portrait), else any NPC door.
            ShopGateScript template = null;
            foreach (NpcDoorDB.Variant v in room.Variants)
            {
                if (NpcDoorHarvester.Gates.TryGetValue(room.HomeField + "|" + v.Gate, out template) && template != null)
                    break;
            }
            if (template == null)
            {
                foreach (ShopGateScript g in UnityEngine.Object.FindObjectsOfType<ShopGateScript>())
                {
                    template = g;
                    break;
                }
                if (template == null)
                {
                    foreach (ShopGateScript g in NpcDoorHarvester.Gates.Values)
                    {
                        template = g;
                        break;
                    }
                }
                Plugin.Log.LogWarning($"[NpcDoors] Room {roomId}: no harvested portrait, using fallback art");
            }
            if (template == null)
            {
                Plugin.Log.LogError($"[NpcDoors] Room {roomId}: no ShopGateScript template at all; room not placed");
                return null;
            }

            GameObject go = UnityEngine.Object.Instantiate(template.gameObject, pos, Quaternion.identity);
            go.name = "AP NpcRoom " + roomId;
            go.SetActive(true);
            ShopGateScript gate = go.GetComponent<ShopGateScript>();
            gate.shdowtask = null;           // see l2task-clone-shdowtask-gotcha
            gate.fieldEventMode = false;

            var runtime = new List<NpcRoomGate.RuntimeVariant>();
            foreach (NpcDoorDB.Variant v in room.Variants)
            {
                NpcDoorHarvester.Gates.TryGetValue(room.HomeField + "|" + v.Gate, out ShopGateScript art);
                L2FlagBoxParent[] start = ToParents(v.Start);
                // Endless Corridor Freyja: SceneRandomizer re-gates her vanilla door on the
                // item placed at Freyas Item (stays until received), not the vanilla (3,30)<80.
                if (roomId == FreyjaL08Room && SceneRandomizer.Instance != null)
                    start = SceneRandomizer.Instance.FreyasItemOfferCondition() ?? start;
                // Alsedana: closed while his funeral is pending. See FuneralPendingClosedStart.
                if (roomId == AlsedanaGiltoriyoRoom && v.Gate == AlsedanaGate)
                    start = FuneralPendingClosedStart();
                // Endless Corridor Freyja's vanilla gate has no BGM (-1): her music is the
                // field's own base track. Moved elsewhere, she'd keep that field's music,
                // so give her the corridor track. Not at home: the gate would fade out and
                // then stop the base track it's also using.
                int bgm = v.Bgm;
                if (roomId == FreyjaL08Room && bgm < 0 && SceneManager.GetActiveScene().name != room.HomeField)
                    bgm = FreyjaL08Bgm;
                runtime.Add(new NpcRoomGate.RuntimeVariant
                {
                    Sheet = v.Sheet,
                    Bgm = bgm,
                    Kataribe = v.Kataribe,
                    Width = v.Width,
                    Height = v.Height,
                    Start = start,
                    AnimeMain = art != null ? art.Anime_Main : gate.Anime_Main,
                    AnimeSub = art != null ? art.Anime_Sub : gate.Anime_Sub,
                });
            }
            NpcRoomGate ctl = go.AddComponent<NpcRoomGate>();
            ctl.Init(gate, runtime.ToArray(), spot, sys, visitKey, RoomPrefix + roomId);

            foreach (NpcDoorDB.Chip chip in room.Chips)
                SpawnChip(room, chip, pos, sys);

            if (FairyStarOffsets.TryGetValue(roomId, out Vector2 starOffset) && _movedRooms.Contains(roomId))
            {
                SpawnFairyStar(room, pos, starOffset);
                if (FairyTalks.TryGetValue(roomId, out FairyTalk talk))
                    SpawnFairyTalk(room, pos, talk, sys);
            }

            Plugin.Log.LogInfo($"[NpcDoors] Placed room {roomId} at ({pos.x},{pos.y})");
            return ctl;
        }

        private static void AddQuestionMark(string key, Vector3 doorPos, float doorHeight, Func<bool> isOpen)
        {
            if (IsVisited(key)) return;
            var go = new GameObject("AP NpcDoor Mystery " + key);
            go.transform.position = new Vector3(doorPos.x, doorPos.y + doorHeight * 0.5f, 1f); // z=1: synthetic world sprite
            go.AddComponent<NpcMysteryMarker>().Init(key, isOpen);
        }

        private static void SpawnTransport(string doorId, Vector3 pos, float w, float h, string anchorName, int fieldNo,
                                           L2FlagBoxParent[] spot, L2System sys, string targetToken)
        {
            AnchorGateZ template = null;
            foreach (AnchorGateZ g in UnityEngine.Object.FindObjectsOfType<AnchorGateZ>())
            {
                if (template == null) template = g;
                if (g.myCollider == null && g.shdowtask == null && g.gateMode == AnchorGateZ.AnchorGateMode.GATE)
                {
                    template = g;
                    break;
                }
            }
            if (template == null)
            {
                Plugin.Log.LogError($"[NpcDoors] {doorId}: no AnchorGateZ template in scene; door left closed");
                return;
            }

            GameObject go = UnityEngine.Object.Instantiate(template.gameObject, pos, Quaternion.identity, template.transform.parent);
            go.name = "AP NpcDoor Transport " + doorId;
            go.SetActive(true);
            AnchorGateZ gate = go.GetComponent<AnchorGateZ>();
            gate.shdowtask = null;
            gate.myCollider = null;
            gate.gateMode = AnchorGateZ.AnchorGateMode.GATE;
            gate.gateEfxType = AnchorGateZ.AnchorGateMode.GATE;
            gate.GateWidth = w;
            gate.GateHeight = h;
            gate.gateFlags = new L2FlagBoxEnd[0];
            gate.AnchorName = anchorName;
            gate.FieldNo = fieldNo;
            gate.AnchorID = -1;
            gate.bgmFadeOut = false;
            // Into EPG/EPD (a door spot there, or the f14GateN6 soul gate): grail seal.
            SceneRandomizer.AddPrisonEntryFlag(gate, SceneManager.GetActiveScene().name, fieldNo);

            if (spot != null)
                go.AddComponent<NpcSpotGate>().Init(gate, w, spot, sys);
            _transportKeys[gate.GetInstanceID()] = doorId;
            _edgeByGate[gate.GetInstanceID()] = new KeyValuePair<string, string>(doorId, targetToken);

            Plugin.Log.LogInfo($"[NpcDoors] {doorId} -> '{anchorName}' (field {fieldNo})");
        }

        private static void SpawnChip(NpcDoorDB.Room room, NpcDoorDB.Chip chip, Vector3 doorPos, L2System sys)
        {
            if (!NpcDoorHarvester.Chips.TryGetValue(room.HomeField + "|" + chip.Name, out MonsterChipScript source) || source == null)
            {
                Plugin.Log.LogWarning($"[NpcDoors] Room {room.Id}: chip '{chip.Name}' not harvested; glossary entry not placed");
                return;
            }

            Vector3 pos = new Vector3(doorPos.x + chip.Dx, doorPos.y + chip.Dy, source.transform.position.z);
            GameObject go = UnityEngine.Object.Instantiate(source.gameObject, pos, source.transform.rotation);
            go.name = source.gameObject.name;
            MonsterChipScript clone = go.GetComponent<MonsterChipScript>();
            go.SetActive(false); // NpcChipGate activates it like the vanilla shadow would

            // Vanilla shadow condition (talker flag); the view-flag chips (VoD shop
            // brothers, Hiner) are gated on their itemActiveFlag instead, like
            // GlossaryChipActiveGate.MirrorToShadow does for the vanilla ones.
            L2FlagBoxParent[] exist = source.shdowtask != null ? source.shdowtask.startflag : null;
            if (ReadsViewFlag(clone.itemActiveFlag))
                exist = clone.itemActiveFlag;
            clone.shdowtask = null;

            var ctl = new GameObject("AP NpcChipGate " + chip.Name);
            ctl.AddComponent<NpcChipGate>().Init(clone, exist, sys);
        }

        /// <summary>
        /// Re-places a fairy guild's one-time event star next to the guild's new door.
        /// The star is self-contained: its awakeFlags (purchase flag set, event not yet
        /// seen) and hit area come from the clone itself, and its position from its
        /// transform, so it plays the vanilla event wherever it stands.
        /// </summary>
        private static void SpawnFairyStar(NpcDoorDB.Room room, Vector3 doorPos, Vector2 offset)
        {
            if (!NpcDoorHarvester.FairyEventStars.TryGetValue(room.HomeField, out FairyStarScript source) || source == null)
            {
                Plugin.Log.LogWarning($"[NpcDoors] Room {room.Id}: fairy event star not harvested; event not placed");
                return;
            }

            Vector3 pos = new Vector3(doorPos.x + offset.x, doorPos.y + offset.y, source.transform.position.z);
            GameObject go = UnityEngine.Object.Instantiate(source.gameObject, pos, source.transform.rotation);
            go.name = "AP FairyStar " + room.Id;
            go.GetComponent<FairyStarScript>().shdowtask = null; // see l2task-clone-shdowtask-gotcha
            go.SetActive(true); // Start registers the task; Init then hides the star itself
        }

        /// <summary>
        /// Re-places the fairy event's dialog gate (fieldEventMode TalkGateFairyN) next to
        /// the moved door. Its vanilla L2TaskShadow can't come along, so NpcEventTalkGate
        /// holds it shut (GateWidth 0) until the shadow's condition passes.
        /// </summary>
        private static void SpawnFairyTalk(NpcDoorDB.Room room, Vector3 doorPos, FairyTalk talk, L2System sys)
        {
            if (!NpcDoorHarvester.Gates.TryGetValue(room.HomeField + "|" + talk.Gate, out ShopGateScript source) || source == null)
            {
                Plugin.Log.LogWarning($"[NpcDoors] Room {room.Id}: '{talk.Gate}' not harvested; fairy dialog not placed");
                return;
            }

            Vector3 pos = new Vector3(doorPos.x + talk.Offset.x, doorPos.y + talk.Offset.y, source.transform.position.z);
            GameObject go = UnityEngine.Object.Instantiate(source.gameObject, pos, source.transform.rotation);
            go.name = "AP FairyTalk " + room.Id;
            ShopGateScript gate = go.GetComponent<ShopGateScript>();
            gate.shdowtask = null; // see l2task-clone-shdowtask-gotcha
            float width = gate.GateWidth;
            gate.GateWidth = 0f;
            go.SetActive(true);

            L2FlagBoxParent[] start = ToParents(new[]
            {
                new[] { 0, 3, talk.SeenFlag, (int)COMPARISON.Equal, -1, 0, 1,
                           0, talk.EventFlag, (int)COMPARISON.Equal, -1, 1, 1 },
            });
            go.AddComponent<NpcEventTalkGate>().Init(gate, width, start, sys);
        }

        // ================================================================
        // Helpers
        // ================================================================

        /// <summary>
        /// True if a vanilla gate stands on this door spot. In GotD the flip
        /// (F07ReverseGate → BGScrollSystem.flipFieldVirtical) scales the main layer
        /// to y = -1, so a gate at the mirrored (x, -y) stands on this spot while the
        /// field is flipped: Nekhbet's flipped-side door TalkGate (6) sits at
        /// (-1208,-64) and covers the upper spot at (-1208,64). Scenes always load
        /// unflipped, so world positions here are the unflipped ones.
        /// </summary>
        private static bool AtDoorSpot(Component g, NpcDoorDB.Door door)
        {
            Vector3 p = g.transform.position;
            if (Mathf.Abs(p.x - door.X) > 4f) return false;
            if (Mathf.Abs(p.y - door.Y) <= 4f) return true;
            return door.Field == "field07" && Mathf.Abs(p.y + door.Y) <= 4f;
        }

        private static bool ReadsViewFlag(L2FlagBoxParent[] gate)
        {
            if (gate == null) return false;
            foreach (L2FlagBoxParent p in gate)
            {
                if (p?.BOX == null) continue;
                foreach (L2FlagBox b in p.BOX)
                    if (b != null && b.seet_no1 == 1) return true;
            }
            return false;
        }

        public static int FieldNo(string field)
        {
            if (field == "fieldL00") return 17;
            if (field == "fieldL08") return 21;
            return int.Parse(field.Substring("field".Length));
        }

        private static void AddWorldAnchor(BGScrollSystem bgScroll, string name, Vector3 worldPos)
        {
            GameObject obj = new GameObject(name);
            obj.transform.SetParent(bgScroll.transform);
            PlayerAnchor2 anchor = obj.AddComponent<PlayerAnchor2>();
            anchor.transform.position = worldPos;
            bgScroll.WarpAnchors.Add(anchor);
        }

        /// <summary>
        /// Start condition for Alsedana's variant of a moved AlsedanaGiltoriyo room.
        /// Vanilla is (5,0)!=2, so he stays open while the funeral is pending
        /// ((5,0)=1, set by the "sougiOn" watcher outside field01) and only Giltoriyo
        /// takes over once "sougiOff" writes 2 after the field01 funeral. At home the
        /// funeral plays as soon as you return, but a moved room could be reached first.
        /// Here he is only open before the funeral is triggered:
        ///   (5,0)==0 AND funeral count &lt; 6
        /// The count is the same sheet/flag the sougiOn rewrite in
        /// SceneRandomizer.ChangeFlagWatchers compares (souls under shuffle_guardian_souls),
        /// so he also closes in field01 (where sougiOn doesn't run) right at the 6th kill.
        /// Between then and (5,0)=2 no variant passes and the door is shut.
        /// </summary>
        private static L2FlagBoxParent[] FuneralPendingClosedStart() => ToParents(new[]
        {
            new[] { 0, 5, 0, (int)COMPARISON.Equal, -1, 0, 1,
                       GuardianSoulManager.GateCountSheet, GuardianSoulManager.GateCountFlag,
                       (int)COMPARISON.Less, -1, 6, 1 },
        });

        /// <summary>NpcDoorDB parent arrays → L2FlagBoxParent[] (null stays null).</summary>
        private static L2FlagBoxParent[] ToParents(int[][] data)
        {
            if (data == null) return null;
            var parents = new L2FlagBoxParent[data.Length];
            for (int i = 0; i < data.Length; i++)
            {
                int[] d = data[i];
                int count = (d.Length - 1) / 6;
                var boxes = new L2FlagBox[count];
                for (int b = 0; b < count; b++)
                {
                    int o = 1 + b * 6;
                    boxes[b] = new L2FlagBox
                    {
                        seet_no1 = d[o], flag_no1 = d[o + 1], comp = (COMPARISON)d[o + 2],
                        seet_no2 = d[o + 3], flag_no2 = d[o + 4], logic = (LOGIC)d[o + 5],
                    };
                }
                parents[i] = new L2FlagBoxParent { BOX = boxes, logoc = (LOGIC)d[0] };
            }
            return parents;
        }

        internal static bool Check(L2System sys, L2FlagBoxParent[] cond)
            => cond == null || cond.Length == 0 || sys.checkStartFlag(cond);
    }

    /// <summary>
    /// Drives one placed NPC room: shows the first story variant whose start condition
    /// passes (and only while the spot condition passes), by swapping the clone's sheet,
    /// BGM and portrait. No variant live = GateWidth 0, so the door can't be entered.
    /// Never swaps mid-visit.
    /// </summary>
    internal class NpcRoomGate : MonoBehaviour
    {
        internal class RuntimeVariant
        {
            public string Sheet;
            public int Bgm;
            public bool Kataribe;
            public float Width, Height;
            public L2FlagBoxParent[] Start;
            public GameObject AnimeMain, AnimeSub;
        }

        private static readonly AccessTools.FieldRef<ShopGateScript, int> Sta =
            AccessTools.FieldRefAccess<ShopGateScript, int>("sta");

        private ShopGateScript _gate;
        private RuntimeVariant[] _variants;
        private L2FlagBoxParent[] _spot;
        private L2System _sys;
        private RuntimeVariant _current;
        private string _visitKey;
        private string _target;
        private int _lastSta;

        public bool IsOpen => _current != null;

        public void Init(ShopGateScript gate, RuntimeVariant[] variants, L2FlagBoxParent[] spot, L2System sys,
                         string visitKey, string target)
        {
            _gate = gate;
            _variants = variants;
            _spot = spot;
            _sys = sys;
            _visitKey = visitKey;
            _target = target;
            Refresh();
        }

        private void Update() => Refresh();

        private void Refresh()
        {
            if (_gate == null || _sys == null) return;
            int sta = Sta(_gate);
            if (sta != 0 && _lastSta == 0)
            {
                NpcDoorManager.MarkVisited(_visitKey);
                NpcDoorManager.ReportEdge(_visitKey, _target);
            }
            _lastSta = sta;
            if (sta != 0) return; // mid-visit

            RuntimeVariant pick = null;
            if (NpcDoorManager.Check(_sys, _spot))
            {
                foreach (RuntimeVariant v in _variants)
                {
                    if (NpcDoorManager.Check(_sys, v.Start)) { pick = v; break; }
                }
            }

            if (pick != _current && pick != null)
            {
                _gate.sheetName = pick.Sheet;
                _gate.bgmNo = pick.Bgm;
                _gate.isKataribe = pick.Kataribe;
                _gate.GateHeight = pick.Height;
                if (pick.AnimeMain != null) _gate.Anime_Main = pick.AnimeMain;
                if (pick.AnimeSub != null) _gate.Anime_Sub = pick.AnimeSub;
            }
            _current = pick;
            _gate.GateWidth = pick != null ? pick.Width : 0f;
        }
    }

    /// <summary>
    /// Stands in for a moved fieldEventMode talk gate's L2TaskShadow: the gate is only
    /// enterable (and so only auto-starts its dialog) while its start condition passes.
    /// Width only matters while the gate is idle, so this never cuts a running event.
    /// </summary>
    internal class NpcEventTalkGate : MonoBehaviour
    {
        private ShopGateScript _gate;
        private float _width;
        private L2FlagBoxParent[] _start;
        private L2System _sys;

        public void Init(ShopGateScript gate, float width, L2FlagBoxParent[] start, L2System sys)
        {
            _gate = gate; _width = width; _start = start; _sys = sys;
        }

        private void Update()
        {
            if (_gate == null || _sys == null) return;
            _gate.GateWidth = NpcDoorManager.Check(_sys, _start) ? _width : 0f;
        }
    }

    /// <summary>
    /// Closes a door-spot transport while its spot condition fails. AnchorGateZ copies
    /// GateWidth into its hit rect only in Start (updateGateRect moves x/y/height, never
    /// width), so GateWidth alone would leave the transport open: on the DF turnShop the
    /// Brokkr transport then fired on Eitri's side, over Eitri's room.
    /// </summary>
    internal class NpcSpotGate : MonoBehaviour
    {
        private static readonly AccessTools.FieldRef<AnchorGateZ, Rect> GateRect =
            AccessTools.FieldRefAccess<AnchorGateZ, Rect>("myRect");

        private AnchorGateZ _gate;
        private float _width;
        private L2FlagBoxParent[] _spot;
        private L2System _sys;

        public void Init(AnchorGateZ gate, float width, L2FlagBoxParent[] spot, L2System sys)
        {
            _gate = gate; _width = width; _spot = spot; _sys = sys;
        }

        private void Update()
        {
            if (_gate == null || _sys == null) return;
            float w = NpcDoorManager.Check(_sys, _spot) ? _width : 0f;
            _gate.GateWidth = w;
            GateRect(_gate).width = w;
        }
    }

    /// <summary>
    /// Stands in for a moved glossary chip's L2TaskShadow: activates the chip on the
    /// rising edge of its existence condition (the NPC's talker flag) and hides it on
    /// the falling edge, mirroring L2TaskShadow.live(). Lives on its own GameObject
    /// because the chip itself is inactive most of the time.
    /// </summary>
    internal class NpcChipGate : MonoBehaviour
    {
        private MonsterChipScript _chip;
        private L2FlagBoxParent[] _exist;
        private L2System _sys;
        private bool _checkF = true;
        private bool _started;

        public void Init(MonsterChipScript chip, L2FlagBoxParent[] exist, L2System sys)
        {
            _chip = chip; _exist = exist; _sys = sys;
        }

        private void Update()
        {
            if (_chip == null || _sys == null) return;

            if (NpcDoorManager.Check(_sys, _exist))
            {
                if (!_checkF) return;
                _checkF = false;
                _chip.gameObject.SetActive(true);
                if (!_started)
                {
                    _started = true; // Start() registers the task on first activation
                    return;
                }
                if (!_chip.isInitEnd()) _chip.InitFarst();
                _chip.shadowVisble();
                _chip.pause(3);
            }
            else
            {
                if (!_checkF && _started)
                {
                    _chip.shadowHide();
                    _chip.pause(2);
                    _chip.gameObject.SetActive(false);
                }
                _checkF = true;
            }
        }
    }

    /// <summary>Marks a door spot visited when the player enters one of its vanilla NPC gates.</summary>
    internal class NpcVisitWatcher : MonoBehaviour
    {
        private static readonly AccessTools.FieldRef<ShopGateScript, int> Sta =
            AccessTools.FieldRefAccess<ShopGateScript, int>("sta");

        private ShopGateScript _gate;
        private string _key;
        private string _target;
        private int _lastSta;

        public void Init(ShopGateScript gate, string key, string target) { _gate = gate; _key = key; _target = target; }

        private void Update()
        {
            if (_gate == null) return;
            int sta = Sta(_gate);
            if (sta != 0 && _lastSta == 0)
            {
                NpcDoorManager.MarkVisited(_key);
                NpcDoorManager.ReportEdge(_key, _target);
                Destroy(this);
                return;
            }
            _lastSta = sta;
        }
    }

    /// <summary>
    /// World-space "?" over an unvisited shuffled NPC door spot. Only shown while a
    /// door actually stands there (story variant live / spot condition true), and
    /// removed for good once the spot is visited.
    ///
    /// Drawn as a pixel-art SpriteRenderer, the same way the glossary door logo is,
    /// so it sorts behind the player (a font TextMesh's GUI/Text shader drew on top).
    /// </summary>
    internal class NpcMysteryMarker : MonoBehaviour
    {
        private const float Height = 10f; // world units, a touch taller than the 8-unit glossary logo

        // 8x10 glyph, top row first; '#' = fill. A 1px dark outline is added around it.
        private static readonly string[] Glyph =
        {
            "..####..",
            ".##..##.",
            ".##..##.",
            ".....##.",
            "....##..",
            "...##...",
            "...##...",
            "........",
            "...##...",
            "...##...",
        };

        private static Sprite _sprite;

        private string _key;
        private Func<bool> _isOpen;
        private SpriteRenderer _renderer;

        public void Init(string key, Func<bool> isOpen)
        {
            _key = key;
            _isOpen = isOpen;
            _renderer = gameObject.AddComponent<SpriteRenderer>();
            _renderer.sprite = GetSprite();
            _renderer.enabled = false;
        }

        private static Sprite GetSprite()
        {
            if (_sprite != null) return _sprite;

            int gw = Glyph[0].Length, gh = Glyph.Length;
            int w = gw + 2, h = gh + 2;
            var fill = new bool[w, h];
            for (int y = 0; y < gh; y++)
                for (int x = 0; x < gw; x++)
                    fill[x + 1, h - 2 - y] = Glyph[y][x] == '#'; // texture rows go bottom-up

            Color body = new Color(1f, 0.92f, 0.35f, 1f);
            Color edge = new Color(0.12f, 0.08f, 0.02f, 1f);
            var tex = new Texture2D(w, h, TextureFormat.ARGB32, false) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    Color c = Color.clear;
                    if (fill[x, y]) c = body;
                    else
                    {
                        for (int dy = -1; dy <= 1 && c.a == 0f; dy++)
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                int nx = x + dx, ny = y + dy;
                                if (nx >= 0 && ny >= 0 && nx < w && ny < h && fill[nx, ny]) { c = edge; break; }
                            }
                    }
                    tex.SetPixel(x, y, c);
                }
            }
            tex.Apply();
            _sprite = Sprite.Create(tex, new Rect(0, 0, w, h), new Vector2(0.5f, 0.5f), h / Height);
            return _sprite;
        }

        private void Update()
        {
            if (NpcDoorManager.IsVisited(_key))
            {
                Destroy(gameObject);
                return;
            }
            bool show = false;
            try { show = _isOpen == null || _isOpen(); }
            catch { show = false; }
            if (_renderer.enabled != show)
                _renderer.enabled = show;
        }
    }
}
