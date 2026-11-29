using System.Collections.Frozen;

namespace CombatSolver.HotKernel;

internal readonly record struct HotRelicCatalogEntry(
    HotRelicId Id,
    string Entry,
    HotHookMask HookMask,
    bool IsStateful,
    bool IsTracked,
    bool CanHealPlayer,
    bool CanGenerateUnknown);

/// <summary>
/// Static STS2 0.114.0 catalog covering all vanilla concrete relics with exact hook masks and capability flags.
/// </summary>
internal static class HotRelicCatalog
{
    public static readonly HotRelicCatalogEntry[] ById = BuildById();
    public static readonly FrozenDictionary<string, HotRelicId> IdByEntry = BuildIdByEntry();

    public static HotRelicId FindByEntry(string entry)
        => IdByEntry.TryGetValue(entry, out HotRelicId id) ? id : HotRelicId.None;

    public static ref readonly HotRelicCatalogEntry Get(HotRelicId id)
    {
        int idx = (int)id;
        return ref ById[(uint)idx < (uint)ById.Length ? idx : 0];
    }

    public static HotHookMask GetHookMask(string entry)
        => Get(FindByEntry(entry)).HookMask;

    private static FrozenDictionary<string, HotRelicId> BuildIdByEntry()
    {
        Dictionary<string, HotRelicId> map = new(ById.Length, StringComparer.Ordinal);
        for (int i = 1; i < ById.Length; i++)
            map[ById[i].Entry] = ById[i].Id;
        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static HotRelicCatalogEntry[] BuildById()
    {
        HotRelicCatalogEntry[] arr = new HotRelicCatalogEntry[(int)HotRelicId.Count];
        arr[(int)HotRelicId.Akabeko] = new(HotRelicId.Akabeko, "AKABEKO", HotHookMask.AfterSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.AlchemicalCoffer] = new(HotRelicId.AlchemicalCoffer, "ALCHEMICAL_COFFER", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.AmethystAubergine] = new(HotRelicId.AmethystAubergine, "AMETHYST_AUBERGINE", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.Anchor] = new(HotRelicId.Anchor, "ANCHOR", HotHookMask.BeforeSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.ArcaneScroll] = new(HotRelicId.ArcaneScroll, "ARCANE_SCROLL", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.ArchaicTooth] = new(HotRelicId.ArchaicTooth, "ARCHAIC_TOOTH", HotHookMask.None, false, false, false, false);
        // AfterEnergyReset runs directly via HotRelics.HandleAfterEnergyResetRelics (not AfterSideTurnStart).
        arr[(int)HotRelicId.ArtOfWar] = new(HotRelicId.ArtOfWar, "ART_OF_WAR", HotHookMask.AfterCardPlayed | HotHookMask.AfterTurnEnd | HotHookMask.AfterCombatEnd, true, false, false, false);
        arr[(int)HotRelicId.Astrolabe] = new(HotRelicId.Astrolabe, "ASTROLABE", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.BagOfMarbles] = new(HotRelicId.BagOfMarbles, "BAG_OF_MARBLES", HotHookMask.BeforeSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.BagOfPreparation] = new(HotRelicId.BagOfPreparation, "BAG_OF_PREPARATION", HotHookMask.ModifyHandDraw, false, false, false, false);
        arr[(int)HotRelicId.BathRobes] = new(HotRelicId.BathRobes, "BATH_ROBES", HotHookMask.BeforeSideTurnStart, false, false, true, false);
        arr[(int)HotRelicId.BathTowel] = new(HotRelicId.BathTowel, "BATH_TOWEL", HotHookMask.AfterSideTurnStart, false, false, true, false);
        arr[(int)HotRelicId.BeatingRemnant] = new(HotRelicId.BeatingRemnant, "BEATING_REMNANT", HotHookMask.ModifyDamageCap | HotHookMask.AfterDamageReceived | HotHookMask.BeforeSideTurnStart, false, true, false, false);
        arr[(int)HotRelicId.BeautifulBracelet] = new(HotRelicId.BeautifulBracelet, "BEAUTIFUL_BRACELET", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.Bellows] = new(HotRelicId.Bellows, "BELLOWS", HotHookMask.AfterSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.BeltBuckle] = new(HotRelicId.BeltBuckle, "BELT_BUCKLE", HotHookMask.BeforeSideTurnStart | HotHookMask.AfterCombatEnd | HotHookMask.AfterHpLost, true, false, false, false);
        arr[(int)HotRelicId.BigHat] = new(HotRelicId.BigHat, "BIG_HAT", HotHookMask.AfterSideTurnStart, false, false, false, true);
        arr[(int)HotRelicId.BigMushroom] = new(HotRelicId.BigMushroom, "BIG_MUSHROOM", HotHookMask.ModifyHandDraw, false, false, false, false);
        arr[(int)HotRelicId.BiiigHug] = new(HotRelicId.BiiigHug, "BIIIG_HUG", HotHookMask.AfterShuffle, false, false, false, false);
        arr[(int)HotRelicId.BingBong] = new(HotRelicId.BingBong, "BING_BONG", HotHookMask.AfterCardEnteredCombat, false, false, false, false);
        arr[(int)HotRelicId.BizarreLamp] = new(HotRelicId.BizarreLamp, "BIZARRE_LAMP", HotHookMask.BeforeHandDraw, false, false, false, false);
        arr[(int)HotRelicId.BlackBlood] = new(HotRelicId.BlackBlood, "BLACK_BLOOD", HotHookMask.AfterCombatEnd, false, false, true, false);
        arr[(int)HotRelicId.BlackStar] = new(HotRelicId.BlackStar, "BLACK_STAR", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.BlessedAntler] = new(HotRelicId.BlessedAntler, "BLESSED_ANTLER", HotHookMask.ModifyMaxEnergy | HotHookMask.BeforeHandDraw, false, false, false, false);
        arr[(int)HotRelicId.BloodSoakedRose] = new(HotRelicId.BloodSoakedRose, "BLOOD_SOAKED_ROSE", HotHookMask.ModifyMaxEnergy, false, false, false, false);
        arr[(int)HotRelicId.BloodVial] = new(HotRelicId.BloodVial, "BLOOD_VIAL", HotHookMask.AfterSideTurnStart, false, false, true, false);
        arr[(int)HotRelicId.BoneFlute] = new(HotRelicId.BoneFlute, "BONE_FLUTE", HotHookMask.AfterAttack, false, false, false, false);
        arr[(int)HotRelicId.BoneTea] = new(HotRelicId.BoneTea, "BONE_TEA", HotHookMask.AfterSideTurnStart, true, false, false, false);
        arr[(int)HotRelicId.BookOfFiveRings] = new(HotRelicId.BookOfFiveRings, "BOOK_OF_FIVE_RINGS", HotHookMask.AfterCardEnteredCombat, false, false, false, false);
        arr[(int)HotRelicId.BookRepairKnife] = new(HotRelicId.BookRepairKnife, "BOOK_REPAIR_KNIFE", HotHookMask.None, false, false, true, false);
        arr[(int)HotRelicId.Bookmark] = new(HotRelicId.Bookmark, "BOOKMARK", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.BoomingConch] = new(HotRelicId.BoomingConch, "BOOMING_CONCH", HotHookMask.ModifyHandDraw | HotHookMask.AfterSideTurnStart, false, false, false, false);
        // AfterEnergyResetLate runs directly via HotRelics.HandleAfterEnergyResetLateRelics (not AfterSideTurnStart).
        arr[(int)HotRelicId.BoundPhylactery] = new(HotRelicId.BoundPhylactery, "BOUND_PHYLACTERY", HotHookMask.BeforeSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.BowlerHat] = new(HotRelicId.BowlerHat, "BOWLER_HAT", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.Bread] = new(HotRelicId.Bread, "BREAD", HotHookMask.ModifyMaxEnergy | HotHookMask.AfterSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.BrilliantScarf] = new(HotRelicId.BrilliantScarf, "BRILLIANT_SCARF", HotHookMask.ModifyEnergyCost | HotHookMask.ModifyStarCost | HotHookMask.BeforeSideTurnStart | HotHookMask.AfterCardPlayed | HotHookMask.AfterCombatEnd, false, true, false, false);
        arr[(int)HotRelicId.Brimstone] = new(HotRelicId.Brimstone, "BRIMSTONE", HotHookMask.AfterSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.BronzeScales] = new(HotRelicId.BronzeScales, "BRONZE_SCALES", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.BurningBlood] = new(HotRelicId.BurningBlood, "BURNING_BLOOD", HotHookMask.AfterCombatEnd, false, false, true, false);
        arr[(int)HotRelicId.BurningSticks] = new(HotRelicId.BurningSticks, "BURNING_STICKS", HotHookMask.AfterCardExhausted | HotHookMask.AfterCombatEnd, false, true, false, false);
        arr[(int)HotRelicId.Byrdine] = new(HotRelicId.Byrdine, "BYRDINE", HotHookMask.BeforeSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.Byrdpip] = new(HotRelicId.Byrdpip, "BYRDPIP", HotHookMask.BeforeSideTurnStart | HotHookMask.AfterCardPlayed, true, false, false, false);
        arr[(int)HotRelicId.CallingBell] = new(HotRelicId.CallingBell, "CALLING_BELL", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.Candelabra] = new(HotRelicId.Candelabra, "CANDELABRA", HotHookMask.AfterSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.CaptainsWheel] = new(HotRelicId.CaptainsWheel, "CAPTAINS_WHEEL", HotHookMask.ShouldClearBlock, false, false, false, false);
        arr[(int)HotRelicId.Cauldron] = new(HotRelicId.Cauldron, "CAULDRON", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.CentennialPuzzle] = new(HotRelicId.CentennialPuzzle, "CENTENNIAL_PUZZLE", HotHookMask.AfterDamageReceived | HotHookMask.AfterCombatEnd, false, true, false, false);
        arr[(int)HotRelicId.Chandelier] = new(HotRelicId.Chandelier, "CHANDELIER", HotHookMask.AfterSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.CharonsAshes] = new(HotRelicId.CharonsAshes, "CHARONS_ASHES", HotHookMask.AfterCardExhausted, false, false, false, false);
        arr[(int)HotRelicId.ChemicalX] = new(HotRelicId.ChemicalX, "CHEMICAL_X", HotHookMask.BeforeCardPlayed | HotHookMask.ModifyCardPlayCount, false, false, false, false);
        arr[(int)HotRelicId.ChoicesParadox] = new(HotRelicId.ChoicesParadox, "CHOICES_PARADOX", HotHookMask.AfterSideTurnStart, false, false, false, true);
        arr[(int)HotRelicId.ChosenCheese] = new(HotRelicId.ChosenCheese, "CHOSEN_CHEESE", HotHookMask.AfterCombatEnd, false, false, false, false);
        arr[(int)HotRelicId.Circlet] = new(HotRelicId.Circlet, "CIRCLET", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.Claws] = new(HotRelicId.Claws, "CLAWS", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.CloakClasp] = new(HotRelicId.CloakClasp, "CLOAK_CLASP", HotHookMask.BeforeTurnEnd, false, false, false, false);
        arr[(int)HotRelicId.ConductorsBaton] = new(HotRelicId.ConductorsBaton, "CONDUCTORS_BATON", HotHookMask.BeforeSideTurnStart | HotHookMask.AfterCardPlayed, true, false, false, false);
        arr[(int)HotRelicId.CrackedCore] = new(HotRelicId.CrackedCore, "CRACKED_CORE", HotHookMask.BeforeSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.Crossbow] = new(HotRelicId.Crossbow, "CROSSBOW", HotHookMask.AfterSideTurnStart, false, false, false, true);
        arr[(int)HotRelicId.CursedPearl] = new(HotRelicId.CursedPearl, "CURSED_PEARL", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.DarkstonePeriapt] = new(HotRelicId.DarkstonePeriapt, "DARKSTONE_PERIAPT", HotHookMask.AfterCardEnteredCombat, false, false, false, false);
        arr[(int)HotRelicId.DataDisk] = new(HotRelicId.DataDisk, "DATA_DISK", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.DaughterOfTheWind] = new(HotRelicId.DaughterOfTheWind, "DAUGHTER_OF_THE_WIND", HotHookMask.AfterCardPlayed, false, false, false, false);
        // BeforeCombatStart fills open potion slots before Turn 1 root; realized potions are baked into RootState.Potions.
        arr[(int)HotRelicId.DelicateFrond] = new(HotRelicId.DelicateFrond, "DELICATE_FROND", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.DemonTongue] = new(HotRelicId.DemonTongue, "DEMON_TONGUE", HotHookMask.AfterDamageReceived | HotHookMask.BeforeSideTurnStart, false, true, true, false);
        arr[(int)HotRelicId.DiamondDiadem] = new(HotRelicId.DiamondDiadem, "DIAMOND_DIADEM", HotHookMask.AfterSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.DingyRug] = new(HotRelicId.DingyRug, "DINGY_RUG", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.DistinguishedCape] = new(HotRelicId.DistinguishedCape, "DISTINGUISHED_CAPE", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.DivineDestiny] = new(HotRelicId.DivineDestiny, "DIVINE_DESTINY", HotHookMask.AfterSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.DivineRight] = new(HotRelicId.DivineRight, "DIVINE_RIGHT", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.DollysMirror] = new(HotRelicId.DollysMirror, "DOLLYS_MIRROR", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.DowsingRod] = new(HotRelicId.DowsingRod, "DOWSING_ROD", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.DragonFruit] = new(HotRelicId.DragonFruit, "DRAGON_FRUIT", HotHookMask.AfterHpLost, false, false, false, false);
        arr[(int)HotRelicId.DreamCatcher] = new(HotRelicId.DreamCatcher, "DREAM_CATCHER", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.Driftwood] = new(HotRelicId.Driftwood, "DRIFTWOOD", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.DustyTome] = new(HotRelicId.DustyTome, "DUSTY_TOME", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.Ectoplasm] = new(HotRelicId.Ectoplasm, "ECTOPLASM", HotHookMask.ModifyMaxEnergy, false, false, false, false);
        arr[(int)HotRelicId.ElectricShrymp] = new(HotRelicId.ElectricShrymp, "ELECTRIC_SHRYMP", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.EmberTea] = new(HotRelicId.EmberTea, "EMBER_TEA", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.EmotionChip] = new(HotRelicId.EmotionChip, "EMOTION_CHIP", HotHookMask.AfterDamageReceived | HotHookMask.AfterCombatEnd, true, false, false, false);
        arr[(int)HotRelicId.EmptyCage] = new(HotRelicId.EmptyCage, "EMPTY_CAGE", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.EternalFeather] = new(HotRelicId.EternalFeather, "ETERNAL_FEATHER", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.ExerciseMat] = new(HotRelicId.ExerciseMat, "EXERCISE_MAT", HotHookMask.AfterSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.FakeAnchor] = new(HotRelicId.FakeAnchor, "FAKE_ANCHOR", HotHookMask.BeforeSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.FakeBloodVial] = new(HotRelicId.FakeBloodVial, "FAKE_BLOOD_VIAL", HotHookMask.AfterSideTurnStart, false, false, true, false);
        arr[(int)HotRelicId.FakeHappyFlower] = new(HotRelicId.FakeHappyFlower, "FAKE_HAPPY_FLOWER", HotHookMask.BeforeSideTurnStart | HotHookMask.AfterPlayerTurnStartEarly | HotHookMask.AfterCombatEnd, true, false, false, false);
        arr[(int)HotRelicId.FakeLeesWaffle] = new(HotRelicId.FakeLeesWaffle, "FAKE_LEES_WAFFLE", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.FakeMango] = new(HotRelicId.FakeMango, "FAKE_MANGO", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.FakeMerchantsRug] = new(HotRelicId.FakeMerchantsRug, "FAKE_MERCHANTS_RUG", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.FakeOrichalcum] = new(HotRelicId.FakeOrichalcum, "FAKE_ORICHALCUM", HotHookMask.BeforeTurnEnd | HotHookMask.BeforeSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.FakeSneckoEye] = new(HotRelicId.FakeSneckoEye, "FAKE_SNECKO_EYE", HotHookMask.BeforeSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.FakeStrikeDummy] = new(HotRelicId.FakeStrikeDummy, "FAKE_STRIKE_DUMMY", HotHookMask.ModifyDamageAdditive, false, false, false, false);
        // AfterEnergyReset runs directly via HotRelics.HandleAfterEnergyResetRelics (not AfterSideTurnStart).
        arr[(int)HotRelicId.FakeVenerableTeaSet] = new(HotRelicId.FakeVenerableTeaSet, "FAKE_VENERABLE_TEA_SET", HotHookMask.None, true, false, false, false);
        arr[(int)HotRelicId.FencingManual] = new(HotRelicId.FencingManual, "FENCING_MANUAL", HotHookMask.AfterSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.Fertilizer] = new(HotRelicId.Fertilizer, "FERTILIZER", HotHookMask.AfterCardGenerated, false, false, false, false);
        arr[(int)HotRelicId.FestivePopper] = new(HotRelicId.FestivePopper, "FESTIVE_POPPER", HotHookMask.AfterSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.Fiddle] = new(HotRelicId.Fiddle, "FIDDLE", HotHookMask.ModifyHandDraw | HotHookMask.ShouldDraw, false, false, false, false);
        arr[(int)HotRelicId.FishingRod] = new(HotRelicId.FishingRod, "FISHING_ROD", HotHookMask.AfterCombatEnd, false, false, false, false);
        arr[(int)HotRelicId.ForgottenSoul] = new(HotRelicId.ForgottenSoul, "FORGOTTEN_SOUL", HotHookMask.AfterCardExhausted, false, false, false, false);
        arr[(int)HotRelicId.FragrantMushroom] = new(HotRelicId.FragrantMushroom, "FRAGRANT_MUSHROOM", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.FresnelLens] = new(HotRelicId.FresnelLens, "FRESNEL_LENS", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.FrozenEgg] = new(HotRelicId.FrozenEgg, "FROZEN_EGG", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.FuneraryMask] = new(HotRelicId.FuneraryMask, "FUNERARY_MASK", HotHookMask.BeforeHandDraw, false, false, false, false);
        arr[(int)HotRelicId.FurCoat] = new(HotRelicId.FurCoat, "FUR_COAT", HotHookMask.BeforeSideTurnStart | HotHookMask.AfterHpLost, false, false, false, false);
        arr[(int)HotRelicId.GalacticDust] = new(HotRelicId.GalacticDust, "GALACTIC_DUST", HotHookMask.AfterStarsSpent, true, false, false, false);
        arr[(int)HotRelicId.GamblingChip] = new(HotRelicId.GamblingChip, "GAMBLING_CHIP", HotHookMask.AfterSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.GamePiece] = new(HotRelicId.GamePiece, "GAME_PIECE", HotHookMask.AfterCardPlayed, false, false, false, false);
        arr[(int)HotRelicId.GhostSeed] = new(HotRelicId.GhostSeed, "GHOST_SEED", HotHookMask.AfterCardEnteredCombat, false, false, false, false);
        arr[(int)HotRelicId.Girya] = new(HotRelicId.Girya, "GIRYA", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.GlassEye] = new(HotRelicId.GlassEye, "GLASS_EYE", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.Glitter] = new(HotRelicId.Glitter, "GLITTER", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.GnarledHammer] = new(HotRelicId.GnarledHammer, "GNARLED_HAMMER", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.GoldPlatedCables] = new(HotRelicId.GoldPlatedCables, "GOLD_PLATED_CABLES", HotHookMask.AfterOrbChanneled, false, false, false, false);
        arr[(int)HotRelicId.GoldenCompass] = new(HotRelicId.GoldenCompass, "GOLDEN_COMPASS", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.GoldenPearl] = new(HotRelicId.GoldenPearl, "GOLDEN_PEARL", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.Gorget] = new(HotRelicId.Gorget, "GORGET", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.GremlinHorn] = new(HotRelicId.GremlinHorn, "GREMLIN_HORN", HotHookMask.AfterDeath, false, false, false, false);
        arr[(int)HotRelicId.HandDrill] = new(HotRelicId.HandDrill, "HAND_DRILL", HotHookMask.AfterBlockBroken, false, false, false, false);
        arr[(int)HotRelicId.HappyFlower] = new(HotRelicId.HappyFlower, "HAPPY_FLOWER", HotHookMask.BeforeSideTurnStart | HotHookMask.AfterPlayerTurnStartEarly | HotHookMask.AfterCombatEnd, true, false, false, false);
        arr[(int)HotRelicId.HeftyTablet] = new(HotRelicId.HeftyTablet, "HEFTY_TABLET", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.HelicalDart] = new(HotRelicId.HelicalDart, "HELICAL_DART", HotHookMask.AfterCardPlayed, false, false, false, false);
        arr[(int)HotRelicId.HistoryCourse] = new(HotRelicId.HistoryCourse, "HISTORY_COURSE", HotHookMask.AfterSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.HornCleat] = new(HotRelicId.HornCleat, "HORN_CLEAT", HotHookMask.ShouldClearBlock, false, false, false, false);
        arr[(int)HotRelicId.IceCream] = new(HotRelicId.IceCream, "ICE_CREAM", HotHookMask.BeforeSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.InfusedCore] = new(HotRelicId.InfusedCore, "INFUSED_CORE", HotHookMask.AfterSideTurnStart | HotHookMask.AfterOrbChanneled, false, false, false, false);
        arr[(int)HotRelicId.IntimidatingHelmet] = new(HotRelicId.IntimidatingHelmet, "INTIMIDATING_HELMET", HotHookMask.BeforeCardPlayed, false, false, false, false);
        arr[(int)HotRelicId.IronClub] = new(HotRelicId.IronClub, "IRON_CLUB", HotHookMask.AfterCardPlayed, false, true, false, false);
        arr[(int)HotRelicId.IvoryTile] = new(HotRelicId.IvoryTile, "IVORY_TILE", HotHookMask.AfterCardPlayed, false, false, false, false);
        arr[(int)HotRelicId.JeweledMask] = new(HotRelicId.JeweledMask, "JEWELED_MASK", HotHookMask.BeforeHandDraw, false, false, false, false);
        arr[(int)HotRelicId.JewelryBox] = new(HotRelicId.JewelryBox, "JEWELRY_BOX", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.JossPaper] = new(HotRelicId.JossPaper, "JOSS_PAPER", HotHookMask.AfterCardExhausted | HotHookMask.AfterTurnEnd | HotHookMask.AfterCombatEnd, false, true, false, false);
        arr[(int)HotRelicId.JuzuBracelet] = new(HotRelicId.JuzuBracelet, "JUZU_BRACELET", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.Kaleidoscope] = new(HotRelicId.Kaleidoscope, "KALEIDOSCOPE", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.Kifuda] = new(HotRelicId.Kifuda, "KIFUDA", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.Kunai] = new(HotRelicId.Kunai, "KUNAI", HotHookMask.BeforeSideTurnStart | HotHookMask.AfterCardPlayed | HotHookMask.AfterCombatEnd, false, true, false, false);
        arr[(int)HotRelicId.Kusarigama] = new(HotRelicId.Kusarigama, "KUSARIGAMA", HotHookMask.BeforeSideTurnStart | HotHookMask.AfterTurnEnd | HotHookMask.AfterCardPlayed | HotHookMask.AfterCombatEnd, false, true, false, false);
        arr[(int)HotRelicId.Lantern] = new(HotRelicId.Lantern, "LANTERN", HotHookMask.AfterSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.LargeCapsule] = new(HotRelicId.LargeCapsule, "LARGE_CAPSULE", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.LastingCandy] = new(HotRelicId.LastingCandy, "LASTING_CANDY", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.LavaLamp] = new(HotRelicId.LavaLamp, "LAVA_LAMP", HotHookMask.AfterDamageReceived, false, false, false, false);
        arr[(int)HotRelicId.LavaRock] = new(HotRelicId.LavaRock, "LAVA_ROCK", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.LeadPaperweight] = new(HotRelicId.LeadPaperweight, "LEAD_PAPERWEIGHT", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.LeafyPoultice] = new(HotRelicId.LeafyPoultice, "LEAFY_POULTICE", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.LeesWaffle] = new(HotRelicId.LeesWaffle, "LEES_WAFFLE", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.LetterOpener] = new(HotRelicId.LetterOpener, "LETTER_OPENER", HotHookMask.BeforeSideTurnStart | HotHookMask.AfterSideTurnStart | HotHookMask.AfterCardPlayed | HotHookMask.AfterCombatEnd, false, true, false, false);
        arr[(int)HotRelicId.LizardTail] = new(HotRelicId.LizardTail, "LIZARD_TAIL", HotHookMask.ShouldDie, false, true, true, false);
        arr[(int)HotRelicId.LoomingFruit] = new(HotRelicId.LoomingFruit, "LOOMING_FRUIT", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.LordsParasol] = new(HotRelicId.LordsParasol, "LORDS_PARASOL", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.LostCoffer] = new(HotRelicId.LostCoffer, "LOST_COFFER", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.LostWisp] = new(HotRelicId.LostWisp, "LOST_WISP", HotHookMask.AfterCardPlayed, false, false, false, false);
        arr[(int)HotRelicId.LuckyFysh] = new(HotRelicId.LuckyFysh, "LUCKY_FYSH", HotHookMask.AfterCardEnteredCombat, false, false, false, false);
        arr[(int)HotRelicId.LunarPastry] = new(HotRelicId.LunarPastry, "LUNAR_PASTRY", HotHookMask.AfterTurnEnd, false, false, false, false);
        arr[(int)HotRelicId.Mango] = new(HotRelicId.Mango, "MANGO", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.MassiveScroll] = new(HotRelicId.MassiveScroll, "MASSIVE_SCROLL", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.MawBank] = new(HotRelicId.MawBank, "MAW_BANK", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.MealTicket] = new(HotRelicId.MealTicket, "MEAL_TICKET", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.MeatCleaver] = new(HotRelicId.MeatCleaver, "MEAT_CLEAVER", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.MeatOnTheBone] = new(HotRelicId.MeatOnTheBone, "MEAT_ON_THE_BONE", HotHookMask.BeforeSideTurnStart | HotHookMask.AfterHpLost | HotHookMask.AfterCombatEnd, false, false, true, false);
        arr[(int)HotRelicId.MembershipCard] = new(HotRelicId.MembershipCard, "MEMBERSHIP_CARD", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.MercuryHourglass] = new(HotRelicId.MercuryHourglass, "MERCURY_HOURGLASS", HotHookMask.AfterSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.Metronome] = new(HotRelicId.Metronome, "METRONOME", HotHookMask.AfterOrbChanneled | HotHookMask.AfterCombatEnd, false, true, false, false);
        arr[(int)HotRelicId.MightyWings] = new(HotRelicId.MightyWings, "MIGHTY_WINGS", HotHookMask.AfterDamageGiven, false, false, false, false);
        arr[(int)HotRelicId.MiniRegent] = new(HotRelicId.MiniRegent, "MINI_REGENT", HotHookMask.AfterStarsSpent | HotHookMask.BeforeSideTurnStart | HotHookMask.AfterCombatEnd, true, false, false, false);
        arr[(int)HotRelicId.MiniatureCannon] = new(HotRelicId.MiniatureCannon, "MINIATURE_CANNON", HotHookMask.ModifyDamageAdditive, false, false, false, false);
        arr[(int)HotRelicId.MiniatureTent] = new(HotRelicId.MiniatureTent, "MINIATURE_TENT", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.MoltenEgg] = new(HotRelicId.MoltenEgg, "MOLTEN_EGG", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.MrStruggles] = new(HotRelicId.MrStruggles, "MR_STRUGGLES", HotHookMask.AfterSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.MummifiedHand] = new(HotRelicId.MummifiedHand, "MUMMIFIED_HAND", HotHookMask.AfterCardPlayed, false, false, false, false);
        arr[(int)HotRelicId.MusicBox] = new(HotRelicId.MusicBox, "MUSIC_BOX", HotHookMask.BeforeCardPlayed | HotHookMask.AfterCardPlayed | HotHookMask.BeforeSideTurnStart | HotHookMask.AfterCombatEnd, false, true, false, false);
        arr[(int)HotRelicId.MysticLighter] = new(HotRelicId.MysticLighter, "MYSTIC_LIGHTER", HotHookMask.ModifyDamageAdditive, false, false, false, false);
        arr[(int)HotRelicId.NeowsBones] = new(HotRelicId.NeowsBones, "NEOWS_BONES", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.NeowsSacrifice] = new(HotRelicId.NeowsSacrifice, "NEOWS_SACRIFICE", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.NeowsTalisman] = new(HotRelicId.NeowsTalisman, "NEOWS_TALISMAN", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.NeowsTorment] = new(HotRelicId.NeowsTorment, "NEOWS_TORMENT", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.NewLeaf] = new(HotRelicId.NewLeaf, "NEW_LEAF", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.NinjaScroll] = new(HotRelicId.NinjaScroll, "NINJA_SCROLL", HotHookMask.BeforeHandDraw, false, false, false, false);
        arr[(int)HotRelicId.Nunchaku] = new(HotRelicId.Nunchaku, "NUNCHAKU", HotHookMask.AfterCardPlayed, false, true, false, false);
        arr[(int)HotRelicId.NutritiousOyster] = new(HotRelicId.NutritiousOyster, "NUTRITIOUS_OYSTER", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.NutritiousSoup] = new(HotRelicId.NutritiousSoup, "NUTRITIOUS_SOUP", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.ObsidianVice] = new(HotRelicId.ObsidianVice, "OBSIDIAN_VICE", HotHookMask.BeforeTurnEnd, false, false, false, false);
        arr[(int)HotRelicId.Ocarina] = new(HotRelicId.Ocarina, "OCARINA", HotHookMask.BeforeHandDraw, false, false, false, true);
        arr[(int)HotRelicId.OddlySmoothStone] = new(HotRelicId.OddlySmoothStone, "ODDLY_SMOOTH_STONE", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.OldCoin] = new(HotRelicId.OldCoin, "OLD_COIN", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.OrangeDough] = new(HotRelicId.OrangeDough, "ORANGE_DOUGH", HotHookMask.AfterSideTurnStart, false, false, false, true);
        arr[(int)HotRelicId.Orichalcum] = new(HotRelicId.Orichalcum, "ORICHALCUM", HotHookMask.BeforeTurnEnd | HotHookMask.BeforeSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.OrnamentalFan] = new(HotRelicId.OrnamentalFan, "ORNAMENTAL_FAN", HotHookMask.BeforeSideTurnStart | HotHookMask.AfterCardPlayed | HotHookMask.AfterCombatEnd, false, true, false, false);
        arr[(int)HotRelicId.Orrery] = new(HotRelicId.Orrery, "ORRERY", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.PaelsBlood] = new(HotRelicId.PaelsBlood, "PAELS_BLOOD", HotHookMask.ModifyHandDraw, false, false, false, false);
        arr[(int)HotRelicId.PaelsClaw] = new(HotRelicId.PaelsClaw, "PAELS_CLAW", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.PaelsEye] = new(HotRelicId.PaelsEye, "PAELS_EYE", HotHookMask.BeforeCardPlayed | HotHookMask.AfterSideTurnStart | HotHookMask.ShouldTakeExtraTurn | HotHookMask.BeforeTurnEnd | HotHookMask.AfterCombatEnd, true, false, false, false);
        arr[(int)HotRelicId.PaelsFlesh] = new(HotRelicId.PaelsFlesh, "PAELS_FLESH", HotHookMask.ModifyMaxEnergy | HotHookMask.BeforeSideTurnStart | HotHookMask.AfterSideTurnStart | HotHookMask.AfterCombatEnd, false, false, false, false);
        arr[(int)HotRelicId.PaelsGrowth] = new(HotRelicId.PaelsGrowth, "PAELS_GROWTH", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.PaelsHorn] = new(HotRelicId.PaelsHorn, "PAELS_HORN", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.PaelsLegion] = new(HotRelicId.PaelsLegion, "PAELS_LEGION", HotHookMask.BeforeSideTurnStart | HotHookMask.ModifyBlockMultiplicative | HotHookMask.AfterCardPlayed | HotHookMask.AfterSideTurnStart | HotHookMask.AfterCombatEnd, false, true, false, false);
        arr[(int)HotRelicId.PaelsTears] = new(HotRelicId.PaelsTears, "PAELS_TEARS", HotHookMask.BeforeTurnEnd | HotHookMask.AfterSideTurnStart | HotHookMask.AfterCombatEnd, true, false, false, false);
        arr[(int)HotRelicId.PaelsTooth] = new(HotRelicId.PaelsTooth, "PAELS_TOOTH", HotHookMask.AfterCombatEnd, false, false, false, false);
        arr[(int)HotRelicId.PaelsWing] = new(HotRelicId.PaelsWing, "PAELS_WING", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.PandorasBox] = new(HotRelicId.PandorasBox, "PANDORAS_BOX", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.Pantograph] = new(HotRelicId.Pantograph, "PANTOGRAPH", HotHookMask.BeforeSideTurnStart, false, false, true, false);
        arr[(int)HotRelicId.PaperKrane] = new(HotRelicId.PaperKrane, "PAPER_KRANE", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.PaperPhrog] = new(HotRelicId.PaperPhrog, "PAPER_PHROG", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.ParryingShield] = new(HotRelicId.ParryingShield, "PARRYING_SHIELD", HotHookMask.AfterTurnEnd, false, false, false, false);
        arr[(int)HotRelicId.Pear] = new(HotRelicId.Pear, "PEAR", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.PenNib] = new(HotRelicId.PenNib, "PEN_NIB", HotHookMask.ModifyDamageMultiplicative | HotHookMask.BeforeCardPlayed | HotHookMask.AfterCardPlayed, false, true, false, false);
        arr[(int)HotRelicId.Pendulum] = new(HotRelicId.Pendulum, "PENDULUM", HotHookMask.BeforeHandDraw | HotHookMask.ModifyHandDraw | HotHookMask.AfterCombatEnd, true, false, false, false);
        arr[(int)HotRelicId.Permafrost] = new(HotRelicId.Permafrost, "PERMAFROST", HotHookMask.AfterCardPlayed, false, true, false, false);
        arr[(int)HotRelicId.PetrifiedToad] = new(HotRelicId.PetrifiedToad, "PETRIFIED_TOAD", HotHookMask.BeforeSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.PhialHolster] = new(HotRelicId.PhialHolster, "PHIAL_HOLSTER", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.PhilosophersStone] = new(HotRelicId.PhilosophersStone, "PHILOSOPHERS_STONE", HotHookMask.ModifyMaxEnergy | HotHookMask.AfterHpLost, false, false, false, false);
        arr[(int)HotRelicId.PhylacteryUnbound] = new(HotRelicId.PhylacteryUnbound, "PHYLACTERY_UNBOUND", HotHookMask.BeforeSideTurnStart | HotHookMask.AfterSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.Planisphere] = new(HotRelicId.Planisphere, "PLANISPHERE", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.Pocketwatch] = new(HotRelicId.Pocketwatch, "POCKETWATCH", HotHookMask.AfterCardPlayed | HotHookMask.ModifyHandDraw | HotHookMask.BeforeSideTurnStart | HotHookMask.AfterSideTurnStart | HotHookMask.AfterCombatEnd, true, false, false, false);
        arr[(int)HotRelicId.PollinousCore] = new(HotRelicId.PollinousCore, "POLLINOUS_CORE", HotHookMask.BeforeHandDraw | HotHookMask.AfterCombatEnd | HotHookMask.ModifyHandDraw, true, false, false, false);
        arr[(int)HotRelicId.Pomander] = new(HotRelicId.Pomander, "POMANDER", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.PotionBelt] = new(HotRelicId.PotionBelt, "POTION_BELT", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.PowerCell] = new(HotRelicId.PowerCell, "POWER_CELL", HotHookMask.BeforeSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.PrayerWheel] = new(HotRelicId.PrayerWheel, "PRAYER_WHEEL", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.PrecariousShears] = new(HotRelicId.PrecariousShears, "PRECARIOUS_SHEARS", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.PreciseScissors] = new(HotRelicId.PreciseScissors, "PRECISE_SCISSORS", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.PreservedFog] = new(HotRelicId.PreservedFog, "PRESERVED_FOG", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.PrismaticGem] = new(HotRelicId.PrismaticGem, "PRISMATIC_GEM", HotHookMask.ModifyMaxEnergy, false, false, false, false);
        arr[(int)HotRelicId.PumpkinCandle] = new(HotRelicId.PumpkinCandle, "PUMPKIN_CANDLE", HotHookMask.ModifyMaxEnergy | HotHookMask.AfterCombatEnd, false, false, false, false);
        arr[(int)HotRelicId.PunchDagger] = new(HotRelicId.PunchDagger, "PUNCH_DAGGER", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.RadiantPearl] = new(HotRelicId.RadiantPearl, "RADIANT_PEARL", HotHookMask.BeforeHandDraw, false, false, false, false);
        arr[(int)HotRelicId.RainbowRing] = new(HotRelicId.RainbowRing, "RAINBOW_RING", HotHookMask.BeforeSideTurnStart | HotHookMask.AfterCardPlayed | HotHookMask.AfterCombatEnd, true, true, false, false);
        arr[(int)HotRelicId.RazorTooth] = new(HotRelicId.RazorTooth, "RAZOR_TOOTH", HotHookMask.AfterCardPlayed, false, false, false, false);
        arr[(int)HotRelicId.RedMask] = new(HotRelicId.RedMask, "RED_MASK", HotHookMask.BeforeSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.RedSkull] = new(HotRelicId.RedSkull, "RED_SKULL", HotHookMask.AfterCombatEnd | HotHookMask.AfterHpLost | HotHookMask.AfterHeal, true, false, false, false);
        arr[(int)HotRelicId.RegalPillow] = new(HotRelicId.RegalPillow, "REGAL_PILLOW", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.Regalite] = new(HotRelicId.Regalite, "REGALITE", HotHookMask.AfterCardGenerated | HotHookMask.BeforeSideTurnStart | HotHookMask.AfterCombatEnd, false, true, false, false);
        arr[(int)HotRelicId.ReptileTrinket] = new(HotRelicId.ReptileTrinket, "REPTILE_TRINKET", HotHookMask.AfterHpLost, false, false, false, false);
        arr[(int)HotRelicId.RingOfTheDrake] = new(HotRelicId.RingOfTheDrake, "RING_OF_THE_DRAKE", HotHookMask.ModifyHandDraw, false, false, false, false);
        arr[(int)HotRelicId.RingOfTheSnake] = new(HotRelicId.RingOfTheSnake, "RING_OF_THE_SNAKE", HotHookMask.ModifyHandDraw, false, false, false, false);
        arr[(int)HotRelicId.RingingTriangle] = new(HotRelicId.RingingTriangle, "RINGING_TRIANGLE", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.RippleBasin] = new(HotRelicId.RippleBasin, "RIPPLE_BASIN", HotHookMask.BeforeTurnEnd | HotHookMask.AfterCardPlayed | HotHookMask.BeforeSideTurnStart | HotHookMask.AfterCombatEnd, false, false, false, false);
        arr[(int)HotRelicId.RoyalPoison] = new(HotRelicId.RoyalPoison, "ROYAL_POISON", HotHookMask.AfterSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.RoyalStamp] = new(HotRelicId.RoyalStamp, "ROYAL_STAMP", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.RuinedHelmet] = new(HotRelicId.RuinedHelmet, "RUINED_HELMET", HotHookMask.BeforePowerAmountChanged | HotHookMask.AfterPowerAmountChanged | HotHookMask.AfterCombatEnd, true, false, false, false);
        arr[(int)HotRelicId.RunicCapacitor] = new(HotRelicId.RunicCapacitor, "RUNIC_CAPACITOR", HotHookMask.AfterSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.RunicPyramid] = new(HotRelicId.RunicPyramid, "RUNIC_PYRAMID", HotHookMask.BeforeTurnEnd, false, false, false, false);
        arr[(int)HotRelicId.Sai] = new(HotRelicId.Sai, "SAI", HotHookMask.AfterSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.SandCastle] = new(HotRelicId.SandCastle, "SAND_CASTLE", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.ScreamingFlagon] = new(HotRelicId.ScreamingFlagon, "SCREAMING_FLAGON", HotHookMask.BeforeTurnEnd, false, false, false, false);
        arr[(int)HotRelicId.ScrollBoxes] = new(HotRelicId.ScrollBoxes, "SCROLL_BOXES", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.SeaGlass] = new(HotRelicId.SeaGlass, "SEA_GLASS", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.SealOfGold] = new(HotRelicId.SealOfGold, "SEAL_OF_GOLD", HotHookMask.AfterSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.SelfFormingClay] = new(HotRelicId.SelfFormingClay, "SELF_FORMING_CLAY", HotHookMask.AfterDamageReceived, false, false, false, false);
        arr[(int)HotRelicId.SereTalon] = new(HotRelicId.SereTalon, "SERE_TALON", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.Shovel] = new(HotRelicId.Shovel, "SHOVEL", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.Shuriken] = new(HotRelicId.Shuriken, "SHURIKEN", HotHookMask.BeforeSideTurnStart | HotHookMask.AfterCardPlayed | HotHookMask.AfterCombatEnd, false, true, false, false);
        arr[(int)HotRelicId.SignetRing] = new(HotRelicId.SignetRing, "SIGNET_RING", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.SilkenTress] = new(HotRelicId.SilkenTress, "SILKEN_TRESS", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.SilverCrucible] = new(HotRelicId.SilverCrucible, "SILVER_CRUCIBLE", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.SlingOfCourage] = new(HotRelicId.SlingOfCourage, "SLING_OF_COURAGE", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.SmallCapsule] = new(HotRelicId.SmallCapsule, "SMALL_CAPSULE", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.SneckoEye] = new(HotRelicId.SneckoEye, "SNECKO_EYE", HotHookMask.BeforeSideTurnStart | HotHookMask.ModifyHandDraw, false, false, false, false);
        arr[(int)HotRelicId.SneckoSkull] = new(HotRelicId.SneckoSkull, "SNECKO_SKULL", HotHookMask.BeforePowerAmountChanged | HotHookMask.AfterPowerAmountChanged, false, false, false, false);
        arr[(int)HotRelicId.SongBow] = new(HotRelicId.SongBow, "SONG_BOW", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.Sozu] = new(HotRelicId.Sozu, "SOZU", HotHookMask.ModifyMaxEnergy, false, false, false, false);
        arr[(int)HotRelicId.SparklingRouge] = new(HotRelicId.SparklingRouge, "SPARKLING_ROUGE", HotHookMask.ShouldClearBlock, false, false, false, false);
        arr[(int)HotRelicId.SpikedGauntlets] = new(HotRelicId.SpikedGauntlets, "SPIKED_GAUNTLETS", HotHookMask.ModifyMaxEnergy | HotHookMask.ModifyEnergyCost, false, false, false, false);
        arr[(int)HotRelicId.StoneCalendar] = new(HotRelicId.StoneCalendar, "STONE_CALENDAR", HotHookMask.AfterSideTurnStart | HotHookMask.BeforeTurnEnd | HotHookMask.AfterCombatEnd, false, false, false, false);
        arr[(int)HotRelicId.StoneCracker] = new(HotRelicId.StoneCracker, "STONE_CRACKER", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.StoneHumidifier] = new(HotRelicId.StoneHumidifier, "STONE_HUMIDIFIER", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.Storybook] = new(HotRelicId.Storybook, "STORYBOOK", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.Storyteller] = new(HotRelicId.Storyteller, "STORYTELLER", HotHookMask.BeforeTurnEnd, false, false, false, false);
        arr[(int)HotRelicId.Strawberry] = new(HotRelicId.Strawberry, "STRAWBERRY", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.StrikeDummy] = new(HotRelicId.StrikeDummy, "STRIKE_DUMMY", HotHookMask.ModifyDamageAdditive, false, false, false, false);
        arr[(int)HotRelicId.SturdyClamp] = new(HotRelicId.SturdyClamp, "STURDY_CLAMP", HotHookMask.ShouldClearBlock, false, false, false, false);
        arr[(int)HotRelicId.SwordOfJade] = new(HotRelicId.SwordOfJade, "SWORD_OF_JADE", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.SwordOfStone] = new(HotRelicId.SwordOfStone, "SWORD_OF_STONE", HotHookMask.AfterCombatEnd, false, false, false, false);
        arr[(int)HotRelicId.SymbioticVirus] = new(HotRelicId.SymbioticVirus, "SYMBIOTIC_VIRUS", HotHookMask.AfterSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.TanxsWhistle] = new(HotRelicId.TanxsWhistle, "TANXS_WHISTLE", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.TeaOfDiscourtesy] = new(HotRelicId.TeaOfDiscourtesy, "TEA_OF_DISCOURTESY", HotHookMask.BeforeSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.TheAbacus] = new(HotRelicId.TheAbacus, "THE_ABACUS", HotHookMask.AfterShuffle, false, false, false, false);
        arr[(int)HotRelicId.TheBoot] = new(HotRelicId.TheBoot, "THE_BOOT", HotHookMask.ModifyDamageCap, false, false, false, false);
        arr[(int)HotRelicId.TheCourier] = new(HotRelicId.TheCourier, "THE_COURIER", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.ThrowingAxe] = new(HotRelicId.ThrowingAxe, "THROWING_AXE", HotHookMask.ModifyCardPlayCount | HotHookMask.AfterCombatEnd, false, true, false, false);
        arr[(int)HotRelicId.Thumbscrew] = new(HotRelicId.Thumbscrew, "THUMBSCREW", HotHookMask.ModifyCardPlayCount, false, false, false, false);
        arr[(int)HotRelicId.Tingsha] = new(HotRelicId.Tingsha, "TINGSHA", HotHookMask.AfterCardDiscarded, false, false, false, false);
        arr[(int)HotRelicId.TinyMailbox] = new(HotRelicId.TinyMailbox, "TINY_MAILBOX", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.ToastyMittens] = new(HotRelicId.ToastyMittens, "TOASTY_MITTENS", HotHookMask.AfterSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.Toolbox] = new(HotRelicId.Toolbox, "TOOLBOX", HotHookMask.BeforeHandDraw, false, false, false, true);
        arr[(int)HotRelicId.TormentousCollar] = new(HotRelicId.TormentousCollar, "TORMENTOUS_COLLAR", HotHookMask.BeforeSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.TouchOfOrobas] = new(HotRelicId.TouchOfOrobas, "TOUCH_OF_OROBAS", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.ToughBandages] = new(HotRelicId.ToughBandages, "TOUGH_BANDAGES", HotHookMask.AfterCardDiscarded, false, false, false, false);
        arr[(int)HotRelicId.ToxicEgg] = new(HotRelicId.ToxicEgg, "TOXIC_EGG", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.ToyBox] = new(HotRelicId.ToyBox, "TOY_BOX", HotHookMask.AfterCombatEnd, false, false, false, false);
        arr[(int)HotRelicId.TriBoomerang] = new(HotRelicId.TriBoomerang, "TRI_BOOMERANG", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.TungstenRod] = new(HotRelicId.TungstenRod, "TUNGSTEN_ROD", HotHookMask.ModifyDamageCap, false, false, false, false);
        arr[(int)HotRelicId.TuningFork] = new(HotRelicId.TuningFork, "TUNING_FORK", HotHookMask.AfterCardPlayed, false, true, false, false);
        arr[(int)HotRelicId.Twine] = new(HotRelicId.Twine, "TWINE", HotHookMask.BeforeAttack, false, false, false, false);
        arr[(int)HotRelicId.TwistedFunnel] = new(HotRelicId.TwistedFunnel, "TWISTED_FUNNEL", HotHookMask.BeforeSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.UnceasingTop] = new(HotRelicId.UnceasingTop, "UNCEASING_TOP", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.UndyingSigil] = new(HotRelicId.UndyingSigil, "UNDYING_SIGIL", HotHookMask.ModifyDamageMultiplicative, false, false, false, false);
        arr[(int)HotRelicId.UnsettlingLamp] = new(HotRelicId.UnsettlingLamp, "UNSETTLING_LAMP", HotHookMask.BeforeSideTurnStart | HotHookMask.BeforePowerAmountChanged | HotHookMask.AfterCardPlayed | HotHookMask.AfterCombatEnd, true, false, false, false);
        arr[(int)HotRelicId.Vajra] = new(HotRelicId.Vajra, "VAJRA", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.VakuuCardSelector] = new(HotRelicId.VakuuCardSelector, "VAKUU_CARD_SELECTOR", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.Vambrace] = new(HotRelicId.Vambrace, "VAMBRACE", HotHookMask.BeforeSideTurnStart | HotHookMask.ModifyBlockMultiplicative | HotHookMask.AfterCardPlayed | HotHookMask.AfterCombatEnd, false, true, false, false);
        arr[(int)HotRelicId.VelvetChoker] = new(HotRelicId.VelvetChoker, "VELVET_CHOKER", HotHookMask.ModifyMaxEnergy | HotHookMask.BeforeCardPlayed | HotHookMask.AfterCardPlayed | HotHookMask.AfterCombatEnd | HotHookMask.BeforeSideTurnStart, false, false, false, false);
        // AfterEnergyReset runs directly via HotRelics.HandleAfterEnergyResetRelics (not AfterSideTurnStart).
        arr[(int)HotRelicId.VenerableTeaSet] = new(HotRelicId.VenerableTeaSet, "VENERABLE_TEA_SET", HotHookMask.None, true, false, false, false);
        arr[(int)HotRelicId.VeryHotCocoa] = new(HotRelicId.VeryHotCocoa, "VERY_HOT_COCOA", HotHookMask.AfterSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.VexingPuzzlebox] = new(HotRelicId.VexingPuzzlebox, "VEXING_PUZZLEBOX", HotHookMask.AfterSideTurnStart, false, false, false, true);
        arr[(int)HotRelicId.VitruvianMinion] = new(HotRelicId.VitruvianMinion, "VITRUVIAN_MINION", HotHookMask.ModifyDamageMultiplicative | HotHookMask.ModifyBlockMultiplicative, false, false, false, false);
        arr[(int)HotRelicId.WarHammer] = new(HotRelicId.WarHammer, "WAR_HAMMER", HotHookMask.AfterCombatEnd, false, false, false, false);
        arr[(int)HotRelicId.WarPaint] = new(HotRelicId.WarPaint, "WAR_PAINT", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.Whetstone] = new(HotRelicId.Whetstone, "WHETSTONE", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.WhisperingEarring] = new(HotRelicId.WhisperingEarring, "WHISPERING_EARRING", HotHookMask.ModifyMaxEnergy | HotHookMask.AfterSideTurnStart, false, false, false, false);
        arr[(int)HotRelicId.WhiteBeastStatue] = new(HotRelicId.WhiteBeastStatue, "WHITE_BEAST_STATUE", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.WhiteStar] = new(HotRelicId.WhiteStar, "WHITE_STAR", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.WhittlingKnife] = new(HotRelicId.WhittlingKnife, "WHITTLING_KNIFE", HotHookMask.AfterShuffle, false, false, false, false);
        arr[(int)HotRelicId.WingCharm] = new(HotRelicId.WingCharm, "WING_CHARM", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.WingedBoots] = new(HotRelicId.WingedBoots, "WINGED_BOOTS", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.WongoCustomerAppreciationBadge] = new(HotRelicId.WongoCustomerAppreciationBadge, "WONGO_CUSTOMER_APPRECIATION_BADGE", HotHookMask.None, false, false, false, false);
        arr[(int)HotRelicId.WongosMysteryTicket] = new(HotRelicId.WongosMysteryTicket, "WONGOS_MYSTERY_TICKET", HotHookMask.AfterCombatEnd, false, false, false, false);
        arr[(int)HotRelicId.Wuppy] = new(HotRelicId.Wuppy, "WUPPY", HotHookMask.BeforeSideTurnStart | HotHookMask.AfterHpLost, true, false, false, false);
        arr[(int)HotRelicId.YummyCookie] = new(HotRelicId.YummyCookie, "YUMMY_COOKIE", HotHookMask.None, false, false, false, false);
        return arr;
    }
}
