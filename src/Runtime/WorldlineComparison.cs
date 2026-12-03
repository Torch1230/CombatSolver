namespace CombatSolver;

internal enum WorldlineVerdict { Equivalent, Worsened, Improved, RescueVictory }
internal enum WorldlineWitnessKind { ReSearch, CombatVictory }

internal readonly record struct WorldlineValue(
    bool Won, int DeathSaveUseCount, int OutstandingStolen, bool ForfeitsGold,
    int NetPersistentHpDeltaCenti, int NetPotionOpportunityCostCenti,
    int ProjectedBattleHpLost, int ProjectedBattlePotionCount, int Turn)
{
    public long NetValueCenti => (long)NetPersistentHpDeltaCenti - NetPotionOpportunityCostCenti;
    public int PlayerHp { get; init; }
    public int PlayerMaxHp { get; init; }
    public int GrowthHpCredit { get; init; }
    public int RelicHpCredit { get; init; }
    public int RelicHealingHpCredit { get; init; }
    public int PostCombatRelicHeal { get; init; }
    public ushort OriginalPotionsUsedMask { get; init; }
    public int ExplicitPotionUses { get; init; }
}

internal sealed record WorldlineWitness(
    string SessionId, string AnchorCheckpointId, string CandidateCheckpointId,
    long PlayerDivergenceEvent, WorldlineWitnessKind Kind, int AnchorRootTurn, int CandidateRootTurn,
    WorldlineValue Anchor, WorldlineValue Candidate);

internal readonly record struct WorldlineLegacyHpLoss(
    string Kind, int Before, int After, int Reduction, int AdditionalPotionCount,
    int PotionHpCost, int PotionAdjustedHpReduction);

internal static class WorldlineComparison
{
    public static bool IsCompleteSearch(bool freshCSharp, bool stopped, bool completed,
        bool exactTerminal, int actionLimitTruncations)
        => freshCSharp && !stopped && completed && exactTerminal && actionLimitTruncations == 0;

    public static bool CanTighten(bool sameRoot, bool samePolicy, bool diverged, WorldlineVerdict verdict)
        => sameRoot && samePolicy && !diverged && verdict is WorldlineVerdict.Improved or WorldlineVerdict.RescueVictory;

    public static bool IsVictoryWitness(bool nativeVictory, bool simulatedVictory, bool playerSurvives)
        => nativeVictory && simulatedVictory && playerSurvives;

    public static WorldlineVerdict Compare(WorldlineValue anchor, WorldlineValue candidate,
        bool preserveResources)
    {
        if (!candidate.Won)
            return WorldlineVerdict.Worsened;
        if (!anchor.Won)
            return WorldlineVerdict.RescueVictory;

        int difference = anchor.DeathSaveUseCount.CompareTo(candidate.DeathSaveUseCount);
        if (difference == 0 && preserveResources)
        {
            difference = anchor.OutstandingStolen.CompareTo(candidate.OutstandingStolen);
            if (difference == 0)
                difference = anchor.ForfeitsGold.CompareTo(candidate.ForfeitsGold);
        }
        if (difference == 0)
            difference = candidate.NetValueCenti.CompareTo(anchor.NetValueCenti);
        return difference > 0 ? WorldlineVerdict.Improved
            : difference < 0 ? WorldlineVerdict.Worsened : WorldlineVerdict.Equivalent;
    }

    public static bool SatisfiesPotionConstraints(
        bool disabled, int explicitUses, int explicitForcedUses, int minimumUses,
        ushort explicitlyUsedRootBottles, ushort forcedRootBottles, ushort disabledRootBottles)
        => (!disabled || explicitUses == explicitForcedUses)
            && explicitUses >= minimumUses
            && (explicitlyUsedRootBottles & forcedRootBottles) == forcedRootBottles
            && (explicitlyUsedRootBottles & disabledRootBottles) == 0;

    public static WorldlineLegacyHpLoss LegacyHpLoss(WorldlineValue anchor, WorldlineValue candidate)
    {
        int reduction = anchor.ProjectedBattleHpLost - candidate.ProjectedBattleHpLost;
        int additional = Math.Max(0, candidate.ProjectedBattlePotionCount - anchor.ProjectedBattlePotionCount);
        int cost = 9 * additional;
        return new("manual_projection", anchor.ProjectedBattleHpLost, candidate.ProjectedBattleHpLost,
            reduction, additional, cost, reduction - cost);
    }

    public static object ToReportPayload(WorldlineWitness witness)
    {
        WorldlineValue anchor = witness.Anchor;
        WorldlineValue candidate = witness.Candidate;
        bool research = witness.Kind == WorldlineWitnessKind.ReSearch;
        long netDelta = candidate.NetValueCenti - anchor.NetValueCenti;
        long hpDelta = (long)candidate.NetPersistentHpDeltaCenti - anchor.NetPersistentHpDeltaCenti;
        long potionDelta = (long)candidate.NetPotionOpportunityCostCenti - anchor.NetPotionOpportunityCostCenti;
        // A verified preservation win can have a nonpositive economic delta.
        bool hasResourceTradeoff = netDelta <= 0 || hpDelta < 0 || potionDelta > 0
            || candidate.DeathSaveUseCount > anchor.DeathSaveUseCount
            || candidate.OutstandingStolen > anchor.OutstandingStolen
            || (!anchor.ForfeitsGold && candidate.ForfeitsGold)
            || candidate.PlayerHp + candidate.PostCombatRelicHeal < anchor.PlayerHp + anchor.PostCombatRelicHeal
            || candidate.PlayerMaxHp < anchor.PlayerMaxHp
            || candidate.GrowthHpCredit < anchor.GrowthHpCredit
            || candidate.RelicHpCredit < anchor.RelicHpCredit
            || candidate.RelicHealingHpCredit < anchor.RelicHealingHpCredit;
        return new
        {
            comparisonVersion = 2,
            trigger = research ? "ManualResearch" : "ActualVictory",
            verdict = netDelta > 0 ? "Improved" : "ResourceTrade",
            anchorCheckpointId = witness.AnchorCheckpointId,
            currentCheckpointId = witness.CandidateCheckpointId,
            anchorTurnNumber = witness.AnchorRootTurn,
            currentTurnNumber = witness.CandidateRootTurn,
            anchorEngine = "csharp",
            currentEngine = research ? "csharp" : null,
            hasResourceTradeoff,
            pureParetoDominance = !hasResourceTradeoff,
            prefixParityVerified = true,
            playerDivergenceEvent = witness.PlayerDivergenceEvent,
            deltas = new
            {
                netEconomicValueCenti = netDelta,
                netPersistentHpCenti = hpDelta,
                netPotionOpportunityCostCenti = potionDelta,
                rawHpLossReduction = anchor.ProjectedBattleHpLost - candidate.ProjectedBattleHpLost,
            },
            anchor = RoutePayload(anchor),
            candidate = RoutePayload(candidate),
        };
    }

    private static object RoutePayload(WorldlineValue route) => new
    {
        won = route.Won,
        survives = route.PlayerHp > 0,
        netEconomicValueCenti = route.NetValueCenti,
        netPersistentHpDeltaCenti = route.NetPersistentHpDeltaCenti,
        netPotionOpportunityCostCenti = route.NetPotionOpportunityCostCenti,
        projectedBattleHpLost = route.ProjectedBattleHpLost,
        projectedBattlePotionCount = route.ProjectedBattlePotionCount,
        combatEndedTurn = route.Turn,
        deathSaveUseCount = route.DeathSaveUseCount,
        outstandingStolen = route.OutstandingStolen,
        forfeitsEncounterGold = route.ForfeitsGold,
        endPlayerHp = route.PlayerHp,
        endPlayerMaxHp = route.PlayerMaxHp,
        growthHpCredit = route.GrowthHpCredit,
        relicHpCredit = route.RelicHpCredit,
        postCombatMonotoneHeal = route.PostCombatRelicHeal,
        relicHealingHpCredit = route.RelicHealingHpCredit,
        originalPotionsUsedMask = route.OriginalPotionsUsedMask,
        explicitPotionUses = route.ExplicitPotionUses,
    };
}
