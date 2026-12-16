using L2Flag;
using UnityEngine;

namespace LaMulana2Archipelago.Managers
{
    /// <summary>
    /// Eternal Prison starting areas: Gloom (AreaID.EPG, field14, grail (0,22),
    /// TabletH) and Doom (AreaID.EPDHel: the grail sub-area, field15, grail (0,23),
    /// TabletHB).
    ///
    /// Doom: the block beside the Hel grail (Move Object/B2/B2wall, an
    /// AnimatorController on (18,1)>=1 = trial finished) is shown in its solved
    /// position by clearing its conditions, without touching the trial flag.
    /// B2holy's shutters already open on the grail flag (0,23).
    ///
    /// Start shop: neither Prison field has a ShopGate to clone, so
    /// CreateStartingFieldObjects falls back to BTK's own f04-1e gate,
    /// harvested from field04 on the title (NpcDoorHarvester).
    /// </summary>
    public static class EternalPrisonStart
    {
        public const string ShopTemplateField = "field04";
        private const string ShopTemplateGate = "ShopGate (2)"; // BTK, sheet f04-1e

        /// <summary>BTK's harvested shop gate, or null if field04 isn't harvested yet.</summary>
        public static ShopGateScript GetShopTemplate()
        {
            NpcDoorHarvester.Gates.TryGetValue(ShopTemplateField + "|" + ShopTemplateGate, out ShopGateScript gate);
            return gate;
        }

        /// <summary>field15 load for a Doom start: B2wall already moved aside.</summary>
        public static void ApplyDoomScene()
        {
            foreach (AnimatorController controller in Object.FindObjectsOfType<AnimatorController>())
            {
                if (controller.name != "B2wall") continue;
                // Empty CheckFlags = always met (checkStartFlag), and empty finishFlags so
                // the finished state never resets. Runs before the controller's Init.
                controller.CheckFlags = new L2FlagBoxParent[0];
                controller.finishFlags = new L2FlagBoxParent[0];
                Plugin.Log.LogInfo("[EPStart] Doom: B2wall opened (Hel grail passage).");
                return;
            }
            Plugin.Log.LogWarning("[EPStart] B2wall not found in field15.");
        }
    }
}
