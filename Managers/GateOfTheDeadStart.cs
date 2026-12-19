using System.Collections.Generic;
using L2Base;
using L2Word;
using UnityEngine;

namespace LaMulana2Archipelago.Managers
{
    /// <summary>
    /// Gate of the Dead starting area (starting_area == AreaID.GotD).
    ///
    /// Vanilla GotD's only free exit is the Wedjat gate (F-5, scene room F4),
    /// and that opens on (11,16) F4_gate once all four white pedestals are
    /// used. Each pedestal sets its dais flag ((11,1)/(11,4)/(11,14)/(11,19))
    /// and adds 1 to (11,41) whiteLockC; FlagWatcherG1..4 turn (11,41)>=k into
    /// (11,36+k) whiteLock k, which plays gateclose k (light up, vanish).
    ///
    /// For this start the gate is open from the beginning and the four seals
    /// move to Aten-Ra's door in DSLM instead:
    ///   (0,19)  HollyA7   GotD grail tablet                        (new game)
    ///   (11,16) F4_gate   Wedjat gate open (both sides: DSLM D6 reads it too)
    ///   (11,42) yLadder   ladder under the gate already down
    ///   (11,15) F4_break  breakable wall below the gate already broken
    ///   gateclose1..4     hidden on the GotD gate                   (field07 load)
    ///   seals 1..4        drawn over every entrance to Aten-Ra A's room while (11,41) &lt; k
    ///                     (its DSLM door, or wherever NPC door shuffle put the room).
    ///                     The quads are GotD's own, cloned out of field07 by
    ///                     NpcDoorHarvester on the title screen.
    ///
    /// Aten-Ra's door (and any NPC-shuffle clone of it) cannot be entered while
    /// sealed (AtenRaSealGatePatch). It still needs the pedestals: its door script f11-4 starts the
    /// encounter only when (11,16)!=0 (and Horus (11,26) has been heard), which
    /// is now always true, so that check is retargeted to (11,41) &gt;= 4 — the
    /// pedestal count, written directly by the pedestals rather than by a
    /// room-local watcher. Amen (f07-1) goes silent on the same (11,16) and is
    /// retargeted the same way. (ExitDB also stamps (11,16) when a shuffled gate
    /// lands on the Wedjat gate, so without the retarget gate ER could already
    /// open Aten-Ra early.)
    /// </summary>
    public static class GateOfTheDeadStart
    {
        private const int Sheet = 11;
        private const int GateOpen = 16;      // F4_gate
        private const int PedestalCount = 41; // whiteLockC
        private const int Ladder = 42;        // yLadder
        private const int BreakableWall = 15; // F4_break, the wall below the gate

        private const string GotdGateRoom = "BGScrollSystemBase/MainScrollLayer/Move Objects/F4";

        // NPC room behind DSLM "TalkGate (4)" (NpcDoors.json AtenRaADoor → room AtenRaA).
        private const string AtenRaRoomId = "AtenRaA";
        public const string AtenRaSheet = "f11-4";

        /// <summary>True when the current seed starts in Gate of the Dead.</summary>
        public static bool Active =>
            SceneRandomizer.Instance != null && SceneRandomizer.Instance.IsRandomising
            && SceneRandomizer.Instance.StartingArea == LaMulana2RandomizerShared.AreaID.GotD;

        /// <summary>Aten-Ra's door stays shut until all four pedestals are used.</summary>
        public static bool AtenRaSealed(L2System sys)
        {
            short used = 0;
            sys.getFlag(Sheet, PedestalCount, ref used);
            return used < 4;
        }

        // Seal cluster centre above an entrance spot; the gate's own seal layout is
        // centred on YugGateDoor, which sits ~19 above the gate's floor anchor.
        private static readonly Vector3 SealClusterOffset = new Vector3(0f, 20f, 0f);
        private const float SealFaceZ = 1f; // behind Lumisa, like other synthetic world sprites

        // Seal k = gateclose k: world offset from the gate centre, read off
        // F4/gateclose k + its child mesh vs F4/YugGateDoor (56.1, 27).
        private static readonly Vector2[] SealOffsets =
        {
            new Vector2(-12.1f,   9f),   // gateclose1  winged figure 24x32
            new Vector2( 17.9f,   5f),   // gateclose2  cobra staff   12x32
            new Vector2(  5.9f, -10f),   // gateclose3  heart scarab  28x22
            new Vector2( -2.1f,   1f),   // gateclose4  wedjat eye    36x32
        };

        /// <summary>Called from GameFlagResetsPatch after fsys.allReset().</summary>
        public static void ApplyNewGameFlags(L2System sys)
        {
            sys.setFlagData(Sheet, GateOpen, 1);
            sys.setFlagData(Sheet, Ladder, 1);
            sys.setFlagData(Sheet, BreakableWall, 1);
            Plugin.Log.LogInfo("[GotDStart] New game: Wedjat gate open, ladder down, wall below it broken.");
        }

        /// <summary>field07 load: the seals no longer live on the gate.</summary>
        public static void ApplyGotdScene()
        {
            GameObject room = GameObject.Find(GotdGateRoom);
            if (room == null)
            {
                Plugin.Log.LogWarning("[GotDStart] F4 not found in field07; gate seals left in place.");
                return;
            }
            for (int k = 1; k <= 4; k++)
            {
                Transform seal = room.transform.Find("gateclose" + k);
                if (seal != null) seal.gameObject.SetActive(false);
            }
        }

        /// <summary>
        /// Every field load: put the outstanding seals over each entrance to
        /// Aten-Ra A's room in this field — its own DSLM door, or wherever NPC
        /// door shuffle placed the room (door spot or gate). Must run after
        /// ChangeEntrances, which registers rooms placed on gates.
        /// </summary>
        public static void ApplySeals(string field, L2System sys)
        {
            List<Vector3> entrances = NpcDoorManager.GetRoomEntrances(AtenRaRoomId, field);
            if (entrances.Count == 0) return;

            short used = 0;
            sys.getFlag(Sheet, PedestalCount, ref used);
            if (used >= 4) return;

            foreach (Vector3 entrance in entrances)
            {
                Vector3 centre = entrance + SealClusterOffset;
                int drawn = 0;
                for (int k = 1; k <= 4; k++)
                {
                    if (used >= k) continue;
                    GameObject template = NpcDoorHarvester.WedjatSeals[k - 1];
                    if (template == null)
                    {
                        Plugin.Log.LogWarning($"[GotDStart] Wedjat seal {k} not harvested yet; not drawn.");
                        continue;
                    }

                    // Instantiated without a parent: a root in the active (field)
                    // scene, active, carrying the quad's own Y-180 rotation.
                    GameObject seal = Object.Instantiate(template);
                    seal.name = "AP Wedjat Seal " + k;
                    seal.transform.rotation = template.transform.localRotation;
                    seal.transform.localScale = template.transform.localScale;
                    seal.transform.position = new Vector3(
                        centre.x + SealOffsets[k - 1].x, centre.y + SealOffsets[k - 1].y, 0f);
                    seal.SetActive(true);

                    // The quad's vertices sit 6.9 off its pivot in z; put the face itself
                    // at z=1 (behind the player, in front of the room background).
                    Renderer r = seal.GetComponent<Renderer>();
                    if (r != null)
                        seal.transform.position += new Vector3(0f, 0f, SealFaceZ - r.bounds.center.z);
                    drawn++;
                }
                Plugin.Log.LogInfo($"[GotDStart] {field}: {drawn} Wedjat seal(s) on Aten-Ra's entrance at ({entrance.x},{entrance.y}).");
            }
        }

        /// <summary>
        /// Start Shop Entrance box (SceneRandomizer.CreateStartingFieldObjects):
        /// hide it while the field is flipped. The flip (F07ReverseGate →
        /// BGScrollSystem.flipFieldVirtical) only scales the main layer to y = -1;
        /// the box is a scene root, so it would float over the mirrored room.
        /// </summary>
        public static void HideWhenFlipped(GameObject marker)
        {
            marker.AddComponent<FlipHiddenMarker>();
        }

        private class FlipHiddenMarker : MonoBehaviour
        {
            private SpriteRenderer spriteRenderer;
            private BGScrollSystem bgScroll;

            private void Awake()
            {
                spriteRenderer = GetComponent<SpriteRenderer>();
            }

            private void LateUpdate()
            {
                if (spriteRenderer == null) return;
                if (bgScroll == null)
                    bgScroll = FindObjectOfType<BGScrollSystem>();
                if (bgScroll == null || bgScroll.mainLayer == null) return;

                spriteRenderer.enabled = bgScroll.mainLayer.transform.localScale.y > 0f;
            }
        }

        /// <summary>
        /// One-time talk DB rewrite (SceneRandomizer.ChangeDialogueItems);
        /// WorldDataRestore puts the vanilla strings back between seeds.
        /// </summary>
        public static void RewriteTalkScripts(L2TalkDataBase talkDb)
        {
            Replace(talkDb, "f11-4", "firstTalk",
                "[@iff,11,16,=,0,f11-4,2nd]", "[@iff,11,41,&lt;,4,f11-4,2nd]");
            Replace(talkDb, "f07-1", "firstTalk",
                "[@iff,11,16,&gt;,0,f07-1,3rd]", "[@iff,11,41,&gt;,3,f07-1,3rd]");
        }

        private static void Replace(L2TalkDataBase db, string sheetName, string rowName, string from, string to)
        {
            int sheet = System.Array.IndexOf(db.seetName, sheetName);
            if (sheet < 0 || db.cellData[sheet] == null)
            {
                Plugin.Log.LogWarning($"[GotDStart] Talk sheet {sheetName} not found.");
                return;
            }
            string[][][] rows = db.cellData[sheet];
            for (int r = 0; r < rows.Length; r++)
            {
                if (rows[r] == null || rows[r].Length < 2 || rows[r][0]?[0] != rowName) continue;
                string script = rows[r][1][0];
                if (script == null || !script.Contains(from))
                {
                    Plugin.Log.LogWarning($"[GotDStart] {sheetName}/{rowName}: '{from}' not found; script unchanged.");
                    return;
                }
                rows[r][1][0] = script.Replace(from, to);
                Plugin.Log.LogInfo($"[GotDStart] {sheetName}/{rowName}: retargeted the Wedjat check to the pedestal count.");
                return;
            }
            Plugin.Log.LogWarning($"[GotDStart] {sheetName}: row {rowName} not found.");
        }
    }
}
