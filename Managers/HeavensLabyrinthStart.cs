using L2Base;
using UnityEngine;

namespace LaMulana2Archipelago.Managers
{
    /// <summary>
    /// Heaven's Labyrinth starting area (starting_area == AreaID.HL).
    ///
    /// Vanilla HL has no way out for a fresh file: the Four Pillars gate (D-1)
    /// wants Griffin/Glasya/Scylla/Arachne dead, and those only spawn once the
    /// C-4 terminal (13,12) is lit at rotation 1. The start therefore pre-sets:
    ///
    ///   (0,21)  HollyA9       HL grail tablet                       (GameFlagResetsPatch)
    ///   (13,3)  D0_gate       Four Pillars gate open                (new game)
    ///   (13,47) C1_drop       C-2 dais already weighted, pillar down (new game)
    ///   C-1 right side permanently under the high water            (every field09 load)
    ///   the Four Pillars gate's four boss locks hidden              (every field09 load)
    ///   D-3 side walls retracted, chandelier left up                 (every field09 load while Glasya lives)
    ///
    /// Rotation stays vanilla. The Mantra target adds 1 to (13,0) (0..7, odd =
    /// nebura spin) and (13,45) (0..3), and every scene's fieldChecker/f09/Off
    /// zeroes both once the player is outside HL, so a rotation stamp would not
    /// survive a revisit. Instead we lift the one thing the start needs out of
    /// the rotation: C-1 (scene room C0) has four layout variants, each a
    /// roomseter whose AnimatorStopper.shdowtask is an L2TaskShadow in
    /// sharedassets11 that SetActive()s it on (13,45)==N:
    ///   roomset0 → roomseterEven   water_sL + water_sR (low)
    ///   roomset1 → roomseterAngel  water_oL (high left) + water_sR
    ///   roomset2 → roomseterEven2  no water
    ///   roomset3 → roomseterEvel   water_sL + water_oR (high right)
    /// water_oR is re-parented onto C0 so no shadow can hide it, and the
    /// now-submerged low right water (water_sR) in Even/Angel is switched off.
    ///
    /// D-3: the walls belong to D2death (AnimatorController, Check (13,10)>=1,
    /// Action (13,10)=2, states D2death / D2deathOpen / D2deathEnd). Its End
    /// pose turns the turning pieces turPillerL/R (visual side walls) and drops
    /// the side colliders Cube/Cube (1), lowers the bronze f09pressR (1)/(2) by
    /// 32, swings the arms D2arm1/D2arm2 aside and hides the canopy halves
    /// D3L/D3R hanging from them, and hides D2break, the dark arch. We hold that
    /// pose minus the arms, canopy and arch while (13,10)==0 and
    /// hand the animator back the moment Glasya dies, so the vanilla
    /// D2deathOpen still breaks the chandelier and commits (13,10)=2.
    /// D2roomguarder (the side presses that close during the fight) and its
    /// PlayerHitArea trigger ((13,12)>=1 && (13,10)==0) are untouched.
    /// </summary>
    public static class HeavensLabyrinthStart
    {
        private const int Sheet = 13;
        private const int GateOpen = 3;        // D0_gate
        private const int GlasyaKill = 10;     // D2_roomguarder
        private const int PillarDrop = 47;     // C1_drop

        private const string C0Path = "BGScrollSystemBase/MainScrollLayer/Move Objects/C0";
        private const string D0Path = "BGScrollSystemBase/MainScrollLayer/Move Objects/D0";

        /// <summary>Called from GameFlagResetsPatch after fsys.allReset().</summary>
        public static void ApplyNewGameFlags(L2System sys)
        {
            sys.setFlagData(Sheet, GateOpen, 1);
            sys.setFlagData(Sheet, PillarDrop, 1);
            Plugin.Log.LogInfo("[HLStart] New game: Four Pillars gate open, C-2 pillar dropped.");
        }

        /// <summary>Called on every field09 load when the seed starts in HL.</summary>
        public static void ApplyScene(L2System sys)
        {
            MakeC1RightWaterPermanent();
            HideFourPillarsLocks();

            if (ReadFlag(sys, GlasyaKill) != 0)
                return; // vanilla D2death already owns the room

            foreach (AnimatorController controller in Object.FindObjectsOfType<AnimatorController>())
            {
                if (controller.name != "D2death") continue;
                var hold = controller.gameObject.GetComponent<D2WallsRetractedHold>()
                           ?? controller.gameObject.AddComponent<D2WallsRetractedHold>();
                hold.Init(sys);
                return;
            }
            Plugin.Log.LogWarning("[HLStart] D2death not found in field09; D-3 walls stay closed.");
        }

        private static void MakeC1RightWaterPermanent()
        {
            // GameObject.Find skips inactive objects, but C0 itself is never
            // hidden; Transform.Find below reaches inactive roomseters too.
            GameObject c0 = GameObject.Find(C0Path);
            if (c0 == null)
            {
                Plugin.Log.LogWarning("[HLStart] C0 not found in field09; C-1 water follows the rotation.");
                return;
            }

            Transform highRight = c0.transform.Find("roomseterEvel/water_oR");
            if (highRight == null)
            {
                Plugin.Log.LogWarning("[HLStart] roomseterEvel/water_oR not found; C-1 water follows the rotation.");
                return;
            }
            highRight.SetParent(c0.transform, true);
            highRight.gameObject.SetActive(true);

            foreach (string lowRight in new[] { "roomseterEven/water_sR", "roomseterAngel/water_sR" })
            {
                Transform t = c0.transform.Find(lowRight);
                if (t != null) t.gameObject.SetActive(false);
            }
            Plugin.Log.LogInfo("[HLStart] C-1 right water fixed high regardless of rotation.");
        }

        // The Four Pillars gate (D0/YugGateDoor) is open from the start, but its four
        // boss locks C0lock / (1) / (2) / (3) (Griffin (13,6), Glasya (13,10),
        // Scylla (13,15), Arachne (13,18)) would still be drawn over it until each
        // boss dies. They are pure visuals (AnimatorControllers, no actions).
        private static void HideFourPillarsLocks()
        {
            GameObject d0 = GameObject.Find(D0Path);
            if (d0 == null) return;
            foreach (string name in new[] { "C0lock", "C0lock (1)", "C0lock (2)", "C0lock (3)" })
            {
                Transform t = d0.transform.Find(name);
                if (t != null) t.gameObject.SetActive(false);
            }
        }

        internal static int ReadFlag(L2System sys, int flag)
        {
            short v = 0;
            sys.getFlag(Sheet, flag, ref v);
            return v;
        }

        /// <summary>
        /// Keeps D2death in its End pose (minus the chandelier) with its
        /// Animator parked, until Glasya Labolas's kill flag goes up.
        /// </summary>
        private sealed class D2WallsRetractedHold : MonoBehaviour
        {
            private L2System sys;
            private Animator animator;
            private AnimationClip endClip;
            private bool released;

            // The green canopy ("chandelier") is D3L/D3R (frill texture, f09map_e
            // (4,6)-(128,52)) hanging from the arms D2arm1/D2arm2 and mirrors; the End
            // pose swings the arms out, turns D3L/D3R and hides them. Arms and D3L/D3R
            // keep their authored transforms and D3L/D3R stay on. The side walls are the turning pieces
            // turPillerL/R (visual, they DO take the End pose) plus the Cube /
            // Cube (1) colliders beside them.
            private static readonly string[] CanopyParts =
            {
                "D2arm1", "D2arm1/D2arm2", "D2arm1/D2arm2/D3L",
                "D2arm1 (1)", "D2arm1 (1)/D2arm2 (1)", "D2arm1 (1)/D2arm2 (1)/D3R",
            };
            private readonly System.Collections.Generic.Dictionary<string, Pose3> canopyPose =
                new System.Collections.Generic.Dictionary<string, Pose3>();

            private struct Pose3
            {
                public Vector3 Position;
                public Quaternion Rotation;
                public Vector3 Scale;
            }

            public void Init(L2System system)
            {
                sys = system;
                animator = GetComponent<Animator>();

                // Authored pose, captured before anything samples the End clip.
                foreach (string path in CanopyParts)
                {
                    Transform t = transform.Find(path);
                    if (t != null)
                        canopyPose[path] = new Pose3 { Position = t.localPosition, Rotation = t.localRotation, Scale = t.localScale };
                }
                if (animator != null && animator.runtimeAnimatorController != null)
                {
                    foreach (AnimationClip clip in animator.runtimeAnimatorController.animationClips)
                        if (clip != null && clip.name == "D2deathEnd") { endClip = clip; break; }
                }
                if (endClip == null)
                    Plugin.Log.LogWarning("[HLStart] D2deathEnd clip not found; applying the explicit wall subset only.");

                if (animator != null)
                {
                    // speed 0 stops AnimatorController.animatorStopCheck from
                    // re-enabling a disabled Animator every frame.
                    animator.speed = 0f;
                    animator.enabled = false;
                }
                ApplyPose();
                Plugin.Log.LogInfo("[HLStart] D-3 side walls retracted (chandelier kept).");
            }

            private void LateUpdate()
            {
                if (released || sys == null) return;

                if (ReadFlag(sys, GlasyaKill) != 0)
                {
                    Release();
                    return;
                }

                // AnimatorController.Init / resetActionCharacter re-enable it and
                // Play(startState); its write-defaults would restore the walls.
                if (animator != null && animator.enabled)
                {
                    animator.speed = 0f;
                    animator.enabled = false;
                    ApplyPose();
                }
            }

            private void Release()
            {
                released = true;
                if (animator != null)
                {
                    animator.speed = 1f;
                    animator.enabled = true;
                }
                Plugin.Log.LogInfo("[HLStart] Glasya Labolas down; D2death animator handed back.");
                Destroy(this);
            }

            private void ApplyPose()
            {
                if (endClip != null)
                {
                    try { endClip.SampleAnimation(gameObject, 0f); }
                    catch (System.Exception ex)
                    {
                        Plugin.Log.LogWarning($"[HLStart] SampleAnimation(D2deathEnd) failed: {ex.Message}");
                    }
                }

                // Gameplay-relevant part of the D2deathEnd pose, applied explicitly
                // so the room is passable even if sampling did nothing.
                SetActive("Cube", false);
                SetActive("Cube (1)", false);
                SetLocalPosition("f09pressR (1)", new Vector3(-207.9f, -100f, 0f));
                SetLocalPosition("f09pressR (2)", new Vector3(208.1f, -60f, 0f));
                SetLocalPosition("turPillerL", new Vector3(-144f, -44f, 9f));
                SetLocalPosition("turPillerR", new Vector3(144f, -44f, 9f));

                // The canopy ("chandelier": arms + D3L/D3R) and the arch above it stay
                // until Glasya is actually killed.
                foreach (var kv in canopyPose)
                {
                    Transform t = transform.Find(kv.Key);
                    if (t == null) continue;
                    t.localPosition = kv.Value.Position;
                    t.localRotation = kv.Value.Rotation;
                    t.localScale = kv.Value.Scale;
                }
                SetActive("D2arm1/D2arm2/D3L", true);
                SetActive("D2arm1 (1)/D2arm2 (1)/D3R", true);
                SetActive("D2break", true);
            }

            private void SetActive(string path, bool active)
            {
                Transform t = transform.Find(path);
                if (t != null && t.gameObject.activeSelf != active)
                    t.gameObject.SetActive(active);
            }

            private void SetLocalPosition(string path, Vector3 pos)
            {
                Transform t = transform.Find(path);
                if (t != null) t.localPosition = pos;
            }
        }
    }
}
