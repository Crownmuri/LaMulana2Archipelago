namespace LaMulana2Archipelago.Managers
{
    /// <summary>
    /// Eternal Prison starting areas: Gloom (AreaID.EPG, field14, grail (0,22),
    /// TabletH) and Doom (AreaID.EPDHel: the grail sub-area, field15, grail (0,23),
    /// TabletHB).
    ///
    /// No equipment seal at the start: (18,0) stays 0, so the grail is free. The
    /// seal trial itself only runs when entered through the Vidofnir -> EP soul
    /// gate, whose gateFlags set (18,0)=1 as in vanilla, so nothing to adjust.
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
    }
}
