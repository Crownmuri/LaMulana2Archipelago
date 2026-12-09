using System.Collections.Generic;
using HarmonyLib;
using L2Flag;
using L2Task;

namespace LaMulana2Archipelago.Patches
{
    /// <summary>
    /// Keeps NPC doors and Gate of the Dead's Pepper switches working during
    /// the escape sequence.
    ///
    /// The game hides these objects with <c>L2TaskShadow</c>s, shared prefabs
    /// in the sharedassets files whose <c>startflag</c> includes
    /// <c>(3,95) "Escape" == 0</c>. When the start condition fails,
    /// <c>L2TaskShadow.live()</c> calls <c>SetActive(false)</c> on the child:
    ///   * about 75 <c>ShopGateScript</c> NPC/shop doors in every field use
    ///     "shop in escape", "f04 shopOn/Off", "mu tent*", "f06 fairyshop*", etc.;
    ///   * GotD's "f07 flipGate P" = <c>(11,24)==0 &amp; (3,95)==0</c> covers the
    ///     D4/C5 White Pedestal Pepper targets (<c>UsingItemTargetScript</c>), the
    ///     <c>F07FlipGate</c>s that switch to the M side (where the C0/D1 pedestals
    ///     live), trap floors, and most GotD doors;
    ///   * Annwfn's DLC Ixtab rematch ("f02 call IxtabEx"), the way to Eden.
    /// In a randomizer, NPCs, the Wedjat Gate route and Eden can hold checks the
    /// player still needs after the final boss, so escape must not lock them out.
    ///
    /// Fix: <c>L2TaskSystem.setSceneTask/setTask</c> clones the shadow prefab per
    /// object and attaches it with <c>setShadowObject</c>. Right after that, and
    /// before the clone's first <c>Farst()</c> reads <c>startflag</c>, we rebuild
    /// the clone's <c>startflag</c> without the <c>(3,95)==0</c> box. Every other
    /// condition (flip state, shop-variant switches, story gates) is kept. Only
    /// the per-object clone changes; the shared prefab is never touched.
    ///
    /// Box chains are folded left to right using each box's own <c>logic</c>, so
    /// a box is only removed from a pure-AND chain. A chain with any OR is left
    /// alone and logged. Removing every box leaves an empty BOX array, which
    /// <c>checkStartFlag</c> treats as always true.
    /// </summary>
    [HarmonyPatch(typeof(L2TaskSystemBase), nameof(L2TaskSystemBase.setShadowObject))]
    internal static class EscapeShadowPatch
    {
        private const int EscapeSheet = 3;
        private const int EscapeFlag = 95;

        /// <summary>
        /// Non-door shadows to un-gate, matched by prefab name (clones carry a
        /// "(Clone)" suffix, hence StartsWith).
        /// </summary>
        private static readonly string[] ShadowNames =
        {
            // GotD P side: White Pedestal Pepper targets (D4/C5), flip gates to
            // the M side (C0/D1 pedestals), trap floors, doors.
            "f07 flipGate P",
            // Annwfn DLC Ixtab rematch (IxtabEx, room E-3), the way to Eden:
            // (25,2)==1 & (25,13)==0 & (6,18)!=0 & (25,60)==0 & (3,95)==0.
            // Without this, a Heimdall kill during escape spawns the ladder but
            // never Ixtab. ("f02 call Ixtab", the original fight, has no escape box.)
            "f02 call IxtabEx",
        };

        static void Postfix(L2TaskSystemBase __instance, L2TaskShadow s_obj)
        {
            if (s_obj == null || s_obj.startflag == null || s_obj.startflag.Length == 0)
                return;

            bool isNpcDoor = __instance is ShopGateScript;
            if (!isNpcDoor && !MatchesShadowName(s_obj.name))
                return;

            try
            {
                if (TryStripEscapeGate(s_obj.startflag, out L2FlagBoxParent[] rebuilt))
                {
                    s_obj.startflag = rebuilt;
                    Plugin.Log.LogDebug(
                        $"[EscapeShadow] Dropped (3,95)==0 from '{s_obj.name}' for '{__instance.name}'");
                }
            }
            catch (System.Exception ex)
            {
                Plugin.Log.LogWarning(
                    $"[EscapeShadow] Failed on '{s_obj.name}' / '{__instance.name}': {ex.Message}");
            }
        }

        /// <summary>
        /// Builds a copy of <paramref name="parents"/> with every
        /// <c>(3,95) == 0</c> box removed. Returns false when there was nothing
        /// to remove, or when a chain uses OR and removal could change its meaning.
        /// </summary>
        private static bool TryStripEscapeGate(L2FlagBoxParent[] parents, out L2FlagBoxParent[] rebuilt)
        {
            rebuilt = null;
            bool changed = false;
            var outParents = new L2FlagBoxParent[parents.Length];

            for (int p = 0; p < parents.Length; p++)
            {
                L2FlagBoxParent src = parents[p];
                L2FlagBox[] boxes = src?.BOX;
                if (boxes == null || boxes.Length == 0)
                {
                    outParents[p] = src;
                    continue;
                }

                // Only the boxes the engine actually evaluates: box 0, then boxes
                // up to the first NON (checkStartFlag breaks there).
                int live = 1;
                bool pureAnd = true;
                for (int j = 1; j < boxes.Length; j++)
                {
                    if (boxes[j].logic == LOGIC.NON) break;
                    if (boxes[j].logic != LOGIC.AND) pureAnd = false;
                    live++;
                }

                var kept = new List<L2FlagBox>(live);
                bool removedHere = false;
                for (int j = 0; j < live; j++)
                {
                    if (IsEscapeOffGate(boxes[j])) { removedHere = true; continue; }
                    kept.Add(boxes[j]);
                }

                if (!removedHere)
                {
                    outParents[p] = src;
                    continue;
                }
                if (!pureAnd)
                {
                    Plugin.Log.LogWarning("[EscapeShadow] Escape gate inside an OR chain — left unchanged.");
                    outParents[p] = src;
                    continue;
                }

                // New box objects so nothing shared with the prefab is mutated.
                // Every join is AND; box 0's logic is ignored by the engine.
                var newBoxes = new L2FlagBox[kept.Count];
                for (int k = 0; k < kept.Count; k++)
                {
                    L2FlagBox b = kept[k];
                    newBoxes[k] = new L2FlagBox
                    {
                        seet_no1 = b.seet_no1, flag_no1 = b.flag_no1, comp = b.comp,
                        seet_no2 = b.seet_no2, flag_no2 = b.flag_no2,
                        logic = LOGIC.AND,
                    };
                }
                outParents[p] = new L2FlagBoxParent { BOX = newBoxes, logoc = src.logoc };
                changed = true;
            }

            if (changed) rebuilt = outParents;
            return changed;
        }

        private static bool MatchesShadowName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            foreach (string n in ShadowNames)
                if (name.StartsWith(n)) return true;
            return false;
        }

        /// <summary><c>(3,95) == 0</c> against a literal — "not in escape".</summary>
        private static bool IsEscapeOffGate(L2FlagBox b)
        {
            return b != null
                && b.seet_no1 == EscapeSheet && b.flag_no1 == EscapeFlag
                && b.comp == COMPARISON.Equal
                && b.seet_no2 < 0 && b.flag_no2 == 0;
        }
    }
}
