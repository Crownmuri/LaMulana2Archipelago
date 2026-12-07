using HarmonyLib;
using L2Base;
using L2Flag;
using LaMulana2RandomizerShared;
using LaMulana2Archipelago.Managers;
using UnityEngine;

namespace LaMulana2Archipelago.Patches
{
    /// <summary>
    /// Caps the HP change of an injected trap hit (see <see cref="TrapManager"/>).
    ///
    /// NewPlayer.hitCallBack only queues the damage into <c>hitdamege</c>; the
    /// player's own update applies it later through
    /// <c>sys.setPLayerHP(-hitdamege)</c>. TrapManager arms a short clamp window when
    /// it injects the hit, and the first negative HP change inside that window is
    /// rewritten: Divine Retribution leaves at least 1 HP, Knockback Trap takes none.
    /// </summary>
    [HarmonyPatch(typeof(L2System), nameof(L2System.setPLayerHP))]
    internal static class TrapHpClampPatch
    {
        static void Prefix(L2System __instance, ref int add)
        {
            TrapManager.ClampHpChange(__instance, ref add);
        }
    }

    /// <summary>
    /// Keeps the floor reading as ice while a Stinky Shoes trip is in progress.
    /// <c>checkFloorTag</c> re-derives <c>footCon</c> from the floor collider's tag
    /// every check; the SLIP state's slowdown uses <c>ice_ratio</c> only while
    /// <c>footCon == ICE</c>, so without this the trip would end with the normal
    /// floor's friction instead of sliding out like on an IceFloor.
    /// </summary>
    [HarmonyPatch(typeof(NewPlayer), "checkFloorTag")]
    internal static class TrapForceIceFloorPatch
    {
        static void Postfix(NewPlayer __instance)
        {
            if (TrapManager.ForceIce)
                TrapManager.ApplyIceFloor(__instance);
        }
    }

    /// <summary>
    /// Drops the FakeItem's own (1,12)=1 "conch wrong" write when TrapManager has
    /// just played the horn itself, so rooms with a WrongCall don't play it twice.
    /// </summary>
    [HarmonyPatch(typeof(L2FlagSystem), nameof(L2FlagSystem.setFlagData),
        new System.Type[] { typeof(int), typeof(int), typeof(short) })]
    internal static class TrapHornFlagSuppressPatch
    {
        static bool Prefix(int seet_no, int flag_no, short data)
            => !TrapManager.SuppressHornFlag(seet_no, flag_no, data);
    }

    /// <summary>
    /// Swaps our text into the bottom-right PopUpDialog line that
    /// TrapManager.ShowRemoteNotice opened (type 2, environment-alert icon).
    /// StartSwitch fills slot NextMesCount and then advances it, so the line is
    /// the one before the current NextMesCount.
    /// </summary>
    [HarmonyPatch(typeof(PopUpDialog), nameof(PopUpDialog.StartSwitch))]
    internal static class TrapNoticePopUpPatch
    {
        static void Prefix(PopUpDialog __instance, out int __state)
        {
            var t = Traverse.Create(__instance);
            int[] mess = t.Field("MessInt").GetValue<int[]>();
            // Only our call: type 2 with alert number 0 (no vanilla alert uses 0).
            __state = (mess != null && mess.Length > 1 && mess[0] == 2 && mess[1] == 0)
                ? t.Field("NextMesCount").GetValue<int>() : -1;
        }

        static void Postfix(PopUpDialog __instance, int __state)
        {
            if (__state < 0) return;
            string text = TrapManager.TakePendingNotice();
            if (text == null) return;
            try
            {
                var con = Traverse.Create(__instance).Field("con").GetValue();
                var texts = Traverse.Create(con).Field("PopUpDialog_Text").GetValue() as System.Array;
                var label = texts?.GetValue(__state);
                if (label != null) Traverse.Create(label).Property("text").SetValue(text);
            }
            catch (System.Exception ex)
            {
                Plugin.Log.LogWarning("[TRAP] notice text swap failed: " + ex.Message);
            }
        }
    }

    /// <summary>
    /// showItemSymbol re-enables an item's lights and replays its particles; keep
    /// an own-trap drop looking like a bare FakeItem.
    /// </summary>
    [HarmonyPatch(typeof(AbstractItemBase), "showItemSymbol")]
    internal static class TrapDropShowSymbolPatch
    {
        static void Postfix(AbstractItemBase __instance)
        {
            try
            {
                if (__instance != null
                    && TreasureBoxSpritePatch.TryGetApLocation(__instance, out LocationID loc)
                    && TrapManager.IsOwnTrapAt(loc))
                    TrapManager.StripGlow(__instance);
            }
            catch { }
        }
    }

    /// <summary>
    /// Stinky Shoes' forced walk: while TrapManager holds a direction, left/right
    /// read as that direction held and the opposite one released. NewPlayer's walk
    /// update derives move_type from getL2Keys(left/right), so she walks exactly as
    /// if the player were holding the key.
    /// </summary>
    [HarmonyPatch(typeof(L2System), nameof(L2System.getL2Keys))]
    internal static class TrapForcedWalkKeysPatch
    {
        static void Postfix(L2KEYS lk, KEYSTATE ks, ref bool __result)
        {
            int dir = TrapManager.ForcedWalkDir;
            if (dir == 0) return;
            if (lk != L2KEYS.left && lk != L2KEYS.right) return;

            bool held = (lk == L2KEYS.right) == (dir > 0);
            if (!held) { __result = false; return; }

            if (ks == KEYSTATE.NORMAL) __result = true;
            else if (ks == KEYSTATE.DOWN) __result = TrapManager.ForcedWalkFirstFrame;
        }
    }

    /// <summary>
    /// Re-strips own-trap drops every frame, in case anything re-enables a glow
    /// renderer, light or particle after the spawn-time strip. Cheap: only items
    /// StripGlow already handled are touched.
    /// </summary>
    [HarmonyPatch(typeof(AbstractItemBase), nameof(AbstractItemBase.groundFirst))]
    internal static class TrapDropKeepStrippedPatch
    {
        static void Postfix(AbstractItemBase __instance)
        {
            try
            {
                if (TrapManager.IsStripped(__instance))
                    TrapManager.StripGlow(__instance);
            }
            catch { }
        }
    }

    /// <summary>
    /// Claydoll suit + forced dash: the suit's dash animation has no frames
    /// (invisible), so dash requests become a sped-up walk. See TrapManager.SuitDashToWalk.
    /// </summary>
    [HarmonyPatch(typeof(L2Base.Charcter.PlayerAnimetion), nameof(L2Base.Charcter.PlayerAnimetion.setAnime))]
    internal static class TrapSuitDashAnimePatch
    {
        static void Prefix(ref L2Base.Charcter.PLAYERANIME a, ref float speed)
        {
            TrapManager.SuitDashToWalk(ref a, ref speed);
        }
    }
}
